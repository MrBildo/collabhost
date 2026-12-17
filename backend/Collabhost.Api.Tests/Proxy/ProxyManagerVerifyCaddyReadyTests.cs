using System.Reflection;

using Collabhost.Api.ActivityLog;
using Collabhost.Api.Capabilities;
using Collabhost.Api.Data;
using Collabhost.Api.Data.AppTypes;
using Collabhost.Api.Platform;
using Collabhost.Api.Proxy;
using Collabhost.Api.Registry;
using Collabhost.Api.Supervisor;
using Collabhost.Api.Supervisor.Containment;
using Collabhost.Api.Tests.Fixtures;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Shouldly;

using Xunit;

namespace Collabhost.Api.Tests.Proxy;

// Tests the post-launch admin-API probe:
// - 5s overall deadline
// - 1s per-attempt timeout
// - 200ms delay between retries
// - returns true on first healthy response within deadline
// - returns false on deadline exhaustion
public class ProxyManagerVerifyCaddyReadyTests
{
    [Fact]
    public async Task VerifyCaddyReadyAsync_HealthyImmediately_ReturnsTrue()
    {
        var caddy = new ScriptedCaddyClient(alwaysReady: true);
        var manager = CreateProxyManager(caddy);

        var result = await manager.VerifyCaddyReadyAsync(CancellationToken.None);

        result.ShouldBeTrue();
        caddy.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task VerifyCaddyReadyAsync_SlowStart_ReturnsTrueWithinDeadline()
    {
        // Simulate slow-start: caddy returns unhealthy for the first two polls, healthy on the
        // third. With virtual time, two 200ms inter-attempt delays elapse logically before
        // the third call returns true -- well under the 5s deadline. Asserting in logical
        // time eliminates the wall-clock flake class that surfaced on PR #154 (card #258).
        var caddy = new ScriptedCaddyClient(readyAfterCalls: 3);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var manager = CreateProxyManager(caddy, clock);

        var start = clock.GetUtcNow();

        var probeTask = manager.VerifyCaddyReadyAsync(CancellationToken.None);

        await DriveProbeLoopAsync(probeTask, clock);

        var elapsed = clock.GetUtcNow() - start;

        (await probeTask).ShouldBeTrue();
        caddy.CallCount.ShouldBe(3);
        // Range assertion (#381 / #347 precedent; driver hardened in #394): the honest
        // virtual-time minimum is exactly two 200ms inter-attempt delays before the third
        // (successful) probe call. The floor (>= 400ms) is the load-bearing guard: it catches
        // the real regression -- the probe returning too fast because it skipped the
        // inter-attempt backoff or the readyAfterCalls gate broke and it returned on an
        // earlier call. The clock can only advance in 200ms steps (DriveProbeLoopAsync), so
        // 400ms is the exact honest minimum and the floor is tight; over-advance can only
        // inflate elapsed UP, never below the floor, so the floor is also flake-proof.
        //
        // The ceiling is the backstop for *residual* driver/continuation race. #394 hardened
        // DriveProbeLoopAsync's drain (bounded spin, ~20 scheduling opportunities per advance
        // vs the prior single fixed yield), which makes the over-advance that blew this
        // assertion under CI contention vanishingly unlikely -- so on a hardened driver this
        // lands at 400ms. The ceiling is deliberately KEPT (not tightened to a point assert)
        // because the determinism guarantee for the floor comes from the over-advance-only-
        // inflates asymmetry, not from the drain being provably perfect; tightening to an
        // exact == 400ms would re-bet on driver perfection and re-open the exact flake class
        // #347/#355/#381 patched. 2s is ample headroom yet stays well clear of the 5s
        // never-ready deadline signature -- and CallCount == 3 above already pins that the
        // probe returned on the third call rather than running to exhaustion.
        elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(400));
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task VerifyCaddyReadyAsync_NeverReady_ReturnsFalseAfter5s()
    {
        // Caddy is never ready. The probe loop must exhaust its 5s deadline and return false.
        // Virtual-time assertion: the deadline check fires when GetUtcNow() >= start + 5s,
        // which lands at exactly 5s of advanced clock (no wall-clock variance).
        var caddy = new ScriptedCaddyClient(alwaysReady: false);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var manager = CreateProxyManager(caddy, clock);

        var start = clock.GetUtcNow();

        var probeTask = manager.VerifyCaddyReadyAsync(CancellationToken.None);

        await DriveProbeLoopAsync(probeTask, clock);

        var elapsed = clock.GetUtcNow() - start;

        (await probeTask).ShouldBeFalse();
        // Loop predicate keeps iterating while UtcNow remains strictly less than the deadline.
        // With 200ms virtual-time steps starting at zero, the loop exits the first iteration
        // where the post-step clock reaches 5s exactly.
        elapsed.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task VerifyCaddyReadyAsync_CallerCancelled_ReturnsFalseFast()
    {
        // Caller cancellation tripping mid-probe must cause the probe to return false. Use the
        // time-provider-aware CTS constructor so the 300ms cancel timer also runs on virtual
        // time -- consistent with the rest of the file.
        var caddy = new ScriptedCaddyClient(alwaysReady: false);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var manager = CreateProxyManager(caddy, clock);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300), clock);

        var probeTask = manager.VerifyCaddyReadyAsync(cts.Token);

        await DriveProbeLoopAsync(probeTask, clock);

        (await probeTask).ShouldBeFalse();
    }

