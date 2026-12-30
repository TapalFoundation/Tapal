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
        var mailContentSelection = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/ViewModels/MainWindowViewModel.MailContentSelection.cs"));
        var theme = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Styles/TapalTheme.axaml"));
        var auditReviewTheme = File.ReadAllText(Path.Combine(repositoryRoot, "src/Tapal.UI/Styles/AuditReviewLayout.axaml"));

        Assert.Contains("Name=\"MailWorkspaceRoot\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"SpatialShell\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CompactAppMenuButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsCompactMailboxLayout}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"TopComposeButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CompactContextMenuHost\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"subtle icon-only\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes.Active=\"{Binding IsCompactContextRailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ToggleRightRailCommand}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Classes=\"RailAppMenuSummary\"\n\t                                           TextWrapping=\"Wrap\"\n                                               MaxLines=\"2\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"ConnectedDailyBriefBody CompactDailyBriefSecondary\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"ConnectedDailyBrief\"\n                                VerticalAlignment=\"Top\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes.Expanded=\"{Binding IsDailyBriefExpanded}\"", xaml, StringComparison.Ordinal);
        var briefStart = xaml.IndexOf("Classes=\"ConnectedDailyBrief\"", StringComparison.Ordinal);
        var briefEnd = xaml.IndexOf("Classes=\"ConnectedDailyBriefMetric\"", briefStart, StringComparison.Ordinal);
        Assert.True(briefStart >= 0 && briefEnd > briefStart);
        Assert.DoesNotContain("RowDefinitions=\"Auto,Auto,Auto,Auto,Auto,Auto,Auto\"\n                                  RowSpacing=\"8\"", xaml[briefStart..briefEnd], StringComparison.Ordinal);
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
        Assert.Contains("Name=\"CompactContextMenuHost\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsCompactContextRailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CompanionInspectorPane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CleaningWorkspace\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CleaningQueuePane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"CleaningReviewPane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"AuditWorkspace\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"ActivityNavigationPane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"ActivityContentPane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"AuditReviewMetricsPanel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsResponsiveCleaningQueueVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding IsResponsiveCleaningReviewVisible}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PointerPressed=\"OnCompactCleaningRowPointerPressed\"", xaml, StringComparison.Ordinal);
        Assert.Contains("KeyDown=\"OnCompactCleaningListKeyDown\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Back to cleanup decisions\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"OnboardingStepScroller\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"IncomingServerGrid\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Name=\"OutgoingServerGrid\"", xaml, StringComparison.Ordinal);
        Assert.Contains("views:MainWindow.FocusWhenTrue=\"{Binding IsAccountSetupRecoveryVisible}\"", xaml, StringComparison.Ordinal);

        Assert.Contains("CompactMailboxWidthBreakpoint = 680", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CompactMailboxHeightBreakpoint = 520", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CompactCommandBarHorizontalInset = 16", codeBehind, StringComparison.Ordinal);
        Assert.Contains("new ColumnDefinitions(useCompactLayout ? \"*,0,0,0\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("MailboxLayoutMode.Compact => \"0,0,*,0,0\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(contentWorkspace, useCompactLayout ? 2 : 4)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("viewModel.IsCompactMailboxLayout = layoutMode == MailboxLayoutMode.Compact", codeBehind, StringComparison.Ordinal);
        Assert.Contains("compactCommandBar.Width = availableWidth", codeBehind, StringComparison.Ordinal);
        Assert.Contains("compactCommandBar.MaxWidth = availableWidth", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(compactContextRail, 0)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(companionInspector, useCompactLayout ? 0 : 1)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ApplySettingsGridLayout(settingsWorkspace, layoutMode == MailboxLayoutMode.Compact)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ApplyCleaningGridLayout(cleaningWorkspace, layoutMode)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ApplyAuditGridLayout(auditWorkspace, layoutMode == MailboxLayoutMode.Compact)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ApplyOnboardingServerGridLayout(", codeBehind, StringComparison.Ordinal);
        Assert.Contains("useCompactLayout ? \"*,*\" : \"*,74,128\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumnSpan(hostField, useCompactLayout ? 2 : 1)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("MailboxLayoutMode.Compact => \"*,0,0,0,0\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("QueueCompactCleaningReviewOpen(viewModel)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("new RowDefinitions(useCompactLayout ? \"Auto,*\" : \"*\")", codeBehind, StringComparison.Ordinal);
        Assert.Contains("sectionButtons.Orientation = useCompactLayout ? Orientation.Horizontal : Orientation.Vertical", codeBehind, StringComparison.Ordinal);
        Assert.Contains("OpenCompactMailboxReaderCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ArmResponsiveLayoutRefresh()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("LayoutUpdated -= OnMainWindowLayoutUpdated", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("GetVisualRoot()", codeBehind, StringComparison.Ordinal);

        Assert.Contains("private bool isCompactMailboxLayout", viewModel, StringComparison.Ordinal);
        Assert.Contains("private bool isCompactMailboxReaderOpen", viewModel, StringComparison.Ordinal);
        Assert.Contains("private bool isCompactContextRailOpen", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsAdaptiveDailyBriefSecondaryVisible", viewModel, StringComparison.Ordinal);
        Assert.Contains("private void OpenCompactMailboxReader()", viewModel, StringComparison.Ordinal);
        Assert.Contains("private void CloseCompactMailboxReader()", viewModel, StringComparison.Ordinal);
        Assert.Contains("private bool isCompactCleaningReviewOpen", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsResponsiveCleaningNavigationVisible", viewModel, StringComparison.Ordinal);
        Assert.Contains("private void OpenCompactCleaningReview()", viewModel, StringComparison.Ordinal);
        Assert.Contains("private void CloseCompactCleaningReview()", viewModel, StringComparison.Ordinal);
        Assert.Contains("IsCompactMailboxReaderOpen = false", mailContentSelection, StringComparison.Ordinal);

        Assert.Contains("Grid.MailWindow.CompactViewport Border.AppleMailToolbar", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Grid.DesktopGlobalCommandBarLayout", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Grid.CompactGlobalCommandBarLayout", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.CompactMailSearchField TextBox.ToolbarSearchBox", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Control.CompactDailyBriefSecondary", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.ConnectedDailyBriefLayout.Expanded", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Grid.ConnectedDailyBriefLayout.Expanded", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport StackPanel.StatusBarModeGroup", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Border.CompactAccountSwitcher", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Button.CompactReaderBackButton", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.MailWindow.CompactViewport Border.ReaderAvatar", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.SettingsWorkspace.CompactViewport Border.SettingsNavigationCard", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.SettingsWorkspace.CompactViewport Border.SettingsSectionCard", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.AuditWorkspace.CompactViewport Border.ActivityNavigationCard", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.AuditWorkspace.CompactViewport UniformGrid.AuditReviewMetricsPanel", auditReviewTheme, StringComparison.Ordinal);
        Assert.Contains("Grid.AuditWorkspace.CompactViewport Grid.AuditReviewFooter", auditReviewTheme, StringComparison.Ordinal);
        Assert.Contains("Grid.CleaningWorkspace.CompactViewport Button.CompactCleaningBackButton", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.CleaningWorkspace.CompactViewport Border.AdaptiveCleaningScope", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.CleaningWorkspace.CompactViewport UniformGrid.CleaningDashboardSummaryGrid", theme, StringComparison.Ordinal);
        Assert.Contains("Grid.OnboardingWorkspace.CompactViewport ScrollViewer.OnboardingStepScroller", theme, StringComparison.Ordinal);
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
