// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Chat.Abstractions;

namespace Tapal.Core.Contracts;

/// <summary>Known storage commit followed by failed original physical cleanup; never blindly replay.</summary>
public sealed class PeerChatAcknowledgedCleanupException(PeerChatMutationResult acknowledged, Exception cleanup)
    : IOException("The chat history change was saved, but its storage cleanup needs attention. Refresh the original account before another change.", cleanup)
{
    public PeerChatMutationResult Acknowledged { get; } = acknowledged;
}
public sealed class PeerChatCommitUncertainException(Exception failure)
    : IOException("Tapal could not confirm this history commit. Refresh the original account before retrying the explicit change.", failure)
{ }

/// <summary>Bounded pure input copying before SQL, transport or any current authority admission.</summary>
public static class LocalPeerChatInput
{
    public const string MatrixProtocolId = "matrix";
    public const int MaximumAccounts = 128;
    public const int MaximumIdentityCharacters = 1_000;
    public const int MaximumTitleCharacters = 512;
    public const int MaximumContentCharacters = 65_536;
    public const int MaximumCursorCharacters = 4_096;
    public const int MaximumConversationsPerBatch = 128;
    public const int MaximumMessagesPerBatch = 2_048;
    public const long MaximumBatchTextCharacters = 8 * 1024 * 1024;
    public const int MaximumPageSize = 100;

