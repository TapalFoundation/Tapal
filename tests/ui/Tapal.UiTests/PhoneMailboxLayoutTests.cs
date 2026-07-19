namespace Tapal.UiTests;

public sealed class PhoneMailboxLayoutTests
{
    [Fact]
    public void Mailbox_defines_a_single_surface_phone_layout_with_account_and_reader_navigation()
    {
        var repositoryRoot = FindRepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Views/MainWindow.axaml"));
        var codeBehind = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Views/MainWindow.axaml.cs"));
        var viewModel = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/ViewModels/MainWindowViewModel.cs"));
        var theme = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Styles/TapalTheme.axaml"));

        Assert.Contains("Name=\"MailWorkspaceRoot\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"GlobalCommandBarLayout\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"GlobalSearchActionGrid\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CompactGlobalCommandBarLayout\"", xaml, StringComparison.Ordinal);
        Assert.Contains("HorizontalAlignment=\"Left\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"CompactGlobalCommandBarLayout\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ColumnDefinitions=\"38,*,38\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"MailSearchField CompactMailSearchField\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MinWidth=\"0\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"GlobalPrimaryActionButton CompactGlobalPrimaryActionButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"ConnectedDailyBriefBody CompactDailyBriefSecondary\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsAdaptiveDailyBriefSecondaryVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"MailboxWorkspace\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CompactAccountSwitcher\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Compact email accounts\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PointerPressed=\"OnCompactMessageRowPointerPressed\"", xaml, StringComparison.Ordinal);
        Assert.Contains("KeyDown=\"OnCompactMessageListKeyDown\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Back to conversations\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseCompactMailboxReaderCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsResponsiveMessageListPaneVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsResponsiveContentWorkspaceVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"ContextRailPane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsResponsiveRightRailVisible}\"", xaml, StringComparison.Ordinal);

        Assert.Contains("CompactMailboxWidthBreakpoint = 720", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CompactMailboxHeightBreakpoint = 560", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CompactCommandBarHorizontalInset = 16", codeBehind, StringComparison.Ordinal);
        Assert.Contains("new ColumnDefinitions(useCompactLayout ? \"*,0,0,0\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("MailboxLayoutMode.Compact => \"0,0,*,0,0\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(contentWorkspace, useCompactLayout ? 2 : 4)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("viewModel.IsCompactMailboxLayout = layoutMode == MailboxLayoutMode.Compact", codeBehind, StringComparison.Ordinal);
        Assert.Contains("compactCommandBar.Width = availableWidth", codeBehind, StringComparison.Ordinal);
        Assert.Contains("compactCommandBar.MaxWidth = availableWidth", codeBehind, StringComparison.Ordinal);
        Assert.Contains("OpenCompactMailboxReaderCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ArmResponsiveLayoutRefresh()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("LayoutUpdated -= OnMainWindowLayoutUpdated", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("GetVisualRoot()", codeBehind, StringComparison.Ordinal);

        Assert.Contains("private bool isCompactMailboxLayout", viewModel, StringComparison.Ordinal);
        Assert.Contains("private bool isCompactMailboxReaderOpen", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsAdaptiveDailyBriefSecondaryVisible", viewModel, StringComparison.Ordinal);
        Assert.Contains("private void OpenCompactMailboxReader()", viewModel, StringComparison.Ordinal);
        Assert.Contains("private void CloseCompactMailboxReader()", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsCompactMailboxReaderOpen = false;", viewModel, StringComparison.Ordinal);

        Assert.Contains("Grid.MailWindow.CompactViewport Border.AppleMailToolbar", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Grid.DesktopGlobalCommandBarLayout", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Grid.CompactGlobalCommandBarLayout", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.CompactMailSearchField TextBox.ToolbarSearchBox", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Control.CompactDailyBriefSecondary", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Button.FutureCommunicationMode", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Border.CompactAccountSwitcher", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Button.CompactReaderBackButton", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Border.ReaderAvatar", theme, StringComparison.Ordinal);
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
