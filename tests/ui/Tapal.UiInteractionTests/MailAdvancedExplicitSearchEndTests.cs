// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class MailAdvancedExplicitSearchEndTests
{
    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-01
    [AvaloniaFact]
    public async Task Desktop_advanced_filter_explicit_search_admits_current_intent_and_blocks_stale_debounced_search()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            var observedQueries = new ConcurrentQueue<MailSearchQuery>();
            await using var fixture = await SearchInteractionFixture.CreateAsync(
                width: 1440,
                height: 2400,
                seedAccounts: true,
                onSearchAsync: (inner, query, page, token) =>
                {
                    observedQueries.Enqueue(query);
                    return inner.SearchAsync(query, page, token);
                });

            var vm = fixture.ViewModel;
            Assert.False(vm.IsCompactMailboxLayout);
            Assert.False(vm.IsTabletMailboxLayout);
            Assert.False(vm.IsAdvancedSearchVisible);

            // Open AdvancedSearchBuilder through the unified ⌘K Command Palette.
            fixture.OpenAdvancedFiltersFromCommandPalette();
            Assert.True(vm.IsAdvancedSearchVisible);

            // Part A: Edit From/To/After/Before/Flagged without changing SearchText.
            var today = DateOnly.FromDateTime(DateTime.Today);
            var afterText = today.AddDays(-5).ToString("d", englishUs);
            var beforeText = today.AddDays(1).ToString("d", englishUs);

            var fromBox = fixture.FindBuilderTextBox("mail.search.from.name");
            var toBox = fixture.FindBuilderTextBox("mail.search.to.name");
            var afterBox = fixture.FindBuilderTextBox("mail.search.after.name");
            var beforeBox = fixture.FindBuilderTextBox("mail.search.before.name");
            var flaggedBox = fixture.FindBuilderCheckBox("mail.search.flagged.name");

            fromBox.Text = "finance@example.com";
            toBox.Text = "work@example.com";
            afterBox.Text = afterText;
            beforeBox.Text = beforeText;
            flaggedBox.IsChecked = true;
            fixture.Layout();

            Assert.Equal(string.Empty, vm.SearchText);
            Assert.True(vm.MailLoading.IsError);
            Assert.Contains("Run Search", vm.MailLoading.Detail, StringComparison.Ordinal);
            Assert.Empty(observedQueries);

            var searchButton = fixture.FindExplicitSearchButton();
            fixture.Click(searchButton);

            await WaitUntilAsync(() =>
                vm.MailLoading.IsReady &&
                vm.VisibleMessages.Count == 1 &&
                vm.VisibleMessages[0].Id == "msg-work-budget");
            fixture.Layout();

            Assert.True(observedQueries.TryDequeue(out var explicitQuery));
            Assert.Equal(string.Empty, explicitQuery!.Query);
            Assert.Equal("finance@example.com", explicitQuery.From);
            Assert.Equal("work@example.com", explicitQuery.To);
            Assert.Equal(today.AddDays(-5), explicitQuery.After);
            Assert.Equal(today.AddDays(1), explicitQuery.Before);
            Assert.True(explicitQuery.FlaggedOnly);
            Assert.Empty(observedQueries);

            // Part B: Type SearchText to start a 120ms debounced Search, then immediately edit From before 120ms expires.
            fixture.Click(fixture.FindClearFiltersButton());
            await WaitUntilAsync(() => !vm.HasActiveSearch && vm.MailLoading.IsReady && vm.VisibleMessages.Count >= 3);
            while (observedQueries.TryDequeue(out _))
            {
            }

            fromBox = fixture.FindBuilderTextBox("mail.search.from.name");
            fixture.OpenCommandPalette();
            var paletteSearch = fixture.FindCommandPaletteMailSearchBox();
            paletteSearch.Text = "Quarterly";
            fromBox.Text = "ops@example.com";
            fixture.CloseCommandPalette();
            fixture.Layout();

            // Wait past the 120ms debounce window; the stale debounced Search must NOT issue a query.
            await Task.Delay(220);
            fixture.Layout();
            Assert.Empty(observedQueries);
            Assert.True(vm.MailLoading.IsError);

            // Clicking native "Search mail" executes the current combined intent once.
            searchButton = fixture.FindExplicitSearchButton();
            fixture.Click(searchButton);

            await WaitUntilAsync(() =>
                vm.MailLoading.IsReady &&
                vm.VisibleMessages.Count == 1 &&
                vm.VisibleMessages[0].Id == "msg-work-ops");

            var admittedQuery = Assert.Single(observedQueries);
            Assert.Equal("Quarterly", admittedQuery.Query);
            Assert.Equal("ops@example.com", admittedQuery.From);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-02
    [AvaloniaFact]
    public async Task Compact_and_mobile_threshold_preserves_five_column_saved_query_row_and_left_aligned_search_action()
    {
        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 420,
            height: 2400,
            seedAccounts: true);

        var vm = fixture.ViewModel;
        Assert.True(vm.IsCompactMailboxLayout);
        var mailRoot = fixture.FindMailWorkspaceRoot();
        Assert.Contains("CompactViewport", mailRoot.Classes);
        Assert.True(double.IsNaN(vm.ResponsiveMessageListPaneWidth));

        fixture.OpenAdvancedFiltersFromCommandPalette();
        Assert.True(vm.IsAdvancedSearchVisible);

        var builder = fixture.FindAdvancedSearchBuilder();
        var builderGrid = Assert.IsType<Grid>(builder.Child);
        Assert.Equal(7, builderGrid.RowDefinitions.Count);

        // Verify Row 5 preserves the unchanged five-column saved-query row (*,Auto,Auto,Auto,Auto).
        var savedQueryRow = Assert.Single(
            builderGrid.Children.OfType<Grid>(),
            grid => Grid.GetRow(grid) == 5);
        Assert.Equal(5, savedQueryRow.ColumnDefinitions.Count);
        Assert.True(savedQueryRow.ColumnDefinitions[0].Width.IsStar);
        for (var col = 1; col < 5; col++)
        {
            Assert.True(savedQueryRow.ColumnDefinitions[col].Width.IsAuto);
        }

        var conversationPane = fixture.FindConversationListPane();
        Assert.True(savedQueryRow.Bounds.Width <= conversationPane.Bounds.Width);

        // Verify the added Row 6 Auto row hosts the left-aligned native Search mail button.
        var searchButton = fixture.FindExplicitSearchButton();
        Assert.Equal(6, Grid.GetRow(searchButton));
        Assert.Equal(HorizontalAlignment.Left, searchButton.HorizontalAlignment);
        fixture.AssertInsideControl(searchButton, conversationPane);
        fixture.AssertInsideWindow(searchButton);

        fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
        fixture.Layout();
        fixture.Click(searchButton);

        await WaitUntilAsync(() =>
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-budget");

        // Verify compact-height threshold (< CompactMailboxHeightBreakpoint = 560) and mobile width (390x844).
        // Also honestly assert the visual-tree fact that AdvancedSearchBuilder has no wrapping ScrollViewer.
        foreach (var (w, h) in new[] { (420d, 520d), (390d, 844d) })
        {
            fixture.ResizeWindow(w, h);
            Assert.True(vm.IsCompactMailboxLayout);
            Assert.Contains("CompactViewport", fixture.FindMailWorkspaceRoot().Classes);

            builder = fixture.FindAdvancedSearchBuilder();
            builderGrid = Assert.IsType<Grid>(builder.Child);
            Assert.Equal(7, builderGrid.RowDefinitions.Count);

            savedQueryRow = Assert.Single(builderGrid.Children.OfType<Grid>(), grid => Grid.GetRow(grid) == 5);
            Assert.Equal(5, savedQueryRow.ColumnDefinitions.Count);
            Assert.True(savedQueryRow.Bounds.Width <= fixture.FindConversationListPane().Bounds.Width);

            searchButton = fixture.FindExplicitSearchButton();
            Assert.Equal(6, Grid.GetRow(searchButton));
            Assert.Equal(HorizontalAlignment.Left, searchButton.HorizontalAlignment);
            Assert.True(searchButton.IsEffectivelyVisible);
            Assert.False(HasScrollViewerAncestor(builder));
        }
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-03
    [AvaloniaFact]
    public async Task Keyboard_tab_accessibility_space_enter_canexecute_and_no_autofocus_or_global_enter()
    {
        var searchCalls = 0;
        TaskCompletionSource<bool>? searchEntered = null;
        TaskCompletionSource<bool>? releaseSearch = null;
        var pauseNextSearch = false;

        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: true,
            onSearchAsync: async (inner, query, page, token) =>
            {
                Interlocked.Increment(ref searchCalls);
                if (pauseNextSearch)
                {
                    pauseNextSearch = false;
                    searchEntered?.TrySetResult(true);
                    await releaseSearch!.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                }

                return await inner.SearchAsync(query, page, token);
            });

        var vm = fixture.ViewModel;
        fixture.OpenCommandPalette();
        var toggleButton = fixture.FindCommandPaletteAdvancedFiltersButton();
        Assert.True(toggleButton.Focus(NavigationMethod.Tab));
        fixture.Layout();

        // Opening AdvancedSearchBuilder must NOT autofocus Search mail or steal focus inside the builder.
        fixture.PressKey(PhysicalKey.Space);
        Assert.False(vm.IsCommandPaletteOpen);
        Assert.True(vm.IsAdvancedSearchVisible);

        var builder = fixture.FindAdvancedSearchBuilder();
        var searchButton = fixture.FindExplicitSearchButton();
        var focusedAfterOpen = TopLevel.GetTopLevel(fixture.View)?.FocusManager?.GetFocusedElement() as Visual;
        Assert.NotSame(searchButton, focusedAfterOpen);
        Assert.False(focusedAfterOpen is not null && builder.IsVisualAncestorOf(focusedAfterOpen));

        // Verify exact localized AutomationProperties.Name and HelpText on the native Search mail button.
        var expectedName = vm.ShellLocalization["mail.shell.search.name"].Text;
        var expectedHelp = vm.ShellLocalization["mail.shell.search.help"].Text;
        Assert.Equal("Search mail", expectedName);
        Assert.Equal(expectedName, AutomationProperties.GetName(searchButton));
        Assert.Equal(expectedHelp, AutomationProperties.GetHelpText(searchButton));

        // Verify NO global Enter binding: pressing Enter inside From TextBox must not invoke SearchCommand.
        var fromBox = fixture.FindBuilderTextBox("mail.search.from.name");
        Assert.True(fromBox.Focus(NavigationMethod.Tab));
        fromBox.Text = "finance@example.com";
        fixture.Layout();
        fixture.PressKey(PhysicalKey.Enter);
        await Task.Delay(50);
        fixture.Layout();
        Assert.Equal(0, Volatile.Read(ref searchCalls));
        Assert.True(vm.MailLoading.IsError);

        // Tab from the Reset button in Row 5 through the remaining builder controls to Search mail.
        var resetButton = fixture.FindBuilderButton("mail.search.reset.name");
        var focusedButton = fixture.TabUntilFocused(resetButton, searchButton, maxTabs: 12);
        Assert.Same(searchButton, focusedButton);
        Assert.True(vm.SearchCommand.CanExecute(null));
        Assert.True(searchButton.IsEffectivelyEnabled);

        // Activate via native Space key.
        fixture.PressKey(PhysicalKey.Space);
        await WaitUntilAsync(() =>
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-budget");
        Assert.Equal(1, Volatile.Read(ref searchCalls));

        // Edit From again, Tab to Search mail, and activate via native Enter key while observing busy CanExecute.
        fromBox = fixture.FindBuilderTextBox("mail.search.from.name");
        fromBox.Text = "ops@example.com";
        fixture.Layout();

        searchEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pauseNextSearch = true;

        focusedButton = fixture.TabUntilFocused(resetButton, searchButton, maxTabs: 12);
        Assert.Same(searchButton, focusedButton);
        fixture.PressKey(PhysicalKey.Enter);

        await searchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Layout();
        Assert.True(vm.SearchCommand.IsRunning);
        Assert.False(vm.SearchCommand.CanExecute(null));
        Assert.False(searchButton.IsEffectivelyEnabled);

        releaseSearch.TrySetResult(true);
        await WaitUntilAsync(() =>
            !vm.SearchCommand.IsRunning &&
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-ops");
        Assert.Equal(2, Volatile.Read(ref searchCalls));
        Assert.True(vm.SearchCommand.CanExecute(null));
        Assert.True(searchButton.IsEffectivelyEnabled);
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-04
    [AvaloniaFact]
    public async Task Invalid_advanced_dates_refuse_before_query_and_audit_with_retained_input_and_guidance()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            var searchCalls = 0;
            await using var fixture = await SearchInteractionFixture.CreateAsync(
                width: 1440,
                height: 2400,
                seedAccounts: true,
                onSearchAsync: (inner, query, page, token) =>
                {
                    Interlocked.Increment(ref searchCalls);
                    return inner.SearchAsync(query, page, token);
                });

            var vm = fixture.ViewModel;
            fixture.OpenAdvancedFiltersFromCommandPalette();

            // Verify original TryParseSearchDate returns null on malformed text.
            var tryParseMethod = typeof(MainWindowViewModel).GetMethod(
                "TryParseSearchDate",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(tryParseMethod);
            Assert.Null(tryParseMethod!.Invoke(null, ["not-a-valid-date"]));

            var initialAuditCount = vm.AuditLog.Count;
            var afterBox = fixture.FindBuilderTextBox("mail.search.after.name");
            var beforeBox = fixture.FindBuilderTextBox("mail.search.before.name");

            // 1. Malformed After refuses before query/page/audit while retaining raw input and chip.
            afterBox.Text = "not-a-valid-date";
            fixture.Layout();
            fixture.Click(fixture.FindExplicitSearchButton());
            await WaitUntilAsync(() =>
                !vm.SearchCommand.IsRunning &&
                vm.MailLoading.IsError &&
                vm.MailLoading.Detail.Contains("After date is invalid", StringComparison.Ordinal));
            fixture.Layout();

            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);
            Assert.Contains("After date is invalid", vm.MailLoading.Detail, StringComparison.Ordinal);
            Assert.Contains("After date is invalid", vm.StatusText, StringComparison.Ordinal);
            Assert.Equal("not-a-valid-date", afterBox.Text);
            Assert.Equal("not-a-valid-date", vm.AdvancedSearchAfter);
            Assert.Contains(vm.ActiveSearchChips, c => c.Key == "after" && c.Value == "not-a-valid-date");
            Assert.Equal(initialAuditCount, vm.AuditLog.Count);
            Assert.Empty(vm.VisibleMessages);
            Assert.Contains("After date is invalid", fixture.FindWrappedOperationalErrorDetail().Text, StringComparison.Ordinal);

            // 2. Malformed Before refuses similarly with retained raw input and guidance.
            afterBox.Text = string.Empty;
            beforeBox.Text = "bad-before-date";
            fixture.Layout();
            fixture.Click(fixture.FindExplicitSearchButton());
            await WaitUntilAsync(() =>
                !vm.SearchCommand.IsRunning &&
                vm.MailLoading.IsError &&
                vm.MailLoading.Detail.Contains("Before date is invalid", StringComparison.Ordinal));
            fixture.Layout();

            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);
            Assert.Contains("Before date is invalid", vm.MailLoading.Detail, StringComparison.Ordinal);
            Assert.Equal("bad-before-date", beforeBox.Text);
            Assert.Equal("bad-before-date", vm.AdvancedSearchBefore);
            Assert.Equal(initialAuditCount, vm.AuditLog.Count);
            Assert.Contains("Before date is invalid", fixture.FindWrappedOperationalErrorDetail().Text, StringComparison.Ordinal);

            // 3. Inverted range (After > Before) refuses before query/audit.
            var later = new DateOnly(2026, 12, 15).ToString("d", englishUs);
            var earlier = new DateOnly(2026, 12, 1).ToString("d", englishUs);
            afterBox.Text = later;
            beforeBox.Text = earlier;
            fixture.Layout();
            fixture.Click(fixture.FindExplicitSearchButton());
            await WaitUntilAsync(() =>
                !vm.SearchCommand.IsRunning &&
                vm.MailLoading.IsError &&
                vm.MailLoading.Detail.Contains("After must be on or before Before", StringComparison.Ordinal));
            fixture.Layout();

            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);
            Assert.Contains("After must be on or before Before", vm.MailLoading.Detail, StringComparison.Ordinal);
            Assert.Equal(later, afterBox.Text);
            Assert.Equal(earlier, beforeBox.Text);
            Assert.Equal(initialAuditCount, vm.AuditLog.Count);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-05
    [AvaloniaFact]
    public async Task No_accounts_and_connect_remove_reload_update_has_real_accounts_and_search_button_state()
    {
        // Subcase A: Startup with no real accounts -> connect account + F5 reload -> held removal preserves account.
        await using (var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: false))
        {
            var vm = fixture.ViewModel;
            Assert.False(vm.HasRealAccounts);
            Assert.True(vm.IsExecutiveHomeVisible);
            Assert.False(vm.IsInboxMailLayoutVisible);
            Assert.False(vm.IsAdvancedSearchVisible);

            Assert.NotNull(fixture.TryFindTopConnectButton(requireVisible: true));
            Assert.Null(fixture.TryFindTopComposeButton(requireVisible: true));

            fixture.OpenCommandPalette();
            var paletteSearch = fixture.FindCommandPaletteMailSearchBox();
            Assert.False(paletteSearch.IsEffectivelyEnabled);
            Assert.Null(fixture.TryFindAdvancedSearchToggleButton(requireVisible: true));
            fixture.CloseCommandPalette();

            vm.ToggleAdvancedSearchCommand.Execute(null);
            fixture.Layout();
            Assert.Equal("Add an account before filtering mail", vm.StatusText);
            Assert.False(vm.IsAdvancedSearchVisible);

            var hasRealAccountsChanges = new List<bool>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.HasRealAccounts))
                {
                    hasRealAccountsChanges.Add(vm.HasRealAccounts);
                }
            };

            // Connect a real IMAP account while unified is selected, then reload via F5.
            await fixture.SeedWorkAccountAsync();
            Assert.True(fixture.FindTopConnectButton().Focus(NavigationMethod.Tab));
            fixture.Layout();
            fixture.PressKey(PhysicalKey.F5);

            await WaitUntilAsync(() => vm.HasRealAccounts && vm.MailLoading.IsReady && vm.IsInboxMailLayoutVisible && !vm.RefreshCommand.IsRunning);
            fixture.Layout();

            Assert.Contains(true, hasRealAccountsChanges);
            Assert.NotNull(fixture.TryFindTopComposeButton(requireVisible: true));
            Assert.Null(fixture.TryFindTopConnectButton(requireVisible: true));

            fixture.OpenCommandPalette();
            Assert.True(fixture.FindCommandPaletteMailSearchBox().IsEffectivelyEnabled);
            var toggle = fixture.FindCommandPaletteAdvancedFiltersButton();
            Assert.True(toggle.IsEffectivelyVisible);
            fixture.Click(toggle);
            Assert.False(vm.IsCommandPaletteOpen);
            Assert.True(vm.IsAdvancedSearchVisible);

            var searchButton = fixture.FindExplicitSearchButton();
            Assert.True(searchButton.IsEffectivelyEnabled);
            fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
            fixture.Layout();
            fixture.Click(searchButton);
            await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.VisibleMessages.Count == 1);

            // Configured IMAP account removal is safely held, keeping HasRealAccounts true and Search mail enabled.
            vm.SelectedAccount = Assert.Single(vm.Accounts, account => account.Id == "acct-work");
            await vm.RequestRemoveSelectedAccountCommand.ExecuteAsync(null);
            fixture.Layout();
            Assert.True(vm.HasRealAccounts);
            Assert.True(fixture.FindExplicitSearchButton().IsEffectivelyEnabled);
        }

        // Subcase B: Store-only local-archive account removed before F5 reload drops HasRealAccounts true -> false.
        var hideArchiveAccounts = false;
        await using (var archiveFixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: false,
            onListAccountsAsync: async (inner, token) => hideArchiveAccounts
                ? []
                : await inner.ListAccountsAsync(token),
            onListSpecialFolderPoliciesAsync: async (inner, token) => hideArchiveAccounts
                ? []
                : await inner.ListAccountSpecialFolderPoliciesAsync(token)))
        {
            var vm = archiveFixture.ViewModel;
            await archiveFixture.Store.UpsertAccountAsync(
                new MailAccount("acct-archive", "Local Archive", "archive@local.tapal", MailProviderKind.ImapSmtp, false),
                CancellationToken.None);
            await archiveFixture.Store.UpsertFoldersAsync(
                [new MailFolder("acct-archive-inbox", "acct-archive", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            Assert.True(archiveFixture.FindTopConnectButton().Focus(NavigationMethod.Tab));
            archiveFixture.Layout();
            archiveFixture.PressKey(PhysicalKey.F5);
            await WaitUntilAsync(() => vm.HasRealAccounts && vm.MailLoading.IsReady && vm.IsInboxMailLayoutVisible && !vm.RefreshCommand.IsRunning);
            archiveFixture.Layout();

            archiveFixture.OpenAdvancedFiltersFromCommandPalette();
            var searchButton = archiveFixture.FindExplicitSearchButton();
            Assert.True(searchButton.IsEffectivelyEnabled);

            var notifications = new List<bool>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.HasRealAccounts))
                {
                    notifications.Add(vm.HasRealAccounts);
                }
            };

            vm.SelectedAccount = Assert.Single(vm.Accounts, account => account.IsUnified);
            hideArchiveAccounts = true;
            Assert.True(archiveFixture.FindTopComposeButton().Focus(NavigationMethod.Tab));
            archiveFixture.Layout();
            archiveFixture.PressKey(PhysicalKey.F5);

            await WaitUntilAsync(() => !vm.HasRealAccounts && vm.MailLoading.IsReady && vm.IsExecutiveHomeVisible && !vm.RefreshCommand.IsRunning);
            archiveFixture.Layout();

            Assert.Contains(false, notifications);
            Assert.False(vm.IsInboxMailLayoutVisible);
            Assert.False(vm.IsAdvancedSearchVisible);
            Assert.False(searchButton.IsEffectivelyEnabled);
            Assert.NotNull(archiveFixture.TryFindTopConnectButton(requireVisible: true));
            Assert.Null(archiveFixture.TryFindTopComposeButton(requireVisible: true));

            archiveFixture.OpenCommandPalette();
            Assert.False(archiveFixture.FindCommandPaletteMailSearchBox().IsEffectivelyEnabled);
            Assert.Null(archiveFixture.TryFindAdvancedSearchToggleButton(requireVisible: true));
            archiveFixture.CloseCommandPalette();
        }
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-06
    [AvaloniaFact]
    public async Task Busy_search_command_disables_native_button_and_blocks_reentry_until_completion()
    {
        var searchEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchCount = 0;

        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: true,
            onSearchAsync: async (inner, query, page, token) =>
            {
                var call = Interlocked.Increment(ref searchCount);
                if (call == 1)
                {
                    searchEntered.TrySetResult(true);
                    await releaseSearch.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                }

                return await inner.SearchAsync(query, page, token);
            });

        var vm = fixture.ViewModel;
        fixture.OpenAdvancedFiltersFromCommandPalette();
        fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
        fixture.Layout();

        var searchButton = fixture.FindExplicitSearchButton();
        Assert.True(vm.SearchCommand.CanExecute(null));
        Assert.True(searchButton.IsEffectivelyEnabled);

        fixture.Click(searchButton);
        await searchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Layout();

        Assert.True(vm.SearchCommand.IsRunning);
        Assert.False(vm.SearchCommand.CanExecute(null));
        Assert.False(searchButton.IsEffectivelyEnabled);

        // Attempting a second click or Space/Enter while executing must NOT re-enter SearchAsync.
        fixture.Click(searchButton);
        Assert.True(searchButton.Focus(NavigationMethod.Tab) || !searchButton.IsEffectivelyEnabled);
        fixture.PressKey(PhysicalKey.Space);
        fixture.PressKey(PhysicalKey.Enter);
        await Task.Delay(50);
        fixture.Layout();
        Assert.Equal(1, Volatile.Read(ref searchCount));

        releaseSearch.TrySetResult(true);
        await WaitUntilAsync(() =>
            !vm.SearchCommand.IsRunning &&
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-budget");
        fixture.Layout();

        Assert.True(vm.SearchCommand.CanExecute(null));
        Assert.True(searchButton.IsEffectivelyEnabled);
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-07
    [AvaloniaFact]
    public async Task Cancellation_account_switch_advanced_edits_and_equal_field_intent_prevent_stale_queries()
    {
        var searchEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextSearch = false;
        var searchCount = 0;

        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: true,
            seedPersonalAccount: true,
            onSearchAsync: async (inner, query, page, token) =>
            {
                Interlocked.Increment(ref searchCount);
                if (pauseNextSearch)
                {
                    pauseNextSearch = false;
                    searchEntered.TrySetResult(token);
                    await releaseSearch.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                    token.ThrowIfCancellationRequested();
                }

                return await inner.SearchAsync(query, page, token);
            });

        var vm = fixture.ViewModel;
        var work = Assert.Single(vm.Accounts, account => account.Id == "acct-work");
        var personal = Assert.Single(vm.Accounts, account => account.Id == "acct-personal");
        vm.SelectedAccount = work;
        await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.VisibleMessages.Any(m => m.AccountId == "acct-work"));

        fixture.OpenAdvancedFiltersFromCommandPalette();

        // 1. Account switch cancels an in-flight SearchCommand and prevents stale Work results from publishing.
        fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
        fixture.Layout();
        pauseNextSearch = true;
        fixture.Click(fixture.FindExplicitSearchButton());

        var capturedToken = await searchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.SelectedAccount = personal;
        await WaitUntilAsync(() => capturedToken.IsCancellationRequested && vm.MailLoading.IsReady);

        releaseSearch.TrySetResult(true);
        await WaitUntilAsync(() => !vm.SearchCommand.IsRunning);
        fixture.Layout();
        Assert.Equal("acct-personal", vm.SelectedAccount?.Id);
        Assert.DoesNotContain(vm.VisibleMessages, message => message.AccountId == "acct-work");

        // 2. Advanced field edit during an in-flight SearchCommand prevents stale audit/Ready overwrite.
        vm.SelectedAccount = work;
        await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.VisibleMessages.Any(m => m.AccountId == "acct-work"));
        await fixture.ClickClearAndWaitAsync();

        var auditsBeforeEdit = vm.AuditLog.Count;
        searchEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pauseNextSearch = true;
        fixture.FindBuilderTextBox("mail.search.from.name").Text = "ops@example.com";
        fixture.Layout();
        fixture.Click(fixture.FindExplicitSearchButton());

        await searchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Edit another advanced field while Search is running -> invalidates field intent.
        fixture.FindBuilderTextBox("mail.search.to.name").Text = "team@example.com";
        fixture.Layout();
        releaseSearch.TrySetResult(true);

        await WaitUntilAsync(() => !vm.SearchCommand.IsRunning);
        fixture.Layout();
        Assert.True(vm.MailLoading.IsError);
        Assert.Equal(auditsBeforeEdit, vm.AuditLog.Count);

        // 3. Equal-valued setter & cancellation callback field edit invalidate debounced Search without extra query/retry.
        await fixture.ClickClearAndWaitAsync();
        var searchesBeforeDebounce = Volatile.Read(ref searchCount);
        vm.SearchText = "Quarterly";
        // Equal-valued setter advances mailSearchFieldIntentRevision without dispatching Search.
        vm.AdvancedSearchFrom = vm.AdvancedSearchFrom;
        await Task.Delay(220);
        fixture.Layout();
        Assert.Equal(searchesBeforeDebounce, Volatile.Read(ref searchCount));

        // 4. Cancellation callback from prior Search editing an advanced field aborts new Search before CTS/query.
        await fixture.ClickClearAndWaitAsync();
        searchesBeforeDebounce = Volatile.Read(ref searchCount);
        var cancelCallbackRegistered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationFieldEdited = false;

        fixture.SetSearchInterceptor(async (inner, query, page, token) =>
        {
            Interlocked.Increment(ref searchCount);
            if (!cancelCallbackRegistered.Task.IsCompleted)
            {
                using var registration = token.Register(() =>
                {
                    cancellationFieldEdited = true;
                    vm.AdvancedSearchSubject = "CanceledCallbackEdit";
                });
                cancelCallbackRegistered.TrySetResult(true);
                await releaseFirstSearch.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                token.ThrowIfCancellationRequested();
            }

            return await inner.SearchAsync(query, page, token);
        });

        fixture.FindBuilderTextBox("mail.search.from.name").Text = "ops@example.com";
        fixture.Layout();
        var firstExplicitTask = vm.SearchCommand.ExecuteAsync(null);
        await cancelCallbackRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second Search cancels the first search CTS; its synchronous cancellation callback edits Subject.
        vm.SearchText = "TriggerCancelCallback";
        releaseFirstSearch.TrySetResult(true);
        await firstExplicitTask;
        await Task.Delay(220);
        fixture.Layout();

        Assert.True(cancellationFieldEdited);
        Assert.Equal("CanceledCallbackEdit", vm.AdvancedSearchSubject);
        Assert.Equal(searchesBeforeDebounce + 1, Volatile.Read(ref searchCount));
        Assert.True(vm.MailLoading.IsError);
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-08
    [AvaloniaFact]
    public async Task Query_failure_retains_error_and_audit_and_recovers_only_via_explicit_search_command()
    {
        var throwNextSearch = true;
        var searchCalls = 0;

        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: true,
            onSearchAsync: (inner, query, page, token) =>
            {
                Interlocked.Increment(ref searchCalls);
                if (throwNextSearch)
                {
                    throwNextSearch = false;
                    throw new IOException("Simulated search store failure.");
                }

                return inner.SearchAsync(query, page, token);
            });

        var vm = fixture.ViewModel;
        fixture.OpenAdvancedFiltersFromCommandPalette();
        fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
        fixture.Layout();

        var searchButton = fixture.FindExplicitSearchButton();
        fixture.Click(searchButton);

        await WaitUntilAsync(() => !vm.SearchCommand.IsRunning && vm.MailLoading.IsError);
        fixture.Layout();

        Assert.Equal(1, Volatile.Read(ref searchCalls));
        Assert.False(vm.MailLoading.IsReady);
        Assert.Equal("Search could not be completed", vm.StatusText);
        Assert.Contains(vm.AuditLog, entry => entry.Action == "Search failed" && entry.Target == nameof(IOException));
        Assert.DoesNotContain(vm.AuditLog, entry => entry.Action == "Search");
        Assert.Empty(vm.VisibleMessages);

        // Recovery starts only through clicking the explicit Search mail button again.
        Assert.True(searchButton.IsEffectivelyEnabled);
        fixture.Click(searchButton);

        await WaitUntilAsync(() =>
            !vm.SearchCommand.IsRunning &&
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-budget");
        fixture.Layout();

        Assert.Equal(2, Volatile.Read(ref searchCalls));
        Assert.Contains(vm.AuditLog, entry => entry.Action == "Search");
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-09
    [AvaloniaFact]
    public async Task Saved_query_save_apply_search_delete_and_reset_retain_five_column_bindings_and_policy()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            await using var fixture = await SearchInteractionFixture.CreateAsync(
                width: 1440,
                height: 2400,
                seedAccounts: true);

            var vm = fixture.ViewModel;
            fixture.OpenAdvancedFiltersFromCommandPalette();

            var afterString = DateOnly.FromDateTime(DateTime.Today).AddDays(-5).ToString("d", englishUs);
            fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
            fixture.FindBuilderTextBox("mail.search.after.name").Text = afterString;
            fixture.FindBuilderTextBox("mail.search.saved-name.name").Text = "Finance explicit";
            fixture.Layout();

            // Verify exact Row 5 five-column buttons exist and Save via the native Save button.
            var saveButton = fixture.FindBuilderButton("mail.search.save.name");
            var applyButton = fixture.FindBuilderButton("mail.search.apply.name");
            var deleteButton = fixture.FindBuilderButton("mail.search.delete.name");
            var resetButton = fixture.FindBuilderButton("mail.search.reset.name");

            fixture.Click(saveButton);
            await WaitUntilAsync(() => vm.SavedSearches.Any(s => s.Name == "Finance explicit"));
            fixture.Layout();

            var saved = Assert.Single(vm.SavedSearches, s => s.Name == "Finance explicit");
            var savedSearchStore = fixture.Services.GetRequiredService<SavedSearchStore>();
            var beforeSearchBytes = await File.ReadAllBytesAsync(savedSearchStore.DefaultPath);

            // Reset via Row 5 Reset button clears filters, chips, and selected smart mailbox.
            Assert.True(resetButton.Focus(NavigationMethod.Tab));
            fixture.Layout();
            fixture.PressKey(PhysicalKey.Space);
            await WaitUntilAsync(() => !vm.HasActiveSearch && vm.SelectedSavedSearch is null && vm.MailLoading.IsReady);
            fixture.Layout();

            // Select saved search and click Apply, then explicitly click Search mail.
            var choice = Assert.Single(vm.SavedSearchLibraryChoices, c => c.Row.Id == saved.Id);
            choice.SelectCommand.Execute(choice.Row);
            fixture.Layout();
            Assert.Same(saved, vm.SelectedSavedSearch);

            Assert.True(applyButton.Focus(NavigationMethod.Tab));
            fixture.Layout();
            fixture.PressKey(PhysicalKey.Space);
            await WaitUntilAsync(() =>
                vm.MailLoading.IsReady &&
                vm.SelectedMailboxSource?.SavedSearchId == saved.Id &&
                vm.VisibleMessages.Count == 1);
            fixture.Layout();

            var chipsBeforeSearch = vm.ActiveSearchChips.Select(c => (c.Key, c.DisplayText)).ToArray();
            var sourceBeforeSearch = vm.SelectedMailboxSource;

            fixture.Click(fixture.FindExplicitSearchButton());
            await WaitUntilAsync(() => !vm.SearchCommand.IsRunning && vm.MailLoading.IsReady);
            fixture.Layout();

            Assert.Equal(chipsBeforeSearch, vm.ActiveSearchChips.Select(c => (c.Key, c.DisplayText)).ToArray());
            Assert.Same(sourceBeforeSearch, vm.SelectedMailboxSource);
            Assert.Equal("Budget work Q4", Assert.Single(vm.VisibleMessages).Subject);
            Assert.Equal(beforeSearchBytes, await File.ReadAllBytesAsync(savedSearchStore.DefaultPath));

            // Delete via Row 5 Delete button removes persistence and resets source to unfiltered list.
            Assert.True(deleteButton.Focus(NavigationMethod.Tab));
            fixture.Layout();
            fixture.PressKey(PhysicalKey.Space);
            await WaitUntilAsync(() =>
                vm.SavedSearches.Count == 0 &&
                vm.SelectedMailboxSource?.SavedSearchId is null &&
                !vm.HasActiveSearch &&
                vm.MailLoading.IsReady);
            Assert.Empty(await savedSearchStore.LoadAsync(CancellationToken.None));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    // Requirement: TAPAL-MAIL-ADVANCED-EXPLICIT-SEARCH-END-10
    [AvaloniaFact]
    public async Task Text_only_search_f5_refresh_clear_aba_and_shutdown_retain_original_semantics()
    {
        var searchCalls = 0;
        var pauseNextSearch = false;
        var queryEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: true,
            onSearchAsync: async (inner, query, page, token) =>
            {
                Interlocked.Increment(ref searchCalls);
                if (pauseNextSearch)
                {
                    pauseNextSearch = false;
                    queryEntered.TrySetResult(token);
                    await releaseQuery.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                    token.ThrowIfCancellationRequested();
                }

                return await inner.SearchAsync(query, page, token);
            },
            onReadSearchWindowAsync: (inner, request, token) =>
            {
                if (request.Scope is SearchMailQueryWindowScope)
                {
                    Interlocked.Increment(ref searchCalls);
                }

                return inner.ReadMailWindowAsync(request, token);
            });

        var vm = fixture.ViewModel;

        // 1. Text-only automatic search via ⌘K Command Palette SearchBox.
        fixture.OpenCommandPalette();
        var paletteSearch = fixture.FindCommandPaletteMailSearchBox();
        Assert.True(paletteSearch.Focus(NavigationMethod.Tab));
        paletteSearch.Text = "newsletter";
        fixture.Layout();

        await WaitUntilAsync(() =>
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-news");
        Assert.Equal(1, Volatile.Read(ref searchCalls));

        // 2. F5 Refresh preserves active SearchText query and refreshes once.
        Assert.True(paletteSearch.Focus(NavigationMethod.Tab));
        fixture.Layout();
        fixture.PressKey(PhysicalKey.F5);
        await WaitUntilAsync(() =>
            !vm.RefreshCommand.IsRunning &&
            Volatile.Read(ref searchCalls) >= 2 &&
            vm.MailLoading.IsReady &&
            vm.SearchText == "newsletter" &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-news");
        Assert.Equal(2, Volatile.Read(ref searchCalls));
        fixture.CloseCommandPalette();

        // 3. Clear search filters restores full inbox list.
        fixture.Click(fixture.FindClearFiltersButton());
        await WaitUntilAsync(() =>
            vm.MailLoading.IsReady &&
            !vm.HasActiveSearch &&
            vm.VisibleMessages.Count == 3);

        // 4. A -> B -> A field intent invalidates stale debounced SearchText A even when field returns to A.
        fixture.OpenAdvancedFiltersFromCommandPalette();
        var fromBox = fixture.FindBuilderTextBox("mail.search.from.name");
        var searchesBeforeAba = Volatile.Read(ref searchCalls);
        fixture.OpenCommandPalette();
        paletteSearch = fixture.FindCommandPaletteMailSearchBox();
        paletteSearch.Text = "Quarterly";
        fromBox.Text = "A";
        fromBox.Text = "B";
        fromBox.Text = "A";
        fixture.CloseCommandPalette();
        fixture.Layout();

        await Task.Delay(220);
        fixture.Layout();
        Assert.Equal(searchesBeforeAba, Volatile.Read(ref searchCalls));

        // Clear From, run explicit Search mail -> single query, no duplicate records.
        fromBox.Text = string.Empty;
        fixture.Layout();
        fixture.Click(fixture.FindExplicitSearchButton());
        await WaitUntilAsync(() =>
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 1 &&
            vm.VisibleMessages[0].Id == "msg-work-ops");
        Assert.Equal(searchesBeforeAba + 1, Volatile.Read(ref searchCalls));

        // 5. Shutdown during an in-flight Search cancels token, joins retirement, and keeps DisposeAsync idempotent.
        await fixture.ClickClearAndWaitAsync();
        pauseNextSearch = true;
        fixture.FindBuilderTextBox("mail.search.from.name").Text = "finance@example.com";
        fixture.Layout();
        fixture.Click(fixture.FindExplicitSearchButton());

        var activeToken = await queryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.PreventStartupWorkRestart();
        fixture.Window.Close();
        var disposeTask = vm.DisposeAsync().AsTask();
        await WaitUntilAsync(() => activeToken.IsCancellationRequested);
        Assert.False(disposeTask.IsCompleted);

        releaseQuery.TrySetResult(true);
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.DisposeAsync();
    }

    // Requirement: TAPAL-MAIL-ADVANCED-DATE-INPUT-END-12 (Desktop & compact keyboard/Tab/AutomationProperties/raw fields/wrapped error/chip Remove/Clear/Refresh + paused/no-account/publication fault/shutdown)
    [AvaloniaTheory]
    [InlineData(1440)]
    [InlineData(420)]
    public async Task Date_input_desktop_compact_keyboard_tab_accessibility_chip_remove_clear_refresh_and_ownership(int width)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            var searchCalls = 0;
            await using var fixture = await SearchInteractionFixture.CreateAsync(
                width: width,
                height: 2400,
                seedAccounts: true,
                onSearchAsync: (inner, query, page, token) =>
                {
                    Interlocked.Increment(ref searchCalls);
                    return inner.SearchAsync(query, page, token);
                });

            var vm = fixture.ViewModel;
            Assert.Equal(width < 720, vm.IsCompactMailboxLayout);

            fixture.OpenAdvancedFiltersFromCommandPalette();

            // 1. Verify AutomationProperties & Tab traversal between raw After and Before date fields.
            var afterBox = fixture.FindBuilderTextBox("mail.search.after.name");
            var beforeBox = fixture.FindBuilderTextBox("mail.search.before.name");
            Assert.Equal("Search after date", AutomationProperties.GetName(afterBox));
            Assert.Equal(vm.ShellLocalization["mail.search.after.help"].Text, AutomationProperties.GetHelpText(afterBox));
            Assert.Equal("Search before date", AutomationProperties.GetName(beforeBox));
            Assert.Equal(vm.ShellLocalization["mail.search.before.help"].Text, AutomationProperties.GetHelpText(beforeBox));

            Assert.Same(beforeBox, fixture.TabUntilFocused(afterBox, beforeBox, maxTabs: 4));

            Assert.True(afterBox.Focus(NavigationMethod.Tab));
            afterBox.Text = "bad-after-raw";
            Assert.True(beforeBox.Focus(NavigationMethod.Tab));
            beforeBox.Text = "bad-before-raw";
            fixture.Layout();

            // Activate Search mail via Tab + Space.
            var resetButton = fixture.FindBuilderButton("mail.search.reset.name");
            var searchButton = fixture.FindExplicitSearchButton();
            Assert.Same(searchButton, fixture.TabUntilFocused(resetButton, searchButton, maxTabs: 12));
            fixture.PressKey(PhysicalKey.Space);
            await WaitUntilAsync(() =>
                !vm.SearchCommand.IsRunning &&
                vm.MailLoading.IsError &&
                vm.MailLoading.Detail.Contains("After date is invalid", StringComparison.Ordinal));

            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);
            Assert.Contains("After date is invalid", vm.MailLoading.Detail, StringComparison.Ordinal);

            // 2. Verify wrapped error detail TextBlock renders readable text in MailboxOperationalState.
            var wrappedError = fixture.FindWrappedOperationalErrorDetail();
            Assert.Equal(TextWrapping.Wrap, wrappedError.TextWrapping);
            Assert.Equal(vm.MailLoading.Detail, wrappedError.Text);
            Assert.True(wrappedError.Bounds.Width > 0 && wrappedError.Bounds.Height > 0);
            Assert.Equal("bad-after-raw", afterBox.Text);
            Assert.Equal("bad-before-raw", beforeBox.Text);

            // 3. Verify Refresh button AutomationProperties, Tab focus, and admission refusal with 0 syncs/queries.
            var refreshOpButton = fixture.FindOperationalRefreshButton();
            Assert.Equal("Refresh selected mailbox", AutomationProperties.GetName(refreshOpButton));
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(refreshOpButton)));
            var groupedInboxButton = fixture.FindGroupedInboxModeButton();
            Assert.Same(refreshOpButton, fixture.TabUntilFocused(groupedInboxButton, refreshOpButton, maxTabs: 12));
            var syncCountBeforeRefresh = fixture.SyncCoordinator.SyncAllCount;
            fixture.PressKey(PhysicalKey.Enter);
            await Task.Delay(50);
            fixture.Layout();
            Assert.Equal(syncCountBeforeRefresh, fixture.SyncCoordinator.SyncAllCount);
            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);

            // 4. Verify chip AutomationProperties, Tab to Remove on "after" chip, Space removes After and reveals Before refusal.
            var afterRemoveButton = fixture.FindSearchChipRemoveButton("after");
            Assert.Equal("Remove search filter After: bad-after-raw", AutomationProperties.GetName(afterRemoveButton));
            Assert.Equal(
                "Removes only this search filter and refreshes the current mail view.",
                AutomationProperties.GetHelpText(afterRemoveButton));

            Assert.True(afterRemoveButton.Focus(NavigationMethod.Tab));
            fixture.Layout();
            fixture.PressKey(PhysicalKey.Space);

            await WaitUntilAsync(() =>
                string.IsNullOrEmpty(vm.AdvancedSearchAfter) &&
                vm.MailLoading.IsError &&
                vm.MailLoading.Detail.Contains("Before date is invalid", StringComparison.Ordinal));
            fixture.Layout();

            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.Equal("bad-before-raw", beforeBox.Text);
            Assert.Contains("Before date is invalid", fixture.FindWrappedOperationalErrorDetail().Text, StringComparison.Ordinal);

            // 5. Tab from remaining "before" chip Remove button to Clear button, Space clears and restores Ready list.
            var beforeRemoveButton = fixture.FindSearchChipRemoveButton("before");
            var clearButton = fixture.FindClearFiltersButton();
            Assert.Equal("Clear search filters", AutomationProperties.GetName(clearButton));
            Assert.Same(clearButton, fixture.TabUntilFocused(beforeRemoveButton, clearButton, maxTabs: 6));
            fixture.PressKey(PhysicalKey.Space);

            await WaitUntilAsync(() =>
                !vm.HasActiveSearch &&
                vm.MailLoading.IsReady &&
                vm.VisibleMessages.Count == 3);
            fixture.Layout();

            // 6. Paused account still refuses invalid dates cleanly without syncing or querying.
            vm.SelectedAccount = Assert.Single(vm.Accounts, account => account.Id == "acct-work");
            await WaitUntilAsync(() => vm.SelectedAccount?.Id == "acct-work" && vm.MailLoading.IsReady);
            await vm.ToggleSelectedAccountSyncCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.IsSelectedAccountSyncPaused && vm.MailLoading.IsReady);
            afterBox = fixture.FindBuilderTextBox("mail.search.after.name");
            afterBox.Text = "paused-bad-date";
            Assert.True(afterBox.Focus(NavigationMethod.Tab));
            fixture.Layout();
            fixture.PressKey(PhysicalKey.F5);
            await WaitUntilAsync(() =>
                vm.MailLoading.IsError &&
                vm.MailLoading.Detail.Contains("After date is invalid", StringComparison.Ordinal));
            fixture.Layout();
            Assert.Equal(syncCountBeforeRefresh, fixture.SyncCoordinator.SyncAllCount);
            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);
            Assert.Contains("After date is invalid", vm.MailLoading.Detail, StringComparison.Ordinal);

            // 7. Publication fault during invalid-date refusal preserves Error without starting a query and closes cleanly.
            var faultThrown = false;
            PropertyChangedEventHandler faultHandler = (_, args) =>
            {
                if (!faultThrown && args.PropertyName == nameof(LoadingStateViewModel.Detail) && vm.MailLoading.IsError)
                {
                    faultThrown = true;
                    throw new InvalidOperationException("Simulated date refusal publication fault.");
                }
            };
            vm.MailLoading.PropertyChanged += faultHandler;
            try
            {
                afterBox.Text = "fault-bad-date";
                fixture.Layout();
                fixture.Click(fixture.FindExplicitSearchButton());
                await WaitUntilAsync(() => !vm.SearchCommand.IsRunning);
            }
            finally
            {
                vm.MailLoading.PropertyChanged -= faultHandler;
            }

            Assert.True(faultThrown);
            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.True(vm.MailLoading.IsError);
            Assert.Equal("fault-bad-date", vm.AdvancedSearchAfter);

            // 8. Clean shutdown after invalid-date refusal retains original close join.
            vm.PreventStartupWorkRestart();
            fixture.Window.Close();
            await vm.DisposeAsync();
            await vm.DisposeAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    // Requirement: SUBJECT-END-07 (with Command Palette Refresh Mail workflow)
    [AvaloniaFact]
    public async Task Command_palette_refresh_and_advanced_subject_importance_locale_end_07()
    {
        var searchCalls = 0;
        await using var fixture = await SearchInteractionFixture.CreateAsync(
            width: 1440,
            height: 2400,
            seedAccounts: true,
            onSearchAsync: (inner, query, page, token) =>
            {
                Interlocked.Increment(ref searchCalls);
                return inner.SearchAsync(query, page, token);
            });

        var vm = fixture.ViewModel;
        var syncBefore = fixture.SyncCoordinator.SyncAllCount;

        // 1. Run Refresh Mail via ⌘K Command Palette and verify palette closes cleanly.
        fixture.OpenCommandPalette();
        var commandSearch = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<TextBox>(),
            box => AutomationProperties.GetName(box) == "Command search" && box.IsEffectivelyVisible);
        commandSearch.Text = "Refresh Mail";
        fixture.Layout();
        fixture.Click(Assert.Single(
            fixture.View.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetName(button) == "Run selected command" && button.IsEffectivelyVisible));
        await WaitUntilAsync(() => !vm.IsCommandPaletteOpen && !vm.RefreshCommand.IsRunning && fixture.SyncCoordinator.SyncAllCount > syncBefore);
        fixture.Layout();

        // 2. Open AdvancedSearchBuilder from ⌘K Filters, verify Subject MaxLength + Importance + local scope + locale refresh without extra search.
        fixture.OpenAdvancedFiltersFromCommandPalette();
        var subjectBox = fixture.FindBuilderTextBox("mail.search.subject.name");
        Assert.Equal(MailSearchQuery.MaximumSubjectCharacters, subjectBox.MaxLength);
        Assert.Equal(vm.SearchSubjectMaximumLength, subjectBox.MaxLength);

        var importanceCombo = Assert.Single(
            fixture.FindAdvancedSearchBuilder().GetVisualDescendants().OfType<ComboBox>(),
            combo => AutomationProperties.GetName(combo) == vm.ShellLocalization["mail.search.importance.label"].Text);
        subjectBox.Text = "Quarterly";
        vm.AdvancedSearchImportance = MailSearchImportance.High;
        fixture.Layout();

        Assert.Equal(0, Volatile.Read(ref searchCalls));
        Assert.True(vm.HasImportanceSearchFilter);

        if (vm.UseEnglishInterfaceLanguageCommand.CanExecute(null))
        {
            vm.UseEnglishInterfaceLanguageCommand.Execute(null);
            fixture.Layout();
        }

        Assert.Equal(0, Volatile.Read(ref searchCalls));
        Assert.Equal("Quarterly", vm.AdvancedSearchSubject);
        Assert.Equal(MailSearchImportance.High, vm.AdvancedSearchImportance);
        Assert.Equal(vm.ShellLocalization["mail.search.subject.name"].Text, AutomationProperties.GetName(subjectBox));
        Assert.Equal(vm.ShellLocalization["mail.search.importance.label"].Text, AutomationProperties.GetName(importanceCombo));

        // 3. Execute explicit Search mail and verify removable subject & importance chips.
        fixture.Click(fixture.FindExplicitSearchButton());
        await WaitUntilAsync(() => !vm.SearchCommand.IsRunning && vm.MailLoading.IsReady);
        fixture.Layout();
        Assert.Equal(1, Volatile.Read(ref searchCalls));

        fixture.Click(fixture.FindSearchChipRemoveButton("subject"));
        await WaitUntilAsync(() =>
            string.IsNullOrEmpty(vm.AdvancedSearchSubject) &&
            Volatile.Read(ref searchCalls) >= 2 &&
            !vm.SearchCommand.IsRunning &&
            vm.MailLoading.IsReady);
        Assert.Equal(MailSearchImportance.High, vm.AdvancedSearchImportance);

        fixture.Click(fixture.FindSearchChipRemoveButton("importance"));
        await WaitUntilAsync(() =>
            !vm.HasImportanceSearchFilter &&
            !vm.HasActiveSearch &&
            !vm.SearchCommand.IsRunning &&
            vm.MailLoading.IsReady &&
            vm.VisibleMessages.Count == 3);
        Assert.Equal(3, vm.VisibleMessages.Count);

        // 4. Verify RecordedMailImportanceViewModel known/Unknown states and compact (420) responsive layout preservation.
        var unknownImportance = RecordedMailImportanceViewModel.For(MailImportance.Unknown);
        var highImportance = RecordedMailImportanceViewModel.For(MailImportance.High);
        var normalImportance = RecordedMailImportanceViewModel.For(MailImportance.Normal);
        var lowImportance = RecordedMailImportanceViewModel.For(MailImportance.Low);
        Assert.False(unknownImportance.IsKnown);
        Assert.True(highImportance.IsKnown && highImportance.IsHigh);
        Assert.True(normalImportance.IsKnown && normalImportance.IsNormal);
        Assert.True(lowImportance.IsKnown && lowImportance.IsLow);

        vm.AdvancedSearchSubject = "Compact check";
        vm.AdvancedSearchImportance = MailSearchImportance.Normal;
        fixture.ResizeWindow(420, 844);
        Assert.True(vm.IsCompactMailboxLayout);
        Assert.True(vm.IsAdvancedSearchVisible);
        Assert.Equal("Compact check", vm.AdvancedSearchSubject);
        Assert.Equal(MailSearchImportance.Normal, vm.AdvancedSearchImportance);
        var compactSearchButton = fixture.FindExplicitSearchButton();
        Assert.Equal(6, Grid.GetRow(compactSearchButton));
        Assert.Equal(HorizontalAlignment.Left, compactSearchButton.HorizontalAlignment);
        Assert.True(compactSearchButton.IsEffectivelyVisible);
        Assert.True(fixture.FindBuilderTextBox("mail.search.subject.name").Bounds.Width <= fixture.FindConversationListPane().Bounds.Width);

        fixture.ResizeWindow(420, 2400);
        fixture.AssertInsideControl(fixture.FindExplicitSearchButton(), fixture.FindConversationListPane());
    }

    private static bool HasScrollViewerAncestor(Visual visual)
    {
        for (var current = visual.GetVisualParent(); current is not null; current = current.GetVisualParent())
        {
            if (current is ScrollViewer)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string? failureDetail = null)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(condition(), failureDetail ?? "The expected search UI state did not settle within ten seconds.");
        Dispatcher.UIThread.RunJobs();
    }

    public interface ICompositeMailSearchStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IClaimedProviderCompletionStore,
        IMailSourceLifetimeVerificationService,
        IFolderMetadataWriteStore,
        IAgentAuditStore,
        IProviderMessageIdentityStore,
        IHistoricalMailOwnershipObserver,
        ILocalJournalStore,
        IPeerChatHistoryStore,
        IImapHistoricalHeaderStore,
        IAttachmentSourceVerificationService,
        IMailSubscriptionCatalogueStore,
        IOriginalMailingListFrozenCohortStore,
        IOriginalMailSubscriptionCurrentActionsStore,
        IMailFutureRoutingLedgerStore,
        ITrackedSendHistoryRemovalStore,
        IRestoredAccountReservationStore,
        IAccountRemovalSqlIntentStore,
        IAccountRemovalSqlEvidenceStore,
        IProviderContentFetchStore,
        IProviderCommittedInboxPublicationStore,
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore
    {
    }

    public class SearchStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync;
        private Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadSearchWindowAsync;
        private Func<IMailQueryService, CancellationToken, Task<IReadOnlyList<MailAccount>>>? onListAccountsAsync;
        private Func<IAccountSpecialFolderPolicyStore, CancellationToken, Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>>>? onListPoliciesAsync;

        public void SetOnSearchAsync(
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? callback) =>
            onSearchAsync = callback;

        public static ICompositeMailSearchStore Wrap(
            ILocalMailStore inner,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadSearchWindowAsync,
            Func<IMailQueryService, CancellationToken, Task<IReadOnlyList<MailAccount>>>? onListAccountsAsync,
            Func<IAccountSpecialFolderPolicyStore, CancellationToken, Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>>>? onListPoliciesAsync,
            out SearchStoreProxy proxyInstance)
        {
            var wrapped = Create<ICompositeMailSearchStore, SearchStoreProxy>();
            var proxy = (SearchStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onSearchAsync = onSearchAsync;
            proxy.onReadSearchWindowAsync = onReadSearchWindowAsync;
            proxy.onListAccountsAsync = onListAccountsAsync;
            proxy.onListPoliciesAsync = onListPoliciesAsync;
            proxyInstance = proxy;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMailQueryService.SearchAsync) &&
                onSearchAsync is not null &&
                args is [MailSearchQuery query, PageRequest page, CancellationToken searchToken])
            {
                return onSearchAsync(inner, query, page, searchToken);
            }

            if (targetMethod.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync) &&
                onReadSearchWindowAsync is not null &&
                args is [MailQueryWindowRequest windowReq, CancellationToken windowToken])
            {
                return onReadSearchWindowAsync((IMailQueryWindowService)inner, windowReq, windowToken);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ListAccountsAsync) &&
                onListAccountsAsync is not null &&
                args is [CancellationToken accountsToken])
            {
                return onListAccountsAsync(inner, accountsToken);
            }

            if (targetMethod.Name == nameof(IAccountSpecialFolderPolicyStore.ListAccountSpecialFolderPoliciesAsync) &&
                onListPoliciesAsync is not null &&
                args is [CancellationToken policiesToken])
            {
                return onListPoliciesAsync((IAccountSpecialFolderPolicyStore)inner, policiesToken);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private sealed class RecordingSyncCoordinator : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new Dictionary<string, SyncHealth>();

        public int SyncAllCount { get; private set; }

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(
                SyncHealthState.Connected,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                UserAction: null,
                LastError: null));

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken)
        {
            SyncAllCount++;
            return Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(
                new Dictionary<string, SyncHealth>());
        }

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SearchInteractionFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private readonly SearchStoreProxy proxy;
        private int disposed;

        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public ServiceProvider Services => services;
        public RecordingSyncCoordinator SyncCoordinator { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private SearchInteractionFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel vm,
            ILocalMailStore store,
            SearchStoreProxy proxy,
            RecordingSyncCoordinator syncCoordinator,
            double width,
            double height)
        {
            this.root = root;
            this.services = services;
            ViewModel = vm;
            Store = store;
            this.proxy = proxy;
            SyncCoordinator = syncCoordinator;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = width, Height = height, Content = View };
            Window.Show();
            Layout();
        }

        public void SetSearchInterceptor(
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? callback) =>
            proxy.SetOnSearchAsync(callback);

        public static async Task<SearchInteractionFixture> CreateAsync(
            double width,
            double height,
            bool seedAccounts,
            bool seedPersonalAccount = false,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync = null,
            Func<IMailQueryService, CancellationToken, Task<IReadOnlyList<MailAccount>>>? onListAccountsAsync = null,
            Func<IAccountSpecialFolderPolicyStore, CancellationToken, Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>>>? onListSpecialFolderPoliciesAsync = null,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadSearchWindowAsync = null)
        {
            var root = Directory.CreateTempSubdirectory("tapal-search-end-interaction-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);

            if (seedAccounts)
            {
                await SeedWorkAccountCoreAsync(services.GetRequiredService<AccountConfigurationStore>(), innerStore);
                if (seedPersonalAccount)
                {
                    await SeedPersonalAccountCoreAsync(services.GetRequiredService<AccountConfigurationStore>(), innerStore);
                }
            }

            var syncCoordinator = new RecordingSyncCoordinator();
            var wrappedStore = SearchStoreProxy.Wrap(
                innerStore,
                onSearchAsync,
                onReadSearchWindowAsync,
                onListAccountsAsync,
                onListSpecialFolderPoliciesAsync,
                out var proxy);
            var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
            var vm = CreateViewModel(services, wrappedStore, syncCoordinator, actorBinding);
            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }

            var fixture = new SearchInteractionFixture(root, services, vm, innerStore, proxy, syncCoordinator, width, height);
            await WaitUntilAsync(() => vm.MailLoading.IsReady);
            fixture.Layout();
            return fixture;
        }

        public Task SeedWorkAccountAsync() =>
            SeedWorkAccountCoreAsync(services.GetRequiredService<AccountConfigurationStore>(), Store);

        private static async Task SeedWorkAccountCoreAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store)
        {
            const string accountId = "acct-work";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: "Work",
                EmailAddress: "work@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "work@example.com",
                SecretName: "secret-acct-work",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("acct-work-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 2),
                    new MailFolder("acct-work-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            var todayNoon = new DateTimeOffset(DateTime.Today.AddHours(12));
            await SeedMessageAsync(store, issued.AccountId, "acct-work-inbox", "work@example.com",
                "msg-work-budget", "Budget work Q4", "finance@example.com", "Budget review packet",
                todayNoon.AddDays(-2), isRead: false, isFlagged: true, "101");
            await SeedMessageAsync(store, issued.AccountId, "acct-work-inbox", "team@example.com",
                "msg-work-ops", "Quarterly ops report", "ops@example.com", "Quarterly status report",
                todayNoon.AddDays(-1), isRead: false, isFlagged: false, "102");
            await SeedMessageAsync(store, issued.AccountId, "acct-work-inbox", "work@example.com",
                "msg-work-news", "Weekly newsletter", "news@example.com", "Weekly roundup",
                todayNoon.AddDays(-10), isRead: true, isFlagged: false, "103");
        }

        private static async Task SeedPersonalAccountCoreAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store)
        {
            const string accountId = "acct-personal";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: "Personal",
                EmailAddress: "personal@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "personal@example.com",
                SecretName: "secret-acct-personal",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("acct-personal-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
                ],
                CancellationToken.None);
            await SeedMessageAsync(store, issued.AccountId, "acct-personal-inbox", "personal@example.com",
                "msg-personal-trip", "Weekend itinerary", "travel@example.com", "Personal trip plan",
                new DateTimeOffset(DateTime.Today.AddHours(10)), isRead: false, isFlagged: false, "201");
        }

        private static async Task SeedMessageAsync(
            ILocalMailStore store,
            string accountId,
            string folderId,
            string to,
            string messageId,
            string subject,
            string from,
            string body,
            DateTimeOffset date,
            bool isRead,
            bool isFlagged,
            string uid)
        {
            var message = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: messageId,
                    AccountId: accountId,
                    FolderId: folderId,
                    From: from,
                    To: [to],
                    Cc: [],
                    Subject: subject,
                    BodyPreview: body,
                    Date: date,
                    IsRead: isRead,
                    IsFlagged: isFlagged,
                    HasAttachments: false,
                    ThreadId: $"thread-{messageId}",
                    ProviderMessageId: uid),
                PlainTextBody: body,
                HtmlBody: $"<p>{body}</p>",
                Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                messageId,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: {from}\r\nTo: {to}\r\nSubject: {subject}\r\n\r\n{body}")),
                CancellationToken.None);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ICompositeMailSearchStore store,
            IBackgroundSyncCoordinator syncCoordinator,
            StatusPresentationActorBinding actorBinding) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                services.GetRequiredService<IMailCommandService>(),
                store,
                services.GetRequiredService<IMcpClientRegistry>(),
                services.GetRequiredService<HelperAccessCoordinator>(),
                services.GetRequiredService<McpConfigGenerator>(),
                services.GetRequiredService<McpConfigInstaller>(),
                services.GetRequiredService<IMcpAuditSink>(),
                services.GetRequiredService<IAiMailboxIntelligenceService>(),
                services.GetRequiredService<ICleaningAssistantService>(),
                services.GetRequiredService<CleaningOperationBatchStore>(),
                services.GetRequiredService<CleaningPreferenceService>(),
                services.GetRequiredService<ICleaningUnsubscribeService>(),
                services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                services.GetRequiredService<AccountConfigurationStore>(),
                services.GetRequiredService<LocalIdentityStore>(),
                services.GetRequiredService<IContactProviderWritebackService>(),
                services.GetRequiredService<IContactProviderPhotoService>(),
                services.GetRequiredService<IContactProviderFolderService>(),
                services.GetRequiredService<AccountSetupService>(),
                services.GetRequiredService<AccountSettingsBackupService>(),
                services.GetRequiredService<DiagnosticsBundleService>(),
                services.GetRequiredService<MailRuleService>(),
                services.GetRequiredService<SavedSearchStore>(),
                services.GetRequiredService<AppearancePreferenceService>(),
                services.GetRequiredService<ShellLayoutPreferenceService>(),
                services.GetRequiredService<ComposerTemplateService>(),
                services.GetRequiredService<ComposerRecoveryService>(),
                services.GetRequiredService<MailReminderService>(),
                services.GetRequiredService<MailReminderPreferenceService>(),
                services.GetRequiredService<CalendarReminderNotificationService>(),
                services.GetRequiredService<MailViewingPreferenceService>(),
                services.GetRequiredService<NotificationPreferenceService>(),
                services.GetRequiredService<SenderPreferenceService>(),
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
                attachmentMemoryService: store,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actorBinding);

        public async Task ClickClearAndWaitAsync()
        {
            Click(FindClearFiltersButton());
            await WaitUntilAsync(() => !ViewModel.HasActiveSearch && ViewModel.MailLoading.IsReady);
            Layout();
        }

        public Grid FindMailWorkspaceRoot() =>
            Assert.Single(View.GetVisualDescendants().OfType<Grid>(), grid => grid.Name == "MailWorkspaceRoot");

        public Border FindConversationListPane() =>
            Assert.Single(View.GetVisualDescendants().OfType<Border>(), border => border.Name == "ConversationListPane");

        public Button? TryFindSpatialCommandBarButton(bool requireVisible) =>
            View.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                (!requireVisible || button.IsEffectivelyVisible) &&
                button.GetVisualDescendants().OfType<TextBlock>()
                    .Any(block => string.Equals(block.Text, "⌘K", StringComparison.Ordinal)));

        public void OpenCommandPalette()
        {
            if (ViewModel.IsCommandPaletteOpen)
            {
                return;
            }

            if (TryFindSpatialCommandBarButton(requireVisible: true) is { } commandBarButton)
            {
                Click(commandBarButton);
            }
            else
            {
                if (!View.Focus(NavigationMethod.Tab))
                {
                    View.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled)
                        ?.Focus(NavigationMethod.Tab);
                }

                Layout();
                PressKey(PhysicalKey.K, RawInputModifiers.Control);
            }

            Layout();
            Assert.True(ViewModel.IsCommandPaletteOpen);
        }

        public void CloseCommandPalette()
        {
            if (!ViewModel.IsCommandPaletteOpen)
            {
                return;
            }

            var closeButton = View.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                AutomationProperties.GetName(button) == "Close Commands" &&
                button.IsEffectivelyVisible);
            if (closeButton is not null)
            {
                Click(closeButton);
            }
            else
            {
                PressKey(PhysicalKey.Escape);
            }

            Layout();
            Assert.False(ViewModel.IsCommandPaletteOpen);
        }

        public void OpenAdvancedFiltersFromCommandPalette()
        {
            OpenCommandPalette();
            Click(FindCommandPaletteAdvancedFiltersButton());
            Layout();
            Assert.False(ViewModel.IsCommandPaletteOpen);
            Assert.True(ViewModel.IsAdvancedSearchVisible);
        }

        public Button? TryFindAdvancedSearchToggleButton(bool requireVisible) =>
            View.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                (button.Name == "CommandPaletteAdvancedFiltersButton" ||
                 AutomationProperties.GetName(button) == "Show or hide advanced filters") &&
                (!requireVisible || button.IsEffectivelyVisible));

        public Button FindCommandPaletteAdvancedFiltersButton() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "CommandPaletteAdvancedFiltersButton" &&
                          button.IsEffectivelyVisible);

        public TextBox FindCommandPaletteMailSearchBox() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<TextBox>(),
                box => box.Name == "CommandPaletteMailSearchBox" &&
                       box.IsEffectivelyVisible);

        public Border FindAdvancedSearchBuilder() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("AdvancedSearchBuilder") && border.IsEffectivelyVisible);

        public Button FindExplicitSearchButton()
        {
            var builder = FindAdvancedSearchBuilder();
            var name = ViewModel.ShellLocalization["mail.shell.search.name"].Text;
            return Assert.Single(
                builder.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == name);
        }

        public Button FindBuilderButton(string localizationNameKey)
        {
            var builder = FindAdvancedSearchBuilder();
            var name = ViewModel.ShellLocalization[localizationNameKey].Text;
            return Assert.Single(
                builder.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == name);
        }

        public TextBox FindBuilderTextBox(string localizationNameKey)
        {
            var builder = FindAdvancedSearchBuilder();
            var name = ViewModel.ShellLocalization[localizationNameKey].Text;
            return Assert.Single(
                builder.GetVisualDescendants().OfType<TextBox>(),
                box => AutomationProperties.GetName(box) == name);
        }

        public CheckBox FindBuilderCheckBox(string localizationNameKey)
        {
            var builder = FindAdvancedSearchBuilder();
            var name = ViewModel.ShellLocalization[localizationNameKey].Text;
            return Assert.Single(
                builder.GetVisualDescendants().OfType<CheckBox>(),
                box => AutomationProperties.GetName(box) == name);
        }

        public Button? TryFindTopConnectButton(bool requireVisible) =>
            View.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                button.Name == "TopConnectButton" &&
                (!requireVisible || button.IsEffectivelyVisible));

        public Button FindTopConnectButton() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "TopConnectButton" &&
                          button.IsEffectivelyVisible);

        public Button? TryFindTopComposeButton(bool requireVisible) =>
            View.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                button.Name == "TopComposeButton" &&
                (!requireVisible || button.IsEffectivelyVisible));

        public Button FindTopComposeButton() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "TopComposeButton" &&
                          button.IsEffectivelyVisible);

        public Button FindGroupedInboxModeButton() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == "Grouped inbox mode" &&
                          button.IsEffectivelyVisible);

        public Button FindOperationalRefreshButton() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == "Refresh selected mailbox" &&
                          button.IsEffectivelyVisible);

        public Border FindSearchFilterBar() =>
            Assert.Single(
                View.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("SearchFilterBar") && border.IsEffectivelyVisible);

        public Button FindClearFiltersButton() =>
            Assert.Single(
                FindSearchFilterBar().GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == "Clear search filters" &&
                          button.IsEffectivelyVisible);

        public Button FindSearchChipRemoveButton(string chipKey) =>
            Assert.Single(
                FindSearchFilterBar().GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("SearchFilterChipRemove") &&
                          string.Equals(button.CommandParameter as string, chipKey, StringComparison.Ordinal));

        public TextBlock FindWrappedOperationalErrorDetail()
        {
            var stateCard = Assert.Single(
                View.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("MailboxOperationalState") && border.IsEffectivelyVisible);
            return Assert.Single(
                stateCard.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Classes.Contains("MailboxOperationalDetail") &&
                         string.Equals(block.Text, ViewModel.MailLoading.Detail, StringComparison.Ordinal));
        }

        public void ResizeWindow(double width, double height)
        {
            Window.Width = width;
            Window.Height = height;
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Click(Control control)
        {
            Layout();
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window);
            Assert.NotNull(center);
            Window.MouseDown(center.Value, MouseButton.Left);
            Window.MouseUp(center.Value, MouseButton.Left);
            Layout();
        }

        public void PressKey(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Window.KeyPressQwerty(key, modifiers);
            Window.KeyReleaseQwerty(key, modifiers);
            Layout();
        }

        public IInputElement? TabUntilFocused(Control startControl, Control targetControl, int maxTabs = 16)
        {
            Assert.True(startControl.Focus(NavigationMethod.Tab));
            Layout();
            var focusManager = TopLevel.GetTopLevel(View)?.FocusManager;
            Assert.NotNull(focusManager);
            for (var i = 0; i < maxTabs; i++)
            {
                PressKey(PhysicalKey.Tab);
                var focused = focusManager!.GetFocusedElement();
                if (ReferenceEquals(focused, targetControl))
                {
                    return focused;
                }
            }

            return focusManager!.GetFocusedElement();
        }

        public void AssertInsideControl(Control control, Control container)
        {
            var topLeft = control.TranslatePoint(new Point(0, 0), container);
            var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), container);
            Assert.NotNull(topLeft);
            Assert.NotNull(bottomRight);
            Assert.True(topLeft!.Value.X >= -0.5);
            Assert.True(topLeft.Value.Y >= -0.5);
            Assert.True(bottomRight!.Value.X <= container.Bounds.Width + 0.5);
            Assert.True(bottomRight.Value.Y <= container.Bounds.Height + 0.5);
        }

        public void AssertInsideWindow(Control control)
        {
            var topLeft = control.TranslatePoint(new Point(0, 0), Window);
            var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), Window);
            Assert.NotNull(topLeft);
            Assert.NotNull(bottomRight);
            Assert.True(topLeft!.Value.X >= 0);
            Assert.True(topLeft.Value.Y >= 0);
            Assert.True(bottomRight!.Value.X <= Window.Bounds.Width + 0.5);
            Assert.True(bottomRight.Value.Y <= Window.Bounds.Height + 0.5);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                Window.Close();
                await ViewModel.DisposeAsync();
            }
            finally
            {
                await services.DisposeAsync();
                try { Directory.Delete(root, true); }
                catch (IOException) { }
            }
        }
    }
}
