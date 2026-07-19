namespace Tapal.UiTests;

public sealed class TabletMailboxLayoutTests
{
    [Fact]
    public void Mailbox_defines_a_two_pane_tablet_layout_with_an_on_demand_context_rail()
    {
        var repositoryRoot = FindRepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Views/MainWindow.axaml"));
        var codeBehind = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Views/MainWindow.axaml.cs"));
        var viewModel = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/ViewModels/MainWindowViewModel.cs"));
        var theme = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Styles/TapalTheme.axaml"));

        Assert.Contains("Name=\"TabletGlobalCommandBarLayout\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"TabletGlobalCommandBarLayout\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ColumnDefinitions=\"38,*,38,38,38,38\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"MailSearchField TabletMailSearchField\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"GlobalPrimaryActionButton TabletGlobalPrimaryActionButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"MailIconButton TabletPaneButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes.Active=\"{Binding IsResponsiveMessageListPaneVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes.Active=\"{Binding IsResponsiveRightRailVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"{Binding ResponsiveRightRailPaneWidth}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Opacity=\"{Binding ResponsiveRightRailContentOpacity}\"", xaml, StringComparison.Ordinal);

        Assert.Contains("CompactMailboxWidthBreakpoint = 720", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CompactMailboxHeightBreakpoint = 560", codeBehind, StringComparison.Ordinal);
        Assert.Contains("TabletMailboxWidthBreakpoint = 1180", codeBehind, StringComparison.Ordinal);
        Assert.Contains("NarrowTabletReaderBreakpoint = 900", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ResolveMailboxLayoutMode(Size viewportSize)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("MailboxLayoutMode.Tablet => \"0,0,Auto,Auto,*\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("SetClass(mailWorkspaceRoot, \"TabletViewport\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("SetClass(mailWorkspaceRoot, \"NarrowTabletViewport\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("viewModel.IsTabletMailboxLayout = layoutMode == MailboxLayoutMode.Tablet", codeBehind, StringComparison.Ordinal);
        Assert.Contains("? \"44,*\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("useNarrowTabletReaderLayout ? \"Auto,Auto,Auto\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(readerMetadata, useNarrowTabletReaderLayout ? 1 : 0)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(readerActions, useNarrowTabletReaderLayout ? 2 : 1)", codeBehind, StringComparison.Ordinal);

        Assert.Contains("private bool isTabletMailboxLayout", viewModel, StringComparison.Ordinal);
        Assert.Contains("private bool isTabletContextRailOpen", viewModel, StringComparison.Ordinal);
        Assert.Contains("TabletMessageListPaneMaximumWidth = 360", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsTabletMailboxLayout", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsTabletContextRailOpen", viewModel, StringComparison.Ordinal);
        Assert.Contains("ResponsiveRightRailPaneWidth", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsAdaptiveDailyBriefSecondaryVisible", viewModel, StringComparison.Ordinal);
        Assert.Contains(
            "Classes=\"ConnectedDailyBriefDemoDetail CompactDailyBriefSecondary\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "Classes=\"ConnectedDailyBriefActionText CompactDailyBriefSecondary\"",
            xaml,
            StringComparison.Ordinal);

        Assert.Contains("Grid.MailWindow.TabletViewport Grid.DesktopGlobalCommandBarLayout", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.TabletViewport Grid.TabletGlobalCommandBarLayout", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.TabletViewport Border.CompactAccountSwitcher", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.TabletViewport Border.AppleMessageListPane", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.TabletViewport Border.WorkspacePrimaryContentCard.ContentWorkspaceCard", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.TabletViewport Border.AppleCompanionRail.ContextRailCard", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.TabletViewport Border.ConnectedDailyBrief", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.NarrowTabletViewport Border.MessageHeader", theme, StringComparison.Ordinal);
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
