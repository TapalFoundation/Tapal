using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

[assembly: AvaloniaTestApplication(typeof(Tapal.UiInteractionTests.InteractionApplication))]

namespace Tapal.UiInteractionTests;

public sealed class InteractionApplication : Avalonia.Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<InteractionApplication>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());

    public override void Initialize()
    {
        // The production App's complete style chain, without its platform lifetime/service startup.
        RequestedThemeVariant = ThemeVariant.Light;
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Tapal.App/"))
        {
            Source = new Uri("avares://Innvt.Framework.Design/Themes/DesignTokens.axaml")
        });
        // Mirror App.axaml Light & Dark Tapal Vermilion brand overrides so headless tests match production App.
        var lightDict = new ResourceDictionary();
        lightDict["InnvtAccentBrush"] = new SolidColorBrush(Color.Parse("#B54028"));
        lightDict["InnvtAccentSoftBrush"] = new SolidColorBrush(Color.Parse("#1AB54028"));
        lightDict["InnvtAccentBorderBrush"] = new SolidColorBrush(Color.Parse("#42B54028"));
        lightDict["InnvtOnAccentBrush"] = new SolidColorBrush(Color.Parse("#FFFFFF"));
        lightDict["InnvtFocusBrush"] = new SolidColorBrush(Color.Parse("#E86043"));
        Resources.ThemeDictionaries[ThemeVariant.Light] = lightDict;

        var darkDict = new ResourceDictionary();
        darkDict["InnvtAccentBrush"] = new SolidColorBrush(Color.Parse("#E86043"));
        darkDict["InnvtAccentSoftBrush"] = new SolidColorBrush(Color.Parse("#26E86043"));
        darkDict["InnvtAccentBorderBrush"] = new SolidColorBrush(Color.Parse("#57E86043"));
        darkDict["InnvtOnAccentBrush"] = new SolidColorBrush(Color.Parse("#FFFFFF"));
        darkDict["InnvtFocusBrush"] = new SolidColorBrush(Color.Parse("#FFB0A1"));
        Resources.ThemeDictionaries[ThemeVariant.Dark] = darkDict;

        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Tapal.App/"))
        {
            Source = new Uri("avares://Innvt.Framework.Design/Themes/InnvtTheme.axaml")
        });
        Styles.Add(new StyleInclude(new Uri("avares://Tapal.App/"))
        {
            Source = new Uri("avares://Tapal.App/Styles/TapalTheme.axaml")
        });
        Styles.Add(new StyleInclude(new Uri("avares://Tapal.App/"))
        {
            Source = new Uri("avares://Innvt.Framework.Avalonia/Themes/DisclosureAndNotice.axaml")
        });
    }
}
