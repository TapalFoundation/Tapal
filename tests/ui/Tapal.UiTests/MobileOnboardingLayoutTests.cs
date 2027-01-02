namespace Tapal.UiTests;

public sealed class MobileOnboardingLayoutTests
{
    [Fact]
    public void Onboarding_defines_a_compact_phone_layout_without_fixed_horizontal_actions()
    {
        var repositoryRoot = FindRepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Views/MainWindow.axaml"));
        var codeBehind = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Views/MainWindow.axaml.cs"));
        var theme = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Styles/TapalTheme.axaml"));

        Assert.Contains("Name=\"TapalOnboardingFlowHost\"", xaml, StringComparison.Ordinal);
        Assert.Contains("innvt:InnvtOnboardingFlowHost", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"TapalWhatsNewDialog\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CompactOnboardingBreakpoint = 720", codeBehind, StringComparison.Ordinal);
        Assert.Contains("SizeChanged += OnMainWindowSizeChanged", codeBehind, StringComparison.Ordinal);
        Assert.Contains("RefreshResponsiveLayouts(Bounds.Size)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("workspace.Classes.Add(\"CompactViewport\")", codeBehind, StringComparison.Ordinal);
        Assert.Contains("new ColumnDefinitions(\"*\")", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ApplyOnboardingServerGridLayout(", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Name=\"OnboardingQuickStartPickerPanel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"OnboardingQuickStartConnectPanel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Grid.OnboardingWorkspace.CompactViewport Border.OnboardingIllustrationPane", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.OnboardingWorkspace.CompactViewport StackPanel.OnboardingWelcomeActions", theme, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"TextBlock.SetupHeroTitle\">", theme, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"TextWrapping\" Value=\"Wrap\" />", theme, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Tapal repository root was not found.");
    }
}