    [Fact]
    public async Task VerifyCaddyReadyAsync_PerAttemptTimeoutThrows_LoopContinuesToSuccess()
    {
        // Regression for #153 Phase 2 cold-boot bug: when IsReadyAsync throws
        // OperationCanceledException because the per-attempt linked CTS tripped (for
        // example, when a resilience pipeline eats the 1s budget during connection
        // acquisition), the probe loop must treat the exception as a per-attempt timeout
        // and continue, not let it propagate up to ProbeAndActivateAsync's outer OCE
        // catch and silently terminate the probe.
        //
        // Scenario: first attempt throws OCE (simulating the per-attempt CTS firing
        // mid-call); subsequent attempts return healthy. The probe must reach success.
        var caddy = new OceThenReadyCaddyClient(oceCountBeforeReady: 1);
        var manager = CreateProxyManager(caddy);

        var result = await manager.VerifyCaddyReadyAsync(CancellationToken.None);

        result.ShouldBeTrue();
        caddy.CallCount.ShouldBe(2);
    }

    [Fact]
    public async Task VerifyCaddyReadyAsync_EveryAttemptThrowsPerAttemptOce_ReturnsFalseAfter5s()
    {
        // Companion to the loop-continues test: if every attempt throws the per-attempt
        // OCE, the probe must still exhaust its 5s budget and return false (so
        // ProbeAndActivateAsync transitions to Failed + _proxyDisabled). Previously this
        // would bubble OCE into ProbeAndActivateAsync's outer catch and leave the state
        // at Starting forever. Virtual-time variant of the budget-exhaustion assertion.
        var caddy = new OceThenReadyCaddyClient(oceCountBeforeReady: int.MaxValue);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var manager = CreateProxyManager(caddy, clock);

        var start = clock.GetUtcNow();

        var probeTask = manager.VerifyCaddyReadyAsync(CancellationToken.None);

        await DriveProbeLoopAsync(probeTask, clock);

        var elapsed = clock.GetUtcNow() - start;

        (await probeTask).ShouldBeFalse();
        elapsed.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ProbeAndActivate_PerAttemptOceOnFirstAttempt_StillReachesRunning()
    {
        // End-to-end regression for the cold-boot bug. Before the fix, the per-attempt
        // OCE on the first IsReadyAsync call would propagate out of VerifyCaddyReadyAsync
        // and be swallowed by ProbeAndActivateAsync's "Expected during shutdown" catch.
        // The probe task would vanish and _currentState would stay at Starting for the
        // process lifetime. After the fix, the loop continues and the state reaches
        // Running on the next successful attempt.
        var caddy = new OceThenReadyCaddyClient(oceCountBeforeReady: 1);
        var manager = CreateProxyManager(caddy);

        manager.CurrentState.ShouldBe(ProxyState.Starting);

        await manager.ProbeAndActivateAsync(CancellationToken.None);

        manager.CurrentState.ShouldBe(ProxyState.Running);
    }

    [Fact]
    public void CurrentState_InitialValue_IsStarting()
    {
        var manager = CreateProxyManager(new ScriptedCaddyClient(alwaysReady: true));

        manager.CurrentState.ShouldBe(ProxyState.Starting);
    }

    [Fact]
    public async Task ProbeAndActivate_NeverReady_TransitionsToFailedAndDisables()
    {
        // MED-5: assert the downstream side-effects of the soft-fail path, not just the
        // VerifyCaddyReadyAsync return value. After the 5s probe budget exhausts, the
        // probe-and-activate flow must leave _currentState == Failed and _proxyDisabled == true.
        var caddy = new ScriptedCaddyClient(alwaysReady: false);
        var manager = CreateProxyManager(caddy);

        await manager.ProbeAndActivateAsync(CancellationToken.None);

        manager.CurrentState.ShouldBe(ProxyState.Failed);
        GetProxyDisabled(manager).ShouldBeTrue();
    }

    [Fact]
    public async Task ProbeAndActivate_ReadyFromStarting_TransitionsToRunning()
    {
        var caddy = new ScriptedCaddyClient(alwaysReady: true);
        var manager = CreateProxyManager(caddy);

        manager.CurrentState.ShouldBe(ProxyState.Starting);

        await manager.ProbeAndActivateAsync(CancellationToken.None);

        manager.CurrentState.ShouldBe(ProxyState.Running);
        GetProxyDisabled(manager).ShouldBeFalse();
    }

    [Fact]
    public async Task ProbeAndActivate_RecoversAfterLatchSet_ClearsDisabledLatch()
    {
        // PRX-01 regression: the disabled latch must clear on the probe-success / CAS-into-Running
        // recovery path so route sync resumes after a transient proxy outage -- no Collabhost
        // restart needed. Before the fix the latch set true and was cleared nowhere, so a recovered
        // proxy reported Running while sync stayed dead for the process lifetime.
        //
        // Scenario: a first never-ready probe latches _proxyDisabled = true and Failed (driven on
        // virtual time so the 5s budget elapses logically, not on the wall clock). A later restart
        // event re-opens the probe window (state back to Starting); the proxy is now up, so the
        // second probe succeeds, CASes into Running, and must clear the latch.
        var caddy = new RecoveringCaddyClient();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var manager = CreateProxyManager(caddy, clock);

        var firstProbe = manager.ProbeAndActivateAsync(CancellationToken.None);
        await DriveProbeLoopAsync(firstProbe, clock);
        await firstProbe;

        manager.CurrentState.ShouldBe(ProxyState.Failed);
        GetProxyDisabled(manager).ShouldBeTrue();

        // The proxy comes back: flip the client to ready and re-open the probe window (the Running
        // event handler does exactly this Exchange before spawning the next probe).
        caddy.MarkReady();
        SetCurrentState(manager, ProxyState.Starting);

        // The second probe is ready on its first call, so it completes without needing the clock
        // advanced -- await it directly.
        await manager.ProbeAndActivateAsync(CancellationToken.None);

        manager.CurrentState.ShouldBe(ProxyState.Running);
        GetProxyDisabled(manager).ShouldBeFalse();
    }

    [Fact]
    public async Task ProbeAndActivate_ReadyButTerminalEventLanded_KeepsDisabledLatch()
    {
        // Guard against over-clearing: when the probe sees Caddy ready but a terminal event
        // (Fatal/Crashed/Stopped) moved the state out of Starting mid-probe, the late Running
        // write is suppressed AND the latch must stay set -- the proxy is not actually back, so
        // resuming sync would be wrong. Only the won-CAS-from-Starting arm clears the latch.
        var caddy = new RecoveringCaddyClient();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var manager = CreateProxyManager(caddy, clock);

        var firstProbe = manager.ProbeAndActivateAsync(CancellationToken.None);
        await DriveProbeLoopAsync(firstProbe, clock);
        await firstProbe;

        GetProxyDisabled(manager).ShouldBeTrue();

        // The proxy is reachable again, but a terminal event landed instead of a clean restart:
        // state is Failed, not Starting. The second probe sees ready=true but its CAS-from-Starting
        // loses, so it must leave both the state and the latch untouched.
        caddy.MarkReady();
        SetCurrentState(manager, ProxyState.Failed);

        await manager.ProbeAndActivateAsync(CancellationToken.None);

        manager.CurrentState.ShouldBe(ProxyState.Failed);
        GetProxyDisabled(manager).ShouldBeTrue();
    }

    [Fact]
    public async Task ProbeAndActivate_CrashedMidProbe_LeavesStateAsFailed()
    {
        // MED-4: directed race test for the MED-1 CAS fix.
        //
        // Scenario: probe is mid-flight when a Crashed event fires. Previous code
        // (unconditional write) would overwrite Failed with Running and mask the crash.
        // After the CAS fix, the probe's late Running write must be suppressed -- state
        // stays at Failed. This test drives that interleave deterministically via a gated
        // CaddyClient: the probe blocks inside IsReadyAsync until we flip the state to
        // Failed, then releases, reads "ready=true", and attempts its CAS.
        using var gate = new ManualResetEventSlim(initialState: false);
        using var caddy = new GatedCaddyClient(gate, readyAfterGate: true);
        var manager = CreateProxyManager(caddy);

        manager.CurrentState.ShouldBe(ProxyState.Starting);

        // Start the probe on a background thread. It will block inside IsReadyAsync
        // waiting on the gate.
        var probeTask = Task.Run(() => manager.ProbeAndActivateAsync(CancellationToken.None));

        // Wait until the probe has entered IsReadyAsync (caddy client set the arrival flag).
        caddy.WaitForArrival(TimeSpan.FromSeconds(2)).ShouldBeTrue();

        // Simulate the Crashed event handler landing while the probe is still blocked.
        // Direct field write mimics what HandleProxyAppStateChange would do.
        SetCurrentState(manager, ProxyState.Failed);

        // Release the probe. It observes ready=true, tries to CAS from Starting->Running,
        // sees the field is already Failed, and must suppress the write.
        gate.Set();

        await probeTask;

        manager.CurrentState.ShouldBe(ProxyState.Failed);
    }

    [Fact]
    public async Task ProbeAndActivate_StoppedMidProbeNeverReady_LeavesStateAsStopped()
    {
        // Companion to the Crashed-mid-probe race: during the 5s probe budget a Stopped
        // event lands, then the probe never sees Caddy ready. The probe's Failed write
        // must also CAS from Starting, so Stopped is preserved.
        var caddy = new ScriptedCaddyClient(alwaysReady: false);
        var manager = CreateProxyManager(caddy);

        // Pretend the event handler wrote Stopped while the probe was mid-loop.
        SetCurrentState(manager, ProxyState.Stopped);

        await manager.ProbeAndActivateAsync(CancellationToken.None);

        manager.CurrentState.ShouldBe(ProxyState.Stopped);
        // _proxyDisabled still latches -- the probe is giving up on this process lifetime
        // even though it defers to the event handler for the public-facing state.
        GetProxyDisabled(manager).ShouldBeTrue();
    }

    private static bool GetProxyDisabled(ProxyManager manager)
    {
        var field = typeof(ProxyManager).GetField
        (
            "_proxyDisabled",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        field.ShouldNotBeNull();

        return (bool)field.GetValue(manager)!;
    }

    private static void SetCurrentState(ProxyManager manager, ProxyState state)
    {
        var field = typeof(ProxyManager).GetField
        (
            "_currentState",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        field.ShouldNotBeNull();
        field.SetValue(manager, (int)state);
    }

    private static ProxyManager CreateProxyManager(ICaddyClient caddy, TimeProvider? timeProvider = null)
    {
        var dbFactory = new UnusedDbContextFactory();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var appStore = new AppStore(dbFactory, cache, NullLogger<AppStore>.Instance);

        var settings = new ProxySettings
        {
            BaseDomain = "collab.internal",
            BinaryPath = null,
            ListenAddress = ":443",
            CertLifetime = "168h",
            AdminPort = 2019
        };

        var hostingSettings = new HostingSettings { ListenAddress = "localhost", ListenPort = 58400 };

        var typeStore = new TypeStore
        (
            new Collabhost.Api.Events.EventBus<TypeStoreReloadedEvent>(),
            new TypeStoreSettings { UserTypesDirectory = Path.Combine(Path.GetTempPath(), "collabhost-test-notexist") },
            settings,
            new StubHostEnvironment(),
            NullLogger<TypeStore>.Instance
        );

        var capabilityStore = new CapabilityStore(typeStore, appStore, NullLogger<CapabilityStore>.Instance);
        var runner = new UnusedProcessRunner();
        var eventBus = new Collabhost.Api.Events.EventBus<Collabhost.Api.Events.ProcessStateChangedEvent>();
        var activityEventStore = new ActivityEventStore(dbFactory, NullLogger<ActivityEventStore>.Instance);
        var supervisor = new ProcessSupervisor
        (
            runner,
            new NullContainment(),
            appStore,
            capabilityStore,
            typeStore,
            eventBus,
            [],
            [],
            [],
            new HostedAppBundleDirectory(Path.GetTempPath(), NullLogger<HostedAppBundleDirectory>.Instance),
            new PortAllocator(),
            activityEventStore,
            NullLogger<ProcessSupervisor>.Instance
        );

        return new ProxyManager
        (
            caddy,
            appStore,
            capabilityStore,
            typeStore,
            supervisor,
            eventBus,
            settings,
            hostingSettings,
            new Collabhost.Api.Portal.PortalSettings { Subdomain = "collabhost" },
            activityEventStore,
            new Collabhost.Api.StaticSite.RuntimeConfigFileWriter(capabilityStore, new Collabhost.Api.Registry.AppDataPathResolver(Path.GetTempPath()), NullLogger<Collabhost.Api.StaticSite.RuntimeConfigFileWriter>.Instance),
            new Collabhost.Api.Registry.AppDataPathResolver(Path.GetTempPath()),
            TestServeRootGuard.Create(appStore, capabilityStore, typeStore, supervisor),
            timeProvider ?? TimeProvider.System,
            NullLogger<ProxyManager>.Instance
        );
    }

    // Drives a probe-loop task to completion under a FakeTimeProvider clock by advancing
    // time in 200ms steps (the probe loop's inter-attempt delay) until the task completes.
    //
    // FakeTimeProvider.Advance fires due timer callbacks synchronously, which *completes* the
    // probe's `Task.Delay(200ms, clock)` -- but the probe's continuation (its next
    // IsReadyAsync call, then re-parking at the next Task.Delay, or completing) runs
    // asynchronously on the thread pool. The driver must let that continuation drain before
    // the next Advance: if it advances again while the continuation is still in flight, the
    // probe hasn't re-parked yet, so the extra Advance pumps a 200ms quantum that no
    // Task.Delay consumed -- inflating the measured virtual `elapsed`. That over-advance is
    // the root of the #347 / #355 / #381 sibling flakes. The original driver yielded a single
    // fixed Task.Delay(1) between advances; under CI contention 1ms is too short for the
    // thread-pool continuation to be scheduled and run, so the driver over-advances and the
    // virtual elapsed is inflated past tight point-assertions.
    //
    // The fix is a *bounded drain spin* between advances: give the continuation many
    // scheduling opportunities instead of one, breaking out the instant the probe completes.
    // On an uncontended runner the continuation drains in the first yield or two; under
    // contention the spin keeps yielding (bounded) until the continuation has had room to run.
    // Crucially the spin's exit condition is "the probe has had room to drain," not "the probe
    // has completed" -- a mid-flight probe that is *correctly* parked at its next delay reads
    // !IsCompleted until the clock advances again, so a wait-for-completion spin would burn its
    // whole budget every iteration. The drain spin instead yields a bounded budget (breaking
    // out early on completion), then lets the caller advance for the next quantum.
    //
    // The drain budget is real-wall and bounded per advance (20 yields x ~1ms), so total
    // real-wall cost is bounded by (advance count x budget), never by virtual time -- the
    // method stays deterministic. Over-advance only ever ADDS advances (inflates virtual
    // elapsed up); it can never push elapsed below the honest floor. So the drain is strictly
    // an improvement -- it removes the inflation that blew the ceiling, and the floor stays
    // safe regardless.
    //
    // The outer loop is bounded to 100 advances (~20s of virtual time, well past the probe's
    // 5s budget) so a buggy probe loop fails fast instead of hanging the test.
    private static async Task DriveProbeLoopAsync(Task probeTask, FakeTimeProvider clock)
    {
        for (var i = 0; i < 100; i++)
        {
            // Bounded drain: let the probe's thread-pool continuation from the previous
            // Advance settle before advancing again. Twenty independent scheduling
            // opportunities make a missed thread-pool slot under contention vanishingly
            // unlikely, where the prior single fixed yield was not enough. The uncontended
            // path breaks on the first or second check; the budget is only ever fully spent
            // for a probe genuinely parked and waiting for the next quantum (where spending
            // it is harmless -- we advance next).
            for (var drain = 0; drain < 20 && !probeTask.IsCompleted; drain++)
            {
                await Task.Delay(1);
            }

            if (probeTask.IsCompleted)
            {
                return;
            }

            clock.Advance(TimeSpan.FromMilliseconds(200));
        }

        // Final drain after the last advance.
        for (var drain = 0; drain < 20 && !probeTask.IsCompleted; drain++)
        {
            await Task.Delay(1);
        }

        probeTask.IsCompleted.ShouldBeTrue
        (
            "probe loop did not complete after advancing virtual time well past the 5s budget"
        );
    }
}

// Returns controllable readiness results. Tracks call count for assertions.
file sealed class ScriptedCaddyClient : ICaddyClient
{
    private readonly bool _alwaysReady;
    private readonly int _readyAfterCalls;
    private int _callCount;

    public ScriptedCaddyClient(bool alwaysReady)
    {
        _alwaysReady = alwaysReady;
        _readyAfterCalls = -1;
    }

    public ScriptedCaddyClient(int readyAfterCalls)
    {
        _alwaysReady = false;
        _readyAfterCalls = readyAfterCalls;
    }

    public int CallCount => _callCount;

    public Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        var current = Interlocked.Increment(ref _callCount);

        return _alwaysReady || (_readyAfterCalls > 0 && current >= _readyAfterCalls)
            ? Task.FromResult(true)
            : Task.FromResult(false);
    }

    public Task<LoadConfigResult> LoadConfigAsync(System.Text.Json.Nodes.JsonObject config, CancellationToken ct = default) =>
        Task.FromResult(LoadConfigResult.Ok());

    public Task<System.Text.Json.Nodes.JsonObject?> GetConfigAsync(CancellationToken ct = default) =>
        Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null);
}

// Returns unhealthy until MarkReady() is called, then healthy. Models a transient proxy
// outage that later recovers: the first probe exhausts its budget and latches disabled; after
// MarkReady the next probe succeeds. Drives the PRX-01 latch-clears-on-recovery regression.
file sealed class RecoveringCaddyClient : ICaddyClient
{
    private volatile bool _ready;

    public void MarkReady() => _ready = true;

    public Task<bool> IsReadyAsync(CancellationToken ct = default) =>
        Task.FromResult(_ready);

    public Task<LoadConfigResult> LoadConfigAsync(System.Text.Json.Nodes.JsonObject config, CancellationToken ct = default) =>
        Task.FromResult(LoadConfigResult.Ok());

    public Task<System.Text.Json.Nodes.JsonObject?> GetConfigAsync(CancellationToken ct = default) =>
        Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null);
}

