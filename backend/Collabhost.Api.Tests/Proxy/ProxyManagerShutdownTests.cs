using Collabhost.Api.Tests.StaticSite;

using Shouldly;

using Xunit;

namespace Collabhost.Api.Tests.Proxy;

// The proxy manager is stopped twice when a WebApplicationFactory host is disposed: the factory
// stops the host, and Program's RunAsync, woken by that stop, stops it again and then disposes it,
// so the later of the two stops can reach the proxy manager after it was disposed. A host with a
// proxy app is the only one whose proxy manager has anything to cancel. In the "Api" collection
// for the reason ServeRootEnforcementTests gives.
[Collection("Api")]
public sealed class ProxyManagerShutdownTests
{
    [Fact]
    public async Task StopAsync_AgainAfterDispose_DoesNothing()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        await host.Proxy.StopAsync(CancellationToken.None);

        host.Proxy.Dispose();

        await Should.NotThrowAsync(() => host.Proxy.StopAsync(CancellationToken.None));
    }
}
