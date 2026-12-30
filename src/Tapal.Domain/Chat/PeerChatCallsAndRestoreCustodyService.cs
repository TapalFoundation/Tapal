// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;

namespace Tapal.Core.Chat;

public sealed record ImportedPeerChatMessageRecord(
    string ImportedMessageId,
    string ImportedConversationId,
    string SenderHandle,
    string RedactedPreview,
    DateTimeOffset SentAtUtc);

public sealed record ImportedPeerChatConversationRecord(
    string ImportedConversationId,
    string ImportedAccountId,
    string Title,
    string? ForeignSyncCursor);

public sealed record ImportedPeerChatJournalLink(
    string ForeignDisplayId,
    string NoteTitle,
    string OriginalMessageId);

public sealed record ImportedPeerChatSnapshot(
    string ImportedNamespaceId,
    string ImportedAccountId,
    string? ForeignCredentialKeyName,
    IReadOnlyList<ImportedPeerChatConversationRecord> Conversations,
    IReadOnlyList<ImportedPeerChatMessageRecord> Messages,
    IReadOnlyList<ImportedPeerChatJournalLink> JournalLinks);

public sealed record NormalizedInertPeerChatConversation(
    string LocalConversationIncarnationId,
    string OriginalImportedConversationId,
    string Title,
    bool IsInertImported,
    bool SyncPermitted,
    bool ReplayPermitted,
    bool CredentialBound);

public sealed record NormalizedInertPeerChatMessage(
    string LocalMessageIncarnationId,
    string LocalConversationIncarnationId,
    string OriginalImportedMessageId,
    string SenderHandle,
    string RedactedPreview,
    DateTimeOffset SentAtUtc);

public sealed record NormalizedInertPeerChatJournalLink(
    string LocalLinkId,
    string LocalMessageIncarnationId,
    string ForeignDisplayIdPreservedAsLabel,
    string NoteTitle,
    bool HasAtomicityClaimAcrossStores);

public sealed record NormalizedInertPeerChatRestoreResult(
    string LocalNamespaceId,
    string LocalAccountIncarnationId,
    bool IsInertImported,
    bool SyncPermitted,
    bool ReplayPermitted,
    bool CredentialBound,
    bool RequiresFreshConsentAndAuth,
    IReadOnlyList<NormalizedInertPeerChatConversation> Conversations,
    IReadOnlyList<NormalizedInertPeerChatMessage> Messages,
    IReadOnlyList<NormalizedInertPeerChatJournalLink> JournalLinks);

/// <summary>
/// Normalizes imported Chat backups as strictly inert historical observations under fresh
/// local namespace and incarnation identities without inheriting sync, replay, or credentials.
/// </summary>
public static class PeerChatRestoreIdentityNormalizer
{
    public static NormalizedInertPeerChatRestoreResult NormalizeForInertImport(ImportedPeerChatSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.ImportedNamespaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.ImportedAccountId);

        if (snapshot.Conversations.Count == 0 && snapshot.Messages.Count == 0)
            throw new InvalidDataException("Empty peer chat restore observations cannot be admitted as non-empty history.");

        var localNamespaceId = MintDistinctToken("chat-ns", snapshot.ImportedNamespaceId);
        var localAccountId = MintDistinctToken("chat-acct", snapshot.ImportedAccountId);

        var conversationMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var conversations = new List<NormalizedInertPeerChatConversation>(snapshot.Conversations.Count);
        foreach (var conv in snapshot.Conversations)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(conv.ImportedConversationId);
            if (!conversationMap.ContainsKey(conv.ImportedConversationId))
            {
                var localConvId = MintDistinctToken("chat-conv", conv.ImportedConversationId);
                conversationMap.Add(conv.ImportedConversationId, localConvId);
                conversations.Add(new NormalizedInertPeerChatConversation(
                    localConvId,
                    conv.ImportedConversationId,
                    conv.Title,
                    IsInertImported: true,
                    SyncPermitted: false,
                    ReplayPermitted: false,
                    CredentialBound: false));
            }
        }

        var messageMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var messages = new List<NormalizedInertPeerChatMessage>(snapshot.Messages.Count);
        foreach (var msg in snapshot.Messages)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(msg.ImportedMessageId);
            if (!conversationMap.TryGetValue(msg.ImportedConversationId, out var localConvId))
                throw new InvalidDataException($"Message {msg.ImportedMessageId} references unknown imported conversation.");

            var localMsgId = MintDistinctToken("chat-msg", msg.ImportedMessageId);
            messageMap[msg.ImportedMessageId] = localMsgId;
            messages.Add(new NormalizedInertPeerChatMessage(
                localMsgId,
                localConvId,
                msg.ImportedMessageId,
                msg.SenderHandle,
                msg.RedactedPreview,
                msg.SentAtUtc));
        }

        var journalLinks = new List<NormalizedInertPeerChatJournalLink>(snapshot.JournalLinks.Count);
        foreach (var link in snapshot.JournalLinks)
        {
            if (!messageMap.TryGetValue(link.OriginalMessageId, out var localMsgId))
                throw new InvalidDataException($"Journal link references missing imported message {link.OriginalMessageId}.");

            journalLinks.Add(new NormalizedInertPeerChatJournalLink(
                MintDistinctToken("jlnk", link.ForeignDisplayId),
                localMsgId,
                link.ForeignDisplayId,
                link.NoteTitle,
                HasAtomicityClaimAcrossStores: false));
        }

        return new NormalizedInertPeerChatRestoreResult(
            localNamespaceId,
            localAccountId,
            IsInertImported: true,
            SyncPermitted: false,
            ReplayPermitted: false,
            CredentialBound: false,
            RequiresFreshConsentAndAuth: true,
            conversations,
            messages,
            journalLinks);
    }

    private static string MintDistinctToken(string prefix, string original)
    {
        for (var i = 0; i < 4; i++)
        {
            var token = $"{prefix}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
            if (!string.Equals(token, original, StringComparison.Ordinal))
                return token;
        }

        throw new InvalidOperationException("Failed to mint a collision-free local incarnation token.");
    }
}

