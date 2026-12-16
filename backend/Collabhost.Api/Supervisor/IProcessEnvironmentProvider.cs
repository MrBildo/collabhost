namespace Collabhost.Api.Supervisor;

// Allows subsystems to contribute environment variables to a managed app's child
// process at start time. The supervisor invokes each registered provider before
// spawning the process and merges contributions into the child's environment.
//
// Sibling to IProcessArgumentProvider. Exists so secrets that live in Collabhost's
// own host process env (e.g. a Cloudflare API token) can flow into a managed
// child's env without ever touching the database.
//
// A provider logs nothing itself: it returns its warnings with its variables. The
// same call also serves the static-site folder guard, which works out where the
// proxy would write on every route check, and a warning logged from here would
// repeat on every check. The start path logs the warnings once per launch.
public interface IProcessEnvironmentProvider
{
    ProcessEnvironmentContribution ContributeEnvironment(string appSlug);
}

public sealed record ProcessEnvironmentContribution
(
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlyList<string> Warnings
)
{
    public static ProcessEnvironmentContribution None { get; } =
        new(new Dictionary<string, string>(StringComparer.Ordinal), []);
}
