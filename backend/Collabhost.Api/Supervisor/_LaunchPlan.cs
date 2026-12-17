using Collabhost.Api.Capabilities.Configurations;
using Collabhost.Api.Registry;

namespace Collabhost.Api.Supervisor;

// What an app's process would be launched with under its current settings: the folder it
// starts in and the environment the supervisor composes for it. ProcessSupervisor.PlanLaunchAsync
// builds it without side effects, and the start path builds every launch from it, so a caller
// that asks "where would this process run, and with what environment?" (the static-site folder
// guard asks it of the proxy on every route check) gets the start path's own answer, failures
// included.
//
// Not in the plan, because each has a side effect or doesn't exist before the spawn: the
// argument providers (the proxy's writes its bootstrap file), the bundle-extraction folder's
// creation, the port, and the logging of the warnings.
public sealed record LaunchPlan
(
    App App,
    ProcessConfiguration ProcessConfiguration,
    ArtifactConfiguration ArtifactConfiguration,
    DiscoveredProcess DiscoveredProcess,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? BundleDirectory,
    IReadOnlyList<string> Warnings
)
{
    // The environment the child really starts with: the supervisor's dictionary with the
    // runners' OS allowlist applied, exactly as every runner applies it.
    public IReadOnlyDictionary<string, string> ChildEnvironment() =>
        ChildProcessEnvironment.Build(EnvironmentVariables);
}

// The folder and environment a process was actually started with. Recorded on its
// ManagedProcess before the record is registered, and never changed after.
public sealed record LaunchRecord(string WorkingDirectory, IReadOnlyDictionary<string, string> Environment);

// A launch plan that can't be built. The start path parks the app with ParkMessage (when set)
// and rethrows, which is what it did before the plan was factored out; the folder guard reads
// only the message.
public sealed class LaunchPlanException(string message, string? parkMessage = null) : Exception(message)
{
    public string? ParkMessage { get; } = parkMessage;
}
