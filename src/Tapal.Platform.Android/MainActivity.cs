using Android.App;
using Android.Content.PM;
using Avalonia;
using Avalonia.Android;
using Tapal.App.Composition;

namespace Tapal.Platform.Android;

[Activity(
    Label = "Tapal",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<global::Tapal.App.App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        global::Tapal.App.App.ServiceProviderFactory = rootDirectory =>
            AppCompositionRoot.Build(rootDirectory);
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }
}
