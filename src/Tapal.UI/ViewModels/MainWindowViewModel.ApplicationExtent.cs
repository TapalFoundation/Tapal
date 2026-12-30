// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly TapalApplicationExtent applicationExtent;
    private bool AllowsAppEffect(TapalAppEffect effect) => applicationExtent.Availability(effect).IsAvailable;
    private void RequireAppEffect(TapalAppEffect effect) => applicationExtent.Require(effect);
    public bool IsMailReceivePreview => applicationExtent.IsMailReceivePreview;
    public bool IsTaskJournalPreview => applicationExtent.IsTaskJournalPreview;
    public string MailReceivePreviewTitle => ShellLocalization[IsTaskJournalPreview
        ? "task-journal.preview.title" : "mail.preview.receive.title"].Text;
    public string MailReceivePreviewDetail => ShellLocalization[IsTaskJournalPreview
        ? "task-journal.preview.detail" : "mail.preview.receive.detail"].Text;
    public string MailReceivePreviewDraftDetail => ShellLocalization[IsTaskJournalPreview
        ? "task-journal.preview.draft" : "mail.preview.receive.draft"].Text;
    public string MailReceivePreviewQueueDetail => ShellLocalization[IsTaskJournalPreview
        ? "task-journal.preview.queue" : "mail.preview.receive.queue"].Text;

    private bool AllowsPreviewNavigation(ShellSection section) => !IsMailReceivePreview ||
        section is ShellSection.Inbox or ShellSection.Providers or ShellSection.Settings or ShellSection.Audit ||
        IsTaskJournalPreview && (section is ShellSection.Tasks or ShellSection.Journal);
    private bool AllowsPreviewPaletteAction(string key) => !IsMailReceivePreview || key is
        "compose" or "format-bold" or "format-italic" or "format-bulleted-list" or "format-quote-block" or
        "reply" or "reply-all" or "forward" or "search" or "mail" or "settings" or "appearance" or
        "privacy" or "audit" or "next-message" or "previous-message" or "shortcuts" ||
        IsTaskJournalPreview && (key is "tasks" or "journal");
    private bool AllowsPreviewSurfaceValue<T>(FilesSurfaceProperty property, T value) => !IsMailReceivePreview ||
        property switch
        {
            FilesSurfaceProperty.SelectedNavigationItem => value is ShellNavigationItem item && AllowsPreviewNavigation(item.Section),
            FilesSurfaceProperty.SelectedCompanionItem => value is null ||
                IsTaskJournalPreview && value is CompanionRailItemViewModel { Kind: CompanionRailKind.Tasks },
            _ => true
        };
}
