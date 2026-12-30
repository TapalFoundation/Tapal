// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Chat.Abstractions;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One most-recent successful original route read, never a permission source.
    private PeerChatRouteRead? peerChatRouteRead;
    private sealed class PeerChatRouteRead(object actor, IPeerChatHistoryStore? store, ShellNavigationItem navigation,
        long route, long selection, Func<Func<bool>, Task> read)
    {
        internal object Actor { get; } = actor;
        internal IPeerChatHistoryStore? Store { get; } = store;
        internal ShellNavigationItem Navigation { get; } = navigation;
        internal long RouteRevision { get; } = route;
        internal long SelectionRevision { get; } = selection;
        internal Func<Func<bool>, Task> Read { get; } = read;
        internal long OperationRevision;
        internal Task? ActualTask;
        internal PeerChatReadPublication? Publication;
    }
    private sealed record PeerChatReadPublication(PeerChatWorkspaceState Shape, PeerChatStoreVersion Store,
        PeerChatAccountRow? Account, PeerChatConversationRow? Conversation);

    private async Task<bool> ReturnToLinkedPeerChatAsync(JournalSourceReference borrowed,
        Func<bool> isCurrent, Action beforeNavigation)
    {
        borrowed = LocalJournalInput.Capture(borrowed);
        var conversation = borrowed switch
        {
            JournalPeerConversationReference value => value.Source,
            JournalPeerMessageReference value => value.Source.Conversation,
            _ => throw new ArgumentException("The saved source is not a peer Chat reference.", nameof(borrowed))
        };
        var message = (borrowed as JournalPeerMessageReference)?.Source;
        if (!isCurrent() || !CanOpenPeerChatWorkspace || IsPeerChatSection || PeerHistoryStore is not { } store || peerChat.IsBusy) return false;
        var actor = statusPresentationActor; var route = checked(peerChatRouteRevision + 1);
        var selection = checked(peerChatSelectionRevision + 1); var operation = checked(peerChatOperationRevision + 1);
        var target = NavigationItems.First(item => item.Section == ShellSection.Chat);
        OpenPeerChatWorkspace(isCurrent, beforeNavigation);
        bool OwnsRoute() => isCurrent() && IsPeerChatActor && IsPeerChatWorkspaceVisible &&
            ReferenceEquals(statusPresentationActor, actor) && ReferenceEquals(PeerHistoryStore, store) &&
            ReferenceEquals(selectedNavigationItem, target) && route == peerChatRouteRevision && selection == peerChatSelectionRevision;
        if (!OwnsRoute() || peerChatRouteRead is not { ActualTask: { } actual } originalRead ||
            !ReferenceEquals(originalRead.Actor, actor) || !ReferenceEquals(originalRead.Store, store) ||
            !ReferenceEquals(originalRead.Navigation, target) || originalRead.RouteRevision != route ||
            originalRead.SelectionRevision != selection || originalRead.OperationRevision != operation) return false;
        await actual; // Full original route-read Task, including resource joins and finally callbacks.
        if (!actual.IsCompletedSuccessfully || !OwnsRoute() || !ReferenceEquals(peerChatRouteRead, originalRead) ||
            operation != peerChatOperationRevision || peerChat.IsBusy || peerChatNotificationDebt ||
            originalRead.Publication is not { } publication || !ReferenceEquals(publication.Shape, peerChat) ||
            publication.Store != peerChatReadStore || !ReferenceEquals(publication.Account, peerChatSelectedAccount) ||
            !ReferenceEquals(publication.Conversation, peerChatSelectedConversation)) return false;
        var account = publication.Shape.Accounts.SingleOrDefault(item => item.Original.Version.Source == conversation.Account);
        if (account is null || conversation.Account.OriginalStoreEpoch != publication.Store.OriginalStoreEpoch ||
            conversation.Account.StoreNamespace != publication.Store.StoreNamespace) return false;
        var nextOperation = checked(operation + 1); var pointStarted = false; object? pointScope = null;
        bool PointCurrent() => OwnsRoute() && (peerChatOperationRevision == operation || pointStarted && peerChatOperationRevision == nextOperation) &&
            (pointScope is null ? ReferenceEquals(peerChat.Scope, publication.Shape.Scope) : ReferenceEquals(peerChat.Scope, pointScope));
        async Task ReadPointAsync(Func<bool> current)
        {
            if (!current()) return;
            var before = await store.ReadPeerChatStoreVersionAsync(CancellationToken.None);
            if (!current() || before != publication.Store) return;
            var observed = await store.ObservePeerChatConversationAsync(conversation, CancellationToken.None);
            if (!current() || observed.Disposition != PeerChatSourceDisposition.Available || observed.Source != conversation ||
                observed.Original is not { } originalConversation || originalConversation.Version.Source != conversation || originalConversation.RemovedAtUtc is not null) return;
            PeerChatMessageSnapshot? originalMessage = null;
            PeerChatHistoryPage<PeerChatMessageSnapshot>? page = null;
            PeerChatMessageSnapshot[] copiedMessages = [];
            if (message is not null)
            {
                var read = await store.ObservePeerChatMessageAsync(message, CancellationToken.None);
                if (!current() || read.Disposition != PeerChatSourceDisposition.Available || read.Source != message ||
                    read.Original is null || read.Original.Version.Source != message || read.Original.RemovedAtUtc is not null) return;
                originalMessage = read.Original;
                copiedMessages = [originalMessage];
            }
            else
            {
                page = await store.ReadPeerChatMessagesAsync(conversation, new(0, PeerChatPageSize), CancellationToken.None);
                if (!current()) return;
                copiedMessages = ValidatePeerPage(page, 0);
                if (copiedMessages.Any(item => item.Version.Source.Conversation != conversation || item.RemovedAtUtc is not null)) return;
            }
            var after = await store.ReadPeerChatStoreVersionAsync(CancellationToken.None);
            if (!current() || before != after) return;
            var row = CreatePeerConversationRow(originalConversation);
            var messages = copiedMessages.Select(item => CreatePeerMessageRow(item, originalConversation, account.Original.Provider.UserId)).ToArray();
            if (!current()) return;
            RevokePeerChatConsent();
            peerChatSelectedAccount = account; peerChatPreferredAccount = account.Original.Version.Source;
            peerChatSelectedConversation = row; peerChatHistoryOpen = false;
            pointScope = new object();
            peerChat = peerChat with { Conversations = Array.AsReadOnly(new[] { row }), Messages = Array.AsReadOnly(messages),
                ConversationOffset = 0, MessageOffset = 0, MoreConversations = false, MoreMessages = page?.HasMore ?? false,
                Scope = pointScope, Status = PeerText("linked-preview") };
            PublishPeerChatNotifications(true);
        }
        if (!PointCurrent()) return false;
        // Mark only this next immediate original read admission. No await, callback,
        // query or route effect can transfer another request's publication to it.
        pointStarted = true;
        var point = RunPeerChatReadAsync(ReadPointAsync, PointCurrent);
        await point;
        // The exact original point-read Task has settled, including its finally
        // callbacks and resource cleanup. A current missing source must not
        // leave this deliberately opened Chat workspace showing Loading.
        if (point.IsCompletedSuccessfully && peerChatOperationRevision == nextOperation && PointCurrent() &&
            pointScope is null && !peerChatNotificationDebt && !peerChat.IsBusy)
        {
            peerChat = peerChat with { Status = JournalText("source-unavailable") };
            NotifyPeerChat();
        }
        if (!point.IsCompletedSuccessfully || peerChatOperationRevision != nextOperation || !PointCurrent() || pointScope is null || peerChatNotificationDebt || peerChat.IsBusy ||
            CaptureCurrentPeerChatSelection(message is null ? null : peerChat.Messages.SingleOrDefault()) is not { } selected) return false;
        return selected.Conversation.Original.Version.Source == conversation &&
            (message is null || selected.Message?.Original.Version.Source == message);
    }
}
