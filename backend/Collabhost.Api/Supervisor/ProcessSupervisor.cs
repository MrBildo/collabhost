using System.Collections.Concurrent;
using System.Globalization;

using Collabhost.Api.ActivityLog;
using Collabhost.Api.Capabilities;
using Collabhost.Api.Capabilities.Configurations;
using Collabhost.Api.Data.AppTypes;
using Collabhost.Api.Events;
using Collabhost.Api.Registry;
using Collabhost.Api.Shared;
using Collabhost.Api.Supervisor.Containment;

namespace Collabhost.Api.Supervisor;

public class ProcessSupervisor
(
    IManagedProcessRunner runner,
    IProcessContainment containment,
    AppStore appStore,
    CapabilityStore capabilityStore,
    TypeStore typeStore,
    IEventBus<ProcessStateChangedEvent> eventBus,
    IEnumerable<IProcessArgumentProvider> argumentProviders,
    IEnumerable<IProcessEnvironmentProvider> environmentProviders,
    IEnumerable<IReservedPortInitializer> reservedPortInitializers,
    HostedAppBundleDirectory hostedAppBundleDirectory,
    PortAllocator portAllocator,
    ActivityEventStore activityEventStore,
    ILogger<ProcessSupervisor> logger
) : IHostedService, IDisposable
{
    private readonly IManagedProcessRunner _runner = runner
        ?? throw new ArgumentNullException(nameof(runner));

    private readonly IProcessContainment _containment = containment
        ?? throw new ArgumentNullException(nameof(containment));

    private readonly AppStore _appStore = appStore
        ?? throw new ArgumentNullException(nameof(appStore));

    private readonly CapabilityStore _capabilityStore = capabilityStore
        ?? throw new ArgumentNullException(nameof(capabilityStore));

    private readonly TypeStore _typeStore = typeStore
        ?? throw new ArgumentNullException(nameof(typeStore));

    private readonly IEventBus<ProcessStateChangedEvent> _eventBus = eventBus
        ?? throw new ArgumentNullException(nameof(eventBus));

    private readonly IProcessArgumentProvider[] _argumentProviders =
        [.. (argumentProviders ?? throw new ArgumentNullException(nameof(argumentProviders)))];

    private readonly IProcessEnvironmentProvider[] _environmentProviders =
        [.. (environmentProviders ?? throw new ArgumentNullException(nameof(environmentProviders)))];

    private readonly IReservedPortInitializer[] _reservedPortInitializers =
        [.. (reservedPortInitializers ?? throw new ArgumentNullException(nameof(reservedPortInitializers)))];

    private readonly HostedAppBundleDirectory _hostedAppBundleDirectory = hostedAppBundleDirectory
        ?? throw new ArgumentNullException(nameof(hostedAppBundleDirectory));

    private readonly PortAllocator _portAllocator = portAllocator
        ?? throw new ArgumentNullException(nameof(portAllocator));

    private readonly ActivityEventStore _activityEventStore = activityEventStore
        ?? throw new ArgumentNullException(nameof(activityEventStore));

    private readonly ILogger<ProcessSupervisor> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));

    private readonly ConcurrentDictionary<Ulid, ManagedProcess> _processes = new();
    private readonly ConcurrentDictionary<Ulid, RestartPolicy> _restartPolicies = new();
    private readonly ProcessLogBufferStore _logBufferStore = new();

    // SUP-01: per-appId operation lock held ON THE SUPERVISOR (keyed by the stable appId),
    // not on the ManagedProcess -- because start/restart REPLACE the ManagedProcess, a lock
    // living on the instance can never span the operation (disposing the object disposes the
    // lock). Every lifecycle operation (start / stop / restart / kill, the auto-start boot
    // loop, and the background startup-retry / crash-restart tasks) acquires this lock for the
    // WHOLE operation, so a given app's lifecycle is serialized and concurrent starts can never
    // double-spawn or orphan an OS process. The semaphore is created on first use and lives for
    // the supervisor's lifetime; it is intentionally not removed on app-delete (an unbounded but
    // tiny per-registered-app cost, and removing it would reopen a TOCTOU against an in-flight
    // operation -- the lock's whole job).
    private readonly ConcurrentDictionary<Ulid, SemaphoreSlim> _operationLocks = new();
    private Timer? _graceTimer;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Process supervisor starting -- checking for auto-start apps");

        _graceTimer = new Timer(CheckGracePeriods, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

        try
        {
            var apps = await _appStore.ListAsync(cancellationToken);

            // Reserve every pinned port before any automatic allocation runs.
            // A pinned app that is stopped (or not set to auto-start) still owns
            // its port -- otherwise an automatic allocation for a different app
            // could be handed that number while the pinned app is down, and the
            // pinned app would fail to bind when it next starts.
            await HydratePinnedPortReservationsAsync(apps, cancellationToken);

            // Infrastructure consumers (the proxy admin port) claim their ports now
            // -- after every pin is reserved, before anything auto-starts -- so their
            // allocation excludes pinned ports and cannot be handed a number a pin
            // owns. The proxy process may itself be auto-started in the loop below,
            // and it reads its admin port at start; the port must be set before that.
            foreach (var initializer in _reservedPortInitializers)
            {
                initializer.Initialize(_portAllocator);
            }

            foreach (var app in apps)
            {
                var autoStartConfiguration = await _capabilityStore.ResolveAsync<AutoStartConfiguration>
                (
                    "auto-start", app, cancellationToken
                );

                if (autoStartConfiguration is null || !autoStartConfiguration.Enabled)
                {
                    continue;
                }

                // Operator-stopped state survives Collabhost restart (card #350). If the
                // operator stopped this app via the Stop / Kill endpoint before the
                // restart, the persisted StoppedByOperator flag tells the supervisor to
                // skip auto-start. The flag clears on the next Start operation. The
                // peer hydration for routing-only apps lives in
                // ProxyManager.HydrateRouteStatesFromPersistenceAsync.
                if (app.StoppedByOperator)
                {
                    _logger.LogInformation
                    (
                        "Skipping auto-start for '{DisplayName}' -- stopped by operator before restart",
                        app.DisplayName
                    );
                    continue;
                }

                var hasProcess = _typeStore.HasBinding(app.AppTypeSlug, "process");

                if (!hasProcess)
                {
                    continue;
                }

                try
                {
                    _logger.LogInformation("Auto-starting app '{DisplayName}'", app.DisplayName);

                    // Boot auto-start is uncontended (the API has not begun accepting requests),
                    // but routed through the per-appId lock for one uniform acquire-site shape --
                    // every StartAppInternalAsync caller holds the supervisor lock, no per-caller
                    // "is this path contended?" judgment. (SUP-01)
                    await using (await AcquireAppLockAsync(app.Id, cancellationToken))
                    {
                        await StartAppInternalAsync(app.Id, cancellationToken);
                    }

                    try
                    {
                        await _activityEventStore.RecordAsync
                        (
                            ActivityEvent.ForSystem(ActivityEventTypes.AppAutoStarted, app.Id, app.Slug),
                            CancellationToken.None
                        );
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to record activity event for '{DisplayName}'", app.DisplayName);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogError
                    (
                        exception,
                        "Failed to auto-start app '{DisplayName}'",
                        app.DisplayName
                    );
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to run auto-start check");
        }

        _logger.LogInformation("Process supervisor started");
    }

    private async Task HydratePinnedPortReservationsAsync
    (
        IReadOnlyCollection<App> apps,
        CancellationToken ct
    )
    {
        foreach (var app in apps)
        {
            var portInjectionConfiguration = await _capabilityStore.ResolveAsync<PortInjectionConfiguration>
            (
                "port-injection", app, ct
            );

            if (portInjectionConfiguration is { FixedPort: > 0 } pinned)
            {
                _portAllocator.Reserve(app.Id, pinned.FixedPort);

                _logger.LogInformation
                (
                    "Reserved fixed port {Port} for '{DisplayName}'",
                    pinned.FixedPort,
                    app.DisplayName
                );
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Process supervisor stopping -- stopping all managed processes");

        if (_graceTimer is not null)
        {
            await _graceTimer.DisposeAsync();
        }

        // Cancel any pending restart-delay tasks BEFORE iterating processes.
        // Without this, a process in Backoff/Restarting state during shutdown will not
        // hit the IsRunning branch below; its Task.Delay completes after ApplicationStopping
        // fires and StartAppInternalAsync runs against a torn-down dictionary state. (#191)
        foreach (var process in _processes.Values)
        {
            process.CancelPendingRestart();
        }

        var stopTasks = _processes.Select
        (
            async kvp =>
            {
                var (appId, process) = kvp;

                // The lock-acquire here must not propagate the host's shutdown CT. The host's
                // linked shutdown token may already be signalled (host shutdown timeout, a second
                // SIGTERM, an internal sibling-service cancellation) by the time this closure runs.
                // SemaphoreSlim.WaitAsync(ct) with a signalled token throws TaskCanceledException
                // synchronously; aggregated through Task.WhenAll it escapes StopAsync as an
                // unhandled exception, and systemd marks the unit `failed (result: core-dump)`
                // instead of `inactive` -- even though the graceful shutdown work below has
                // already completed cleanly. The lock is uncontended at this point (the API has
                // stopped accepting requests; restart-retry closures hold no lock; pending
                // restart-delay tasks were cancelled in the loop above), so an unconditional
                // acquire is safe. The host CT is still honoured on the actual stop work
                // (StopProcessWithShutdownPolicyAsync below) -- propagation belongs ON the stop
                // work, not on the bookkeeping lock-acquire. Mirrors the grace-period site
                // below at the AcquireAppLockAsync(CancellationToken.None) call. (#358 / SUP-01)
                await using var _ = await AcquireAppLockAsync(appId, CancellationToken.None);

                if (process.IsRunning)
                {
                    await StopProcessWithShutdownPolicyAsync(appId, process, cancellationToken);

                    _logger.LogInformation
                    (
                        "Stopped app '{DisplayName}' (PID {Pid})",
                        process.DisplayName,
                        process.Pid
                    );
                }

                process.Dispose();
            }
        );

        await Task.WhenAll(stopTasks);

        _processes.Clear();
        _restartPolicies.Clear();
        _logBufferStore.Clear();

        _logger.LogInformation("Process supervisor stopped");
    }

    // SUP-01: acquire the supervisor-held per-appId operation lock. Held across a whole
    // lifecycle operation so concurrent start/stop/restart/kill of the same app serialize.
    // The semaphore is keyed by the stable appId on the supervisor, so it survives the
    // ManagedProcess replacement that start/restart performs -- the exact property a
    // per-ManagedProcess lock cannot provide.
    private async Task<IAsyncDisposable> AcquireAppLockAsync(Ulid appId, CancellationToken ct)
    {
        var gate = _operationLocks.GetOrAdd(appId, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(ct);

        return new OperationLockRelease(gate);
    }

    public async Task<ManagedProcess> StartAppAsync(Ulid appId, CancellationToken ct = default)
    {
        await using var operationLock = await AcquireAppLockAsync(appId, ct);

        // If a previous ManagedProcess exists in a NON-active terminal state (Stopped, Crashed,
        // Fatal, Backoff -- anything that is neither Running nor Starting), dispose it BEFORE
        // starting the new one. A Running or Starting process already owns a live OS spawn and is
        // left for StartAppInternalAsync to reject ("already running") -- disposing it here would
        // drop the supervisor's only handle on a live process and orphan it. Holding the
        // supervisor's per-appId lock (not the old process's own lock) is what makes the
        // dispose-then-start sequence safe to serialize: a concurrent start blocks on the lock
        // instead of racing through this check-then-act window and double-spawning. (SUP-01)
        if (_processes.TryGetValue(appId, out var existing)
            && existing.State is not (ProcessState.Running or ProcessState.Starting))
        {
            _processes.TryRemove(appId, out _);
            existing.Dispose();
        }

        return await StartAppInternalAsync(appId, ct);
    }

    public async Task<ManagedProcess> StopAppAsync(Ulid appId, CancellationToken ct = default)
    {
        await using var _ = await AcquireAppLockAsync(appId, ct);

        if (!_processes.TryGetValue(appId, out var process) || process.IsStopped)
        {
            throw new InvalidOperationException("App is already stopped.");
        }

        process.MarkStoppedByOperator();

        // Persist the operator-stop intent. Mirrors the in-memory MarkStoppedByOperator()
        // call onto persistence so the state survives Collabhost restart. Best-effort --
        // a DB failure here does not abort the stop; the in-memory flag still suppresses
        // crash-restart within this lifetime, and the operator can re-stop after restart
        // to converge. Card #350.
        try
        {
            await _appStore.SetStoppedByOperatorAsync(appId, process.AppSlug, true, ct);
        }
        catch (Exception persistException)
        {
            _logger.LogWarning
            (
                persistException,
                "Failed to persist StoppedByOperator flag for '{DisplayName}'",
                process.DisplayName
            );
        }

        await StopProcessWithShutdownPolicyAsync(appId, process, ct);

        _logger.LogInformation("Stopped app '{DisplayName}'", process.DisplayName);

        return process;
    }

    public async Task<ManagedProcess> RestartAppAsync(Ulid appId, CancellationToken ct = default)
    {
        // One supervisor lock spans the whole stop-then-start so no concurrent operator
        // start, stop, or crash-restart can interleave between the two halves and orphan
        // a process. The lock lives on the supervisor (keyed by appId), so disposing the
        // stopped ManagedProcess below does NOT invalidate it -- the property the old
        // per-process lock could not provide. (SUP-01)
        await using var operationLock = await AcquireAppLockAsync(appId, ct);

        if (_processes.TryGetValue(appId, out var existing) && existing.IsRunning)
        {
            existing.MarkStoppedByOperator();

            await StopProcessWithShutdownPolicyAsync(appId, existing, ct);

            _processes.TryRemove(appId, out _);
            existing.Dispose();
        }

        return await StartAppInternalAsync(appId, ct);
    }

    public async Task KillAppAsync(Ulid appId, CancellationToken ct = default)
    {
        await using var _ = await AcquireAppLockAsync(appId, ct);

        if (!_processes.TryGetValue(appId, out var process))
        {
            throw new InvalidOperationException("No managed process found for this app.");
        }

        process.MarkStoppedByOperator();

        // Persist the operator-stop intent (kill is operator-driven). Card #350.
        try
        {
            await _appStore.SetStoppedByOperatorAsync(appId, process.AppSlug, true, ct);
        }
        catch (Exception persistException)
        {
            _logger.LogWarning
            (
                persistException,
                "Failed to persist StoppedByOperator flag for '{DisplayName}' on kill",
                process.DisplayName
            );
        }

        process.KillProcess();

        var previous = process.MarkStopped();

        PublishStateChanged(process, previous);

        _logger.LogInformation("Killed app '{DisplayName}'", process.DisplayName);
    }

    public ManagedProcess? GetProcess(Ulid appId)
    {
        _processes.TryGetValue(appId, out var process);
        return process;
    }

    // Snapshot of all currently-tracked processes. The returned collection is a copy --
    // callers that iterate while a process starts, stops, or restarts will not see
    // their iteration corrupted, but they may see a stale entry for a single tick.
    public IReadOnlyCollection<ManagedProcess> GetProcesses() => [.. _processes.Values];

    public RingBuffer<LogEntry> GetOrCreateLogBuffer(Ulid appId) =>
        _logBufferStore.GetOrCreate(appId);

    public void CleanupDeletedApp(Ulid appId, string appSlug)
    {
        _logBufferStore.Remove(appId);
        _restartPolicies.TryRemove(appId, out _);

        // A deleted app's pinned-port reservation (if any) returns to the
        // automatic-allocation pool. No-op when the app was never pinned.
        _portAllocator.Release(appId);

        if (_processes.TryRemove(appId, out var process))
        {
            process.Dispose();
        }

        // Best-effort reap of the per-app single-file bundle-extraction dir
        // provisioned at start for hosted dotnet-apps. Slug-keyed and isolated,
        // so a non-dotnet app simply has no dir to remove. (#313.)
        _hostedAppBundleDirectory.Reap(appSlug);
    }

    private async Task<ManagedProcess> StartAppInternalAsync(Ulid appId, CancellationToken ct)
    {
        // Reject a start when a spawn already exists for this app -- Running OR Starting. A
        // Starting process has ALREADY spawned its OS process and registered (it only stays
        // Starting until the grace-period task promotes it); restarting it here would spawn a
        // second OS process and orphan the first. The IsRunning-only check missed the Starting
        // window -- the gap that let two serialized starts double-spawn when the second ran during
        // the first's grace period. (SUP-01)
        if (_processes.TryGetValue(appId, out var existing)
            && existing.State is ProcessState.Running or ProcessState.Starting)
        {
            throw new InvalidOperationException("App is already running.");
        }

        var app = await _appStore.GetByIdAsync(appId, ct)
            ?? throw new InvalidOperationException("App not found.");

        // Everything up to the spawn that has no side effect is the launch plan, built by the
        // same function the static-site folder guard calls for the proxy. Building every launch
        // from it is what keeps the two in step: while the plan fails, the app can't start.
        LaunchPlan plan;

        try
        {
            plan = await PlanLaunchAsync(app, ct);
        }
        catch (LaunchPlanException ex)
        {
            if (ex.ParkMessage is not null)
            {
                ParkErrorProcess(appId, app, ex.ParkMessage);
            }

            throw new InvalidOperationException(ex.Message, ex);
        }

        foreach (var warning in plan.Warnings)
        {
            _logger.LogWarning("{Warning}", warning);
        }

        var processConfiguration = plan.ProcessConfiguration;
        var discoveredProcess = plan.DiscoveredProcess;

        // Allow subsystems to augment process arguments at start time.
        // This is how the proxy subsystem injects the dynamic admin port into Caddy's arguments.
        var augmentedArguments = discoveredProcess.Arguments;

        foreach (var provider in _argumentProviders)
        {
            augmentedArguments = provider.AugmentArguments(app.Slug, augmentedArguments);
        }

        if (!string.Equals(augmentedArguments, discoveredProcess.Arguments, StringComparison.Ordinal))
        {
            discoveredProcess = discoveredProcess with { Arguments = augmentedArguments };
        }

        // The plan named the bundle-extraction folder; creating it is the start path's side effect.
        if (plan.BundleDirectory is not null)
        {
            _hostedAppBundleDirectory.EnsureFor(app.Slug);
        }

        var environmentVariables = new Dictionary<string, string>(plan.EnvironmentVariables, StringComparer.Ordinal);

        var managed = new ManagedProcess(app.Id, app.Slug, app.DisplayName);

        var portInjectionConfiguration = await _capabilityStore.ResolveAsync<PortInjectionConfiguration>
        (
            "port-injection", app, ct
        );

        if (portInjectionConfiguration is not null)
        {
            int effectivePort;

            // A non-zero FixedPort pins the app to a stable address so consumers
            // that reach it at localhost:<port> survive its restarts without
            // re-pointing. Reserve it so automatic allocation for any other app
            // can never be handed the same number. Zero (the default) keeps the
            // historical behavior: the platform picks a free port automatically.
            if (portInjectionConfiguration.FixedPort > 0)
            {
                effectivePort = portInjectionConfiguration.FixedPort;
                _portAllocator.Reserve(appId, effectivePort);

                // A reservation only keeps Collabhost from internally reassigning
                // the port -- it says nothing about an owner OUTSIDE Collabhost
                // (another host service, a container, a leftover process). The
                // pinned app is about to be told to bind this exact number; if it
                // is already taken the child would fail to bind and crash-loop
                // opaquely. Validate live availability here, at the point of bind,
                // and hard-fail attributably instead of letting it loop.
                // "Attributable" means the port was held at probe time: the probe
                // releases the port before the child binds it, so a port stolen in
                // the sub-millisecond window between probe and child-bind is an
                // inherent TOCTOU that falls to the normal crash path, not this
                // Fatal hard-stop. The probe still deterministically catches the
                // common case -- a port already held by another owner at start.
                if (!PortAllocator.IsPortAvailable(effectivePort))
                {
                    var reason = string.Format
                    (
                        CultureInfo.InvariantCulture,
                        "Cannot start app: pinned port {0} is already in use by another "
                        + "process on this machine. Free the port or change the pinned "
                        + "port in the app's settings, then start the app again.",
                        effectivePort
                    );

                    ParkErrorProcess(appId, app, reason, ProcessState.Fatal);

                    throw new InvalidOperationException(reason);
                }
            }
            else
            {
                // No pin (or an unpin: FixedPort went N->0). Release any prior
                // reservation this app held so unpinning returns the port to the
                // automatic pool in the same session, symmetric with delete --
                // not only on the next reboot. Release is a no-op when nothing
                // was reserved, so the unpinned-from-the-start case is unaffected.
                _portAllocator.Release(appId);

                effectivePort = await _portAllocator.AllocateAsync(ct);
            }

            managed.AssignPort(effectivePort);

            var formattedPortValue = portInjectionConfiguration.PortFormat
                .Replace
                (
                    "{port}",
                    effectivePort.ToString(CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase
                );

            // Port injection wins on name conflict with environment defaults
            environmentVariables[portInjectionConfiguration.EnvironmentVariableName] = formattedPortValue;
        }

        var previousState = managed.MarkStarting();
        managed.ClearStoppedByOperator();

        PublishStateChanged(managed, previousState);

        var startConfiguration = new ProcessStartConfiguration
        (
            discoveredProcess.Command,
            discoveredProcess.Arguments,
            discoveredProcess.WorkingDirectory,
            environmentVariables,
            (line, stream) => GetOrCreateLogBuffer(app.Id).Add(new LogEntry(DateTime.UtcNow, stream, line, LogLevelParser.ParseLevel(line)))
        );

        // Recorded before the spawn and before the record is registered, and never changed after:
        // the folder guard reads it without the per-app lock to know where the running proxy
        // keeps its keys.
        managed.RecordLaunch
        (
            new LaunchRecord
            (
                discoveredProcess.WorkingDirectory,
                ChildProcessEnvironment.Build(environmentVariables)
            )
        );

        var handle = _runner.Start(startConfiguration);

        var container = _containment.CreateContainer(app.Slug);

        if (container is not null)
        {
            if (!container.AssignProcess(handle.Pid))
            {
                _logger.LogWarning("Failed to assign process to containment for '{Slug}'", app.Slug);
            }
        }

        managed.SetContainmentHandle(container);

        // Store the handle and PID without transitioning to Running --
        // the grace period task handles the Starting -> Running transition
        managed.SetHandle(handle);

        var restartConfiguration = await _capabilityStore.ResolveAsync<RestartConfiguration>
        (
            "restart", app, ct
        );

        _restartPolicies[appId] = restartConfiguration?.Policy ?? RestartPolicy.Never;

        // Wire exit handler BEFORE registering the process -- so we catch exits during startup
        handle.Exited += exitCode => OnProcessExited(appId, exitCode);

        _processes.TryRemove(appId, out var old);
        old?.Dispose();

        _processes[appId] = managed;

        // Clear the persisted operator-stop flag once the start has committed.
        // Mirrors the in-memory ClearStoppedByOperator() above onto persistence so
        // the state survives Collabhost restart. Best-effort -- a transient DB
        // failure here does not roll back the start (the process IS running), but
        // a subsequent restart could then skip auto-start; the operator can
        // re-start manually to converge. Card #350.
        try
        {
            await _appStore.SetStoppedByOperatorAsync(appId, app.Slug, false, ct);
        }
        catch (Exception persistException)
        {
            _logger.LogWarning
            (
                persistException,
                "Failed to clear persisted StoppedByOperator flag for '{DisplayName}'",
                app.DisplayName
            );
        }

        _logger.LogInformation
        (
            "Started app '{DisplayName}' (PID {Pid}, Port {Port})",
            app.DisplayName,
            handle.Pid,
            managed.Port?.ToString(CultureInfo.InvariantCulture) ?? "none"
        );

        // Grace period: wait before promoting Starting -> Running.
        // If the process exits during this window, OnProcessExited handles it as a startup failure.
        var gracePeriodSeconds = processConfiguration.StartupGracePeriodSeconds;

        // Grace period is intentionally fire-and-forget -- the task is self-contained
        // with full error handling and acquires the supervisor's per-appId lock before
        // mutating state, serializing the Starting -> Running promotion against any
        // concurrent operator stop/restart. (SUP-01)
#pragma warning disable VSTHRD110, MA0134, CS4014, CA2016, MA0040
        Task.Run
        (
            async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(gracePeriodSeconds), CancellationToken.None);

                    await using var _ = await AcquireAppLockAsync(appId, CancellationToken.None);

                    // The ManagedProcess may have been disposed/replaced by a startup retry or
                    // operator stop. Re-check UNDER the lock that the dictionary still holds THIS
                    // instance before promoting it -- if not, this grace period task is stale.
                    if (!_processes.TryGetValue(appId, out var current) || !ReferenceEquals(current, managed))
                    {
                        return;
                    }

                    if (!managed.HasProcessExited && managed.State == ProcessState.Starting)
                    {
                        var previous = managed.MarkRunning();

                        PublishStateChanged(managed, previous);

                        _logger.LogInformation
                        (
                            "App '{DisplayName}' passed startup grace period ({Seconds}s)",
                            managed.DisplayName,
                            gracePeriodSeconds
                        );
                    }
                }
                catch (ObjectDisposedException)
                {
                    // The ManagedProcess was disposed by a retry or restart -- this grace period
                    // task is stale and should silently exit
                }
                catch (Exception exception)
                {
                    _logger.LogError
                    (
                        exception,
                        "Error during startup grace period for '{DisplayName}'",
                        managed.DisplayName
                    );
                }
            }
        );
#pragma warning restore VSTHRD110, MA0134, CS4014, CA2016, MA0040

        return managed;
    }

    private void OnProcessExited(Ulid appId, int exitCode)
    {
        if (!_processes.TryGetValue(appId, out var process))
        {
            return;
        }

        if (process.State is ProcessState.Stopping or ProcessState.Stopped or ProcessState.Fatal)
        {
            return;
        }

        if (process.StoppedByOperator)
        {
            var previous = process.MarkCrashed(exitCode);

            PublishStateChanged(process, previous);

            _logger.LogInformation
            (
                "App '{DisplayName}' was stopped by operator -- skipping restart (exit code: {ExitCode})",
                process.DisplayName,
                exitCode
            );

            return;
        }

        if (process.State == ProcessState.Starting)
        {
            OnStartupFailure(appId, process, exitCode);
        }
        else
        {
            OnRuntimeCrash(appId, process, exitCode);
        }
    }

    // Called from synchronous Exited event callback -- sync-over-async is intentional
#pragma warning disable VSTHRD002
    private void OnStartupFailure(Ulid appId, ManagedProcess process, int exitCode)
    {
        var previousState = process.MarkBackoff(exitCode);

        PublishStateChanged(process, previousState);

        _logger.LogWarning
        (
            "App '{DisplayName}' failed to start (exit code: {ExitCode}, attempt: {Attempt})",
            process.DisplayName,
            exitCode,
            process.StartupFailures
        );

        // Resolve max startup retries from config -- use default if unavailable
        var maxStartupRetries = 3;

        try
        {
            var app = _appStore.GetByIdAsync(appId, CancellationToken.None).GetAwaiter().GetResult();

            if (app is not null)
            {
                var processConfiguration = _capabilityStore.ResolveAsync<ProcessConfiguration>
                (
                    "process", app, CancellationToken.None
                ).GetAwaiter().GetResult();

                if (processConfiguration is not null)
                {
                    maxStartupRetries = processConfiguration.MaxStartupRetries;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning
            (
                exception,
                "Failed to resolve startup config for '{DisplayName}' -- using default max retries",
                process.DisplayName
            );
        }

        if (process.HasMaxStartupRetriesExceeded(maxStartupRetries))
        {
            previousState = process.MarkFatal();

            PublishStateChanged(process, previousState);

            _logger.LogError
            (
                "App '{DisplayName}' failed to start {Attempts} times -- manual restart required",
                process.DisplayName,
                process.StartupFailures
            );

            try
            {
                _activityEventStore.RecordAsync
                (
                    ActivityEvent.ForSystem
                    (
                        ActivityEventTypes.AppFatal,
                        appId,
                        process.AppSlug,
                        JsonSerializer.Serialize(new { failureCount = process.StartupFailures })
                    ),
                    CancellationToken.None
                ).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to record activity event for '{DisplayName}'", process.DisplayName);
            }

            return;
        }

        // Schedule startup retry with linear delay
        var delay = process.GetStartupRetryDelay();

        _logger.LogInformation
        (
            "App '{DisplayName}' will retry startup in {Delay}s",
            process.DisplayName,
            delay.TotalSeconds
        );

        var cancellation = new CancellationTokenSource();
        process.SetRestartDelayCancellation(cancellation);

        // Capture the token, not the source. CancelPendingRestart() disposes the source
        // (operator stop / process replace); a closure that reads cancellation.Token after
        // disposal throws ObjectDisposedException, which masks the real failure as
        // "Failed to retry startup". A CancellationToken value stays valid post-dispose --
        // a cancelled token simply trips the OperationCanceledException catch below. (#312)
        var token = cancellation.Token;

        // Startup retry is intentionally fire-and-forget from a synchronous event callback (Exited event).
        // The task is self-contained with full error handling and the CancellationTokenSource
        // is tracked on ManagedProcess for cancellation on operator stop.
#pragma warning disable VSTHRD110, MA0134
        Task.Run
        (
            async () =>
            {
                try
                {
                    // Delay OUTSIDE the lock -- holding the per-appId lock across the whole
                    // backoff window would needlessly block an operator stop for that duration.
                    await Task.Delay(delay, token);

                    // The replace-and-start runs UNDER the supervisor's per-appId lock so it
                    // cannot interleave with a concurrent operator start/stop and double-spawn. (SUP-01)
                    await using var _ = await AcquireAppLockAsync(appId, token);

                    // Stale-retry guard: only tear down and respawn if the dictionary still holds
                    // THIS Backoff instance. If an operator start (or another lifecycle op) already
                    // replaced it while this retry was parked on the lock, removing the slot here
                    // would dispose a live process and orphan its spawn -- this retry is stale. (SUP-01)
                    if (!_processes.TryGetValue(appId, out var current) || !ReferenceEquals(current, process))
                    {
                        return;
                    }

                    _processes.TryRemove(appId, out var stale);

                    stale?.Dispose();

                    await StartAppInternalAsync(appId, token);
                }
                catch (OperationCanceledException)
                {
#pragma warning disable S6667 // OperationCanceledException is not a failure
                    _logger.LogDebug("Startup retry cancelled for '{DisplayName}'", process.DisplayName);
#pragma warning restore S6667
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Failed to retry startup for '{DisplayName}'", process.DisplayName);
                }
            },
            token
        );
#pragma warning restore VSTHRD110, MA0134
    }
#pragma warning restore VSTHRD002

    // Called from synchronous Exited event callback -- sync-over-async is intentional
#pragma warning disable VSTHRD002
    private void OnRuntimeCrash(Ulid appId, ManagedProcess process, int exitCode)
    {
        // Check if exit code is a success code (clean shutdown, not a crash)
        var successExitCodes = new[] { 0 };

        try
        {
            var app = _appStore.GetByIdAsync(appId, CancellationToken.None).GetAwaiter().GetResult();

            if (app is not null)
            {
                var restartConfiguration = _capabilityStore.ResolveAsync<RestartConfiguration>
                (
                    "restart", app, CancellationToken.None
                ).GetAwaiter().GetResult();

                if (restartConfiguration?.SuccessExitCodes is not null)
                {
                    successExitCodes = restartConfiguration.SuccessExitCodes;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning
            (
                exception,
                "Failed to resolve restart config for '{DisplayName}' -- using default success exit codes",
                process.DisplayName
            );
        }

        if (successExitCodes.Contains(exitCode))
        {
            var previous = process.MarkStopped();

            PublishStateChanged(process, previous);

            _logger.LogInformation
            (
                "App '{DisplayName}' exited with success code {ExitCode}",
                process.DisplayName,
                exitCode
            );

            return;
        }

        var previousState = process.MarkCrashed(exitCode);

        PublishStateChanged(process, previousState);

        _logger.LogWarning
        (
            "App '{DisplayName}' crashed with exit code {ExitCode}",
            process.DisplayName,
            exitCode
        );

        try
        {
            _activityEventStore.RecordAsync
            (
                ActivityEvent.ForSystem
                (
                    ActivityEventTypes.AppCrashed,
                    appId,
                    process.AppSlug,
                    JsonSerializer.Serialize(new { exitCode })
                ),
                CancellationToken.None
            ).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record activity event for '{DisplayName}'", process.DisplayName);
        }

        _restartPolicies.TryGetValue(appId, out var restartPolicy);

        var shouldRestart = restartPolicy switch
        {
            RestartPolicy.Always => true,
            RestartPolicy.OnCrash => true,
            _ => false
        };

        if (!shouldRestart)
        {
            _logger.LogInformation
            (
                "Restart policy '{RestartPolicy}' for '{DisplayName}' -- not restarting",
                restartPolicy,
                process.DisplayName
            );

            return;
        }

        if (process.HasMaxRestartsExceeded())
        {
            previousState = process.MarkFatal();

            PublishStateChanged(process, previousState);

            _logger.LogError
            (
                "App '{DisplayName}' has exceeded maximum restart count -- manual restart required",
                process.DisplayName
            );

            try
            {
                _activityEventStore.RecordAsync
                (
                    ActivityEvent.ForSystem
                    (
                        ActivityEventTypes.AppFatal,
                        appId,
                        process.AppSlug,
                        JsonSerializer.Serialize(new { failureCount = process.RestartCount })
                    ),
                    CancellationToken.None
                ).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to record activity event for '{DisplayName}'", process.DisplayName);
            }

            return;
        }

        var delay = process.GetBackoffDelay();

        _logger.LogInformation
        (
            "Restart policy '{RestartPolicy}' for '{DisplayName}' -- restarting after {Delay}s",
            restartPolicy,
            process.DisplayName,
            delay.TotalSeconds
        );

        previousState = process.MarkRestarting();

        PublishStateChanged(process, previousState);

        var cancellation = new CancellationTokenSource();
        process.SetRestartDelayCancellation(cancellation);

        // Capture the token, not the source. CancelPendingRestart() disposes the source
        // (operator stop / process replace); a closure that reads cancellation.Token after
        // disposal throws ObjectDisposedException, which masks the real failure as
        // "Failed to restart". A CancellationToken value stays valid post-dispose --
        // a cancelled token simply trips the OperationCanceledException catch below. (#312)
        var token = cancellation.Token;

        // Restart is intentionally fire-and-forget from a synchronous event callback (Exited event).
        // The task is self-contained with full error handling and the CancellationTokenSource
        // is tracked on ManagedProcess for cancellation on operator stop.
#pragma warning disable VSTHRD110, MA0134
        Task.Run
        (
            async () =>
            {
                try
                {
                    // Delay OUTSIDE the lock -- holding the per-appId lock across the whole
                    // backoff window would needlessly block an operator stop for that duration.
                    await Task.Delay(delay, token);

                    // The replace-and-start runs UNDER the supervisor's per-appId lock so it
                    // cannot interleave with a concurrent operator start or stop and double-spawn.
                    // The lock releases before the (non-lifecycle) activity-event record. (SUP-01)
                    await using (await AcquireAppLockAsync(appId, token))
                    {
                        // Stale-restart guard: only respawn if the dictionary still holds THIS
                        // crashed instance. If an operator start/restart already replaced it while
                        // this restart was parked on the lock, removing the slot here would orphan
                        // the live process the newer op spawned -- this restart is stale. (SUP-01)
                        if (!_processes.TryGetValue(appId, out var current) || !ReferenceEquals(current, process))
                        {
                            return;
                        }

                        _processes.TryRemove(appId, out var stale);

                        stale?.Dispose();

                        await StartAppInternalAsync(appId, token);
                    }

                    try
                    {
                        await _activityEventStore.RecordAsync
                        (
                            ActivityEvent.ForSystem
                            (
                                ActivityEventTypes.AppAutoRestarted,
                                appId,
                                process.AppSlug,
                                JsonSerializer.Serialize
                                (
                                    new { restartCount = process.RestartCount, exitCode }
                                )
                            ),
                            CancellationToken.None
                        );
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to record activity event for '{DisplayName}'", process.DisplayName);
                    }
                }
                catch (OperationCanceledException)
                {
#pragma warning disable S6667 // OperationCanceledException is not a failure
                    _logger.LogDebug("Restart cancelled for '{DisplayName}'", process.DisplayName);
#pragma warning restore S6667
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Failed to restart '{DisplayName}'", process.DisplayName);
                }
            },
            token
        );
#pragma warning restore VSTHRD110, MA0134
    }
#pragma warning restore VSTHRD002

    private async Task StopProcessWithShutdownPolicyAsync(Ulid appId, ManagedProcess process, CancellationToken cancellationToken)
    {
        var shutdownTimeoutSeconds = 10;

        try
        {
            var app = await _appStore.GetByIdAsync(appId, cancellationToken);

            if (app is not null)
            {
                var processConfiguration = await _capabilityStore.ResolveAsync<ProcessConfiguration>
                (
                    "process", app, cancellationToken
                );

                if (processConfiguration is not null)
                {
                    shutdownTimeoutSeconds = processConfiguration.ShutdownTimeoutSeconds;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning
            (
                exception,
                "Failed to resolve shutdown config for '{DisplayName}' -- using default timeout",
                process.DisplayName
            );
        }

        var previousState = process.MarkStopping();

        PublishStateChanged(process, previousState);

        await SendGracefulShutdownAsync(process, shutdownTimeoutSeconds, cancellationToken);

        previousState = process.MarkStopped();

        PublishStateChanged(process, previousState);
    }

    private async Task SendGracefulShutdownAsync(ManagedProcess process, int shutdownTimeoutSeconds, CancellationToken cancellationToken)
    {
        _logger.LogInformation
        (
            "Attempting graceful shutdown for '{DisplayName}' (timeout: {Timeout}s)",
            process.DisplayName,
            shutdownTimeoutSeconds
        );

        try
        {
            var signalSent = process.TryGracefulShutdown();

            if (!signalSent)
            {
                _logger.LogWarning
                (
                    "Could not send graceful shutdown signal to '{DisplayName}' -- hard killing",
                    process.DisplayName
                );
                process.KillProcess();
                return;
            }

            _logger.LogDebug("Graceful shutdown signal sent to '{DisplayName}'", process.DisplayName);

            // Link the host's shutdown token with the per-app shutdown timeout.
            // Whichever fires first trips the polling loop and falls through to hard kill,
            // so supervisor shutdown is bounded by min(host budget, per-app timeout). (#191)
            using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellation.CancelAfter(TimeSpan.FromSeconds(shutdownTimeoutSeconds));

            try
            {
                while (!timeoutCancellation.Token.IsCancellationRequested)
                {
                    if (process.HasProcessExited)
                    {
                        _logger.LogInformation("App '{DisplayName}' exited gracefully", process.DisplayName);
                        return;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250), timeoutCancellation.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Either the host budget elapsed or the per-app timeout fired -- fall through to hard kill
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning
            (
                exception,
                "Graceful shutdown error for '{DisplayName}' -- hard killing",
                process.DisplayName
            );
        }

        _logger.LogInformation
        (
            "Graceful shutdown timed out for '{DisplayName}' -- hard killing",
            process.DisplayName
        );

        process.KillProcess();
    }

    private void CheckGracePeriods(object? state)
    {
        foreach (var (appId, process) in _processes)
        {
            if (process.ShouldResetRestartCount())
            {
                process.ResetRestartCount();

                _logger.LogDebug
                (
                    "Reset restart count for '{DisplayName}' after grace period",
                    process.DisplayName
                );
            }

            // Reconciliation: detect processes that died without the supervisor noticing
            if (process.State == ProcessState.Running && process.HasProcessExited)
            {
                _logger.LogWarning
                (
                    "Reconciliation: process '{Slug}' is marked Running but has exited",
                    process.AppSlug
                );

                OnProcessExited(appId, process.HandleExitCode ?? -1);
            }
        }
    }

    private void PublishStateChanged(ManagedProcess process, ProcessState previousState) =>
        _eventBus.Publish
        (
            new ProcessStateChangedEvent
            (
                process.AppId,
                process.AppSlug,
                previousState,
                process.State,
                process.Port
            )
        );

    public void Dispose()
    {
        _graceTimer?.Dispose();

        foreach (var (_, process) in _processes)
        {
            process.Dispose();
        }

        foreach (var (_, gate) in _operationLocks)
        {
            gate.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    // Builds what the app's process would be launched with under its current settings, without
    // side effects: it parks nothing, disposes nothing, reserves no port, creates no folder,
    // writes no file and logs nothing (warnings come back on the plan). The start path builds
    // every launch from it, and the static-site folder guard calls it for the proxy on every
    // route check, so anything added here runs on every check too. Keep it pure: the guard's
    // view of the running proxy lives on the proxy's ManagedProcess, and a park from here would
    // dispose it.
    internal async Task<LaunchPlan> PlanLaunchAsync(App app, CancellationToken ct)
    {
        if (!_typeStore.HasBinding(app.AppTypeSlug, "process"))
        {
            throw new LaunchPlanException("This app type does not have a process capability.");
        }

        var processConfiguration = await _capabilityStore.ResolveAsync<ProcessConfiguration>
        (
            "process", app, ct
        ) ?? throw new LaunchPlanException("Process capability configuration could not be resolved.");

        var artifactConfiguration = await _capabilityStore.ResolveAsync<ArtifactConfiguration>
        (
            "artifact", app, ct
        );

        if (artifactConfiguration is null || string.IsNullOrWhiteSpace(artifactConfiguration.Location))
        {
            throw new LaunchPlanException
            (
                "Cannot start app: artifact location is not configured. Set the artifact capability's location field.",
                "Cannot start app: artifact location is not configured."
            );
        }

        if (!Directory.Exists(artifactConfiguration.Location))
        {
            var errorMessage = $"Cannot start app: artifact location '{artifactConfiguration.Location}' does not exist on disk.";

            throw new LaunchPlanException(errorMessage, errorMessage);
        }

        var effectiveWorkingDirectory = !string.IsNullOrWhiteSpace(processConfiguration.WorkingDirectory)
            ? Path.Combine(artifactConfiguration.Location, processConfiguration.WorkingDirectory)
            : artifactConfiguration.Location;

        var discoveredProcess = DiscoveryStrategyExecutor.Discover(processConfiguration, effectiveWorkingDirectory);

        var environmentConfiguration = await _capabilityStore.ResolveAsync<EnvironmentConfiguration>
        (
            "environment-defaults", app, ct
        );

        var operatorOverrideKeys = await GetEnvironmentOverrideKeysAsync(app.Id, ct);

        // A copy, so adding the bundle variable below never writes into the resolved
        // capability configuration.
        var capabilityVariables = environmentConfiguration?.Variables is { } configured
            ? new Dictionary<string, string>(configured, StringComparer.Ordinal)
            : null;

        // Provision a sandbox-writable single-file bundle-extraction dir for
        // hosted dotnet-apps that actually self-extract. Injected into the
        // capability-variables tier (not as an IProcessEnvironmentProvider) and
        // gated on the operator not having pinned the variable -- so an
        // explicit operator override wins silently, while the platform default
        // is always present otherwise. The self-extraction discriminator keeps
        // the dir from being fabricated for non-single-file publishes that do
        // no extraction at all. The plan names the folder; the start path
        // creates it.
        var isDotnetApp = string.Equals
        (
            app.AppTypeSlug,
            HostedDotnetBundleEnvironment.DotnetAppTypeSlug,
            StringComparison.Ordinal
        );

        var artifactSelfExtracts = isDotnetApp
            && HostedDotnetBundleEnvironment.ArtifactSelfExtracts(artifactConfiguration.Location);

        string? bundleDirectory = null;

        if (HostedDotnetBundleEnvironment.ShouldProvision(app.AppTypeSlug, operatorOverrideKeys, artifactSelfExtracts, out _))
        {
            bundleDirectory = _hostedAppBundleDirectory.ResolveFor(app.Slug);

            capabilityVariables ??= new Dictionary<string, string>(StringComparer.Ordinal);
            capabilityVariables[HostedDotnetBundleEnvironment.BundleExtractBaseDirVariable] = bundleDirectory;
        }

        var warnings = new List<string>();

        var environmentVariables = MergeEnvironmentVariables
        (
            capabilityVariables,
            operatorOverrideKeys,
            _environmentProviders,
            app.Slug,
            warnings
        );

        return new LaunchPlan
        (
            app,
            processConfiguration,
            artifactConfiguration,
            discoveredProcess,
            environmentVariables,
            bundleDirectory,
            warnings
        );
    }

    // Parks an app in a non-running terminal state with an operator-facing reason
    // in its log buffer, without ever launching a process. Used for start-time
    // preconditions that fail before spawn (missing artifact, pinned-port
    // collision). The default Stopped state matches the historical
    // configuration-error parks. Pass ProcessState.Fatal for a hard precondition
    // failure that must not be masked by the restart cycle -- nothing was started,
    // so there is no exit event to drive a retry, and Fatal surfaces "manual
    // restart required" to the operator while still allowing a deliberate retry
    // once the conflict is cleared.
    private void ParkErrorProcess
    (
        Ulid appId,
        App app,
        string errorMessage,
        ProcessState state = ProcessState.Stopped
    )
    {
        var errorProcess = new ManagedProcess(app.Id, app.Slug, app.DisplayName);

        if (state == ProcessState.Fatal)
        {
            errorProcess.MarkFatal();
        }

        GetOrCreateLogBuffer(app.Id).Add(new LogEntry(DateTime.UtcNow, LogStream.StdErr, errorMessage));

        // Dispose-before-overwrite, mirroring the successful start path. A ManagedProcess being
        // overwritten owns an IProcessHandle + containment handle + restart-delay CTS, all released
        // only in Dispose(); a bare `_processes[appId] = errorProcess` would drop those on the floor.
        // Today every caller into the start path pre-clears the slot (#424), so this is a no-op in
        // practice -- but it makes the overwrite site locally safe rather than caller-dependent, so a
        // future park-without-pre-dispose can't silently reintroduce the handle leak. (SUP-08)
        _processes.TryRemove(appId, out var replaced);
        replaced?.Dispose();

        _processes[appId] = errorProcess;
    }

    // Returns the set of environment-variable keys the operator explicitly set on
    // this app's environment-defaults capability override. Used to scope shadow
    // warnings to operator-opt-in keys -- type-level defaults that happen to share
    // a key with a provider contribution are not foot-guns, but operator-dashboard
    // keys silently overridden by the host process env are. (See card #253 / #215.)
    private async Task<FrozenSet<string>> GetEnvironmentOverrideKeysAsync(Ulid appId, CancellationToken ct)
    {
        var overrides = await _appStore.GetOverridesAsync(appId, ct);

        if (!overrides.TryGetValue("environment-defaults", out var capabilityOverride))
        {
            return [];
        }

        JsonNode? root;

        try
        {
            root = JsonNode.Parse(capabilityOverride.ConfigurationJson);
        }
        catch (JsonException)
        {
            // Malformed override JSON shouldn't crash the spawn -- the resolver
            // will surface the same problem more legibly. Treat as "no override
            // keys" so the warning system stays quiet on this app.
            return [];
        }

        var variables = root?["variables"]?.AsObject();

        if (variables is null || variables.Count == 0)
        {
            return [];
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (key, _) in variables)
        {
            keys.Add(key);
        }

        return keys.ToFrozenSet(StringComparer.Ordinal);
    }

    // Builds the merged environment dictionary the supervisor hands to the runner.
    // Type-default + operator-override values land first (the resolved capability
    // config); environment providers then contribute and win on key conflict.
    //
    // When a provider's contribution overrides a key the operator explicitly set
    // via the dashboard with a different value, add one warning per shadowed
    // key. This catches the dual-path-different-values foot-gun: an
    // operator updates the dashboard but forgets to remove a systemd drop-in
    // (or shell wrapper) that injects the same env var into the host process.
    // Warnings, the providers' own included, go into the given list rather than
    // a logger: the launch plan that calls this also runs on every proxy route
    // check, and the start path logs them once per spawn.
    internal static Dictionary<string, string> MergeEnvironmentVariables
    (
        IDictionary<string, string>? capabilityVariables,
        FrozenSet<string> operatorOverrideKeys,
        IReadOnlyList<IProcessEnvironmentProvider> providers,
        string appSlug,
        List<string> warnings
    )
    {
        var environmentVariables = new Dictionary<string, string>(StringComparer.Ordinal);

        if (capabilityVariables is not null)
        {
            foreach (var (key, value) in capabilityVariables)
            {
                environmentVariables[key] = value;
            }
        }

        // Allow subsystems to contribute environment variables at start time.
        // This is how the proxy subsystem flows secrets (e.g. the DNS API token)
        // from Collabhost's own host process env into the Caddy child without
        // ever persisting them to the database. Provider contributions win over
        // capability defaults on key conflict -- the provider is the source of
        // truth for any key it contributes.
        foreach (var provider in providers)
        {
            var contribution = provider.ContributeEnvironment(appSlug);

            warnings.AddRange(contribution.Warnings);

            foreach (var (key, value) in contribution.Variables)
            {
                if (operatorOverrideKeys.Contains(key)
                    && environmentVariables.TryGetValue(key, out var existing)
                    && !string.Equals(existing, value, StringComparison.Ordinal))
                {
                    warnings.Add
                    (
                        $"Environment variable '{key}' provided by {provider.GetType().Name} shadows the capability override value. Provider value used."
                    );
                }

                environmentVariables[key] = value;
            }
        }

        return environmentVariables;
    }
}

// Releases the supervisor's per-appId operation semaphore on disposal. The semaphore lives on
// the supervisor (keyed by the stable appId) for the supervisor's lifetime, so -- unlike the old
// per-ManagedProcess lock -- it is never disposed mid-operation; Release cannot race a dispose.
file readonly record struct OperationLockRelease(SemaphoreSlim Semaphore) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        Semaphore.Release();

        return ValueTask.CompletedTask;
    }
}
