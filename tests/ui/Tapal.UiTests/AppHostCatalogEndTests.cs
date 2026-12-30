// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Localization;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class AppHostCatalogEndTests
{
    private static readonly (ShellSection Section, string Title, string Description)[] OriginalEightNavigationRows =
    [
        (ShellSection.Inbox, "Inbox", "Unified mail surface"),
        (ShellSection.Calendar, "Calendar", "Local agenda, month, events, and reminders"),
        (ShellSection.Chat, "Chat", "Original local peer history and explicit provider sessions"),
        (ShellSection.Journal, "Journal", "Private local notes and original source links"),
        (ShellSection.Clean, "Clean", "Cleaning Assistant workspace"),
        (ShellSection.Providers, "Providers", "IMAP, Gmail, Graph"),
        (ShellSection.Audit, "Activity", "User and helper activity"),
        (ShellSection.Settings, "Settings", "Accounts, mail behavior, privacy")
    ];

    private static readonly (ShellSection Section, string Title, string Description)[] CurrentCatalogNavigationRows =
    [
        (ShellSection.Inbox, "Inbox", "Unified mail surface"),
        (ShellSection.Calendar, "Calendar", "Local agenda, month, events, and reminders"),
        (ShellSection.Chat, "Chat", "Original local peer history and explicit provider sessions"),
        (ShellSection.Tasks, "To-do", "Local tasks, due dates, reminders, and source links."),
        (ShellSection.Journal, "Journal", "Private local notes and original source links"),
        (ShellSection.Clean, "Clean", "Cleaning Assistant workspace"),
        (ShellSection.Providers, "Providers", "IMAP, Gmail, Graph"),
        (ShellSection.Audit, "Activity", "User and helper activity"),
        (ShellSection.Settings, "Settings", "Accounts, mail behavior, privacy")
    ];

    private static readonly (string Id, string LabelKey, ShellSection? Section)[] OriginalSixCommunicationChoices =
    [
        ("mail", "mail.shell.mode.mail.label", ShellSection.Inbox),
        ("calendar", "calendar.workspace.title", ShellSection.Calendar),
        ("chat", "peer-chat.title", ShellSection.Chat),
        ("calls", "mail.shell.mode.calls.unavailable.name", null),
        ("meetings", "mail.shell.mode.meetings.unavailable.name", null),
        ("files", "mail.shell.mode.files.unavailable.name", null)
    ];

    private static readonly (string Id, string LabelKey, ShellSection? Section)[] CurrentCommunicationChoices =
    [
        ("mail", "mail.shell.mode.mail.label", ShellSection.Inbox),
        ("calendar", "calendar.workspace.title", ShellSection.Calendar),
        ("chat", "peer-chat.title", ShellSection.Chat),
        ("tasks", "tasks.workspace.title", ShellSection.Tasks),
        ("journal", "journal.title", ShellSection.Journal),
        ("calls", "mail.shell.mode.calls.unavailable.name", null),
        ("meetings", "mail.shell.mode.meetings.unavailable.name", null),
        ("files", "mail.shell.mode.files.unavailable.name", null)
    ];

    private static readonly (ShellSection Section, string? ExpectedCommunicationId)[] ExpectedCommunicationIdsBySection =
    [
        (ShellSection.Inbox, "mail"),
        (ShellSection.Calendar, "calendar"),
        (ShellSection.Chat, "chat"),
        (ShellSection.Tasks, "tasks"),
        (ShellSection.Journal, "journal"),
        (ShellSection.Clean, null),
        (ShellSection.Providers, null),
        (ShellSection.Audit, null),
        (ShellSection.Settings, null)
    ];

    private static readonly string[] InvalidOrCaseChangedCommunicationIds =
    [
        "",
        "   ",
        "unknown",
        "inbox",
        "clean",
        "providers",
        "audit",
        "settings",
        "contacts",
        "assistant",
        "helpers",
        "commands",
        "shortcuts",
        "Mail",
        "MAIL",
        "Calendar",
        "CALENDAR",
        "Chat",
        "CHAT",
        "Tasks",
        "Journal",
        "Calls",
        "Meetings",
        "Files"
    ];

    private static readonly string[] UnavailableCommunicationIds = ["calls", "meetings", "files"];

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-01: Eight original section/title/description rows retain order and
    /// Inbox default; original service-created row references reach unchanged route owners.
    /// </summary>
    [Fact]
    public async Task End01_Original_eight_section_rows_retain_order_default_and_service_references_reach_unchanged_routes()
    {
        var directService = new ShellNavigationService();
        Assert.Same(directService.Items[0], directService.DefaultItem);
        Assert.Equal(ShellSection.Inbox, directService.DefaultItem.Section);
        Assert.Equal("Inbox", directService.DefaultItem.Title);
        Assert.Equal("Unified mail surface", directService.DefaultItem.Description);

        Assert.Equal(
            CurrentCatalogNavigationRows,
            directService.Items.Select(item => (item.Section, item.Title, item.Description)).ToArray());

        var originalSectionsSet = OriginalEightNavigationRows.Select(row => row.Section).ToHashSet();
        Assert.Equal(
            OriginalEightNavigationRows,
            directService.Items
                .Where(item => originalSectionsSet.Contains(item.Section))
                .Select(item => (item.Section, item.Title, item.Description))
                .ToArray());

        await using var fixture = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: true,
            seedMailbox: true);
        var resolvedService = fixture.Services.GetRequiredService<IShellNavigationService>();
        var viewModel = fixture.ViewModel;

        await fixture.OnPresentationActorAsync(() =>
        {
            Assert.Same(resolvedService.Items, viewModel.NavigationItems);
            Assert.Same(resolvedService.DefaultItem, viewModel.SelectedNavigationItem);
            Assert.Equal(
                CurrentCatalogNavigationRows,
                viewModel.NavigationItems.Select(item => (item.Section, item.Title, item.Description)).ToArray());
        });

        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenCalendarCompanionCommand, ShellSection.Calendar, resolvedService.Items,
            () => viewModel.IsCalendarSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenPeerChatWorkspaceCommand, ShellSection.Chat, resolvedService.Items,
            () => viewModel.IsPeerChatSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenTasksCompanionCommand, ShellSection.Tasks, resolvedService.Items,
            () => viewModel.IsTasksSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenJournalWorkspaceCommand, ShellSection.Journal, resolvedService.Items,
            () => viewModel.IsJournalSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenCleaningWorkspaceCommand, ShellSection.Clean, resolvedService.Items,
            () => viewModel.IsCleanSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenProvidersWorkspaceCommand, ShellSection.Providers, resolvedService.Items,
            () => viewModel.IsProvidersSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenAuditWorkspaceCommand, ShellSection.Audit, resolvedService.Items,
            () => viewModel.IsAuditSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenSettingsWorkspaceCommand, ShellSection.Settings, resolvedService.Items,
            () => viewModel.IsSettingsSection);
        await AssertRouteExecutesAndMatchesItemAsync(
            fixture, viewModel.OpenMailWorkspaceCommand, ShellSection.Inbox, resolvedService.Items,
            () => viewModel.IsInboxSection);
    }

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-02: Six communication IDs/localized keys retain order;
    /// unavailable Calls/Meetings/Files remain disabled.
    /// </summary>
    [Fact]
    public void End02_Communication_ids_and_localized_keys_retain_order_and_unavailable_routes_stay_disabled()
    {
        var modules = ShellModuleCatalog.CommunicationModules;
        Assert.Equal(
            CurrentCommunicationChoices,
            modules.Select(module => (module.Id, module.CommunicationLabelKey!, module.Section)).ToArray());

        var originalIds = OriginalSixCommunicationChoices.Select(choice => choice.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(
            OriginalSixCommunicationChoices,
            modules
                .Where(module => originalIds.Contains(module.Id))
                .Select(module => (module.Id, module.CommunicationLabelKey!, module.Section))
                .ToArray());

        var localization = TapalLocalizationResources.Create(null, AppearancePreferenceReadState.Current);
        var projectedItems = modules.Select(module =>
            new NavigationItem(module.Id, localization[module.CommunicationLabelKey!].Text)
            {
                IsEnabled = module.Section is ShellSection.Inbox or ShellSection.Calendar or ShellSection.Chat
                    or ShellSection.Tasks or ShellSection.Journal
            }).ToArray();

        Assert.Equal(CurrentCommunicationChoices.Length, projectedItems.Length);
        foreach (var unavailableId in UnavailableCommunicationIds)
        {
            var descriptor = ShellModuleCatalog.FindCommunicationModule(unavailableId);
            Assert.NotNull(descriptor);
            Assert.Null(descriptor!.Section);

            var projected = Assert.Single(projectedItems, item => item.Id == unavailableId);
            Assert.False(projected.IsEnabled);
            Assert.Equal(localization[descriptor.CommunicationLabelKey!].Text, projected.Label);
            Assert.Contains("currently unavailable", projected.Label, StringComparison.Ordinal);
        }

        var railFiles = Assert.Single(RightRailModuleCatalog.All, item => item.Kind == RightRailModuleKind.Files);
        Assert.Equal("files", railFiles.Id);
        Assert.Equal("rail-open-files", railFiles.NativeActionId);
        Assert.False(railFiles.IsLockedCore);
        Assert.Equal(14, RightRailModuleCatalog.All.Count);

        var mainWindowSource = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml.cs");
        Assert.Contains("ShellModuleCatalog.CommunicationModules.Select(module =>", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("_ => false", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("_ => null", mainWindowSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-03: Mail/Chat/Calendar activation uses original commands and
    /// actor/attachment/presentation/feature eligibility.
    /// </summary>
    [Fact]
    public async Task End03_Mail_chat_calendar_activation_uses_original_commands_and_eligibility_gates()
    {
        // Pre-startup and onboarding gates refuse premature Calendar/Chat/Tasks/Journal routes.
        await using (var preStartup = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: true,
            initializeViewModel: false,
            skipOnboarding: false))
        {
            await preStartup.OnPresentationActorAsync(() =>
            {
                Assert.False(preStartup.ViewModel.IsStartupComplete);
                Assert.True(preStartup.ViewModel.IsFirstRunOnboardingActive);
                Assert.False(preStartup.ViewModel.CanOpenCalendarWorkspace);
                Assert.False(preStartup.ViewModel.CanOpenPeerChatWorkspace);
                Assert.False(preStartup.ViewModel.CanOpenTasksWorkspace);
                Assert.False(preStartup.ViewModel.CanOpenJournalWorkspace);
                preStartup.ViewModel.OpenCalendarCompanionCommand.Execute(null);
                Assert.False(preStartup.ViewModel.IsCalendarWorkspaceVisible);
                Assert.Equal(ShellSection.Inbox, preStartup.ViewModel.SelectedNavigationItem.Section);
                Assert.False(preStartup.ViewModel.OpenPeerChatWorkspaceCommand.CanExecute(null));
                Assert.False(preStartup.ViewModel.OpenTasksCompanionCommand.CanExecute(null));
                Assert.False(preStartup.ViewModel.OpenJournalWorkspaceCommand.CanExecute(null));
            });

            await preStartup.InitializeViewModelAsync();

            await preStartup.OnPresentationActorAsync(() =>
            {
                Assert.True(preStartup.ViewModel.IsStartupComplete);
                Assert.True(preStartup.ViewModel.IsFirstRunOnboardingActive);
                Assert.False(preStartup.ViewModel.CanOpenCalendarWorkspace);
                Assert.False(preStartup.ViewModel.CanOpenPeerChatWorkspace);
                Assert.False(preStartup.ViewModel.CanOpenTasksWorkspace);
                Assert.False(preStartup.ViewModel.CanOpenJournalWorkspace);
            });

            await preStartup.SkipOnboardingAsync();

            await preStartup.OnPresentationActorAsync(() =>
            {
                Assert.True(preStartup.ViewModel.IsMailWorkspaceVisible);
                Assert.False(preStartup.ViewModel.IsFirstRunOnboardingActive);
                Assert.True(preStartup.ViewModel.OpenMailWorkspaceCommand.CanExecute(null));
                Assert.True(preStartup.ViewModel.CanOpenCalendarWorkspace);
                Assert.True(preStartup.ViewModel.OpenCalendarCompanionCommand.CanExecute(null));
                Assert.True(preStartup.ViewModel.CanOpenPeerChatWorkspace);
                Assert.True(preStartup.ViewModel.OpenPeerChatWorkspaceCommand.CanExecute(null));
                Assert.True(preStartup.ViewModel.CanOpenTasksWorkspace);
                Assert.True(preStartup.ViewModel.OpenTasksCompanionCommand.CanExecute(null));
                Assert.True(preStartup.ViewModel.CanOpenJournalWorkspace);
                Assert.True(preStartup.ViewModel.OpenJournalWorkspaceCommand.CanExecute(null));
            });

            var offThread = await Task.Run(() => (
                preStartup.ViewModel.CanOpenPeerChatWorkspace,
                preStartup.ViewModel.CanOpenJournalWorkspace));
            Assert.False(offThread.CanOpenPeerChatWorkspace);
            Assert.False(offThread.CanOpenJournalWorkspace);
        }

        // Headless actor binding refuses live-only Chat/Journal routes while retaining Mail/Calendar/Tasks.
        await using (var headless = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: false,
            bindHeadlessPresentation: true))
        {
            await headless.OnPresentationActorAsync(() =>
            {
                Assert.True(headless.ViewModel.OpenMailWorkspaceCommand.CanExecute(null));
                Assert.True(headless.ViewModel.CanOpenCalendarWorkspace);
                Assert.True(headless.ViewModel.CanOpenTasksWorkspace);
                Assert.False(headless.ViewModel.CanOpenPeerChatWorkspace);
                Assert.False(headless.ViewModel.OpenPeerChatWorkspaceCommand.CanExecute(null));
                Assert.False(headless.ViewModel.CanOpenJournalWorkspace);
                Assert.False(headless.ViewModel.OpenJournalWorkspaceCommand.CanExecute(null));
            });
        }

        // Feature extent gates disallow Calendar/Chat/Tasks/Journal under MailReceivePreview.
        await using (var receivePreview = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: true,
            applicationExtent: TapalApplicationExtent.MailReceivePreview))
        {
            await receivePreview.OnPresentationActorAsync(() =>
            {
                Assert.True(receivePreview.ViewModel.OpenMailWorkspaceCommand.CanExecute(null));
                Assert.False(receivePreview.ViewModel.CanOpenCalendarWorkspace);
                Assert.False(receivePreview.ViewModel.CanOpenPeerChatWorkspace);
                Assert.False(receivePreview.ViewModel.CanOpenTasksWorkspace);
                Assert.False(receivePreview.ViewModel.CanOpenJournalWorkspace);
            });
        }

        // Feature extent TaskJournalPreview admits Tasks/Journal while blocking PersonalInformation (Calendar/Chat).
        await using (var taskJournalPreview = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: true,
            applicationExtent: TapalApplicationExtent.TaskJournalPreview))
        {
            await taskJournalPreview.OnPresentationActorAsync(() =>
            {
                Assert.True(taskJournalPreview.ViewModel.OpenMailWorkspaceCommand.CanExecute(null));
                Assert.False(taskJournalPreview.ViewModel.CanOpenCalendarWorkspace);
                Assert.False(taskJournalPreview.ViewModel.CanOpenPeerChatWorkspace);
                Assert.True(taskJournalPreview.ViewModel.CanOpenTasksWorkspace);
                Assert.True(taskJournalPreview.ViewModel.CanOpenJournalWorkspace);
            });
        }

        var mainWindowSource = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml.cs");
        Assert.Contains("ShellSection.Inbox => owner.OpenMailWorkspaceCommand,", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains(
            "ShellSection.Calendar when owner.CanOpenCalendarWorkspace => owner.OpenCalendarCompanionCommand,",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "ShellSection.Chat when owner.CanOpenPeerChatWorkspace => owner.OpenPeerChatWorkspaceCommand,",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "ShellSection.Tasks when owner.CanOpenTasksWorkspace => owner.OpenTasksCompanionCommand,",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "ShellSection.Journal when owner.CanOpenJournalWorkspace => owner.OpenJournalWorkspaceCommand,",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains("if (!TryRoute(parameter, out var section, out var command, out var input) ||", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("!IsSettledPresentation()) return;", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("command.Execute(null);", mainWindowSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-04: Null/unknown/case-changed/unavailable IDs execute no route;
    /// an opaque ID grants no feature authority.
    /// </summary>
    [Fact]
    public async Task End04_Null_unknown_case_changed_and_unavailable_ids_execute_no_route_and_opaque_ids_grant_no_authority()
    {
        Assert.Null(ShellModuleCatalog.FindCommunicationModule(null!));
        foreach (var invalidId in InvalidOrCaseChangedCommunicationIds)
        {
            Assert.Null(ShellModuleCatalog.FindCommunicationModule(invalidId));
        }

        foreach (var unavailableId in UnavailableCommunicationIds)
        {
            var descriptor = ShellModuleCatalog.FindCommunicationModule(unavailableId);
            Assert.NotNull(descriptor);
            Assert.Null(descriptor!.Section);
        }

        var opaqueItem = new NavigationItem("opaque-unregistered", "Opaque");
        Assert.Null(ShellModuleCatalog.FindCommunicationModule(opaqueItem.Id));

        await using var previewFixture = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: true,
            applicationExtent: TapalApplicationExtent.MailReceivePreview);
        var viewModel = previewFixture.ViewModel;

        await previewFixture.OnPresentationActorAsync(() =>
        {
            var calendarItem = viewModel.NavigationItems.First(item => item.Section == ShellSection.Calendar);
            var chatItem = viewModel.NavigationItems.First(item => item.Section == ShellSection.Chat);

            viewModel.SelectedNavigationItem = calendarItem;
            Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
            Assert.False(viewModel.IsCalendarWorkspaceVisible);

            viewModel.SelectedNavigationItem = chatItem;
            Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
            Assert.False(viewModel.IsPeerChatWorkspaceVisible);
        });

        var mainWindowSource = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml.cs");
        Assert.Contains(
            "if (parameter is not string id || ShellModuleCatalog.FindCommunicationModule(id)?.Section is not { } route ||",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains("!OwnsHost()) return false;", mainWindowSource, StringComparison.Ordinal);

        var shellNavigationSource = ReadAppSource("src", "Tapal.UI", "Shell", "ShellNavigationService.cs");
        Assert.Contains("string.Equals(module.Id, id, StringComparison.Ordinal)", shellNavigationSource, StringComparison.Ordinal);
        Assert.Contains("an ID never grants route or feature authority", shellNavigationSource, StringComparison.Ordinal);

        var navigationBarSource = ReadFrameworkSource("src", "Innvt.Framework.Avalonia", "Controls", "NavigationBar.cs");
        Assert.Contains("if (!ReferenceEquals(candidate.Item.Id, id)) continue;", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("CanActivate(entry, command, expected)", navigationBarSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-05: Detached/replaced/retired host presentations reject captured commands.
    /// </summary>
    [Fact]
    public async Task End05_Detached_replaced_and_retired_host_presentations_reject_captured_commands()
    {
        await using var fixture = await HostCatalogFixture.CreateAsync(bindLivePresentation: true);
        var viewModel = fixture.ViewModel;

        await fixture.OnPresentationActorAsync(() =>
        {
            Assert.True(viewModel.CanOpenCalendarWorkspace);
            Assert.True(viewModel.CanOpenPeerChatWorkspace);
            Assert.True(viewModel.CanOpenTasksWorkspace);
            Assert.True(viewModel.CanOpenJournalWorkspace);
        });

        await fixture.DisposeAsync();

        await TestLiveUiDispatcher.InvokeAsync(() =>
        {
            Assert.False(viewModel.CanOpenCalendarWorkspace);
            Assert.False(viewModel.CanOpenPeerChatWorkspace);
            Assert.False(viewModel.CanOpenTasksWorkspace);
            Assert.False(viewModel.CanOpenJournalWorkspace);

            Assert.False(viewModel.OpenPeerChatWorkspaceCommand.CanExecute(null));
            Assert.False(viewModel.OpenTasksCompanionCommand.CanExecute(null));
            Assert.False(viewModel.OpenJournalWorkspaceCommand.CanExecute(null));

            viewModel.OpenCalendarCompanionCommand.Execute(null);
            viewModel.OpenPeerChatWorkspaceCommand.Execute(null);
            viewModel.OpenTasksCompanionCommand.Execute(null);
            viewModel.OpenJournalWorkspaceCommand.Execute(null);
            Assert.False(viewModel.IsCalendarWorkspaceVisible);
            Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
            return Task.CompletedTask;
        });

        var mainWindowSource = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml.cs");
        Assert.Contains("host.isAttached && !host.nativeLanguageHostClosing", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("host.startupAttachmentGeneration == attachment", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("host.mailPresentationGeneration == presentationGeneration", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(host.DataContext, owner)", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(host.responsiveMailWorkspaceRoot, shell.PrimaryContent)", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(shell.Navigation, navigation) && ReferenceEquals(navigation.ActivateCommand, this)", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("shell.IsLayoutCurrent && !shell.IsCleanupHeld", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("navigation.IsPresentationCurrent && !navigation.IsCleanupHeld", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("private void RetireMailPrimaryObservation()", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("mailPresentationGeneration++;", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("cleanup.Attempt(() => navigation.ActivateCommand = null);", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("if (!ReferenceEquals(navigation.ActivateCommand, command)) return;", mainWindowSource, StringComparison.Ordinal);

        var navigationBarSource = ReadFrameworkSource("src", "Innvt.Framework.Avalonia", "Controls", "NavigationBar.cs");
        Assert.Contains("protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("retiringEntries = entries;", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("entries = [];", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("ClosePresentation(cleanup, stopObservers: true, clearIcons: true);", navigationBarSource, StringComparison.Ordinal);

        var adaptiveShellSource = ReadFrameworkSource("src", "Innvt.Framework.Avalonia", "Controls", "AdaptiveShell.cs");
        Assert.Contains("protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)", adaptiveShellSource, StringComparison.Ordinal);
        Assert.Contains("CloseActions(cleanup, clearCommands: true);", adaptiveShellSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-06: Chat/Calendar selected IDs and other-section mail fallback
    /// agree in both cached and rebuilt branches.
    /// </summary>
    [Fact]
    public async Task End06_Chat_calendar_and_other_section_selected_ids_agree_across_cached_and_rebuilt_branches()
    {
        foreach (var (section, expectedId) in ExpectedCommunicationIdsBySection)
        {
            Assert.Equal(expectedId, ShellModuleCatalog.CommunicationIdForSection(section));
        }

        Assert.Equal(
            Enum.GetValues<ShellSection>().OrderBy(section => section).ToArray(),
            ExpectedCommunicationIdsBySection.Select(entry => entry.Section).OrderBy(section => section).ToArray());

        await using var fixture = await HostCatalogFixture.CreateAsync(
            bindLivePresentation: true,
            seedMailbox: true);
        var viewModel = fixture.ViewModel;

        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenMailWorkspaceCommand, ShellSection.Inbox, "mail");
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenCalendarCompanionCommand, ShellSection.Calendar, "calendar");
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenPeerChatWorkspaceCommand, ShellSection.Chat, "chat");
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenTasksCompanionCommand, ShellSection.Tasks, "tasks");
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenJournalWorkspaceCommand, ShellSection.Journal, "journal");
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenCleaningWorkspaceCommand, ShellSection.Clean, null);
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenProvidersWorkspaceCommand, ShellSection.Providers, null);
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenAuditWorkspaceCommand, ShellSection.Audit, null);
        await AssertSectionCommunicationIdAsync(fixture, viewModel.OpenSettingsWorkspaceCommand, ShellSection.Settings, null);

        var mainWindowSource = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml.cs");
        Assert.Contains(
            "var retainedSelectedId = ShellModuleCatalog.CommunicationIdForSection(owner.SelectedNavigationItem.Section);",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains("navigation.SelectedId = retainedSelectedId;", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains(
            "var selected = ShellModuleCatalog.CommunicationIdForSection(owner.SelectedNavigationItem.Section);",
            mainWindowSource,
            StringComparison.Ordinal);
        Assert.Contains("navigation.SelectedId = selected;", mainWindowSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// TAPAL-APP-HOST-CATALOG-END-07: Localization refresh and unchanged common
    /// keyboard/focus/accessibility/disabled owners retain original presentation.
    /// </summary>
    [Fact]
    public async Task End07_Localization_refresh_and_common_keyboard_focus_accessibility_disabled_owners_retain_presentation()
    {
        await using var fixture = await HostCatalogFixture.CreateAsync(bindLivePresentation: true);
        var viewModel = fixture.ViewModel;
        var preferenceService = fixture.Services.GetRequiredService<AppearancePreferenceService>();
        var localizationNotifications = new List<TapalShellLocalizationState>();

        void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainWindowViewModel.ShellLocalization))
            {
                localizationNotifications.Add(viewModel.ShellLocalization);
            }
        }

        try
        {
            await fixture.OnPresentationActorAsync(() =>
            {
                viewModel.PropertyChanged += OnPropertyChanged;
                var initial = viewModel.ShellLocalization;
                Assert.Equal(TapalLocalizationResources.ApplicationNamespaceId, initial.ApplicationNamespaceId);
                Assert.True(initial.UsesSystem);
                Assert.Equal("Navigation", initial.Common["navigation-region"].Value.Text);
                Assert.Equal("Current item", initial.Common["current-item"].Value.Text);
                foreach (var choice in CurrentCommunicationChoices)
                {
                    Assert.False(string.IsNullOrWhiteSpace(initial[choice.LabelKey].Text));
                }
                Assert.True(viewModel.CanChangeInterfaceLanguage);

                Assert.True(viewModel.UseEnglishInterfaceLanguageCommand.CanExecute(null));
                viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                Assert.Single(localizationNotifications);
                Assert.NotSame(initial, viewModel.ShellLocalization);
                Assert.True(viewModel.ShellLocalization.UsesEnglish);
                Assert.Equal("Mail", viewModel.ShellLocalization["mail.shell.mode.mail.label"].Text);
                Assert.Equal("Calendar", viewModel.ShellLocalization["calendar.workspace.title"].Text);
                Assert.Equal("Chat", viewModel.ShellLocalization["peer-chat.title"].Text);
                Assert.Equal("Calls, currently unavailable", viewModel.ShellLocalization["mail.shell.mode.calls.unavailable.name"].Text);
                Assert.Equal("Meetings, currently unavailable", viewModel.ShellLocalization["mail.shell.mode.meetings.unavailable.name"].Text);
                Assert.Equal("Files, currently unavailable", viewModel.ShellLocalization["mail.shell.mode.files.unavailable.name"].Text);
            });

            await fixture.WaitUntilAsync(async () =>
                (await preferenceService.LoadAsync(CancellationToken.None)).UiLanguageTag == "en");

            await fixture.OnPresentationActorAsync(() =>
            {
                var englishState = viewModel.ShellLocalization;
                Assert.True(viewModel.UseSystemInterfaceLanguageCommand.CanExecute(null));
                viewModel.UseSystemInterfaceLanguageCommand.Execute(null);
                Assert.Equal(2, localizationNotifications.Count);
                Assert.NotSame(englishState, viewModel.ShellLocalization);
                Assert.True(viewModel.ShellLocalization.UsesSystem);
                Assert.Equal("Navigation", viewModel.ShellLocalization.Common["navigation-region"].Value.Text);
                Assert.Equal("Current item", viewModel.ShellLocalization.Common["current-item"].Value.Text);
            });

            await fixture.WaitUntilAsync(async () =>
                (await preferenceService.LoadAsync(CancellationToken.None)).UiLanguageTag is null);
        }
        finally
        {
            await fixture.OnPresentationActorAsync(() => viewModel.PropertyChanged -= OnPropertyChanged);
        }

        var mainWindowXaml = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml");
        Assert.Contains("Name=\"SpatialShell\"", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("ActiveNavId=\"{Binding ActiveSpatialNavId, Mode=OneWay}\"", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("PrimaryNavItems=\"{Binding SpatialPrimaryNavItems}\"", mainWindowXaml, StringComparison.Ordinal);

        var mainWindowSource = ReadAppSource("src", "Tapal.UI", "Views", "MainWindow.axaml.cs");
        Assert.Contains("args.PropertyName == nameof(MainWindowViewModel.ShellLocalization)) QueueMailPrimaryRefresh();", mainWindowSource, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(communicationNavigationLocalization, localization)", mainWindowSource, StringComparison.Ordinal);

        var navigationBarSource = ReadFrameworkSource("src", "Innvt.Framework.Avalonia", "Controls", "NavigationBar.cs");
        Assert.Contains("protected override void OnKeyDown(KeyEventArgs e)", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("Focus never activates or changes selection.", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("private void RestoreFocus(FocusAnchor? anchor, object expected)", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("AutomationControlType.Group", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetItemStatus(entry.Button, current ? CurrentItemText : string.Empty);", navigationBarSource, StringComparison.Ordinal);
        Assert.Contains("entry.Button.IsEnabled = enabled;", navigationBarSource, StringComparison.Ordinal);

        var themeXaml = ReadAppSource("src", "Tapal.UI", "Styles", "TapalTheme.axaml");
        Assert.Contains("<Style Selector=\"Grid.AppRoot .TapalCommunicationShell controls|NavigationBar\">", themeXaml, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Grid.AppRoot.DarkTheme .TapalCommunicationShell controls|NavigationBar\">", themeXaml, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Grid.AppRoot.HighContrast .TapalCommunicationShell controls|NavigationBar\">", themeXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"DisabledForeground\"", themeXaml, StringComparison.Ordinal);
    }

    private static async Task AssertRouteExecutesAndMatchesItemAsync(
        HostCatalogFixture fixture,
        ICommand command,
        ShellSection expectedSection,
        IReadOnlyList<ShellNavigationItem> serviceItems,
        Func<bool> sectionFlag)
    {
        var expectedItem = serviceItems.Single(item => item.Section == expectedSection);
        await fixture.OnPresentationActorAsync(() =>
        {
            Assert.True(command.CanExecute(null));
            command.Execute(null);
            Assert.Same(expectedItem, fixture.ViewModel.SelectedNavigationItem);
            Assert.True(sectionFlag());
        });

        await WaitForRouteSettlementAsync(fixture, expectedSection);
    }

    private static async Task AssertSectionCommunicationIdAsync(
        HostCatalogFixture fixture,
        ICommand command,
        ShellSection expectedSection,
        string? expectedCommunicationId)
    {
        await fixture.OnPresentationActorAsync(() =>
        {
            Assert.True(command.CanExecute(null));
            command.Execute(null);
            Assert.Equal(expectedSection, fixture.ViewModel.SelectedNavigationItem.Section);
            Assert.Equal(
                expectedCommunicationId,
                ShellModuleCatalog.CommunicationIdForSection(fixture.ViewModel.SelectedNavigationItem.Section));
        });

        await WaitForRouteSettlementAsync(fixture, expectedSection);
    }

    private static async Task WaitForRouteSettlementAsync(HostCatalogFixture fixture, ShellSection section)
    {
        switch (section)
        {
            case ShellSection.Calendar:
                await fixture.WaitUntilOnActorAsync(() => !fixture.ViewModel.CalendarLoading.IsLoading);
                break;
            case ShellSection.Chat:
                await fixture.WaitUntilOnActorAsync(() => !fixture.ViewModel.PeerChat.IsBusy);
                break;
            case ShellSection.Tasks:
                await fixture.ViewModel.WaitForCompanionLoadAsync().WaitAsync(TimeSpan.FromSeconds(10));
                break;
            case ShellSection.Journal:
                await fixture.WaitUntilOnActorAsync(() => !fixture.ViewModel.Journal.IsBusy);
                break;
            case ShellSection.Clean:
                await fixture.WaitUntilOnActorAsync(() => !fixture.ViewModel.CleaningLoading.IsLoading);
                break;
        }
    }

    private static string ReadAppSource(params string[] segments) =>
        ReadSourceFromRoot(RepositoryRoot(), segments);

    private static string ReadFrameworkSource(params string[] segments) =>
        ReadSourceFromRoot(FrameworkRoot(), segments);

    private static string ReadSourceFromRoot(string root, string[] segments) =>
        File.ReadAllText(CombineSegments(root, segments));

    private static string CombineSegments(string root, params string[] segments)
    {
        var path = root;
        foreach (var segment in segments)
        {
            path = Path.Combine(path, segment);
        }

        return path;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    private static string FrameworkRoot()
    {
        var appRoot = RepositoryRoot();
        var configured = Environment.GetEnvironmentVariable("InnvtFrameworkRoot");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(Path.IsPathRooted(configured)
                ? configured
                : Path.GetFullPath(Path.Combine(appRoot, configured)));
        }

        candidates.Add(Path.GetFullPath(CombineSegments(appRoot, "..", "Dependencies", "InnvtFramework")));
        candidates.Add(Path.GetFullPath(CombineSegments(appRoot, "..", "..", "Dependencies", "InnvtFramework")));
        candidates.Add(Path.GetFullPath(CombineSegments(appRoot, "..", "..", "..", "Framework")));

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Could not locate Innvt Framework root.");
    }

    private sealed class HostCatalogFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly bool livePresentationBound;
        private readonly StatusPresentationHeadlessActor? presentationHost;
        private int disposed;

        private HostCatalogFixture(
            string rootDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            bool livePresentationBound,
            StatusPresentationHeadlessActor? presentationHost)
        {
            this.rootDirectory = rootDirectory;
            Services = services;
            ViewModel = viewModel;
            this.livePresentationBound = livePresentationBound;
            this.presentationHost = presentationHost;
        }

        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }

        public static async Task<HostCatalogFixture> CreateAsync(
            bool bindLivePresentation = false,
            bool bindHeadlessPresentation = false,
            TapalApplicationExtent? applicationExtent = null,
            bool initializeViewModel = true,
            bool skipOnboarding = true,
            bool seedMailbox = false)
        {
            if (bindLivePresentation && bindHeadlessPresentation)
            {
                throw new ArgumentException("Live and headless presentation actors are mutually exclusive.");
            }

            var root = CreateCanonicalTempDirectory("tapal-host-catalog-end-").FullName;
            StatusPresentationHeadlessActor? host = null;
            ServiceProvider? services = null;
            MainWindowViewModel? viewModel = null;

            try
            {
                if (bindLivePresentation)
                {
                    TestLiveUiDispatcher.EnsureInitialized();
                    services = await TestLiveUiDispatcher.InvokeAsync(() =>
                        AppCompositionRoot.Build(
                            root,
                            prefersReducedMotion: false,
                            prefersDarkTheme: false,
                            liveUiPresentationActor: true,
                            applicationExtent: applicationExtent));
                }
                else
                {
                    host = bindHeadlessPresentation ? new StatusPresentationHeadlessActor() : null;
                    services = AppCompositionRoot.Build(
                        root,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        headlessPresentationActor: host?.Binding,
                        mcpPresentationHost: host,
                        applicationExtent: applicationExtent);
                }

                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);
                if (seedMailbox)
                {
                    await SeedAccountAsync(store);
                }

                if (bindHeadlessPresentation && skipOnboarding)
                {
                    await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                        new PersistedOnboardingState(
                            OnboardingStateStore.CurrentSchemaVersion,
                            "completed",
                            [],
                            [],
                            DateTimeOffset.UtcNow,
                            PersistedPrivacyChoices.Defaults),
                        CancellationToken.None);
                }

                viewModel = bindLivePresentation
                    ? await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>())
                    : host is null
                        ? services.GetRequiredService<MainWindowViewModel>()
                        : await OnHeadlessActorAsync(host, () => services.GetRequiredService<MainWindowViewModel>());

                var fixture = new HostCatalogFixture(root, services, viewModel, bindLivePresentation, host);
                if (initializeViewModel)
                {
                    await fixture.InitializeViewModelAsync();
                    if (skipOnboarding)
                    {
                        await fixture.SkipOnboardingAsync();
                    }
                }

                return fixture;
            }
            catch
            {
                if (viewModel is not null)
                {
                    if (bindLivePresentation)
                    {
                        await TestLiveUiDispatcher.InvokeAsync(() => viewModel.DisposeAsync().AsTask());
                    }
                    else if (host is null)
                    {
                        await viewModel.DisposeAsync();
                    }
                    else
                    {
                        var disposeTask = await OnHeadlessActorAsync(host, viewModel.DisposeAsync);
                        await disposeTask;
                    }
                }

                if (services is not null)
                {
                    await services.DisposeAsync();
                }

                if (host is not null)
                {
                    await host.CloseAdmission();
                }

                DeleteTempRoot(root);
                throw;
            }
        }

        public async Task InitializeViewModelAsync()
        {
            if (livePresentationBound)
            {
                await TestLiveUiDispatcher.InvokeAsync(ViewModel.InitializeAsync);
                return;
            }

            if (presentationHost is null)
            {
                await ViewModel.InitializeAsync();
                return;
            }

            var initTask = await OnHeadlessActorAsync(presentationHost, ViewModel.InitializeAsync);
            await initTask;
        }

        public async Task SkipOnboardingAsync()
        {
            if (await OnPresentationActorAsync(() => !ViewModel.IsFirstRunOnboardingActive))
            {
                return;
            }

            await ExecuteOnPresentationActorAsync(() => ViewModel.SkipOnboardingCommand);
        }

        public Task<T> OnPresentationActorAsync<T>(Func<T> action) =>
            livePresentationBound
                ? TestLiveUiDispatcher.InvokeAsync(action)
                : presentationHost is not null
                    ? OnHeadlessActorAsync(presentationHost, action)
                    : Task.FromResult(action());

        public Task OnPresentationActorAsync(Action action) =>
            OnPresentationActorAsync(() =>
            {
                action();
                return true;
            });

        public async Task ExecuteOnPresentationActorAsync(Func<IAsyncRelayCommand> commandFactory)
        {
            var executionTask = await OnPresentationActorAsync(() => commandFactory().ExecuteAsync(null));
            await executionTask;
        }

        public async Task WaitUntilOnActorAsync(Func<bool> condition, int timeoutSeconds = 10)
        {
            var timer = Stopwatch.StartNew();
            while (!await OnPresentationActorAsync(condition))
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(timeoutSeconds))
                {
                    throw new TimeoutException($"Presentation actor condition did not settle within {timeoutSeconds}s.");
                }

                await Task.Delay(25);
            }
        }

        public async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutSeconds = 10)
        {
            var timer = Stopwatch.StartNew();
            while (!await condition())
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(timeoutSeconds))
                {
                    throw new TimeoutException($"Async condition did not settle within {timeoutSeconds}s.");
                }

                await Task.Delay(25);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            if (livePresentationBound)
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            else if (presentationHost is null)
            {
                await ViewModel.DisposeAsync();
            }
            else
            {
                var disposeTask = await OnHeadlessActorAsync(presentationHost, ViewModel.DisposeAsync);
                await disposeTask;
            }

            await Services.DisposeAsync();
            if (presentationHost is not null)
            {
                await presentationHost.CloseAdmission();
            }

            DeleteTempRoot(rootDirectory);
        }

        private static async Task<T> OnHeadlessActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try
                {
                    tcs.SetResult(action());
                }
                catch (Exception error)
                {
                    tcs.SetException(error);
                }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                throw new InvalidOperationException("Headless presentation actor refused turn.");
            }

            var outcome = await submission.Receipt.Settlement;
            if (outcome != StatusActorTurnOutcome.Completed)
            {
                throw new InvalidOperationException("Headless presentation actor turn did not complete.");
            }

            return await tcs.Task;
        }

        private static async Task SeedAccountAsync(ILocalMailStore store)
        {
            const string accountId = "host-catalog-work";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Catalog Work", "catalog@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("host-catalog-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
        }

        private static DirectoryInfo CreateCanonicalTempDirectory(string prefix)
        {
            var directory = Directory.CreateTempSubdirectory(prefix);
            if (!OperatingSystem.IsMacOS())
            {
                return directory;
            }

            var fullPath = directory.FullName;
            if (fullPath.StartsWith("/var/", StringComparison.Ordinal) ||
                fullPath.StartsWith("/tmp/", StringComparison.Ordinal))
            {
                return new DirectoryInfo("/private" + fullPath);
            }

            return directory;
        }

        private static void DeleteTempRoot(string root)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(50);
                }
                catch (UnauthorizedAccessException) when (attempt < 3)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
