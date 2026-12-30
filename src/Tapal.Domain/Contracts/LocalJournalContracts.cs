using Innvt.Framework.Chat.Abstractions;

namespace Tapal.Core.Contracts;

/// <summary>Persisted identity claims only; a later read must verify the original profile and row.</summary>
public sealed record JournalEntryVersion(string DatabaseEpoch, string EntryId, string Incarnation, long Revision);

/// <summary>A private local entry. Deletion retains the original row and links for explicit restore.</summary>
public sealed record JournalEntry(string Id, string Incarnation, long Revision, DateOnly LocalDate,
    string Title, string Body, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? DeletedAtUtc);

// These values never grant a source read, navigation, write, provider request or restoration.
// Task claims retain their independent original store namespace and positive sequence.
// Peer-chat claims retain their original store namespace and every parent incarnation.
public abstract record JournalSourceReference;
public sealed record JournalDateReference(DateOnly Date) : JournalSourceReference;
public sealed record JournalMailReference(string DatabaseEpoch, MailSourceLifetimeClaim Source) : JournalSourceReference;
public sealed record JournalCalendarReference(string DatabaseEpoch, string EventId, string Incarnation) : JournalSourceReference;
public sealed record JournalEntryReference(string DatabaseEpoch, string EntryId, string Incarnation) : JournalSourceReference;
public sealed record JournalTaskReference(LocalTaskReference Source) : JournalSourceReference;
public sealed record JournalPeerConversationReference(PeerChatConversationReference Source) : JournalSourceReference;
public sealed record JournalPeerMessageReference(PeerChatMessageReference Source) : JournalSourceReference;

public sealed record JournalLink(string Id, JournalSourceReference Source);
public sealed record JournalEntrySnapshot(JournalEntryVersion Version, JournalEntry Entry, IReadOnlyList<JournalLink> Links);
public sealed record JournalEntryDraft(DateOnly LocalDate, string Title, string Body);
public sealed record JournalQuery(string SearchText = "", DateOnly? FromInclusive = null,
    DateOnly? ThroughInclusive = null, bool DeletedOnly = false)
{
    // One copied historical relationship filter; never source read or navigation authority.
    public LocalTaskReference? LinkedTask { get; init; }
    public JournalCalendarReference? LinkedCalendar { get; init; }
    public JournalMailReference? LinkedMail { get; init; }
    public JournalPeerConversationReference? LinkedPeerConversation { get; init; }
}
/// <summary>The same-read original profile identity, including a genuinely empty range.</summary>
public sealed record JournalRangeObservation(string DatabaseEpoch, PageResult<JournalEntrySnapshot> Page);

public enum JournalMutationDisposition { Acknowledged, OriginalChanged, SourceUnavailable, CreationConflict }
public sealed record JournalMutationResult(JournalMutationDisposition Disposition, JournalEntrySnapshot? Entry);

// A fresh original read of creation metadata, not a domain ACK or replay grant.
// An exact initial submission can still have a newer/deleted current entry;
// callers retain raw work and compare that actual version before retirement.
public enum JournalCreationReadDisposition { DifferentProfile, Absent, ExactSubmissionPresent, CreationConflict }
public sealed record JournalCreationObservation(string DatabaseEpoch, string CreationOperationId,
    JournalEntryDraft SubmittedDraft, JournalCreationReadDisposition Disposition, JournalEntrySnapshot? Entry)
{
    // Copied original submission only. It is not current Mail availability or permission.
    public JournalMailReference? InitialMailSource { get; init; }
}
public enum JournalSourceDisposition { Available, Unavailable }
public sealed record JournalSourceObservation(JournalSourceDisposition Disposition, JournalSourceReference Source);

/// <summary>Known commit followed by failed physical cleanup. This never invites a blind write retry.</summary>
public sealed class JournalAcknowledgedCleanupException(JournalMutationResult acknowledged, Exception cleanup)
    : IOException("The journal change was saved, but storage cleanup needs attention. Refresh the original entry before another change.", cleanup)
{
    public JournalMutationResult Acknowledged { get; } = acknowledged;
}

