// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Modules.Chat;

namespace Tapal.App.ViewModels;

public sealed record PeerChatAccountRow(PeerChatAccountSnapshot Original, string Title, string Detail);
public sealed record PeerChatConversationRow(PeerChatConversationSnapshot Original, string Title, string DetailText,
    string SelectionAccessibleLabel) : IChatConversationPresentation
{
    public string Id => Original.Version.Source.ConversationId;
}
public sealed record PeerChatMessageRow(PeerChatMessageSnapshot Original, string SpeakerLabel, string Text,
    string DetailText, ChatMessageRole Role) : IChatMessagePresentation
{
    public string Id => Original.Version.Source.MessageId;
}
public sealed record PeerChatWorkspaceState(IReadOnlyList<PeerChatAccountRow> Accounts,
    IReadOnlyList<PeerChatConversationRow> Conversations, IReadOnlyList<PeerChatMessageRow> Messages,
    int ConversationOffset, int MessageOffset, bool MoreConversations, bool MoreMessages,
    bool IsBusy, string Status, object? Scope);

/// <summary>Borrowed UI observation only. Persistence must reobserve the exact original store claims.</summary>
internal sealed record PeerChatOriginalSelection(MainWindowViewModel Owner, PeerChatAccountRow Account,
    PeerChatConversationRow Conversation, PeerChatMessageRow? Message, object PublicationScope,
    long RouteRevision, long SelectionRevision);

/// <summary>Pure bounded host publication. Shared ChatView owns templates, layout and observation lifetime.</summary>
public sealed class PeerChatWorkspacePresentation : IChatPresentation
{
    private readonly MainWindowViewModel owner;
    internal PeerChatWorkspacePresentation(MainWindowViewModel owner) => this.owner = owner;
    public event PropertyChangedEventHandler? PropertyChanged;
    public ChatText Text { get; internal set; } = new("", "", "", "", "", "", "", "", "", "");
    public ChatPresentationTemplates? Templates { get; internal set; }
    public string ReadOnlyNotice { get; internal set; } = "";
    public bool IsAdmitted => owner.IsPeerChatPresentationCurrent;
    public object? PresentationScope => IsAdmitted ? owner.PeerChat.Scope : null;
    public IReadOnlyList<IChatConversationPresentation> Conversations => IsAdmitted ? owner.PeerChat.Conversations : [];
    public IReadOnlyList<IChatMessagePresentation> Messages => IsAdmitted ? owner.PeerChat.Messages : [];
    public IChatConversationPresentation? SelectedConversation => IsAdmitted ? owner.PeerChatSelectedConversation : null;
    public string DraftText
    {
        get => "";
        set { Dispatcher.UIThread.VerifyAccess(); if (!string.IsNullOrEmpty(value)) throw new InvalidOperationException("Peer sending is not available in this history view."); }
    }
    public int MaximumDraftCharacters => 1;
    public bool IsAvailable => IsAdmitted;
    public bool IsBusy => owner.PeerChat.IsBusy;
    public bool CanSend => false;
    public bool CanCancel => false;
    public bool CanSelectConversation => owner.CanSelectPeerChatConversation;
    public string StatusText => owner.PeerChat.Status;
    public string ErrorText => "";
    public string AdmissionText => ReadOnlyNotice;
    public string DisclosureText => "";
    public ICommand? OpenHistoryCommand => owner.ShowPeerChatHistoryCommand;
    public ICommand? SendCommand => null;
    public ICommand? CancelCommand => null;
    public ICommand? SelectConversationCommand => owner.SelectPeerChatConversationCommand;
    public ChatTextRenderingMode TextRenderingMode => ChatTextRenderingMode.HostTemplates;
    internal void NotifyPublished() => PropertyChanged?.Invoke(this, new(string.Empty));
}