// Throws OperationCanceledException for the first N calls (simulating the per-attempt
// CTS tripping mid-IsReadyAsync), then returns healthy. Drives the regression tests for
// the #153 Phase 2 cold-boot stuck-starting bug.
file sealed class OceThenReadyCaddyClient
(
    int oceCountBeforeReady
)
    : ICaddyClient
{
    private readonly int _oceCountBeforeReady = oceCountBeforeReady;
    private int _callCount;

    public int CallCount => _callCount;

    public Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        var current = Interlocked.Increment(ref _callCount);

        if (current <= _oceCountBeforeReady)
        {
            // Mirror what the real CaddyClient does when its linked CTS trips during
            // HttpClient.GetAsync: the underlying TaskCanceledException has
            // ct.IsCancellationRequested == true, so CaddyClient's narrow catch filter
            // rejects it and the exception propagates out.
            return Task.FromException<bool>(new OperationCanceledException(ct));
        }

        return Task.FromResult(true);
    }

    public Task<LoadConfigResult> LoadConfigAsync(System.Text.Json.Nodes.JsonObject config, CancellationToken ct = default) =>
        Task.FromResult(LoadConfigResult.Ok());

    public Task<System.Text.Json.Nodes.JsonObject?> GetConfigAsync(CancellationToken ct = default) =>
        Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null);
}

