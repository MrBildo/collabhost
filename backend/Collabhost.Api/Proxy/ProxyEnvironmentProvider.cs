using Collabhost.Api.Supervisor;

namespace Collabhost.Api.Proxy;

// Plumbs the DNS provider's API token from Collabhost's host process env into
// Caddy's child process env at spawn time. Token never touches the database --
// it lives only in the host process env (set by the operator via systemd unit
// override, .env file, or shell wrapper).
//
// Caddy's ACME issuer references the token via {env.<NAME>} placeholder syntax
// in the JSON config; this provider is what makes the env var visible to the
// Caddy child so the placeholder resolves at issue time.
//
// Self-filtering by appSlug == "proxy" follows the established pattern from
// ProxyArgumentProvider. Warnings are returned, not logged: the supervisor logs
// them once per launch (see IProcessEnvironmentProvider).
public class ProxyEnvironmentProvider(ProxySettings settings) : IProcessEnvironmentProvider
{
    private readonly ProxySettings _settings = settings
        ?? throw new ArgumentNullException(nameof(settings));

    public ProcessEnvironmentContribution ContributeEnvironment(string appSlug)
    {
        if (!string.Equals(appSlug, "proxy", StringComparison.Ordinal))
        {
            return ProcessEnvironmentContribution.None;
        }

        // Internal-CA branch needs no token. Skip silently when the operator
        // hasn't opted into a DNS provider.
        if (string.IsNullOrWhiteSpace(_settings.DnsProvider))
        {
            return ProcessEnvironmentContribution.None;
        }

        var tokenEnvVar = _settings.DnsApiTokenEnvVar;

        if (string.IsNullOrWhiteSpace(tokenEnvVar))
        {
            return Warn($"DnsProvider is set to '{_settings.DnsProvider}' but DnsApiTokenEnvVar is empty -- ACME DNS-01 challenge will fail at issue time");
        }

        var tokenValue = Environment.GetEnvironmentVariable(tokenEnvVar);

        return string.IsNullOrWhiteSpace(tokenValue)
            ? Warn($"DnsProvider is set to '{_settings.DnsProvider}' but env var '{tokenEnvVar}' is not set on the host process -- ACME DNS-01 challenge will fail at issue time")
            : new ProcessEnvironmentContribution
            (
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [tokenEnvVar] = tokenValue
                },
                []
            );
    }

    private static ProcessEnvironmentContribution Warn(string warning) =>
        ProcessEnvironmentContribution.None with { Warnings = [warning] };
}