public sealed class JournalCommitUncertainException(Exception failure)
    : IOException("Tapal could not confirm the journal commit. Refresh the original entry before retrying the same explicit change.", failure)
{ }

/// <summary>One selected profile's encrypted SQL owner; no second document/store or provider route.</summary>
public interface ILocalJournalStore
{
    Task<PageResult<JournalEntrySnapshot>> SearchJournalAsync(JournalQuery query, PageRequest page, CancellationToken cancellationToken);
    Task<JournalRangeObservation> ReadJournalRangeAsync(JournalQuery query, PageRequest page, CancellationToken cancellationToken);
    Task<JournalEntrySnapshot?> GetJournalEntryAsync(string entryId, CancellationToken cancellationToken);
    // Original owner/transaction retains its existing initialization semantics.
    // The creation query reads only; this is no cold/nonmigrating-open guarantee.
    Task<JournalCreationObservation> ObserveJournalCreationAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft submittedDraft, CancellationToken cancellationToken);
    Task<JournalMutationResult> CreateJournalEntryAsync(string creationOperationId, JournalEntryDraft draft, CancellationToken cancellationToken);
    Task<JournalMutationResult> CreateJournalEntryIfProfileCurrentAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft draft, CancellationToken cancellationToken);
    Task<JournalMutationResult> EditJournalEntryAsync(JournalEntryVersion expected, JournalEntryDraft draft, CancellationToken cancellationToken);
    Task<JournalMutationResult> SetJournalEntryDeletedAsync(JournalEntryVersion expected, bool deleted, CancellationToken cancellationToken);
    Task<JournalMutationResult> LinkJournalSourceAsync(JournalEntryVersion expected, JournalSourceReference source, CancellationToken cancellationToken);
    // Relationship acknowledgement is not Task availability. The original Task owner
    // must be observed separately before/after this conditional Journal-only write.
    Task<JournalMutationResult> LinkJournalTaskReferenceAsync(JournalEntryVersion expected, JournalTaskReference source, CancellationToken cancellationToken);
    Task<JournalMutationResult> UnlinkJournalSourceAsync(JournalEntryVersion expected, string linkId, CancellationToken cancellationToken);
    Task<JournalSourceObservation> ObserveJournalSourceAsync(JournalSourceReference source, CancellationToken cancellationToken);
}

/// <summary>Optional product capability: create one note and its initial exact Mail link in the same original transaction.</summary>
public interface ILocalJournalInitialMailSourceStore : ILocalJournalStore
{
    Task<JournalMutationResult> CreateJournalEntryWithInitialMailSourceIfProfileCurrentAsync(
        string expectedDatabaseEpoch, string creationOperationId, JournalEntryDraft draft,
        JournalMailReference initialMailSource, CancellationToken cancellationToken);
    Task<JournalCreationObservation> ObserveJournalCreationWithInitialMailSourceAsync(
        string expectedDatabaseEpoch, string creationOperationId, JournalEntryDraft submittedDraft,
        JournalMailReference initialMailSource, CancellationToken cancellationToken);
}

/// <summary>Closed, bounded input copying before any SQL or profile admission; no authority issuance.</summary>
public static class LocalJournalInput
{
    public const int MaximumTitleCharacters = 200;
    public const int MaximumBodyCharacters = 65_536;
    public const int MaximumLinksPerEntry = 64;
    public const int MaximumPageSize = 100;
    public const int MaximumIdentityCharacters = 1_000;
    public const int MaximumSearchCharacters = 200;

    public static JournalEntryDraft Capture(JournalEntryDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        Text(draft.Title, MaximumTitleCharacters, false);
        Text(draft.Body, MaximumBodyCharacters, true);
        if (string.IsNullOrWhiteSpace(draft.Title) && string.IsNullOrWhiteSpace(draft.Body))
            throw new ArgumentException("Write a title or a note before saving a journal entry.", nameof(draft));
        return draft with { };
    }