public enum PeerChatMessageE2eeStatus
{
    Unverified = 0,
    Verified = 1,
    MembershipChangedHold = 2,
    PlaintextDowngradeRefused = 3
}

public sealed record PeerChatE2eeSendDecision(
    bool Permitted,
    PeerChatMessageE2eeStatus Status,
    string Reason);

/// <summary>
/// Explicitly separates local SQLite encryption, transport TLS, account authentication,
/// and per-room message E2EE session state so membership changes hold unverified sends.
/// </summary>
public sealed class PeerChatE2eeSessionBoundary
{
    public bool LocalSqlEncrypted { get; private set; }
    public bool TransportTlsVerified { get; private set; }
    public bool AccountAuthenticated { get; private set; }
    public long RoomMembershipEpoch { get; private set; }
    public PeerChatMessageE2eeStatus MessageE2eeStatus { get; private set; } = PeerChatMessageE2eeStatus.Unverified;
    public bool OutboundKeyShareValid { get; private set; }

    public void UpdateTransportAndStorageLayer(bool localSqlEncrypted, bool transportTlsVerified, bool accountAuthenticated)
    {
        LocalSqlEncrypted = localSqlEncrypted;
        TransportTlsVerified = transportTlsVerified;
        AccountAuthenticated = accountAuthenticated;
    }

    public void VerifyRoomE2eeKeys(long membershipEpoch)
    {
        if (membershipEpoch < RoomMembershipEpoch)
            throw new ArgumentOutOfRangeException(nameof(membershipEpoch), "Membership epoch cannot regress.");
        RoomMembershipEpoch = membershipEpoch;
        MessageE2eeStatus = PeerChatMessageE2eeStatus.Verified;
        OutboundKeyShareValid = true;
    }

    public void OnRoomMembershipChanged(long newMembershipEpoch)
    {
        if (newMembershipEpoch <= RoomMembershipEpoch)
            throw new ArgumentOutOfRangeException(nameof(newMembershipEpoch), "New membership epoch must advance.");

        RoomMembershipEpoch = newMembershipEpoch;
        OutboundKeyShareValid = false;
        MessageE2eeStatus = PeerChatMessageE2eeStatus.MembershipChangedHold;
    }

    public PeerChatE2eeSendDecision CanSendMessage(bool requireE2ee)
    {
        if (!TransportTlsVerified || !AccountAuthenticated)
        {
            return new(false, PeerChatMessageE2eeStatus.Unverified,
                "Transport TLS and account authentication must be verified before sending.");
        }

        if (requireE2ee && (!OutboundKeyShareValid || MessageE2eeStatus != PeerChatMessageE2eeStatus.Verified))
        {
            var status = MessageE2eeStatus == PeerChatMessageE2eeStatus.MembershipChangedHold
                ? PeerChatMessageE2eeStatus.MembershipChangedHold
                : PeerChatMessageE2eeStatus.PlaintextDowngradeRefused;
            return new(false, status,
                "E2EE room key verification is held after membership change or missing device verification; silent plaintext fallback is refused.");
        }

        return new(true, MessageE2eeStatus, "Send admitted under explicit security layer status.");
    }
}

public enum PeerCallState
{
    Idle = 0,
    Prejoin = 1,
    Ringing = 2,
    Connecting = 3,
    Live = 4,
    Interrupted = 5,
    Ended = 6,
    Declined = 7,
    Missed = 8
}

public enum CallMediaTrackKind
{
    Microphone = 0,
    Camera = 1,
    ScreenShare = 2
}

public enum CallMediaPermissionState
{
    Unknown = 0,
    Denied = 1,
    Granted = 2,
    Revoked = 3
}