    public static PeerChatStoreVersion Capture(PeerChatStoreVersion value)
    {
        ArgumentNullException.ThrowIfNull(value); Hex(value.OriginalStoreEpoch); Hex(value.StoreNamespace); Revision(value.Revision);
        return value with { };
    }
    public static PeerChatAccountReference Capture(PeerChatAccountReference value)
    {
        ArgumentNullException.ThrowIfNull(value); Hex(value.OriginalStoreEpoch); Hex(value.StoreNamespace); Hex(value.AccountId); Hex(value.Incarnation);
        return value with { };
    }
    public static PeerChatAccountVersion Capture(PeerChatAccountVersion value)
    {
        ArgumentNullException.ThrowIfNull(value); Revision(value.Revision); return value with { Source = Capture(value.Source) };
    }
    public static PeerChatConversationReference Capture(PeerChatConversationReference value)
    {
        ArgumentNullException.ThrowIfNull(value); Hex(value.ConversationId); Hex(value.Incarnation);
        return value with { Account = Capture(value.Account) };
    }
    public static PeerChatMessageReference Capture(PeerChatMessageReference value)
    {
        ArgumentNullException.ThrowIfNull(value); Hex(value.MessageId); Hex(value.Incarnation);
        return value with { Conversation = Capture(value.Conversation) };
    }
    public static PeerChatConversationVersion Capture(PeerChatConversationVersion value)
    {
        ArgumentNullException.ThrowIfNull(value); Revision(value.Revision); return value with { Source = Capture(value.Source) };
    }
    public static PeerChatMessageVersion Capture(PeerChatMessageVersion value)
    {
        ArgumentNullException.ThrowIfNull(value); Revision(value.Revision); return value with { Source = Capture(value.Source) };
    }
    public static PeerChatAccountDraft Capture(PeerChatAccountDraft value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.ProtocolId != MatrixProtocolId) throw new ArgumentException("This peer protocol is not supported.", nameof(value));
        Identity(value.Endpoint); Identity(value.UserId); Identity(value.DeviceId); Text(value.DisplayName, MaximumTitleCharacters);
        if (!Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("Use the exact reviewed HTTPS peer endpoint without credentials, query or fragment.", nameof(value));
        return value with { };
    }
    public static PeerChatIncomingBatch Capture(PeerChatIncomingBatch value)
    {
        ArgumentNullException.ThrowIfNull(value); Hex(value.OperationId);
        if (value.ExpectedCursor is not null) Text(value.ExpectedCursor, MaximumCursorCharacters, false);
        Text(value.NextCursor, MaximumCursorCharacters, false);
        if (value.NextCursor.Length == 0 || value.ExpectedCursor is { Length: 0 })
            throw new ArgumentException("The peer sync cursor is unavailable.");
        ArgumentNullException.ThrowIfNull(value.Conversations);
        var conversationCount = value.Conversations.Count;
        if (conversationCount is < 0 or > MaximumConversationsPerBatch) throw new ArgumentException("This peer history batch is too large.");
        var result = new List<PeerChatIncomingConversation>(conversationCount);
        var rooms = new HashSet<string>(StringComparer.Ordinal); var count = 0; long text = value.NextCursor.Length + (value.ExpectedCursor?.Length ?? 0);
        foreach (var room in value.Conversations)
        {
            if (result.Count >= MaximumConversationsPerBatch) throw new ArgumentException("This peer history batch is too large.");
            ArgumentNullException.ThrowIfNull(room); Identity(room.ProviderConversationId); Text(room.Title, MaximumTitleCharacters);
            if (!Enum.IsDefined(room.Encryption)) throw new ArgumentException("This peer encryption observation is unsupported.");
            ArgumentNullException.ThrowIfNull(room.Messages);
            var messageCount = room.Messages.Count;
            if (!rooms.Add(room.ProviderConversationId) || messageCount < 0 || messageCount > MaximumMessagesPerBatch - count)
                throw new ArgumentException("This peer history batch has duplicate rooms or too many messages.");
            text = checked(text + room.ProviderConversationId.Length + room.Title.Length);
            var messages = new List<PeerChatIncomingMessage>(messageCount); var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var message in room.Messages)
            {
                if (count >= MaximumMessagesPerBatch) throw new ArgumentException("This peer history batch has too many messages.");
                count = checked(count + 1);
                ArgumentNullException.ThrowIfNull(message); Identity(message.ProviderEventId); Identity(message.SenderId);
                if (!ids.Add(message.ProviderEventId) || !Enum.IsDefined(message.Kind)) throw new ArgumentException("This peer event identity or kind is unsupported.");
                Text(message.Content, MaximumContentCharacters, true);
                if (message.Kind is PeerChatContentKind.Unsupported or PeerChatContentKind.Redacted && message.Content.Length != 0)
                    throw new ArgumentException("Unsupported or redacted content cannot become plain message text.");
                text = checked(text + message.ProviderEventId.Length + message.SenderId.Length + message.Content.Length);
                if (text > MaximumBatchTextCharacters) throw new ArgumentException("This peer history batch exceeds its text budget.");
                messages.Add(message with { });
            }
            result.Add(room with { Messages = Array.AsReadOnly(messages.ToArray()) });
        }
        if (text > MaximumBatchTextCharacters) throw new ArgumentException("This peer history batch exceeds its text budget.");
        return value with { Conversations = Array.AsReadOnly(result.ToArray()) };
    }
    public static PeerChatHistoryPageRequest Capture(PeerChatHistoryPageRequest value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Offset < 0 || value.Limit is < 1 or > MaximumPageSize) throw new ArgumentException("Choose a supported chat history page.");
        return value with { };
    }
    public static void Identity(string value)
    {
        Text(value, MaximumIdentityCharacters, false);
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim()) throw new ArgumentException("Use the exact original peer identity.");
    }
    public static void Hex(string value)
    {
        if (!PeerChatInputFormats.IsNonzeroLowercaseHex32(value))
            throw new ArgumentException("The original peer lifetime must be nonzero lowercase hexadecimal.");
    }
    private static void Revision(long value)
    {
        if (value < 0 || value == long.MaxValue) throw new ArgumentException("The peer history revision cannot be changed.");
    }
    public static void Text(string value, int maximum, bool multiline = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        var issue = PeerChatInputFormats.InspectText(value, maximum, allowMultiline: multiline);
        if (issue == PeerChatTextIssue.None) return;
        throw issue switch
        {
            PeerChatTextIssue.TooLong => new ArgumentException("The peer history field is too large."),
            PeerChatTextIssue.IncompleteSurrogatePair => new ArgumentException("The peer history field contains malformed Unicode."),
            _ => new ArgumentException("The peer history field has an unsupported character.")
        };
    }
}