    public static JournalQuery Capture(JournalQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        Text(query.SearchText, MaximumSearchCharacters, false);
        if (query.FromInclusive is { } from && query.ThroughInclusive is { } through && from > through)
            throw new ArgumentException("The journal date range is reversed.", nameof(query));
        if ((query.LinkedTask is not null ? 1 : 0) + (query.LinkedCalendar is not null ? 1 : 0) +
            (query.LinkedMail is not null ? 1 : 0) + (query.LinkedPeerConversation is not null ? 1 : 0) > 1)
            throw new ArgumentException("Choose one linked Journal source filter.", nameof(query));
        return query with
        {
            LinkedTask = query.LinkedTask is { } task ? LocalTaskReferenceIdentity.Capture(task) : null,
            LinkedCalendar = query.LinkedCalendar is { } calendar ? (JournalCalendarReference)Capture(calendar) : null,
            LinkedMail = query.LinkedMail is { } mail ? (JournalMailReference)Capture(mail) : null,
            LinkedPeerConversation = query.LinkedPeerConversation is { } conversation
                ? (JournalPeerConversationReference)Capture(conversation) : null
        };
    }

    public static JournalEntryVersion Capture(JournalEntryVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        Hex(version.DatabaseEpoch); Identity(version.EntryId); Hex(version.Incarnation);
        if (version.Revision < 0 || version.Revision == long.MaxValue)
            throw new ArgumentException("The journal revision cannot be changed.", nameof(version));
        return version with { };
    }

    public static JournalSourceReference Capture(JournalSourceReference source)
    {
        ArgumentNullException.ThrowIfNull(source);
        switch (source)
        {
            case JournalDateReference date: return date with { };
            case JournalMailReference mail:
                Hex(mail.DatabaseEpoch); ArgumentNullException.ThrowIfNull(mail.Source);
                Identity(mail.Source.AccountId); Identity(mail.Source.MessageId);
                Hex(mail.Source.AccountIncarnationId); Identity(mail.Source.MessageLocalIncarnationToken, 128);
                return mail with { Source = mail.Source with { } };
            case JournalCalendarReference calendar:
                Hex(calendar.DatabaseEpoch); Identity(calendar.EventId); Hex(calendar.Incarnation);
                return calendar with { };
            case JournalEntryReference entry:
                Hex(entry.DatabaseEpoch); Identity(entry.EntryId); Hex(entry.Incarnation);
                return entry with { };
            case JournalTaskReference task:
                return task with { Source = LocalTaskReferenceIdentity.Capture(task.Source) };
            case JournalPeerConversationReference conversation:
                return conversation with { Source = LocalPeerChatInput.Capture(conversation.Source) };
            case JournalPeerMessageReference message:
                return message with { Source = LocalPeerChatInput.Capture(message.Source) };
            default: throw new ArgumentException("This source family has no supported original-identity link.", nameof(source));
        }
    }

    public static void Identity(string value, int maximum = MaximumIdentityCharacters)
    {
        Text(value, maximum, false);
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim())
            throw new ArgumentException("Use an exact original identity; it cannot be trimmed or substituted.");
    }

    public static void Hex(string value)
    {
        if (value is not { Length: 32 } || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            value.All(c => c == '0')) throw new ArgumentException("The original incarnation must be nonempty lowercase hexadecimal.");
    }

    private static void Text(string value, int maximum, bool multiline)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > maximum) throw new ArgumentException("The journal value exceeds its supported size.");
        for (var index = 0; index < value.Length; index++)
        {
            var c = value[index];
            if (char.IsControl(c) && !(multiline && c is '\r' or '\n' or '\t') || char.IsLowSurrogate(c))
                throw new ArgumentException("The journal value contains an unsupported character.");
            if (char.IsHighSurrogate(c) && (++index >= value.Length || !char.IsLowSurrogate(value[index])))
                throw new ArgumentException("The journal value contains malformed Unicode.");
        }
    }
}