public sealed record PeerCallStateSnapshot(
    string CallId,
    PeerCallState State,
    CallMediaPermissionState MicrophonePermission,
    CallMediaPermissionState CameraPermission,
    CallMediaPermissionState ScreenSharePermission,
    bool MicrophoneEnabled,
    bool CameraEnabled,
    bool ScreenShareEnabled,
    bool Muted,
    string? SelectedAudioDeviceId,
    string? SelectedVideoDeviceId,
    string? ScheduledCalendarEventId,
    string? StatusDetail);

public sealed class PeerCallSessionStateMachine
{
    private readonly string callId;
    private PeerCallState state = PeerCallState.Idle;
    private CallMediaPermissionState micPermission = CallMediaPermissionState.Unknown;
    private CallMediaPermissionState cameraPermission = CallMediaPermissionState.Unknown;
    private CallMediaPermissionState screenPermission = CallMediaPermissionState.Unknown;
    private bool micEnabled;
    private bool cameraEnabled;
    private bool screenEnabled;
    private bool muted;
    private string? audioDeviceId;
    private string? videoDeviceId;
    private string? calendarEventId;
    private string? statusDetail;

    public PeerCallSessionStateMachine(string callId, string? scheduledCalendarEventId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        this.callId = callId.Trim();
        calendarEventId = scheduledCalendarEventId;
    }

    public PeerCallStateSnapshot Current => new(
        callId, state, micPermission, cameraPermission, screenPermission,
        micEnabled, cameraEnabled, screenEnabled, muted, audioDeviceId, videoDeviceId,
        calendarEventId, statusDetail);

    public void SetPermission(CallMediaTrackKind track, CallMediaPermissionState permission)
    {
        switch (track)
        {
            case CallMediaTrackKind.Microphone:
                micPermission = permission;
                if (permission != CallMediaPermissionState.Granted) micEnabled = false;
                break;
            case CallMediaTrackKind.Camera:
                cameraPermission = permission;
                if (permission != CallMediaPermissionState.Granted) cameraEnabled = false;
                break;
            case CallMediaTrackKind.ScreenShare:
                screenPermission = permission;
                if (permission != CallMediaPermissionState.Granted) screenEnabled = false;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(track), track, null);
        }
    }

    public void EnterPrejoin(string? audioDevice = null, string? videoDevice = null)
    {
        state = PeerCallState.Prejoin;
        audioDeviceId = audioDevice;
        videoDeviceId = videoDevice;
        statusDetail = "Prejoin device and permission check ready.";
    }

    public void ReceiveInvitation()
    {
        state = PeerCallState.Ringing;
        statusDetail = "Incoming call ringing.";
    }

    public void DeclineInvitation()
    {
        micEnabled = false;
        cameraEnabled = false;
        screenEnabled = false;
        state = PeerCallState.Declined;
        statusDetail = "Call invitation declined.";
    }

    public void MarkMissed()
    {
        state = PeerCallState.Missed;
        statusDetail = "Call invitation missed.";
    }

    public void JoinAndConnect()
    {
        state = PeerCallState.Connecting;
        statusDetail = "Connecting call media.";
    }

    public void MarkLive()
    {
        if (state != PeerCallState.Connecting && state != PeerCallState.Interrupted)
            throw new InvalidOperationException("Call must be Connecting or Interrupted to enter Live state.");
        state = PeerCallState.Live;
        statusDetail = "Call live.";
    }

    public void MarkInterrupted(string reason)
    {
        state = PeerCallState.Interrupted;
        statusDetail = string.IsNullOrWhiteSpace(reason) ? "Call interrupted." : reason.Trim();
    }

    public void EndCall()
    {
        micEnabled = false;
        cameraEnabled = false;
        screenEnabled = false;
        state = PeerCallState.Ended;
        statusDetail = "Call ended cleanly.";
    }

    public bool TrySetTrackEnabled(CallMediaTrackKind track, bool enabled, out string? refusalReason)
    {
        if (!enabled)
        {
            SetTrackFlag(track, false);
            refusalReason = null;
            return true;
        }

        var perm = track switch
        {
            CallMediaTrackKind.Microphone => micPermission,
            CallMediaTrackKind.Camera => cameraPermission,
            CallMediaTrackKind.ScreenShare => screenPermission,
            _ => CallMediaPermissionState.Unknown
        };

        if (perm != CallMediaPermissionState.Granted)
        {
            refusalReason = $"{track} OS permission is {perm}; track cannot be enabled.";
            return false;
        }

        SetTrackFlag(track, true);
        refusalReason = null;
        return true;
    }

    public void SetMuted(bool isMuted) => muted = isMuted;
    public void SelectAudioDevice(string deviceId) => audioDeviceId = deviceId;
    public void SelectVideoDevice(string deviceId) => videoDeviceId = deviceId;

    private void SetTrackFlag(CallMediaTrackKind track, bool value)
    {
        switch (track)
        {
            case CallMediaTrackKind.Microphone: micEnabled = value; break;
            case CallMediaTrackKind.Camera: cameraEnabled = value; break;
            case CallMediaTrackKind.ScreenShare: screenEnabled = value; break;
        }
    }
}