file sealed class UnusedDbContextFactory : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext() =>
        throw new NotSupportedException("Not used in probe tests");
#pragma warning disable VSTHRD200 // Async method naming -- interface implementation
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Not used in probe tests");
#pragma warning restore VSTHRD200
}

file sealed class UnusedProcessRunner : IManagedProcessRunner
{
    public IProcessHandle Start(ProcessStartConfiguration configuration) =>
        throw new NotSupportedException("Not used in probe tests");

    public Task<ProcessRunResult> RunToCompletionAsync
    (
        ProcessStartConfiguration configuration,
        TimeSpan timeout,
        CancellationToken ct = default
    ) =>
        throw new NotSupportedException("Not used in probe tests");
}

// Blocks inside IsReadyAsync until the gate is signalled. Used to orchestrate the
// directed MED-1 race (probe mid-flight when an event-handler write lands).
file sealed class GatedCaddyClient(ManualResetEventSlim gate, bool readyAfterGate) : ICaddyClient, IDisposable
{
    private readonly ManualResetEventSlim _gate = gate;
    private readonly bool _readyAfterGate = readyAfterGate;
    private readonly ManualResetEventSlim _arrival = new(initialState: false);

    public bool WaitForArrival(TimeSpan timeout) =>
        _arrival.Wait(timeout);

    public Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        _arrival.Set();
        _gate.Wait(ct);

        return Task.FromResult(_readyAfterGate);
    }

    public Task<LoadConfigResult> LoadConfigAsync(System.Text.Json.Nodes.JsonObject config, CancellationToken ct = default) =>
        Task.FromResult(LoadConfigResult.Ok());

    public Task<System.Text.Json.Nodes.JsonObject?> GetConfigAsync(CancellationToken ct = default) =>
        Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null);

    public void Dispose() =>
        _arrival.Dispose();
}
