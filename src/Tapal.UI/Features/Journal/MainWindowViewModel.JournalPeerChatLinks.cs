// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Localization;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // A read of saved relationships, not a Chat mutation or permission from a saved link.
    public bool CanFindPeerChatJournalNotes => CanOpenJournalWorkspace && JournalStore is not null &&
        PeerHistoryStore is not null && peerChatReadStore is not null && !peerChatWriteUncertain &&
        !IsPeerChatLocalHistoryRemovalReviewOpen && !journalOrdinaryClosePreparing &&
        !journal.IsBusy && !journal.EditorOpen && !journalDirty && !journalWriteUncertain &&
        !journalOriginalNeedsReview && !filesSurfaceAdmissionFaulted &&
        CaptureCurrentPeerChatSelection() is not null;

    [RelayCommand(CanExecute = nameof(CanFindPeerChatJournalNotes))]
    private Task FindPeerChatJournalNotesAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanFindPeerChatJournalNotes || filesSurfaceTransitionDepth != 0 ||
            JournalStore is not { } store || PeerHistoryStore is not { } peers ||
            peerChatReadStore is not { } publishedStore || CaptureCurrentPeerChatSelection() is not { } borrowed) return;
        var source = (JournalPeerConversationReference)LocalJournalInput.Capture(
            new JournalPeerConversationReference(borrowed.Conversation.Original.Version.Source));
        var peerStore = LocalPeerChatInput.Capture(publishedStore);
        var review = peerChatLocalHistoryRemovalReview;
        var epoch = source.Source.Account.OriginalStoreEpoch;
        if (peerStore.OriginalStoreEpoch != epoch || peerStore.StoreNamespace != source.Source.Account.StoreNamespace) return;
        var actor = statusPresentationActor; var account = selectedAccount;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var nextNavigation = checked(navigationIntent + 1); var nextCompanion = checked(companionIntent + 1);
        var peerRoute = peerChatRouteRevision; var nextPeerRoute = checked(peerRoute + 1);
        var peerOperation = peerChatOperationRevision; var nextPeerSelection = checked(borrowed.SelectionRevision + 1);
        var route = journalRouteRevision; var nextRoute = checked(route + 1);
        var edit = journalEditorRevision; var note = journalSelectedOriginal; var creation = journalCreationOperation;
        var initialMail = journalInitialMailSource; var draftEpoch = journalDraftProfileEpoch;
        var previousChoice = journalLinkedSourceQuery;
        var queryIntent = journalQueryInputRevision; var nextQueryIntent = checked(queryIntent + 1);
        var search = journalSearch; var from = journalFrom; var through = journalThrough; var deleted = journal.DeletedOnly;
        var operation = checked(journalOperationRevision + 1); var readOperation = checked(operation + 1);
        var target = NavigationItems.First(item => item.Section == ShellSection.Journal);
        var query = LocalJournalInput.Capture(new JournalQuery(DeletedOnly: deleted) { LinkedPeerConversation = source });
        var choice = new JournalLinkedSourceQuery(query.LinkedPeerConversation!, borrowed.Conversation.Title);
        var clearingPane = false; var marked = false; var projected = false; var reading = false;
        bool Current()
        {
            if (!CanOpenJournalWorkspace || !IsPeerChatActor || !ReferenceEquals(statusPresentationActor, actor) ||
                !ReferenceEquals(JournalStore, store) || !ReferenceEquals(PeerHistoryStore, peers) ||
                !ReferenceEquals(selectedAccount, account) || selectedAccountSelectionIntentRevision != accountIntent ||
                peerChatOperationRevision != peerOperation || peerChat.IsBusy || peerChatWriteUncertain ||
                journalOrdinaryClosePreparing || journal.EditorOpen || journalDirty || journalWriteUncertain ||
                journalOriginalNeedsReview || filesSurfaceAdmissionFaulted || journalEditorRevision != edit ||
                !ReferenceEquals(journalSelectedOriginal, note) || journalCreationOperation != creation ||
                journalInitialMailSource != initialMail || journalDraftProfileEpoch != draftEpoch ||
                !ReferenceEquals(journalLinkedSourceQuery, projected ? choice : previousChoice) ||
                journalQueryInputRevision != (projected ? nextQueryIntent : queryIntent) || journal.DeletedOnly != deleted ||
                journalSearch != (projected ? "" : search) || journalFrom != (projected ? "" : from) ||
                journalThrough != (projected ? "" : through) ||
                (reading ? journalOperationRevision != operation && journalOperationRevision != readOperation :
                    journalOperationRevision != operation)) return false;
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var originalPane = ReferenceEquals(selectedCompanionItem, companion) &&
                (pane == companionIntent || clearingPane && pane == nextCompanion);
            var clearedPane = clearingPane && selectedCompanionItem is null && pane == nextCompanion;
            if (ReferenceEquals(selectedNavigationItem, navigation) && journalRouteRevision == route && peerChatRouteRevision == peerRoute)
                return (nav == navigationIntent || marked && nav == nextNavigation) &&
                    (marked ? clearedPane : originalPane || clearedPane) && peerChatReadStore == peerStore &&
                    ReferenceEquals(peerChatLocalHistoryRemovalReview, review) && IsCurrentPeerChatSelection(borrowed);
            // Only this marked route change may retire the captured Chat publication.
            // Its original identity remains the query; retired rows never become live authority.
            return marked && clearedPane && nav == nextNavigation && ReferenceEquals(selectedNavigationItem, target) &&
                IsJournalWorkspaceVisible && journalRouteRevision == nextRoute && peerChatRouteRevision == nextPeerRoute &&
                peerChatSelectionRevision == nextPeerSelection && peerChatReadStore is null && peerChat.Scope is null &&
                peerChatSelectedAccount is null && peerChatSelectedConversation is null &&
                peerChatLocalHistoryRemovalReview is null;
        }
        void MarkCompanionClear() { if (!clearingPane && Current()) clearingPane = true; }
        void MarkHandoff()
        {
            if (!marked && Current() && selectedCompanionItem is null &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == nextCompanion) marked = true;
        }
        journalOperationRevision = operation;
        journal = journal with { IsBusy = true };
        Exception? first = null;
        try
        {
            NotifyJournal();
            if (!Current()) return;
            var observed = await store.ObserveJournalSourceAsync(source, CancellationToken.None);
            if (!Current()) return;
            if (observed.Source != source || observed.Disposition != JournalSourceDisposition.Available)
            {
                peerChat = peerChat with { Status = JournalText("peer-notes-unavailable") };
                NotifyPeerChat();
                return;
            }
            OpenJournalWorkspaceOwned(Current, MarkHandoff, MarkCompanionClear);
            if (!marked || !Current() || !IsJournalWorkspaceVisible || selectedCompanionItem is not null ||
                filesSurfaceTransitionDepth != 0) return;
            SetJournalLinkedSourceQuery(choice); projected = true;
            journalSearch = journalFrom = journalThrough = "";
            NotifyJournal(nameof(JournalSearch), nameof(JournalFrom), nameof(JournalThrough), nameof(JournalLinkTarget));
            if (!Current()) return;
            journal = journal with { IsBusy = false };
            reading = true;
            await RunJournalReadAsync(0, deleted, reloadSelected: false, appliedQuery: query,
                applyIf: Current, expectedDatabaseEpoch: epoch);
        }
        catch (Exception error) { first = error; }
        finally
        {
            first = FinishJournalLinkedSourceRead(reading, operation, route, Current, first);
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    });

    private JournalPeerChatChoice? journalPeerChatChoice;
    private sealed record JournalPeerChatChoice(JournalEntrySnapshot Original, ILocalJournalStore Store,
        object Actor, Func<bool> Current, Func<bool> DuringMutation);
    public bool CanChooseJournalPeerChat => CanLinkJournalDate && CanOpenPeerChatWorkspace;
    public bool CanLinkPeerChatConversationToJournal => journalPeerChatChoice is { } choice && choice.Current() &&
        !journal.IsBusy && CaptureCurrentPeerChatSelection() is not null;
    private bool CanLinkPeerChatMessageToJournal(PeerChatMessageRow? row) => journalPeerChatChoice is { } choice &&
        choice.Current() && !journal.IsBusy && row is not null && CaptureCurrentPeerChatSelection(row) is not null;
    public bool IsPeerChatJournalLinkChoiceActive => journalPeerChatChoice is { } choice && choice.Current() && IsPeerChatWorkspaceVisible;
    public string PeerChatJournalLinkCaption => journalPeerChatChoice is { } choice && choice.Current() && IsPeerChatWorkspaceVisible
        ? ShellLocalization.Format("journal.peer-link-caption", [SafeTextFormatter.Value(choice.Original.Entry.Title, CultureInfo.CurrentCulture)]).Text : "";

    [RelayCommand(CanExecute = nameof(CanChooseJournalPeerChat))]
    private void ChooseJournalPeerChat()
    {
        if (!CanChooseJournalPeerChat || JournalStore is not { } store || journalSelectedOriginal is not { } original) return;
        var actor = statusPresentationActor; var editor = journalEditorRevision; var operation = journalOperationRevision;
        bool Claims() => IsJournalActor && ReferenceEquals(statusPresentationActor, actor) && ReferenceEquals(JournalStore, store) &&
            ReferenceEquals(journalSelectedOriginal, original) && journalEditorRevision == editor && !journalDirty &&
            !journalWriteUncertain && !journalOriginalNeedsReview && journalDraftProfileEpoch == original.Version.DatabaseEpoch;
        if (CaptureJournalPeerChatHandoff(Claims) is not { } handoff) return;
        bool Current() => journalOperationRevision == operation && handoff.Current();
        journalPeerChatChoice = new(original, store, actor!, Current, handoff.Current);
        OpenPeerChatWorkspace(Current, handoff.Mark);
        if (!Current()) journalPeerChatChoice = null;
        if (IsPeerChatActor && IsPeerChatWorkspaceVisible) NotifyPeerChat(nameof(PeerChatJournalLinkCaption));
    }

    [RelayCommand(CanExecute = nameof(CanLinkPeerChatConversationToJournal))]
    private Task LinkPeerChatConversationToJournalAsync() => StartJournalActionOwned(() => LinkCurrentPeerChatToJournalAsync(null));
    [RelayCommand(CanExecute = nameof(CanLinkPeerChatMessageToJournal))]
    private Task LinkPeerChatMessageToJournalAsync(PeerChatMessageRow? row) => StartJournalActionOwned(() =>
        row is null ? Task.CompletedTask : LinkCurrentPeerChatToJournalAsync(row));

    private async Task LinkCurrentPeerChatToJournalAsync(PeerChatMessageRow? row)
    {
        if (journalPeerChatChoice is not { } choice || !choice.Current() || journal.IsBusy ||
            CaptureCurrentPeerChatSelection(row) is not { } borrowed) return;
        var operation = journalOperationRevision; var editor = journalEditorRevision;
        JournalSourceReference target = borrowed.Message is { } message
            ? new JournalPeerMessageReference(message.Original.Version.Source)
            : new JournalPeerConversationReference(borrowed.Conversation.Original.Version.Source);
        target = LocalJournalInput.Capture(target);
        bool Before() => choice.Current() && operation == journalOperationRevision && IsCurrentPeerChatSelection(borrowed);
        var observed = await choice.Store.ObserveJournalSourceAsync(target, CancellationToken.None);
        if (!Before()) return;
        if (observed.Source != target || observed.Disposition != JournalSourceDisposition.Available)
        { peerChat = peerChat with { Status = JournalText("source-unavailable") }; NotifyPeerChat(); return; }
        JournalMutationResult? written = null;
        var admittedOperation = checked(operation + 1);
        bool DuringWrite() => choice.DuringMutation() && IsCurrentPeerChatSelection(borrowed);
        if (!Before()) return;
        journalPeerChatChoice = null; // This explicit write consumes the chooser before any callback.
        NotifyPeerChat(nameof(PeerChatJournalLinkCaption));
        if (!DuringWrite() || journalOperationRevision != operation) return;
        await RunJournalMutationAsync(async store =>
        {
            if (!DuringWrite() || !ReferenceEquals(store, choice.Store)) return new(JournalMutationDisposition.SourceUnavailable, null);
            var result = await store.LinkJournalSourceAsync(choice.Original.Version, target, CancellationToken.None);
            written = result; // Keep the genuine relationship receipt; original mutation retains ACK before callbacks.
            return result;
        }, true, DuringWrite);
        if (IsCurrentPeerChatSelection(borrowed) && ReferenceEquals(statusPresentationActor, choice.Actor) &&
            ReferenceEquals(JournalStore, choice.Store) && journalOperationRevision == admittedOperation &&
            written is { Disposition: not JournalMutationDisposition.Acknowledged })
        {
            peerChat = peerChat with { Status = JournalText(written.Disposition == JournalMutationDisposition.SourceUnavailable
                ? "source-unavailable" : "original-changed") };
            NotifyPeerChat(); return;
        }
        if (!IsCurrentPeerChatSelection(borrowed) || !ReferenceEquals(statusPresentationActor, choice.Actor) ||
            !ReferenceEquals(JournalStore, choice.Store) || journalOperationRevision != admittedOperation ||
            written is not { Disposition: JournalMutationDisposition.Acknowledged, Entry: { } acknowledged } ||
            !ReferenceEquals(journalSelectedOriginal, acknowledged) || journalEditorRevision != checked(editor + 1) ||
            journalDraftProfileEpoch != acknowledged.Version.DatabaseEpoch || !acknowledged.Links.Any(link => link.Source == target)) return;
        // The relationship ACK does not freeze source availability. Check the same
        // original claim again, without retry, compensation, sync or token access.
        observed = await choice.Store.ObserveJournalSourceAsync(target, CancellationToken.None);
        if (!IsCurrentPeerChatSelection(borrowed) || !ReferenceEquals(journalSelectedOriginal, acknowledged) ||
            journalOperationRevision != admittedOperation || journalEditorRevision != checked(editor + 1)) return;
        peerChat = peerChat with { Status = PeerText(observed.Source == target && observed.Disposition == JournalSourceDisposition.Available
            ? "journal-link-saved" : "journal-link-unavailable") };
        NotifyPeerChat(nameof(PeerChatJournalLinkCaption));
    }

    private async Task<bool> ReturnToJournalPeerChatAsync(JournalSourceReference source, Func<bool> originOwns, Func<bool> claimsCurrent)
    {
        if (!originOwns()) return false;
        if (CaptureJournalPeerChatHandoff(claimsCurrent) is not { } handoff) return false;
        return await ReturnToLinkedPeerChatAsync(source, handoff.Current, handoff.Mark);
    }

    // One product-specific handoff policy shared by choosing and opening a link.
    // Captured claims remain the caller's original note/link/profile authority.
    private sealed record JournalPeerChatHandoff(Func<bool> Current, Action Mark);
    private JournalPeerChatHandoff? CaptureJournalPeerChatHandoff(Func<bool> claimsCurrent)
    {
        if (!IsJournalActor || !IsJournalWorkspaceVisible || journalReadProfileEpoch is not { } epoch || !claimsCurrent()) return null;
        var actor = statusPresentationActor; var store = JournalStore;
        var route = journalRouteRevision; var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var nextNavigation = checked(navigationIntent + 1); var nextCompanion = checked(companionIntent + 1); var nextRoute = checked(route + 1);
        var target = NavigationItems.First(item => item.Section == ShellSection.Chat); var marked = false;
        bool Current()
        {
            if (!claimsCurrent() || !IsJournalActor || !ReferenceEquals(statusPresentationActor, actor) || !ReferenceEquals(JournalStore, store)) return false;
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var comp = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var initial = ReferenceEquals(selectedCompanionItem, companion) && comp == companionIntent;
            var cleared = selectedCompanionItem is null && comp == nextCompanion;
            if (ReferenceEquals(selectedNavigationItem, navigation) && nav == navigationIntent && journalRouteRevision == route &&
                IsJournalWorkspaceVisible && journalReadProfileEpoch == epoch)
                return !journalNotificationDebt && (marked ? cleared : initial || cleared);
            return marked && cleared && ReferenceEquals(selectedNavigationItem, target) && nav == nextNavigation &&
                journalRouteRevision == nextRoute && journalReadProfileEpoch is null && IsPeerChatWorkspaceVisible;
        }
        void Mark() { if (!marked && Current() && selectedCompanionItem is null &&
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == nextCompanion) marked = true; }
        return new(Current, Mark);
    }
}
