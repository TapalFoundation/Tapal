using Avalonia;
using Avalonia.iOS;
using Foundation;
using Tapal.App;
using Tapal.App.Composition;

namespace Tapal.Platform.iOS;

[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<global::Tapal.App.App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        global::Tapal.App.App.ServiceProviderFactory = rootDirectory =>
            AppCompositionRoot.Build(rootDirectory);
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }
}
