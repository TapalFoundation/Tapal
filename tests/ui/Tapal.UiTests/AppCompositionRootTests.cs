using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class AppCompositionRootTests
{
    [Fact]
    public void Host_supplied_platform_services_replace_desktop_fallback()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-platform-{Guid.NewGuid():N}");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);

            using var services = AppCompositionRoot.Build(platformServices: platform);

            Assert.Same(platform, services.GetRequiredService<IPlatformServices>());
            Assert.Same(platform.SecretStore, services.GetRequiredService<ISecretStore>());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
