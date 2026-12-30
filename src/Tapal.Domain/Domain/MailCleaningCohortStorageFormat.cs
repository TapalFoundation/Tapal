// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

/// <summary>Closed source syntax and logical payload accounting only. No
/// stored root, classification, receipt or bound grants live authority.</summary>
public static class MailCleaningCohortStorageFormat
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public const int SourceCatalog = 121;
    public const string MigrationId = "0121_mail_cleaning_cohorts";
    public const string CohortsTable = "mail_cleaning_cohorts";
    public const string MembersTable = "mail_cleaning_cohort_members";
    public const string BatchesTable = "mail_cleaning_cohort_batches";
    public const int KnownTableCount = 135, SelectedTableCount = 134;
    public const ushort CohortsKnownTableId = 132, MembersKnownTableId = 133,
        BatchesKnownTableId = 134;
    public const int CohortsSelectedOrdinal = 131, MembersSelectedOrdinal = 132,
        BatchesSelectedOrdinal = 133, ParentIdentityMapKind = 12;
    public const int Capture = 107, CaptureMailHistory = 108, CaptureMailBodyHistory = 109;
    public const int RulesSource = 5, RulesArchive = 5, SqlTable = 12, QueuedSql = 12,
        LogicalSection = 7, PhotoScope = 13, LinkedIntentSchema = 4, LinkedHistorySchema = 5;
    public const int MaximumChildRows = OriginalMailingListCleaningLimits.MaximumCompleteRows;
    public const int SourceIdentityCharacters = 1000;
    public const int HashCharacters = 64, CanonicalIdentityCharacters = 32;
    public const int FingerprintScratchBytes = 4096;

    public static bool IsSourceCatalog(int? value) => value == SourceCatalog;
    public static bool IsCapture(int? value) => value is Capture or CaptureMailHistory or CaptureMailBodyHistory;
    public static int InheritedCapture(int value) => value switch
    { Capture => 14, CaptureMailHistory => 15, CaptureMailBodyHistory => 16,
        _ => throw new InvalidDataException("Unknown frozen Cleaning capture context.") };

    public static bool IsCanonicalId(string? value) => Guid.TryParseExact(value,"N",out var id) &&
        id != Guid.Empty && id.ToString("N") == value;
    public static bool IsHash(string? value) => value is { Length: HashCharacters } &&
        value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static int StrictUtf8ByteCount(string value) => StrictUtf8.GetByteCount(value);

    public static bool IsLink(OriginalCleaningCohortBatchLink? link) => link is not null &&
        IsCanonicalId(link.CohortId) && IsCanonicalId(link.BatchId) &&
        link.ParentRevision > 0 && link.ReviewGeneration > 0 &&
        IsHash(link.MembershipFingerprint) && IsHash(link.ReviewFingerprint) &&
        link.FirstOrdinal >= 0 && link.MemberCount is > 0 and <= MaximumChildRows &&
        link.FirstOrdinal <= long.MaxValue-link.MemberCount &&
        OriginalCleaningDurableFormat.IsFolderReference(link.DestinationFolderId) &&
        OriginalCleaningDurableFormat.IsFolderReference(link.DestinationProviderPath) &&
        link.Attempts is { Count:>0 and <=MaximumChildRows } && link.Attempts.Count<=link.MemberCount &&
        link.Attempts.All(attempt=>attempt is not null && attempt.Ordinal>=link.FirstOrdinal &&
            attempt.Ordinal<link.FirstOrdinal+link.MemberCount && IsOperationId(attempt.OperationId) && IsSourceIdentity(attempt.AccountId) && IsSourceIdentity(attempt.MessageId) &&
            IsCanonicalId(attempt.MessageLocalIncarnationToken)) &&
        link.Attempts.Select(attempt=>attempt.Ordinal).Distinct().Count()==link.Attempts.Count &&
        link.Attempts.Select(attempt=>attempt.OperationId).Distinct(StringComparer.Ordinal).Count()==link.Attempts.Count;

    public static bool IsOperationId(string? value) => IsCanonicalId(value) ||
        value is not null && (value.StartsWith("move-",StringComparison.Ordinal) && IsCanonicalId(value[5..]) ||
            value.StartsWith("delete-",StringComparison.Ordinal) && IsCanonicalId(value[7..]) ||
            value.StartsWith("archive-",StringComparison.Ordinal) && IsCanonicalId(value[8..]));

    private static bool IsSourceIdentity(string? value) => value is {Length:>0 and <=SourceIdentityCharacters} &&
        value.Trim()==value && OriginalCleaningDurableFormat.IsFolderReference(value);

    public static OriginalCleaningCohortBatchLink? SnapshotLink(OriginalCleaningCohortBatchLink? link)
    {
        if(link is null)return null;
        if(!IsLink(link))throw new ArgumentException("The exact linked child is invalid.",nameof(link));
        return link with {Attempts=Array.AsReadOnly(link.Attempts.Select(attempt=>attempt with {}).ToArray())};
    }

    public static bool SameLink(OriginalCleaningCohortBatchLink? a,OriginalCleaningCohortBatchLink? b) =>
        a is null ? b is null : b is not null && a.CohortId==b.CohortId && a.BatchId==b.BatchId &&
        a.ParentRevision==b.ParentRevision && a.ReviewGeneration==b.ReviewGeneration &&
        a.MembershipFingerprint==b.MembershipFingerprint && a.ReviewFingerprint==b.ReviewFingerprint &&
        a.FirstOrdinal==b.FirstOrdinal && a.MemberCount==b.MemberCount &&
        a.DestinationFolderId==b.DestinationFolderId && a.DestinationProviderPath==b.DestinationProviderPath &&
        a.UsesPublishedHeaders==b.UsesPublishedHeaders && a.Attempts.SequenceEqual(b.Attempts);

    // The original final predicate's ONE exact equality policy. Do not replace
    // it with JSON(summary): several of these properties deliberately ignore JSON.
    public static bool SameReviewedSummary(MailMessageSummary a, MailMessageSummary b) =>
        b.To is not null && b.Cc is not null && a.Id == b.Id && a.AccountId == b.AccountId && a.FolderId == b.FolderId &&
        a.LocalIncarnationToken == b.LocalIncarnationToken && a.ProviderMessageId == b.ProviderMessageId &&
        a.From == b.From && a.To.SequenceEqual(b.To, StringComparer.Ordinal) && a.Cc.SequenceEqual(b.Cc, StringComparer.Ordinal) &&
        a.Subject == b.Subject && a.BodyPreview == b.BodyPreview && a.Date.EqualsExact(b.Date) &&
        a.HasKnownDate == b.HasKnownDate && a.IsRead == b.IsRead && a.IsFlagged == b.IsFlagged &&
        a.HasAttachments == b.HasAttachments && a.ThreadId == b.ThreadId &&
        a.MailingListEvidence == b.MailingListEvidence && a.CategoryEvidence == b.CategoryEvidence &&
        a.RecordedImportance == b.RecordedImportance;

    /// <summary>Exact review DATA fingerprint, never positive source authority.
    /// The original final owner still re-reads and checks its whole predicate.</summary>
    public static string CreateReviewFingerprint(OriginalMailingListCleaningScope scope,
        string databaseEpoch, long ordinal, OriginalMailingListCleaningRow row,
        OriginalCleaningProtectionHeaderObservation? headers, bool publishedHeaders)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(row);
        using var hash = new Fingerprint("tapal:mail-cleaning-review:v1");
        hash.Text(databaseEpoch); hash.Number(ordinal);
        hash.Text(scope.AccountId); hash.Text(scope.ExpectedAccountIncarnationId);
        hash.Text(scope.ExpectedLocalAccountGeneration); hash.Number((int)scope.ExpectedProviderKind);
        hash.Text(scope.SourceFolderId); hash.Text(scope.ObservedListId);
        hash.Text(row.Source.AccountId); hash.Text(row.Source.AccountIncarnationId);
        hash.Text(row.Source.MessageId); hash.Text(row.Source.MessageLocalIncarnationToken);
        var s = row.Summary;
        hash.Text(s.Id); hash.Text(s.AccountId); hash.Text(s.FolderId);
        hash.Text(s.LocalIncarnationToken); hash.Text(s.ProviderMessageId);
        hash.Text(s.From); hash.Texts(s.To); hash.Texts(s.Cc);
        hash.Text(s.Subject); hash.Text(s.BodyPreview);
        hash.Number(s.Date.Ticks); hash.Number(s.Date.Offset.Ticks);
        hash.Flag(s.HasKnownDate); hash.Flag(s.IsRead); hash.Flag(s.IsFlagged);
        hash.Flag(s.HasAttachments); hash.Text(s.ThreadId);
        hash.Number(s.MailingListEvidence is null ? -1 : (int)s.MailingListEvidence.Source);
        hash.Text(s.MailingListEvidence?.ObservedListId);
        hash.Number(s.CategoryEvidence is null ? -1 : (int)s.CategoryEvidence.Source);
        hash.Text(s.CategoryEvidence?.Key); hash.Number((int)s.RecordedImportance);
        hash.Text(row.ContentWitness); hash.Text(row.RawPointerWitness); hash.Text(row.RawMimeSha256);
        hash.Flag(publishedHeaders); hash.Flag(headers is not null);
        if (headers is not null)
        { hash.Text(headers.RawSha256); hash.Text(headers.ListId); hash.Text(headers.ListUnsubscribe); }
        return hash.Complete();
    }

    public static string CreateAbsentReviewFingerprint(OriginalMailingListFrozenCohort parent,
        OriginalMailingListFrozenMember member, MailCleaningMemberReview classification)
    {
        if (classification is not (MailCleaningMemberReview.Unknown or MailCleaningMemberReview.ChangedMissing))
            throw new ArgumentException("A missing source cannot be eligible or protected.", nameof(classification));
        using var hash = new Fingerprint("tapal:mail-cleaning-review-absent:v1");
        hash.Text(parent.Id); hash.Text(parent.SourceDatabaseEpoch); hash.Text(parent.MembershipFingerprint);
        hash.Number(parent.ReviewGeneration); hash.Flag(parent.UsesPublishedHeaders);
        hash.Number(member.Ordinal); hash.Text(member.MessageId); hash.Text(member.MessageLocalIncarnationToken);
        hash.Number((int)classification);
        return hash.Complete();
    }

    /// <summary>Small purpose-only framed digest. Callers pre-admit the existing
    /// strings,4096-byte scratch,encoder/hash and64-character output destinations.
    /// No whole UTF8 field array or reflection serializer is produced.</summary>
    public sealed class Fingerprint : IDisposable
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] scratch = new byte[FingerprintScratchBytes];
        private readonly Encoder encoder = Utf8.GetEncoder();
        private bool completed;
        public Fingerprint(string domain) { Text(domain); }
        public void Number(long value)
        {
            if (completed) throw new InvalidOperationException("A completed Cleaning fingerprint cannot be reused.");
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value); hash.AppendData(bytes);
        }
        public void Flag(bool value) => Number(value ? 1 : 0);
        public void Texts(IReadOnlyList<string> values)
        {
            ArgumentNullException.ThrowIfNull(values); Number(values.Count);
            foreach (var value in values) Text(value);
        }
        public void Text(string? value)
        {
            if (completed) throw new InvalidOperationException("A completed Cleaning fingerprint cannot be reused.");
            if (value is null) { Number(-1); return; }
            Number(Utf8.GetByteCount(value));
            encoder.Reset(); var remaining = value.AsSpan();
            while (!remaining.IsEmpty)
            {
                encoder.Convert(remaining, scratch, true, out var characters, out var bytes, out _);
                if (characters == 0 && bytes == 0) throw new InvalidDataException("The Cleaning fingerprint input cannot advance.");
                hash.AppendData(scratch.AsSpan(0, bytes)); remaining = remaining[characters..];
            }
        }
        public string Complete()
        {
            if (completed) throw new InvalidOperationException("A completed Cleaning fingerprint cannot be reused.");
            completed = true; var bytes = hash.GetHashAndReset();
            try { return Convert.ToHexStringLower(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        public void Dispose() { hash.Dispose(); CryptographicOperations.ZeroMemory(scratch); }
    }

    /// <summary>Root-selected independent retained field/framing maxima, not
    /// preallocations, process heap or physical SQLite/WAL/disk reservations.</summary>
    public static MailCleaningCohortStorageBudget SelectedBudget { get; } = new(
        MaximumCohorts:64, MaximumParentBytes:8L*1024*1024,
        MaximumMembers:1_000_000, MaximumMemberBytes:1024L*1024*1024,
        MaximumBatches:65_536, MaximumBatchBytes:256L*1024*1024,
        MaximumIntentBytes:1024L*1024*1024, MaximumReceiptBytes:2L*1024*1024*1024,
        MaximumStoredBytes:4L*1024*1024*1024, MaximumWorkingBytes:1024L*1024*1024);
}

/// <summary>Logical limits must be selected after exact row/codec/native
/// overlap derivation. These counters are not disk reservations or heap bounds.</summary>
public sealed record MailCleaningCohortStorageBudget(long MaximumCohorts,
    long MaximumParentBytes, long MaximumMembers, long MaximumMemberBytes, long MaximumBatches,
    long MaximumBatchBytes, long MaximumIntentBytes, long MaximumReceiptBytes,
    long MaximumStoredBytes, long MaximumWorkingBytes);

/// <summary>Monotonic admission for one original operation. No credit refund
/// from GC, another Source4 call, disposed inputs or an unknown child.</summary>
public sealed class MailCleaningCohortStorageAdmission
{
    private readonly MailCleaningCohortStorageBudget budget;
    public long Cohorts { get; private set; }
    public long ParentBytes { get; private set; }
    public long Members { get; private set; }
    public long MemberBytes { get; private set; }
    public long Batches { get; private set; }
    public long BatchBytes { get; private set; }
    public long IntentBytes { get; private set; }
    public long ReceiptBytes { get; private set; }
    public long WorkingBytes { get; private set; }
    public long StoredBytes => checked(ParentBytes+MemberBytes+BatchBytes+IntentBytes+ReceiptBytes);
    public MailCleaningCohortStorageAdmission(MailCleaningCohortStorageBudget selectedBudget)
    {
        ArgumentNullException.ThrowIfNull(selectedBudget);
        if (selectedBudget.MaximumCohorts<=0 || selectedBudget.MaximumParentBytes<=0 ||
            selectedBudget.MaximumMembers<=0 || selectedBudget.MaximumMemberBytes<=0 ||
            selectedBudget.MaximumBatches<=0 || selectedBudget.MaximumBatchBytes<=0 ||
            selectedBudget.MaximumIntentBytes<=0 || selectedBudget.MaximumReceiptBytes<=0 ||
            selectedBudget.MaximumStoredBytes<=0 || selectedBudget.MaximumWorkingBytes<=0)
            throw new ArgumentException("A positive selected frozen Cleaning policy is required.",nameof(selectedBudget));
        budget=selectedBudget;
    }

    public bool Charge(long cohorts = 0, long parentBytes = 0,
        long members = 0, long memberBytes = 0, long batches = 0, long batchBytes = 0,
        long intentBytes = 0, long receiptBytes = 0, long workingBytes = 0)
    {
        if (cohorts < 0 || parentBytes < 0 || members < 0 || memberBytes < 0 || batches < 0 || batchBytes < 0 || intentBytes < 0 ||
            receiptBytes < 0 || workingBytes < 0 ||
            cohorts > budget.MaximumCohorts-Cohorts || parentBytes > budget.MaximumParentBytes-ParentBytes ||
            members > budget.MaximumMembers-Members || memberBytes > budget.MaximumMemberBytes-MemberBytes ||
            batches > budget.MaximumBatches-Batches || batchBytes > budget.MaximumBatchBytes-BatchBytes ||
            intentBytes > budget.MaximumIntentBytes-IntentBytes ||
            receiptBytes > budget.MaximumReceiptBytes-ReceiptBytes || workingBytes > budget.MaximumWorkingBytes-WorkingBytes)
            return false;
        var addedStored=checked(parentBytes+memberBytes+batchBytes+intentBytes+receiptBytes);
        if(addedStored>budget.MaximumStoredBytes-StoredBytes)return false;
        Cohorts += cohorts; ParentBytes += parentBytes;
        Members += members; MemberBytes += memberBytes; Batches += batches; BatchBytes += batchBytes;
        IntentBytes += intentBytes; ReceiptBytes += receiptBytes; WorkingBytes += workingBytes;
        return true;
    }
}
