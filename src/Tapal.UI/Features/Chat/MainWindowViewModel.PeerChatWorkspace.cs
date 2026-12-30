// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Abstractions.Security;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Design;
using Innvt.Framework.Modules.Chat;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int PeerChatPageSize = 100;
    private static readonly PeerChatWorkspaceState ClosedPeerChat = new([], [], [], 0, 0, false, false, false, "", null);
    private PeerChatWorkspaceState peerChat = new([], [], [], 0, 0, false, false, false, "", null);
    private PeerChatWorkspacePresentation peerChatPresentation = null!;
    private PeerMatrixAccountSessions? peerMatrixSessions;
    private PeerMatrixConsent? peerChatConsent;
    private PeerMatrixConsent? peerChatCredentialCleanupConsent;
    private PeerChatStoreVersion? peerChatReadStore;
    private PeerChatAccountRow? peerChatSelectedAccount;
    private PeerChatConversationRow? peerChatSelectedConversation;
    private PeerChatAccountReference? peerChatPreferredAccount;
    private PeerChatMutationResult? peerChatAcknowledged;
    private Exception? peerChatOriginalFailure;
    // One passive review of an original local account or conversation; existing owners admit effects.
    private PeerChatLocalHistoryRemovalReview? peerChatLocalHistoryRemovalReview;
    private sealed record PeerChatLocalHistoryRemovalReview(object Actor, IPeerChatHistoryStore Store,
        PeerChatStoreVersion StoreVersion, PeerChatAccountRow Account, ShellNavigationItem Navigation,
        object Scope, long RouteRevision, long OperationRevision, long SelectionRevision, bool RemoveCredential = false,
        PeerChatConversationRow? Conversation = null, PeerChatConversationVersion? ConversationVersion = null);
    private long peerChatRouteRevision, peerChatOperationRevision, peerChatSelectionRevision;
    private bool peerChatNotificationDebt, peerChatWriteUncertain, peerChatAccountConsent, peerChatHistoryOpen;
    private string peerChatEndpoint = "", peerChatUser = "", peerChatDevice = "", peerChatDisplayName = "", peerChatToken = "";
    private string peerChatComposeDraftText = "";
    private MatrixSendReceipt? lastPeerChatSendReceipt;
    private IPeerChatHistoryStore? PeerHistoryStore => localStore as IPeerChatHistoryStore;
    public PeerChatWorkspaceState PeerChat => IsPeerChatActor && IsPeerChatWorkspaceVisible ? peerChat : ClosedPeerChat;
    public PeerChatWorkspacePresentation PeerChatPresentation => peerChatPresentation;
    public ChatViewMode PeerChatViewMode => peerChatHistoryOpen ? ChatViewMode.ConversationHistory : ChatViewMode.Conversation;
    public Thickness PeerChatWorkspaceMargin => new(DesignMetrics.GapMedium);
    public bool IsPeerChatSection => selectedNavigationItem.Section == ShellSection.Chat;
    public bool IsPeerChatWorkspaceVisible => IsPeerChatActor && IsPeerChatSection && IsStartupComplete && IsMailWorkspaceVisible;
    private bool IsPeerChatActor => AllowsAppEffect(TapalAppEffect.PersonalInformation) && statusPresentationActor is { IsCurrentActor: true, IsHeadless: false } &&
        Dispatcher.UIThread.CheckAccess() && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed);
    public bool CanOpenPeerChatWorkspace => IsPeerChatActor && IsStartupComplete && !IsFirstRunOnboardingActive;
    public bool CanRefreshPeerChat => IsPeerChatActor && IsPeerChatWorkspaceVisible && PeerHistoryStore is not null && !peerChat.IsBusy;
    public bool CanSelectPeerChatAccount => CanRefreshPeerChat && !peerChatNotificationDebt;
    public bool CanSelectPeerChatConversation => CanSelectPeerChatAccount && peerChatSelectedAccount is not null;
    public bool CanPreviousPeerChatConversations => CanSelectPeerChatConversation && peerChat.ConversationOffset > 0;
    public bool CanNextPeerChatConversations => CanSelectPeerChatConversation && peerChat.MoreConversations;
    public bool CanPreviousPeerChatMessages => CanSelectPeerChatConversation && peerChatSelectedConversation is not null && peerChat.MessageOffset > 0;
    public bool CanNextPeerChatMessages => CanSelectPeerChatConversation && peerChatSelectedConversation is not null && peerChat.MoreMessages;
    public bool CanUsePeerChatAccountForm => CanRefreshPeerChat && !peerChatNotificationDebt && !peerChatWriteUncertain &&
        peerChatReadStore is not null && peerMatrixSessions is { IsPhysicallyQuiescent: true };
    public bool CanConnectPeerChatAccount => CanUsePeerChatAccountForm && peerChatAccountConsent &&
        peerChatEndpoint.Length > 0 && peerChatUser.Length > 0 && peerChatDevice.Length > 0 && peerChatToken.Length > 0;
    public bool CanSyncPeerChatAccount => CanUsePeerChatAccountForm && peerChatSelectedAccount is { Original.RemovedAtUtc: null } && peerChatAccountConsent;
    public MatrixSendReceipt? LastPeerChatSendReceipt => IsPeerChatActor && IsPeerChatWorkspaceVisible ? lastPeerChatSendReceipt : null;
    public string PeerChatComposeDraftText
    {
        get => IsPeerChatActor && IsPeerChatWorkspaceVisible ? peerChatComposeDraftText : "";
        set => StorePeerAccountText(ref peerChatComposeDraftText, value, nameof(PeerChatComposeDraftText), 4096);
    }
    public bool CanSendPeerChatTextMessage =>
        CanSyncPeerChatAccount &&
        peerChatSelectedConversation is { Original: { RemovedAtUtc: null, Encryption: PeerChatEncryptionState.NotRequired } } conversation &&
        peerChat.Conversations.Any(row => ReferenceEquals(row, peerChatSelectedConversation)) &&
        conversation.Original.Version.Source.Account == peerChatSelectedAccount?.Original.Version.Source &&
        !string.IsNullOrWhiteSpace(peerChatComposeDraftText);
    private bool CanRemoveLocalPeerChatAccount => CanSelectPeerChatAccount && !peerChatWriteUncertain &&
        PeerHistoryStore is not null && peerChatReadStore is not null && peerChat.Scope is not null &&
        peerChatSelectedAccount is { Original.RemovedAtUtc: null } account &&
        peerChat.Accounts.Any(row => ReferenceEquals(row, account)) &&
        (peerMatrixSessions is null || peerMatrixSessions.IsPhysicallyQuiescent);
    private bool IsCurrentPeerChatLocalHistoryRemovalReview(PeerChatLocalHistoryRemovalReview review) =>
        CanRemoveLocalPeerChatAccount && ReferenceEquals(statusPresentationActor, review.Actor) &&
        ReferenceEquals(PeerHistoryStore, review.Store) && peerChatReadStore == review.StoreVersion &&
        ReferenceEquals(selectedNavigationItem, review.Navigation) && peerChatRouteRevision == review.RouteRevision &&
        peerChatOperationRevision == review.OperationRevision && peerChatSelectionRevision == review.SelectionRevision &&
        ReferenceEquals(peerChat.Scope, review.Scope) && ReferenceEquals(peerChatSelectedAccount, review.Account) &&
        (review.Conversation is null && review.ConversationVersion is null ||
            review.Conversation is { Original.RemovedAtUtc: null } conversation &&
            review.ConversationVersion is { } version &&
            ReferenceEquals(peerChatSelectedConversation, conversation) &&
            peerChat.Conversations.Any(row => ReferenceEquals(row, conversation)) &&
            conversation.Original.Version == version &&
            version.Source.Account == review.Account.Original.Version.Source);
    public bool IsPeerChatLocalHistoryRemovalReviewOpen => peerChatLocalHistoryRemovalReview is { } review &&
        IsCurrentPeerChatLocalHistoryRemovalReview(review);
    public bool IsPeerChatAccountRemovalReviewOpen => IsPeerChatLocalHistoryRemovalReviewOpen &&
        peerChatLocalHistoryRemovalReview?.Conversation is null;
    public bool IsPeerChatConversationRemovalReviewOpen => IsPeerChatLocalHistoryRemovalReviewOpen &&
        peerChatLocalHistoryRemovalReview?.Conversation is not null;
    public bool CanReviewPeerChatAccountRemoval => CanRemoveLocalPeerChatAccount && !IsPeerChatLocalHistoryRemovalReviewOpen;
    public bool CanReviewPeerChatConversationRemoval => CanRemoveLocalPeerChatAccount &&
        !IsPeerChatLocalHistoryRemovalReviewOpen &&
        peerChatSelectedConversation is { Original.RemovedAtUtc: null } conversation &&
        peerChat.Conversations.Any(row => ReferenceEquals(row, conversation)) &&
        conversation.Original.Version.Source.Account == peerChatSelectedAccount?.Original.Version.Source;
    public bool CanConfirmPeerChatConversationRemoval => IsPeerChatConversationRemovalReviewOpen;
    public bool CanConfirmPeerChatAccountRemoval => IsPeerChatAccountRemovalReviewOpen;
    public bool PeerChatRemoveOriginalCredential
    {
        get => IsPeerChatAccountRemovalReviewOpen && peerChatLocalHistoryRemovalReview?.RemoveCredential == true;
        set
        {
            if (!CanConfirmPeerChatAccountRemoval || peerChatLocalHistoryRemovalReview is not { } review ||
                review.RemoveCredential == value) return;
            RevokePeerChatConsent();
            peerChatLocalHistoryRemovalReview = review with { RemoveCredential = value };
            NotifyPeerChat();
        }
    }
    private static string FormatPeerChatAccountIdentity(PeerChatAccountRow account) =>
        account.Title + "\n" + account.Original.Provider.Endpoint + "\n" +
        account.Original.Provider.UserId + "\n" + account.Original.Provider.DeviceId;
    public string PeerChatAccountRemovalDetail => IsPeerChatAccountRemovalReviewOpen && peerChatLocalHistoryRemovalReview is { } review
        ? FormatPeerChatAccountIdentity(review.Account) : "";
    public PeerChatConversationRow? PeerChatConversationRemovalTarget => IsPeerChatConversationRemovalReviewOpen &&
        peerChatLocalHistoryRemovalReview is { Conversation: { } conversation } ? conversation : null;
    public PeerChatAccountRow? PeerChatConversationRemovalAccount => IsPeerChatConversationRemovalReviewOpen &&
        peerChatLocalHistoryRemovalReview is { } review ? review.Account : null;
    public string PeerChatLocalHistoryRemovalConfirmLabel => PeerText(IsPeerChatConversationRemovalReviewOpen
        ? "confirm-local-conversation-removal" : "confirm-local-account-removal");
    public System.Windows.Input.ICommand? PeerChatLocalHistoryRemovalConfirmCommand =>
        !IsPeerChatLocalHistoryRemovalReviewOpen ? null : IsPeerChatConversationRemovalReviewOpen
            ? ConfirmPeerChatConversationRemovalCommand : ConfirmPeerChatAccountRemovalCommand;
    public bool IsPeerChatPresentationCurrent => IsPeerChatActor && IsPeerChatWorkspaceVisible && peerChat.Scope is not null && !peerChatNotificationDebt;
    private string PeerText(string key) => ShellLocalization["peer-chat." + key].Text;
    public PeerChatAccountRow? PeerChatSelectedAccount
    {
        get => IsPeerChatActor && IsPeerChatWorkspaceVisible ? peerChatSelectedAccount : null;
        set
        {
            if (!CanSelectPeerChatAccount || value is not null && !peerChat.Accounts.Any(row => ReferenceEquals(row, value)) || ReferenceEquals(value, peerChatSelectedAccount)) return;
            RevokePeerChatConsent(); peerChatLocalHistoryRemovalReview = null; checked { peerChatSelectionRevision++; }
            peerChatSelectedAccount = value; peerChatPreferredAccount = value?.Original.Version.Source;
            peerChatSelectedConversation = null;
            peerChat = peerChat with { Conversations = [], Messages = [], ConversationOffset = 0, MessageOffset = 0,
                MoreConversations = false, MoreMessages = false, Scope = new object() };
            NotifyPeerChat();
            if (value is not null && ReferenceEquals(value, peerChatSelectedAccount) && CanSelectPeerChatAccount) _ = RefreshPeerChatAccountAsync();
        }
    }
    public PeerChatConversationRow? PeerChatSelectedConversation => IsPeerChatActor && IsPeerChatWorkspaceVisible ? peerChatSelectedConversation : null;
    public string PeerChatEndpoint { get => peerChatEndpoint; set => StorePeerAccountText(ref peerChatEndpoint, value, nameof(PeerChatEndpoint), LocalPeerChatInput.MaximumIdentityCharacters); }
    public string PeerChatUser { get => peerChatUser; set => StorePeerAccountText(ref peerChatUser, value, nameof(PeerChatUser), LocalPeerChatInput.MaximumIdentityCharacters); }
    public string PeerChatDevice { get => peerChatDevice; set => StorePeerAccountText(ref peerChatDevice, value, nameof(PeerChatDevice), LocalPeerChatInput.MaximumIdentityCharacters); }
    public string PeerChatDisplayName { get => peerChatDisplayName; set => StorePeerAccountText(ref peerChatDisplayName, value, nameof(PeerChatDisplayName), LocalPeerChatInput.MaximumTitleCharacters); }
    public string PeerChatToken { get => peerChatToken; set => StorePeerAccountText(ref peerChatToken, value, nameof(PeerChatToken), 8192); }
    public bool PeerChatAccountConsent
    {
        get => peerChatAccountConsent;
        set { if (!CanUsePeerChatAccountForm || peerChatAccountConsent == value) return; RevokePeerChatConsent(); peerChatAccountConsent = value; NotifyPeerChat(); }
    }
    private void StorePeerAccountText(ref string field, string? value, string property, int bound)
    {
        if (!CanUsePeerChatAccountForm) return;
        value ??= "";
        if (value.Length > bound) return;
        if (field == value) return;
        RevokePeerChatConsent(); field = value; NotifyPeerChat(property);
    }
    private void InitializePeerChatWorkspace(PeerMatrixAccountSessions? sessions)
    {
        peerMatrixSessions = sessions;
        peerChatPresentation = new(this);
        RefreshPeerChatLocalization(static () => true);
    }
    private bool RefreshPeerChatLocalization(Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        peerChatPresentation.Text = new(PeerText("title"), PeerText("conversations"), PeerText("messages"),
            PeerText("draft"), "", PeerText("send"), PeerText("cancel"), PeerText("no-conversations"),
            PeerText("no-messages"), PeerText("held"), PeerText("history"));
        peerChatPresentation.ReadOnlyNotice = PeerText("read-only");
        if (IsPeerChatActor)
        {
            try
            {
                peerChatPresentation.NotifyPublished();
                if (!stillOwns()) return false;
                OnPropertyChanged(nameof(PeerChatLocalHistoryRemovalConfirmLabel));
            }
            catch { peerChatNotificationDebt = true; throw; }
        }
        return stillOwns();
    }
    public void SetPeerChatWorkspaceTemplates(ChatPresentationTemplates templates)
    {
        if (!IsPeerChatActor || !IsPeerChatWorkspaceVisible) return;
        peerChatPresentation.Templates = templates; NotifyPeerChat();
    }
    private void NotifyPeerChat(params string[] properties) => PublishPeerChatNotifications(false, properties);
    private void PublishPeerChatNotifications(bool recover, params string[] properties)
    {
        var priorDebt = peerChatNotificationDebt; peerChatNotificationDebt = true;
        var shape = peerChat; var route = peerChatRouteRevision; var operation = peerChatOperationRevision; var selection = peerChatSelectionRevision;
        bool OwnsPublication() => IsPeerChatActor && route == peerChatRouteRevision && operation == peerChatOperationRevision &&
            selection == peerChatSelectionRevision && ReferenceEquals(shape, peerChat);
        Exception? first = null;
        var eligibilityProperties = new[] { nameof(CanSelectPeerChatAccount), nameof(CanUsePeerChatAccountForm),
            nameof(IsPeerChatAccountRemovalReviewOpen), nameof(PeerChatAccountRemovalDetail), nameof(PeerChatRemoveOriginalCredential),
            nameof(IsPeerChatLocalHistoryRemovalReviewOpen), nameof(IsPeerChatConversationRemovalReviewOpen),
            nameof(PeerChatConversationRemovalTarget), nameof(PeerChatConversationRemovalAccount),
            nameof(PeerChatLocalHistoryRemovalConfirmLabel), nameof(PeerChatLocalHistoryRemovalConfirmCommand) };
        foreach (var name in properties.Concat([nameof(PeerChat), nameof(PeerChatSelectedAccount), nameof(PeerChatSelectedConversation), nameof(PeerChatToken), nameof(PeerChatAccountConsent), nameof(PeerChatComposeDraftText), nameof(CanSendPeerChatTextMessage), nameof(LastPeerChatSendReceipt), nameof(PeerChatViewMode), nameof(PeerChatJournalLinkCaption), nameof(IsPeerChatJournalLinkChoiceActive), nameof(CanLinkPeerChatConversationToJournal), nameof(CanFindPeerChatJournalNotes)]).Concat(eligibilityProperties))
            try { OnPropertyChanged(name); } catch (Exception error) { first ??= error; peerChatNotificationDebt = true; }
        if (first is null && OwnsPublication() && (!priorDebt || recover)) peerChatNotificationDebt = false;
        else peerChatNotificationDebt = true;
        try { peerChatPresentation.NotifyPublished(); } catch (Exception error) { first ??= error; peerChatNotificationDebt = true; }
        foreach (var command in new IRelayCommand[] { OpenPeerChatWorkspaceCommand, RefreshPeerChatCommand, RefreshPeerChatAccountCommand,
            SelectPeerChatConversationCommand, PreviousPeerChatConversationsCommand, NextPeerChatConversationsCommand,
            PreviousPeerChatMessagesCommand, NextPeerChatMessagesCommand, ConnectPeerChatAccountCommand, SyncPeerChatAccountCommand, SendPeerChatTextMessageCommand, ReviewPeerChatAccountRemovalCommand, ConfirmPeerChatAccountRemovalCommand, CancelPeerChatAccountRemovalCommand,
            ReviewPeerChatConversationRemovalCommand, ConfirmPeerChatConversationRemovalCommand,
            CancelPeerChatLocalHistoryRemovalCommand, ShowPeerChatHistoryCommand, ClosePeerChatHistoryCommand,
            LinkPeerChatConversationToJournalCommand, LinkPeerChatMessageToJournalCommand, FindPeerChatJournalNotesCommand })
            try { command.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; peerChatNotificationDebt = true; }
        if (first is not null || !OwnsPublication()) peerChatNotificationDebt = true;
        // Eligibility can become true only after this original publication has
        // genuinely recovered its debt and all presenter/command callbacks ran.
        foreach (var name in eligibilityProperties)
        {
            if (!OwnsPublication()) { peerChatNotificationDebt = true; break; }
            if (first is not null) peerChatNotificationDebt = true;
            try { OnPropertyChanged(name); } catch (Exception error) { first ??= error; peerChatNotificationDebt = true; }
        }
        if (first is not null && OwnsPublication())
        {
            // An earlier binding may have observed true before a later callback
            // failed. Close both bindings once under this same owner; this does
            // not retry eligibility recovery or notify a replacement owner.
            foreach (var name in eligibilityProperties)
            {
                if (!OwnsPublication()) break;
                peerChatNotificationDebt = true;
                try { OnPropertyChanged(name); } catch (Exception error) { first ??= error; }
            }
        }
        if (first is not null || !OwnsPublication()) peerChatNotificationDebt = true;
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private Task StartPeerChatActionOwned(Func<Task> producer) => StartCalendarEditMutationOwned(producer);
    private void RevokePeerChatConsent()
    {
        Interlocked.Exchange(ref peerChatConsent, null)?.Revoke();
        Interlocked.Exchange(ref peerChatCredentialCleanupConsent, null)?.Revoke();
    }
    private void AdvancePeerChatWorkspaceRoute()
    {
        RevokePeerChatConsent(); peerChatRouteRead = null; checked { peerChatRouteRevision++; peerChatSelectionRevision++; }
        peerChatLocalHistoryRemovalReview = null; peerChatToken = ""; peerChatAccountConsent = false; peerChatHistoryOpen = false; peerChatSelectedAccount = null; peerChatSelectedConversation = null; peerChatReadStore = null;
        peerChat = peerChat with { Accounts = [], Conversations = [], Messages = [], Scope = null };
        peerChatNotificationDebt = true;
    }
    private void NotifyPeerChatWorkspaceRoute() => NotifyPeerChat(nameof(IsPeerChatSection), nameof(IsPeerChatWorkspaceVisible), nameof(CanOpenPeerChatWorkspace));
    private void LoadCurrentPeerChatWorkspaceRoute(ShellNavigationItem route)
    {
        if (ReferenceEquals(route, selectedNavigationItem) && IsPeerChatWorkspaceVisible && initialized && !peerChat.IsBusy)
        {
            var read = new PeerChatRouteRead(statusPresentationActor!, PeerHistoryStore, route, peerChatRouteRevision,
                peerChatSelectionRevision, ReadPeerAccountsAsync);
            peerChatRouteRead = read;
            read.ActualTask = StartPeerChatActionOwned(() => RunPeerChatReadAsync(read.Read, routeRead: read));
        }
    }
    [RelayCommand(CanExecute = nameof(CanOpenPeerChatWorkspace))]
    private void OpenPeerChatWorkspace() => OpenPeerChatWorkspace(null, null);

    private void OpenPeerChatWorkspace(Func<bool>? applyIf, Action? beforeNavigation)
    {
        bool Current() => CanOpenPeerChatWorkspace && (applyIf?.Invoke() ?? true);
        if (!Current()) return;
        EnsureContentWorkspaceVisible();
        if (!Current()) return;
        SelectedCompanionItem = null;
        if (!Current() || SelectedCompanionItem is not null) return;
        var route = NavigationItems.First(item => item.Section == ShellSection.Chat);
        if (!ReferenceEquals(route, selectedNavigationItem))
        {
            beforeNavigation?.Invoke(); // Pure caller marker immediately before the original setter.
            if (!Current() || SelectedCompanionItem is not null) return;
            SelectedNavigationItem = route;
        }
        else _ = RefreshPeerChatAsync();
    }
    [RelayCommand(CanExecute = nameof(CanRefreshPeerChat))]
    private Task RefreshPeerChatAsync() => StartPeerChatActionOwned(() => RunPeerChatReadAsync(ReadPeerAccountsAsync));
    [RelayCommand(CanExecute = nameof(CanSelectPeerChatConversation))]
    private Task RefreshPeerChatAccountAsync() => StartPeerChatActionOwned(() => RunPeerChatReadAsync(current => ReadPeerConversationsAsync(0, current)));
    [RelayCommand(CanExecute = nameof(CanPreviousPeerChatConversations))]
    private Task PreviousPeerChatConversationsAsync() => StartPeerChatActionOwned(() => RunPeerChatReadAsync(current => ReadPeerConversationsAsync(Math.Max(0, peerChat.ConversationOffset - PeerChatPageSize), current)));
    [RelayCommand(CanExecute = nameof(CanNextPeerChatConversations))]
    private Task NextPeerChatConversationsAsync() => StartPeerChatActionOwned(() => RunPeerChatReadAsync(current => ReadPeerConversationsAsync(checked(peerChat.ConversationOffset + PeerChatPageSize), current)));
    private bool CanSelectPeerConversation(PeerChatConversationRow? row) => CanSelectPeerChatConversation && row is not null && peerChat.Conversations.Any(item => ReferenceEquals(item, row));
    [RelayCommand(CanExecute = nameof(CanSelectPeerConversation))]
    private Task SelectPeerChatConversationAsync(PeerChatConversationRow? row) => StartPeerChatActionOwned(async () =>
    {
        if (!CanSelectPeerConversation(row)) return;
        RevokePeerChatConsent(); checked { peerChatSelectionRevision++; }
        peerChatSelectedConversation = row; peerChatHistoryOpen = false;
        peerChat = peerChat with { Messages = [], MessageOffset = 0, MoreMessages = false, Scope = new object() };
        await RunPeerChatReadAsync(current => ReadPeerMessagesAsync(0, current));
    });
    [RelayCommand(CanExecute = nameof(CanPreviousPeerChatMessages))]
    private Task PreviousPeerChatMessagesAsync() => StartPeerChatActionOwned(() => RunPeerChatReadAsync(current => ReadPeerMessagesAsync(Math.Max(0, peerChat.MessageOffset - PeerChatPageSize), current)));
    [RelayCommand(CanExecute = nameof(CanNextPeerChatMessages))]
    private Task NextPeerChatMessagesAsync() => StartPeerChatActionOwned(() => RunPeerChatReadAsync(current => ReadPeerMessagesAsync(checked(peerChat.MessageOffset + PeerChatPageSize), current)));

    private async Task RunPeerChatReadAsync(Func<Func<bool>, Task> read, Func<bool>? applyIf = null,
        PeerChatRouteRead? routeRead = null)
    {
        if (!CanRefreshPeerChat || !(applyIf?.Invoke() ?? true)) return;
        if (routeRead is null) peerChatRouteRead = null;
        var route = peerChatRouteRevision; var operation = checked(++peerChatOperationRevision); var selection = peerChatSelectionRevision;
        if (routeRead is not null) routeRead.OperationRevision = operation;
        bool Current() => IsPeerChatActor && IsPeerChatWorkspaceVisible && route == peerChatRouteRevision && operation == peerChatOperationRevision &&
            selection == peerChatSelectionRevision && (applyIf?.Invoke() ?? true);
        Exception? first = null; peerChat = peerChat with { IsBusy = true, Status = PeerText("loading") };
        try { NotifyPeerChat(); if (Current()) await read(Current); }
        catch (Exception error)
        {
            first = error; peerChatOriginalFailure ??= error;
            if (Current()) peerChat = peerChat with { Conversations = [], Messages = [], Scope = null, Status = PeerText("held") };
        }
        finally
        {
            if (operation == peerChatOperationRevision) peerChat = peerChat with { IsBusy = false };
            if (IsPeerChatActor) try { NotifyPeerChat(); if (route != peerChatRouteRevision && IsPeerChatWorkspaceVisible && !peerChat.IsBusy) LoadCurrentPeerChatWorkspaceRoute(selectedNavigationItem); } catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        // Observation data only, after all original finally notifications. A consumer
        // must additionally join this exact full original Task successfully and recheck it.
        if (routeRead is not null && ReferenceEquals(peerChatRouteRead, routeRead) && Current() &&
            !peerChatNotificationDebt && !peerChat.IsBusy && peerChat.Scope is not null && peerChatReadStore is not null)
            routeRead.Publication = new(peerChat, peerChatReadStore, peerChatSelectedAccount, peerChatSelectedConversation);
    }
    private async Task ReadPeerAccountsAsync(Func<bool> current)
    {
        var store = PeerHistoryStore!;
        var before = await store.ReadPeerChatStoreVersionAsync(CancellationToken.None);
        if (!current()) return;
        var accounts = await store.ReadPeerChatAccountsAsync(CancellationToken.None);
        if (!current()) return;
        var after = await store.ReadPeerChatStoreVersionAsync(CancellationToken.None);
        if (!current()) return;
        var copiedAccounts = CapturePeerWindow(accounts, LocalPeerChatInput.MaximumAccounts);
        if (before != after || copiedAccounts.Any(item => item.Version.Source.OriginalStoreEpoch != after.OriginalStoreEpoch || item.Version.Source.StoreNamespace != after.StoreNamespace))
            throw new InvalidDataException("The original peer accounts changed during their observation.");
        var rows = Array.AsReadOnly(copiedAccounts.Where(item => item.RemovedAtUtc is null).Select(item => new PeerChatAccountRow(item, item.Provider.DisplayName.Length == 0 ? item.Provider.UserId : item.Provider.DisplayName, item.Provider.Endpoint)).ToArray());
        peerChatReadStore = after;
        peerChatSelectedAccount = rows.FirstOrDefault(item => item.Original.Version.Source == peerChatPreferredAccount);
        peerChatSelectedConversation = null;
        peerChat = peerChat with { Accounts = rows, Conversations = [], Messages = [], Scope = new object(), Status = rows.Count == 0 ? PeerText("no-accounts") : PeerText("local-history") };
        // An explicit stable read can recover UI notification debt, but never an unknown native credential write.
        PublishPeerChatNotifications(true);
        if (current() && peerChatSelectedAccount is not null) await ReadPeerConversationsAsync(0, current);
    }
    private async Task ReadPeerConversationsAsync(int offset, Func<bool> current)
    {
        var account = peerChatSelectedAccount; if (account is null) return;
        var page = await PeerHistoryStore!.ReadPeerChatConversationsAsync(account.Original.Version.Source, new(offset, PeerChatPageSize), CancellationToken.None);
        if (!current() || !ReferenceEquals(account, peerChatSelectedAccount)) return;
        var copied = ValidatePeerPage(page, offset);
        var rows = Array.AsReadOnly(copied.Select(CreatePeerConversationRow).ToArray());
        peerChatSelectedConversation = null;
        peerChat = peerChat with { Conversations = rows, Messages = [], ConversationOffset = offset, MessageOffset = 0,
            MoreConversations = page.HasMore, MoreMessages = false, Scope = new object(), Status = PeerText("local-history") };
        PublishPeerChatNotifications(true);
    }
    private async Task ReadPeerMessagesAsync(int offset, Func<bool> current)
    {
        var row = peerChatSelectedConversation; if (row is null) return;
        var store = PeerHistoryStore!;
        var page = await store.ReadPeerChatMessagesAsync(row.Original.Version.Source, new(offset, PeerChatPageSize), CancellationToken.None);
        if (!current() || !ReferenceEquals(row, peerChatSelectedConversation)) return;
        var observed = await store.ObservePeerChatConversationAsync(row.Original.Version.Source, CancellationToken.None);
        if (!current() || !ReferenceEquals(row, peerChatSelectedConversation)) return;
        if (observed.Disposition != PeerChatSourceDisposition.Available || observed.Original?.Version != row.Original.Version)
            throw new InvalidDataException("The original peer conversation changed during its observation.");
        var copied = ValidatePeerPage(page, offset);
        var rows = Array.AsReadOnly(copied.Select(item => CreatePeerMessageRow(item, row.Original, peerChatSelectedAccount?.Original.Provider.UserId)).ToArray());
        peerChat = peerChat with { Messages = rows, MessageOffset = offset, MoreMessages = page.HasMore, Scope = new object(), Status = PeerText("partial") };
        PublishPeerChatNotifications(true);
    }
    private PeerChatConversationRow CreatePeerConversationRow(PeerChatConversationSnapshot item) =>
        new(item, item.Title.Length == 0 ? PeerText("untitled") : item.Title,
            item.Encryption == PeerChatEncryptionState.NotRequired ? PeerText("partial") : PeerText("locked"), PeerText("select-conversation"));
    private PeerChatMessageRow CreatePeerMessageRow(PeerChatMessageSnapshot item, PeerChatConversationSnapshot conversation, string? user) =>
        new(item, item.SenderId,
            item.Kind == PeerChatContentKind.PlainText && conversation.Encryption == PeerChatEncryptionState.NotRequired ? item.Content :
                PeerText(item.Kind == PeerChatContentKind.Redacted ? "redacted" : item.Kind == PeerChatContentKind.Unsupported ? "unsupported" : "locked"),
            item.SentAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            item.Kind == PeerChatContentKind.PlainText && conversation.Encryption == PeerChatEncryptionState.NotRequired
                ? (item.SenderId == user ? ChatMessageRole.Outgoing : ChatMessageRole.Incoming) : ChatMessageRole.Notice);

    private static T[] ValidatePeerPage<T>(PeerChatHistoryPage<T> page, int offset)
    {
        var copied = CapturePeerWindow(page.Items, PeerChatPageSize);
        if (page.Disposition != PeerChatSourceDisposition.Available || page.Offset != offset || page.Limit != PeerChatPageSize || page.Total < 0 ||
            page.HasMore && copied.Length != PeerChatPageSize)
            throw new InvalidDataException("The original peer history window is unavailable or incomplete.");
        return copied;
    }
    private static T[] CapturePeerWindow<T>(IReadOnlyList<T> original, int ceiling)
    {
        ArgumentNullException.ThrowIfNull(original);
        var count = original.Count;
        if (count < 0 || count > ceiling) throw new InvalidDataException("The original peer window exceeds its presentation bound.");
        // A bounded sentinel detects changed/custom collections without allocating from a second untrusted Count.
        var copied = original.Take(ceiling + 1).ToArray();
        if (copied.Length != count) throw new InvalidDataException("The original peer window changed during copying.");
        return copied;
    }

    [RelayCommand(CanExecute = nameof(CanRefreshPeerChat))]
    private void ShowPeerChatHistory() { if (!CanRefreshPeerChat) return; peerChatHistoryOpen = true; NotifyPeerChat(); }
    [RelayCommand(CanExecute = nameof(CanRefreshPeerChat))]
    private void ClosePeerChatHistory() { if (!CanRefreshPeerChat) return; peerChatHistoryOpen = false; NotifyPeerChat(); }

    // Pure current-selection port for a future independently owned Journal link action.
    // It grants no write, transport, navigation or restored-source authority.
    private PeerChatOriginalSelection? CaptureCurrentPeerChatSelection(PeerChatMessageRow? borrowedMessage = null)
    {
        if (!CanSelectPeerChatConversation || peerChat.Scope is not { } scope || peerChatSelectedAccount is not { } account ||
            peerChatSelectedConversation is not { } conversation ||
            !peerChat.Accounts.Any(row => ReferenceEquals(row, account)) ||
            !peerChat.Conversations.Any(row => ReferenceEquals(row, conversation)) ||
            conversation.Original.Version.Source.Account != account.Original.Version.Source ||
            borrowedMessage is not null && (!peerChat.Messages.Any(row => ReferenceEquals(row, borrowedMessage)) ||
                borrowedMessage.Original.Version.Source.Conversation != conversation.Original.Version.Source)) return null;
        return new(this, account, conversation, borrowedMessage, scope, peerChatRouteRevision, peerChatSelectionRevision);
    }
    private bool IsCurrentPeerChatSelection(PeerChatOriginalSelection borrowed) =>
        ReferenceEquals(borrowed.Owner, this) && CanSelectPeerChatConversation &&
        borrowed.RouteRevision == peerChatRouteRevision && borrowed.SelectionRevision == peerChatSelectionRevision &&
        ReferenceEquals(borrowed.PublicationScope, peerChat.Scope) && ReferenceEquals(borrowed.Account, peerChatSelectedAccount) &&
        ReferenceEquals(borrowed.Conversation, peerChatSelectedConversation) &&
        (borrowed.Message is null || peerChat.Messages.Any(row => ReferenceEquals(row, borrowed.Message)));

    [RelayCommand(CanExecute = nameof(CanReviewPeerChatAccountRemoval))]
    private void ReviewPeerChatAccountRemoval()
    {
        if (!CanReviewPeerChatAccountRemoval || peerChatSelectedAccount is not { } account ||
            PeerHistoryStore is not { } store || peerChatReadStore is not { } version || peerChat.Scope is not { } scope) return;
        var review = new PeerChatLocalHistoryRemovalReview(statusPresentationActor!, store, LocalPeerChatInput.Capture(version),
            account, selectedNavigationItem, scope, peerChatRouteRevision, peerChatOperationRevision, peerChatSelectionRevision);
        RevokePeerChatConsent(); // No active provider work is admitted by the quiescent local-removal gate.
        peerChatLocalHistoryRemovalReview = review;
        NotifyPeerChat();
    }
    [RelayCommand(CanExecute = nameof(CanConfirmPeerChatAccountRemoval))]
    private void CancelPeerChatAccountRemoval()
    {
        if (!CanConfirmPeerChatAccountRemoval) return;
        RevokePeerChatConsent();
        peerChatLocalHistoryRemovalReview = null;
        NotifyPeerChat();
    }
    [RelayCommand(CanExecute = nameof(CanConfirmPeerChatAccountRemoval))]
    private Task ConfirmPeerChatAccountRemovalAsync() => StartPeerChatActionOwned(RunPeerChatAccountRemovalAsync);
    private async Task RunPeerChatAccountRemovalAsync()
    {
        if (!CanConfirmPeerChatAccountRemoval || peerChatLocalHistoryRemovalReview is not { } review ||
            !IsCurrentPeerChatLocalHistoryRemovalReview(review)) return;
        var expected = LocalPeerChatInput.Capture(review.Account.Original.Version);
        var operation = checked(++peerChatOperationRevision); var refreshingRemovedAccount = false; var acknowledged = false;
        bool OwnsOperation() => IsPeerChatActor && ReferenceEquals(statusPresentationActor, review.Actor) &&
            ReferenceEquals(PeerHistoryStore, review.Store) && peerChatOperationRevision == operation;
        bool Current() => OwnsOperation() && IsPeerChatWorkspaceVisible &&
            ReferenceEquals(selectedNavigationItem, review.Navigation) && peerChatRouteRevision == review.RouteRevision &&
            peerChatSelectionRevision == review.SelectionRevision && !peerChatNotificationDebt &&
            peerChatReadStore is { } live && live.OriginalStoreEpoch == review.StoreVersion.OriginalStoreEpoch &&
            live.StoreNamespace == review.StoreVersion.StoreNamespace &&
            (ReferenceEquals(peerChatSelectedAccount, review.Account) && ReferenceEquals(peerChat.Scope, review.Scope) ||
                refreshingRemovedAccount && peerChatSelectedAccount is null);
        RevokePeerChatConsent(); peerChatLocalHistoryRemovalReview = null; peerChatRouteRead = null;
        // This separate reviewed consent is captured before any notification.
        // Existing selection/route/shutdown hooks revoke it before their callbacks.
        var cleanupConsent = review.RemoveCredential ? peerChatCredentialCleanupConsent = new() : null;
        SecureStorageRemovalResult? credentialOutcome = null;
        var credentialCleanupSettled = false;
        string CredentialOutcomeText() => PeerText(credentialOutcome switch
        {
            SecureStorageRemovalResult.Removed => "local-account-credential-removed",
            SecureStorageRemovalResult.Missing => "local-account-credential-missing",
            SecureStorageRemovalResult.Changed => "local-account-credential-changed",
            _ => "local-account-removed"
        });
        Exception? first = null;
        peerChat = peerChat with { IsBusy = true, Status = PeerText("removing-local-account") };
        try
        {
            NotifyPeerChat(); if (!Current()) return;
            async Task<PeerChatMutationResult> ForgetOriginalAsync()
            {
                if (!Current()) throw new InvalidOperationException("The reviewed local account removal is no longer current.");
                cleanupConsent?.RequireCurrent();
                PeerChatMutationResult removed;
                try { removed = await review.Store.ForgetPeerChatAccountAsync(expected, CancellationToken.None); }
                catch (PeerChatAcknowledgedCleanupException error)
                {
                    peerChatAcknowledged = error.Acknowledged; peerChatWriteUncertain = true;
                    acknowledged = PeerMatrixAccountSessions.IsOriginalRemovedAccountAcknowledgement(expected, error.Acknowledged);
                    throw; // SQL ACK with unresolved physical cleanup never starts native removal.
                }
                catch (PeerChatCommitUncertainException) { peerChatWriteUncertain = true; throw; }
                peerChatAcknowledged = removed; // Actual store receipt precedes refresh or notification callbacks.
                if (removed.Disposition != PeerChatMutationDisposition.Acknowledged)
                {
                    if (Current()) peerChat = peerChat with { Status = PeerText("remove-local-account-changed") };
                    return removed; // A changed original never selects another account or retries its mutation.
                }
                if (!PeerMatrixAccountSessions.IsOriginalRemovedAccountAcknowledgement(expected, removed))
                {
                    peerChatWriteUncertain = true;
                    throw new InvalidDataException("The original local peer account removal receipt is unavailable.");
                }
                acknowledged = true;
                return removed;
            }
            if (cleanupConsent is null) await ForgetOriginalAsync();
            else
            {
                var sessions = peerMatrixSessions ?? throw new PlatformNotSupportedException(
                    "The original credential owner is unavailable on this device.");
                async Task<PeerChatMutationResult> ForgetOnOriginalActorAsync()
                {
                    PeerChatMutationResult? originalAck = null;
                    await InvokeBackgroundOwnedUiTaskAsync(async () => { originalAck = await ForgetOriginalAsync(); });
                    return originalAck ?? throw new InvalidDataException("The original account removal Task has no receipt.");
                }
                credentialOutcome = await sessions.ForgetWithOriginalCredentialRetirementAsync(
                    expected, cleanupConsent, ForgetOnOriginalActorAsync, CancellationToken.None);
                credentialCleanupSettled = true; // The full original native loan returned before UI refresh.
            }
            if (!acknowledged || !Current()) return;
            peerChatPreferredAccount = null;
            // Only this direct original read may clear our captured removed selection.
            // Original route/selection/operation counters still reject every newer read or choice.
            refreshingRemovedAccount = true;
            await ReadPeerAccountsAsync(Current);
            if (Current()) peerChat = peerChat with { Status = CredentialOutcomeText() };
        }
        catch (PlatformNotSupportedException error) when (cleanupConsent is not null && !acknowledged)
        {
            first = error; peerChatOriginalFailure ??= error;
            if (Current()) peerChat = peerChat with { Status = PeerText("credential-cleanup-unsupported") };
        }
        catch (Exception error)
        {
            first = error; peerChatOriginalFailure ??= error;
            if (error is PeerMatrixCredentialRetirementException native) credentialOutcome = native.ActualResult;
            if (cleanupConsent is not null && !credentialCleanupSettled && OwnsOperation() &&
                (acknowledged || peerMatrixSessions is { IsPhysicallyQuiescent: false })) peerChatWriteUncertain = true;
            if (Current()) peerChat = peerChat with { Status = cleanupConsent is not null && credentialCleanupSettled
                ? CredentialOutcomeText() + " " + PeerText("credential-result-refresh-held")
                : PeerText(cleanupConsent is null ?
                    peerChatWriteUncertain ? "write-held" : acknowledged ? "removed-local-account-refresh-held" : "remove-local-account-held" :
                    credentialOutcome == SecureStorageRemovalResult.Removed ? "credential-removed-cleanup-held" :
                    acknowledged ? "removed-local-account-credential-held" : "credential-cleanup-held") };
        }
        finally
        {
            cleanupConsent?.Revoke();
            if (ReferenceEquals(peerChatCredentialCleanupConsent, cleanupConsent)) peerChatCredentialCleanupConsent = null;
            if (OwnsOperation())
            {
                peerChat = peerChat with { IsBusy = false };
                try
                {
                    NotifyPeerChat();
                    if (OwnsOperation() && review.RouteRevision != peerChatRouteRevision && IsPeerChatWorkspaceVisible && !peerChat.IsBusy)
                        LoadCurrentPeerChatWorkspaceRoute(selectedNavigationItem);
                }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    [RelayCommand(CanExecute = nameof(CanReviewPeerChatConversationRemoval))]
    private void ReviewPeerChatConversationRemoval()
    {
        if (!CanReviewPeerChatConversationRemoval || peerChatSelectedAccount is not { } account ||
            peerChatSelectedConversation is not { } conversation ||
            PeerHistoryStore is not { } store || peerChatReadStore is not { } version ||
            peerChat.Scope is not { } scope) return;
        // Capture the original on-device target once, before any review callback.
        var expected = LocalPeerChatInput.Capture(conversation.Original.Version);
        peerChatLocalHistoryRemovalReview = new(statusPresentationActor!, store, LocalPeerChatInput.Capture(version),
            account, selectedNavigationItem, scope, peerChatRouteRevision, peerChatOperationRevision,
            peerChatSelectionRevision, Conversation: conversation, ConversationVersion: expected);
        NotifyPeerChat();
    }

    [RelayCommand(CanExecute = nameof(IsPeerChatLocalHistoryRemovalReviewOpen))]
    private void CancelPeerChatLocalHistoryRemoval()
    {
        if (!IsPeerChatLocalHistoryRemovalReviewOpen || peerChatLocalHistoryRemovalReview is not { } review) return;
        if (review.Conversation is null) { CancelPeerChatAccountRemoval(); return; }
        // Local conversation review never revokes an authenticated provider session.
        peerChatLocalHistoryRemovalReview = null;
        NotifyPeerChat();
    }

    [RelayCommand(CanExecute = nameof(CanConfirmPeerChatConversationRemoval))]
    private Task ConfirmPeerChatConversationRemovalAsync()
    {
        var review = peerChatLocalHistoryRemovalReview;
        if (!CanConfirmPeerChatConversationRemoval || review?.ConversationVersion is null) return Task.CompletedTask;
        return StartPeerChatActionOwned(() => RunPeerChatConversationRemovalAsync(review));
    }

    private async Task RunPeerChatConversationRemovalAsync(PeerChatLocalHistoryRemovalReview review)
    {
        if (!ReferenceEquals(peerChatLocalHistoryRemovalReview, review) ||
            !CanConfirmPeerChatConversationRemoval || !IsCurrentPeerChatLocalHistoryRemovalReview(review) ||
            review.ConversationVersion is not { } expected) return;
        var operation = checked(++peerChatOperationRevision);
        var refreshing = false;
        var acknowledged = false;
        PeerChatMutationResult? originalReceipt = null;
        bool OwnsOperation() => IsPeerChatActor && ReferenceEquals(statusPresentationActor, review.Actor) &&
            ReferenceEquals(PeerHistoryStore, review.Store) && peerChatOperationRevision == operation;
        bool Current() => OwnsOperation() && IsPeerChatWorkspaceVisible &&
            ReferenceEquals(selectedNavigationItem, review.Navigation) && peerChatRouteRevision == review.RouteRevision &&
            peerChatSelectionRevision == review.SelectionRevision && !peerChatNotificationDebt &&
            peerChatReadStore is { } live && live.OriginalStoreEpoch == review.StoreVersion.OriginalStoreEpoch &&
            live.StoreNamespace == review.StoreVersion.StoreNamespace &&
            (peerMatrixSessions is null || peerMatrixSessions.IsPhysicallyQuiescent) &&
            (!refreshing
                ? ReferenceEquals(peerChatSelectedAccount, review.Account) &&
                  ReferenceEquals(peerChatSelectedConversation, review.Conversation) &&
                  ReferenceEquals(peerChat.Scope, review.Scope)
                : peerChatSelectedAccount is null ||
                  peerChatSelectedAccount.Original.Version.Source == expected.Source.Account);
        bool IsOriginalReceipt(PeerChatMutationResult? receipt) =>
            receipt is { Disposition: PeerChatMutationDisposition.Acknowledged, Account: null, Store: { } store } &&
            store.OriginalStoreEpoch == review.StoreVersion.OriginalStoreEpoch &&
            store.StoreNamespace == review.StoreVersion.StoreNamespace &&
            store.Revision > review.StoreVersion.Revision;
        peerChatLocalHistoryRemovalReview = null;
        peerChatRouteRead = null;
        Exception? first = null;
        peerChat = peerChat with { IsBusy = true, Status = PeerText("removing-local-conversation") };
        try
        {
            NotifyPeerChat();
            if (!Current()) return;
            try
            {
                originalReceipt = await review.Store.ForgetPeerChatConversationAsync(expected, CancellationToken.None);
            }
            catch (PeerChatAcknowledgedCleanupException error)
            {
                originalReceipt = error.Acknowledged;
                acknowledged = IsOriginalReceipt(originalReceipt);
                if (OwnsOperation()) peerChatAcknowledged = originalReceipt;
                peerChatWriteUncertain = true;
                throw; // Real commit ACK does not acknowledge physical cleanup or permit replay.
            }
            catch
            {
                // This original VM still owns the same store even if a newer read/selection
                // superseded presentation. An unreceived write must keep later mutations held.
                peerChatWriteUncertain = true;
                throw; // No raw result from the original call; do not infer that nothing changed.
            }
            if (OwnsOperation()) peerChatAcknowledged = originalReceipt;
            if (originalReceipt is null ||
                originalReceipt.Disposition is not (PeerChatMutationDisposition.Acknowledged or
                    PeerChatMutationDisposition.OriginalChanged or PeerChatMutationDisposition.CreationConflict))
            {
                peerChatWriteUncertain = true;
                throw new InvalidDataException("The original conversation history removal has no recognized receipt.");
            }
            if (originalReceipt.Disposition != PeerChatMutationDisposition.Acknowledged)
            {
                if (Current()) peerChat = peerChat with { Status = PeerText("remove-local-conversation-changed") };
                return;
            }
            if (!IsOriginalReceipt(originalReceipt))
            {
                peerChatWriteUncertain = true;
                throw new InvalidDataException("The original conversation history removal receipt is unavailable.");
            }
            acknowledged = true; // This exact versioned store call, not list absence, received the ACK.
            if (!Current()) return;
            // The mutation advanced the account revision. Read actual new account/conversation rows;
            // never synthesize an unchanged selected account or retarget original Journal links.
            refreshing = true;
            await ReadPeerAccountsAsync(Current);
            if (Current()) peerChat = peerChat with { Status = PeerText("local-conversation-removed") };
        }
        catch (Exception error)
        {
            first = error; peerChatOriginalFailure ??= error;
            if (Current()) peerChat = peerChat with { Status = PeerText(peerChatWriteUncertain
                ? acknowledged ? "local-conversation-removal-cleanup-held" : "local-conversation-removal-outcome-unknown"
                : acknowledged ? "removed-local-conversation-refresh-held" : "remove-local-conversation-held") };
        }
        finally
        {
            if (OwnsOperation())
            {
                peerChat = peerChat with { IsBusy = false };
                try
                {
                    NotifyPeerChat();
                    if (OwnsOperation() && review.RouteRevision != peerChatRouteRevision &&
                        IsPeerChatWorkspaceVisible && !peerChat.IsBusy)
                        LoadCurrentPeerChatWorkspaceRoute(selectedNavigationItem);
                }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    [RelayCommand(CanExecute = nameof(CanConnectPeerChatAccount))]
    private Task ConnectPeerChatAccountAsync() => StartPeerChatActionOwned(RunPeerAccountConnectionAsync);
    [RelayCommand(CanExecute = nameof(CanSyncPeerChatAccount))]
    private Task SyncPeerChatAccountAsync() => StartPeerChatActionOwned(RunPeerAccountSyncAsync);

    private async Task RunPeerAccountConnectionAsync()
    {
        if (!CanConnectPeerChatAccount || PeerHistoryStore is not { } store || peerMatrixSessions is not { } sessions || peerChatReadStore is not { } expectedStore) return;
        PeerChatAccountDraft provider;
        try { provider = LocalPeerChatInput.Capture(new PeerChatAccountDraft(LocalPeerChatInput.MatrixProtocolId, peerChatEndpoint, peerChatUser, peerChatDevice, peerChatDisplayName)); }
        catch (ArgumentException) { peerChat = peerChat with { Status = PeerText("invalid-account") }; NotifyPeerChat(); return; }
        var token = peerChatToken; peerChatToken = "";
        var operationId = Guid.NewGuid().ToString("N");
        var route = peerChatRouteRevision; var operation = checked(++peerChatOperationRevision); var selection = peerChatSelectionRevision;
        RevokePeerChatConsent(); var consent = peerChatConsent = new(); Exception? first = null;
        bool Current() => consent.IsCurrent && IsPeerChatActor && IsPeerChatWorkspaceVisible && route == peerChatRouteRevision &&
            operation == peerChatOperationRevision && selection == peerChatSelectionRevision && peerChatAccountConsent;
        peerChat = peerChat with { IsBusy = true, Status = PeerText("verifying") };
        try
        {
            NotifyPeerChat(); if (!Current()) return;
            await sessions.WithCandidateAsync(provider, token, consent, async owner =>
            {
                var source = new MatrixPeerChatSyncSource(owner);
                await source.VerifyIdentityAsync(CancellationToken.None).ConfigureAwait(false);
                return true;
            }, CancellationToken.None);
            if (!Current()) return;
            PeerChatMutationResult recorded;
            try { recorded = await store.RecordPeerChatAccountAsync(expectedStore, operationId, provider, CancellationToken.None); }
            catch (PeerChatAcknowledgedCleanupException error) { peerChatAcknowledged = error.Acknowledged; peerChatWriteUncertain = true; throw; }
            catch (PeerChatCommitUncertainException) { peerChatWriteUncertain = true; throw; }
            peerChatAcknowledged = recorded; // Actual storage ACK before any UI/native-secret callback.
            if (recorded.Disposition != PeerChatMutationDisposition.Acknowledged || recorded.Account is not { } account)
                throw new InvalidOperationException("The original peer account could not be recorded conditionally.");
            peerChatPreferredAccount = account.Version.Source;
            if (!Current()) return; // A metadata ACK alone never authorizes or claims a native session.
            try { await sessions.RememberVerifiedCredentialAsync(account.Version.Source, token, consent, CancellationToken.None); }
            catch { peerChatWriteUncertain = true; throw; } // Never compensate by deleting metadata or a native winner.
            if (!Current()) return;
            peerChatWriteUncertain = false;
            await ReadPeerAccountsAsync(Current);
            if (Current()) peerChat = peerChat with { Status = PeerText("verified") };
        }
        catch (Exception error)
        {
            first = error; peerChatOriginalFailure ??= error;
            if (Current()) peerChat = peerChat with { Status = PeerText(peerChatWriteUncertain ? "write-held" : "connection-held") };
        }
        finally
        {
            token = ""; consent.Revoke(); if (ReferenceEquals(peerChatConsent, consent)) peerChatConsent = null;
            if (operation == peerChatOperationRevision) peerChat = peerChat with { IsBusy = false };
            if (IsPeerChatActor) try { NotifyPeerChat(); if (route != peerChatRouteRevision && IsPeerChatWorkspaceVisible && !peerChat.IsBusy) LoadCurrentPeerChatWorkspaceRoute(selectedNavigationItem); } catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
    private async Task RunPeerAccountSyncAsync()
    {
        if (!CanSyncPeerChatAccount || PeerHistoryStore is not { } store || peerMatrixSessions is not { } sessions || peerChatSelectedAccount is not { } account) return;
        var route = peerChatRouteRevision; var operation = checked(++peerChatOperationRevision); var selection = peerChatSelectionRevision;
        var expected = LocalPeerChatInput.Capture(account.Original.Version); var operationId = Guid.NewGuid().ToString("N");
        var states = new Dictionary<string, PeerChatEncryptionState>(StringComparer.Ordinal);
        foreach (var row in peerChat.Conversations) states.Add(row.Original.ProviderConversationId, row.Original.Encryption);
        RevokePeerChatConsent(); var consent = peerChatConsent = new(); Exception? first = null; var acknowledgedRefresh = false;
        bool Current() => consent.IsCurrent && IsPeerChatActor && IsPeerChatWorkspaceVisible && route == peerChatRouteRevision &&
            operation == peerChatOperationRevision && selection == peerChatSelectionRevision && peerChatAccountConsent &&
            (ReferenceEquals(account, peerChatSelectedAccount) || acknowledgedRefresh && peerChatSelectedAccount?.Original.Version.Source == expected.Source);
        peerChat = peerChat with { IsBusy = true, Status = PeerText("syncing") };
        try
        {
            NotifyPeerChat(); if (!Current()) return;
            var batch = await sessions.WithStoredAsync(account.Original, consent, states, owner =>
                new MatrixPeerChatSyncSource(owner).ReadNextBatchAsync(operationId, account.Original.SyncCursor, CancellationToken.None), CancellationToken.None);
            if (!Current()) return;
            PeerChatMutationResult applied;
            try { applied = await store.ApplyPeerChatBatchAsync(expected, batch, CancellationToken.None); }
            catch (PeerChatAcknowledgedCleanupException error) { peerChatAcknowledged = error.Acknowledged; peerChatWriteUncertain = true; throw; }
            catch (PeerChatCommitUncertainException) { peerChatWriteUncertain = true; throw; }
            peerChatAcknowledged = applied; // Cursor/content ACK is retained before publication and refresh callbacks.
            if (applied.Disposition != PeerChatMutationDisposition.Acknowledged)
                throw new InvalidOperationException("The original peer cursor or account changed before acknowledgement.");
            if (!Current()) return;
            peerChatWriteUncertain = false; acknowledgedRefresh = true;
            await ReadPeerAccountsAsync(Current);
            if (Current())
                peerChat = peerChat with { Status = PeerText("partial") };
        }
        catch (Exception error)
        {
            first = error; peerChatOriginalFailure ??= error;
            if (Current()) peerChat = peerChat with { Status = PeerText(peerChatWriteUncertain ? "write-held" : "connection-held") };
        }
        finally
        {
            consent.Revoke(); if (ReferenceEquals(peerChatConsent, consent)) peerChatConsent = null;
            if (operation == peerChatOperationRevision) peerChat = peerChat with { IsBusy = false };
            if (IsPeerChatActor) try { NotifyPeerChat(); if (route != peerChatRouteRevision && IsPeerChatWorkspaceVisible && !peerChat.IsBusy) LoadCurrentPeerChatWorkspaceRoute(selectedNavigationItem); } catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    [RelayCommand(CanExecute = nameof(CanSendPeerChatTextMessage))]
    private Task SendPeerChatTextMessageAsync() => StartPeerChatActionOwned(RunPeerChatSendTextMessageAsync);

    private async Task RunPeerChatSendTextMessageAsync()
    {
        if (!CanSendPeerChatTextMessage || peerMatrixSessions is not { } sessions ||
            peerChatSelectedAccount is not { } account || peerChatSelectedConversation is not { } conversation)
            return;

        if (conversation.Original.Encryption != PeerChatEncryptionState.NotRequired)
        {
            peerChat = peerChat with { Status = PeerText("locked") };
            NotifyPeerChat();
            return;
        }

        var draftText = peerChatComposeDraftText.Trim();
        var transactionId = "tapal-mtx-" + Guid.NewGuid().ToString("N");
        var draft = new MatrixTextMessageDraft(conversation.Original.ProviderConversationId, transactionId, draftText);
        var route = peerChatRouteRevision;
        var operation = checked(++peerChatOperationRevision);
        var selection = peerChatSelectionRevision;
        var states = new Dictionary<string, PeerChatEncryptionState>(StringComparer.Ordinal);
        foreach (var row in peerChat.Conversations)
            states[row.Original.ProviderConversationId] = row.Original.Encryption;
        RevokePeerChatConsent();
        var consent = peerChatConsent = new();
        Exception? first = null;
        bool Current() => consent.IsCurrent && IsPeerChatActor && IsPeerChatWorkspaceVisible &&
            route == peerChatRouteRevision && operation == peerChatOperationRevision &&
            selection == peerChatSelectionRevision && peerChatAccountConsent &&
            ReferenceEquals(account, peerChatSelectedAccount) &&
            ReferenceEquals(conversation, peerChatSelectedConversation);

        peerChat = peerChat with { IsBusy = true, Status = "Sending Matrix message…" };
        try
        {
            NotifyPeerChat();
            if (!Current()) return;

            var receipt = await sessions.WithStoredPlaintextSendAsync(
                account.Original,
                consent,
                states,
                owner => new MatrixPeerChatSyncSource(owner).SendTextMessageAsync(draft, CancellationToken.None),
                CancellationToken.None);

            lastPeerChatSendReceipt = receipt;
            if (!Current()) return;

            switch (receipt.Outcome)
            {
                case MatrixSendOutcome.Acknowledged:
                    peerChatWriteUncertain = false;
                    peerChatComposeDraftText = "";
                    peerChat = peerChat with { Status = $"Matrix message sent ({receipt.ProviderEventId ?? transactionId})." };
                    break;
                case MatrixSendOutcome.AcknowledgedWithCleanupFailure:
                    peerChatWriteUncertain = true;
                    peerChat = peerChat with { Status = $"Matrix message acknowledged ({receipt.ProviderEventId ?? transactionId}), but response cleanup failed; do not auto-retry." };
                    break;
                case MatrixSendOutcome.PossibleEntryUnknown:
                    peerChatWriteUncertain = true;
                    peerChat = peerChat with { Status = "Matrix send entry outcome is unknown; held without automatic retry." };
                    break;
                case MatrixSendOutcome.RejectedByServer:
                    peerChatWriteUncertain = false;
                    peerChat = peerChat with { Status = $"Matrix server rejected send ({receipt.Failure?.ToString() ?? receipt.StatusCode?.ToString() ?? "rejected"})." };
                    break;
                default:
                    peerChatWriteUncertain = false;
                    peerChat = peerChat with { Status = "Matrix send did not enter transport; draft preserved." };
                    break;
            }
        }
        catch (Exception error)
        {
            first = error;
            peerChatOriginalFailure ??= error;
            if (Current()) peerChat = peerChat with { Status = PeerText(peerChatWriteUncertain ? "write-held" : "connection-held") };
        }
        finally
        {
            consent.Revoke();
            if (ReferenceEquals(peerChatConsent, consent)) peerChatConsent = null;
            if (operation == peerChatOperationRevision) peerChat = peerChat with { IsBusy = false };
            if (IsPeerChatActor)
                try
                {
                    NotifyPeerChat();
                    if (route != peerChatRouteRevision && IsPeerChatWorkspaceVisible && !peerChat.IsBusy)
                        LoadCurrentPeerChatWorkspaceRoute(selectedNavigationItem);
                }
                catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private TapalPeerChatAdvisoryGuardService? peerChatAdvisoryGuardService;
    private TapalChatEnterprisePolicyService? peerChatEnterprisePolicyService;

    internal TapalPeerChatAdvisoryGuardService PeerChatAdvisoryGuards =>
        peerChatAdvisoryGuardService ??= new TapalPeerChatAdvisoryGuardService();

    internal TapalChatEnterprisePolicyService PeerChatEnterprisePolicy =>
        peerChatEnterprisePolicyService ??= new TapalChatEnterprisePolicyService();

    internal MatrixAdvisoryGuardDecision ValidatePeerChatEncryptedReplacement(
        string? originalRoomId,
        string? replacementRoomId,
        string? originalSender,
        string? replacementSender,
        string? originalEventId,
        string? targetEventId,
        string? replacementEventId,
        bool originalWasEncrypted,
        bool replacementIsEncrypted) =>
        PeerChatAdvisoryGuards.ValidateEncryptedReplacement(
            originalRoomId,
            replacementRoomId,
            originalSender,
            replacementSender,
            originalEventId,
            targetEventId,
            replacementEventId,
            originalWasEncrypted,
            replacementIsEncrypted);

    internal MatrixAdvisoryGuardDecision ValidatePeerChatSenderBinding(
        string? claimedOuterSender,
        string? authenticatedKeyOwner,
        bool keyOwnershipVerified) =>
        PeerChatAdvisoryGuards.ValidateVerifiedSenderBinding(
            claimedOuterSender,
            authenticatedKeyOwner,
            keyOwnershipVerified);

    internal MatrixAdvisoryGuardDecision ValidatePeerChatIdentityKeyBundle(MatrixIdentityKeyBundle? bundle) =>
        PeerChatAdvisoryGuards.ValidateIdentityKeyBundle(bundle);
}
