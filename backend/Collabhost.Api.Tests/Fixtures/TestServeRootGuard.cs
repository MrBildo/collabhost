using Collabhost.Api.Capabilities;
using Collabhost.Api.Data.AppTypes;
using Collabhost.Api.Proxy;
using Collabhost.Api.Registry;
using Collabhost.Api.StaticSite;
using Collabhost.Api.Supervisor;

using Microsoft.Extensions.Logging.Abstractions;

namespace Collabhost.Api.Tests.Fixtures;

// A static-site folder guard for tests that build ProxyManager or an operation by hand. Collabhost's
// own folders are the test binaries' folder (where a real boot would resolve the content root and
// program folder) and a data folder of its own under the temp folder, so a test site elsewhere under
// the temp folder passes, as it would on a real install.
internal static class TestServeRootGuard
{
    public static ServeRootGuard Create
    (
        AppStore appStore,
        CapabilityStore capabilityStore,
        TypeStore typeStore,
        ProcessSupervisor supervisor,
        ProxySettings? proxySettings = null
    )
    {
        var dataDirectory = Path.Combine(Path.GetTempPath(), "collabhost-guard-data", Guid.NewGuid().ToString("N"));

        return new ServeRootGuard
        (
            new CollabhostFolders
            (
                dataDirectory,
                AppContext.BaseDirectory,
                AppContext.BaseDirectory,
                null,
                Path.Combine(dataDirectory, "logs"),
                Path.Combine(dataDirectory, "UserTypes")
            ),
            appStore,
            capabilityStore,
            typeStore,
            supervisor,
            proxySettings ?? new ProxySettings
            {
                BaseDomain = "collab.internal",
                ListenAddress = ":443",
                CertLifetime = "168h"
            },
            NullLogger<ServeRootGuard>.Instance
        );
    }
}
