// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System.Collections.Specialized;
using System.Globalization;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Avalonia.Controls;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool isSyncingSpatialShell;

    public AvaloniaList<SpatialNavItem> SpatialPrimaryNavItems { get; } = [];

    public AvaloniaList<SpatialCollectionItem> SpatialCollectionItems { get; } = [];

    [ObservableProperty]
    private string activeSpatialNavId = "inbox";

    [ObservableProperty]
    private string activeSpatialSectionTitle = "Inbox";

    [ObservableProperty]
    private bool isSpatialBriefPanelVisible;

    [ObservableProperty]
    private bool isProfileSwitcherPopoverOpen;

    public string SpatialQuickReplyPlaceholder =>
        HasVisibleSelectedMessage && !string.IsNullOrWhiteSpace(VisibleSelectedMessageDetail.FromDisplay)
            ? $"Quick reply to {ExtractQuickReplyRecipientName(VisibleSelectedMessageDetail.FromDisplay)}…"
            : "Quick reply…";

    internal void InitializeSpatialShell()
    {
        historicalAccountNodes.CollectionChanged += OnSpatialShellSourceCollectionChanged;
        folderRows.CollectionChanged += OnSpatialShellSourceCollectionChanged;
        SyncSpatialShellItems();
    }

    internal void DetachSpatialShellSubscriptions()
    {
        historicalAccountNodes.CollectionChanged -= OnSpatialShellSourceCollectionChanged;
        folderRows.CollectionChanged -= OnSpatialShellSourceCollectionChanged;
    }

    private void OnSpatialShellSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!disposed)
        {
            SyncSpatialShellItems();
        }
    }

    partial void OnIsSpatialBriefPanelVisibleChanged(bool value) => SyncSpatialShellItems();

    [RelayCommand]
    private void ToggleProfileSwitcherPopover() =>
        IsProfileSwitcherPopoverOpen = !IsProfileSwitcherPopoverOpen;

    [RelayCommand]
    private void CloseProfileSwitcherPopover() =>
        IsProfileSwitcherPopoverOpen = false;

    internal void ActivateSpatialNav(string? navId)
    {
        switch (navId)
        {
            case "inbox":
                IsSpatialBriefPanelVisible = false;
                OpenMailWorkspace();
                var inboxFolder = Folders.FirstOrDefault(folder =>
                    folder.Kind == WellKnownFolder.Inbox && !folder.IsAllMailAggregate);
                if (inboxFolder is not null)
                {
                    SelectFolderFilterCommand.Execute(inboxFolder);
                }

                break;

            case "brief":
                OpenMailWorkspace();
                IsSpatialBriefPanelVisible = !IsSpatialBriefPanelVisible;
                if (IsSpatialBriefPanelVisible && !IsDailyBriefExpanded)
                {
                    IsDailyBriefExpanded = true;
                }

                StatusText = IsSpatialBriefPanelVisible ? "Today's Brief opened" : "Today's Brief hidden";
                break;

            case "clean":
                IsSpatialBriefPanelVisible = false;
                OpenCleaningWorkspace();
                break;

            case "sent":
                IsSpatialBriefPanelVisible = false;
                OpenMailWorkspace();
                var sentOrDrafts = Folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Sent) ??
                                   Folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Drafts);
                if (sentOrDrafts is not null)
                {
                    SelectFolderFilterCommand.Execute(sentOrDrafts);
                }

                break;
        }

        SyncSpatialShellItems();
    }

    internal void ActivateSpatialCollection(string? collectionId)
    {
        if (string.IsNullOrWhiteSpace(collectionId))
        {
            return;
        }

        IsSpatialBriefPanelVisible = false;

        if (collectionId.StartsWith("acct:", StringComparison.Ordinal))
        {
            var accountId = collectionId["acct:".Length..];
            var account = Accounts.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, accountId, StringComparison.Ordinal));
            if (account is not null)
            {
                OpenMailWorkspace();
                SelectedAccount = account;
            }
        }
        else if (string.Equals(collectionId, "vip", StringComparison.Ordinal))
        {
            OpenMailWorkspace();
            var inboxFolder = Folders.FirstOrDefault(folder =>
                folder.Kind == WellKnownFolder.Inbox && !folder.IsAllMailAggregate);
            if (inboxFolder is not null)
            {
                SelectFolderFilterCommand.Execute(inboxFolder);
            }

            if (SetInboxModeCommand.CanExecute("Focus"))
            {
                SetInboxModeCommand.Execute("Focus");
            }
        }
        else if (string.Equals(collectionId, "folder:archive", StringComparison.Ordinal))
        {
            OpenMailWorkspace();
            var archiveFolder = Folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Archive);
            if (archiveFolder is not null)
            {
                SelectFolderFilterCommand.Execute(archiveFolder);
            }
        }

        SyncSpatialShellItems();
    }

    internal void SyncSpatialShellItems()
    {
        if (disposed || isSyncingSpatialShell)
        {
            return;
        }

        isSyncingSpatialShell = true;
        try
        {
            var (navId, sectionTitle) = ResolveSpatialNavTarget();
            ActiveSpatialNavId = navId;
            ActiveSpatialSectionTitle = sectionTitle;

            var inboxUnread = Folders
                .Where(folder => folder.Kind == WellKnownFolder.Inbox && !folder.IsAllMailAggregate)
                .Select(folder => folder.Unread)
                .FirstOrDefault();
            if (inboxUnread <= 0)
            {
                inboxUnread = Messages.Count(message => message.IsUnread);
            }

            var inboxBadge = inboxUnread > 0
                ? inboxUnread.ToString(CultureInfo.InvariantCulture)
                : null;

            var cleanupCount = CleaningGroups.Sum(group => Math.Max(0, group.Count));
            if (cleanupCount <= 0)
            {
                cleanupCount = CleaningGroups.Count;
            }

            var cleanupBadge = cleanupCount > 0
                ? cleanupCount.ToString(CultureInfo.InvariantCulture)
                : null;

            SpatialNavItem[] nextNav =
            [
                new SpatialNavItem
                {
                    Id = "inbox",
                    Label = "Inbox",
                    IconId = "mail",
                    Badge = inboxBadge,
                    IsActive = string.Equals(navId, "inbox", StringComparison.Ordinal),
                },
                new SpatialNavItem
                {
                    Id = "brief",
                    Label = "Today's Brief",
                    IconId = "sparkles",
                    IsActive = string.Equals(navId, "brief", StringComparison.Ordinal),
                },
                new SpatialNavItem
                {
                    Id = "clean",
                    Label = "Cleaning Assistant",
                    IconId = "cleanup",
                    Badge = cleanupBadge,
                    IsActive = string.Equals(navId, "clean", StringComparison.Ordinal),
                },
                new SpatialNavItem
                {
                    Id = "sent",
                    Label = "Sent & Drafts",
                    IconId = "send",
                    IsActive = string.Equals(navId, "sent", StringComparison.Ordinal),
                },
            ];

            SpatialPrimaryNavItems.Clear();
            SpatialPrimaryNavItems.AddRange(nextNav);

            var nextCollections = new List<SpatialCollectionItem>();
            foreach (var account in Accounts.Where(candidate => !candidate.IsUnified))
            {
                var count = account.Unread > 0 ? account.Unread : account.Total;
                nextCollections.Add(new SpatialCollectionItem
                {
                    Id = $"acct:{account.Id}",
                    Label = account.Name,
                    Meta = count > 0 ? count.ToString(CultureInfo.InvariantCulture) : null,
                });
            }

            if (HasRealAccounts)
            {
                var archiveFolder = Folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Archive);
                var archiveCount = archiveFolder is null
                    ? 0
                    : archiveFolder.Unread > 0 ? archiveFolder.Unread : archiveFolder.Total;

                nextCollections.Add(new SpatialCollectionItem
                {
                    Id = "vip",
                    Label = "VIP Senders",
                    Meta = null,
                });

                if (archiveFolder is not null)
                {
                    nextCollections.Add(new SpatialCollectionItem
                    {
                        Id = "folder:archive",
                        Label = "Archive",
                        Meta = archiveCount > 0 ? archiveCount.ToString(CultureInfo.InvariantCulture) : null,
                    });
                }
            }

            SpatialCollectionItems.Clear();
            SpatialCollectionItems.AddRange(nextCollections);
            OnPropertyChanged(nameof(SpatialQuickReplyPlaceholder));
        }
        finally
        {
            isSyncingSpatialShell = false;
        }
    }

    private (string NavId, string SectionTitle) ResolveSpatialNavTarget()
    {
        if (IsCleanSection)
        {
            return ("clean", "Cleaning Assistant");
        }

        if (IsInboxSection && SelectedFolder?.Kind is WellKnownFolder.Sent or WellKnownFolder.Drafts)
        {
            return ("sent", "Sent & Drafts");
        }

        if (IsInboxSection && IsSpatialBriefPanelVisible)
        {
            return ("brief", "Today's Brief");
        }

        if (IsInboxSection)
        {
            return ("inbox", "Inbox");
        }

        if (IsCalendarSection)
        {
            return ("calendar", "Calendar");
        }

        if (IsJournalSection)
        {
            return ("journal", JournalText("title"));
        }

        if (IsTasksSection)
        {
            return ("tasks", "Tasks");
        }

        if (IsPeerChatSection)
        {
            return ("chat", "Chat");
        }

        if (IsProvidersSection)
        {
            return ("providers", "Mail Setup");
        }

        if (IsAuditSection)
        {
            return ("audit", "Activity");
        }

        if (IsSettingsSection)
        {
            return ("settings", "Settings");
        }

        return ("inbox", "Inbox");
    }

    private static string ExtractQuickReplyRecipientName(string fromDisplay)
    {
        var trimmed = fromDisplay.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var angleIndex = trimmed.IndexOf('<');
        if (angleIndex > 0)
        {
            trimmed = trimmed[..angleIndex].Trim();
        }

        var spaceIndex = trimmed.IndexOf(' ');
        return spaceIndex > 0 ? trimmed[..spaceIndex].Trim() : trimmed;
    }
}
