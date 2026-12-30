// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Closed product history data only. Validation cannot admit a provider read,
// resume a cursor, remap an account or retire an original operation.
public static class ImapHistoryLedgerPolicy
{
    private static InvalidDataException Invalid() => new("The historical-header ledger is not a complete closed original history.");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // Same session/interval fingerprints and columns from 111 through 123.
    // Restore always sets InertImported; this is no provider/cursor admission.
    public static bool IsSourceCatalog(int? catalog) => catalog is
        111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or
        MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or
        MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog;
    public static string Timestamp(DateTimeOffset value)
    {
        if (value.Offset != TimeSpan.Zero) throw Invalid();
        return value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }
    public static DateTimeOffset ParseTimestamp(string value)
    {
        if (value is null || value.Length != 28 || !DateTimeOffset.TryParseExact(value,
            "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ||
            Timestamp(parsed) != value) throw Invalid();
        return parsed;
    }
    public static ImapHistorySession CaptureSession(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row, "imap_history_sessions");
        var result = new ImapHistorySession(Text(row, "session_id")!,
            new ImapHistorySource(Text(row, "source_profile_epoch")!, Text(row, "account_id")!,
                Text(row, "account_incarnation_id")!, Text(row, "local_folder_id")!,
                Text(row, "folder_provider_path")!, Text(row, "writer_generation")!),
            (ImapHistoryTargetActivation)Number(row, "target_activation", 0, 1)!.Value,
            Number(row, "revision", 1, long.MaxValue - 1)!.Value,
            (ImapHistoryPhase)Number(row, "phase", 0, 4)!.Value,
            OptionalUid(row, "uid_validity"), OptionalUid(row, "high_water_exclusive"),
            checked((uint)Number(row, "scanned_through_uid", 0, uint.MaxValue - 1)!.Value),
            ParseTimestamp(Text(row, "created_at")!), ParseTimestamp(Text(row, "updated_at")!));
        ImapHistoryInput.Session(result); return result;
    }
    public static ImapHistoryIntervalRecord CaptureRecord(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row, "imap_history_intervals");
        var result = new ImapHistoryIntervalRecord(Text(row, "session_id")!, Text(row, "page_id")!,
            (ImapHistoryIntervalKind)Number(row, "row_kind", 0, 1)!.Value,
            checked((uint)Number(row, "observed_uid", 0, uint.MaxValue)!.Value),
            Number(row, "expected_revision", 1, long.MaxValue - 2)!.Value,
            checked((uint)Number(row, "uid_validity", 1, uint.MaxValue)!.Value),
            checked((uint)Number(row, "high_water_exclusive", 1, uint.MaxValue)!.Value),
            checked((uint)Number(row, "after_uid", 0, uint.MaxValue - 1)!.Value),
            checked((uint)Number(row, "through_uid", 0, uint.MaxValue - 1)!.Value),
            Text(row, "observed_uids", true), OptionalCount(row, "observed_count"),
            OptionalCount(row, "applied_count"), OptionalCount(row, "not_applied_count"),
            Text(row, "incoming_summary_id", true), Text(row, "decline_reason", true), Text(row, "candidate_message_id", true),
            OptionalCount(row, "parent_kind"), OptionalUid(row, "parent_uid", true), Text(row, "resolution_page_id", true),
            OptionalCount(row, "resolution_kind"), OptionalUid(row, "resolution_uid", true),
            ParseTimestamp(Text(row, "observed_at")!));
        ValidateRecord(result); return result;
    }
    private static void RequireRow(ProfileTransferSqlArchiveRow row, string name)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.TableName != name || !IsSourceCatalog(row.SourceCatalog)) throw Invalid();
        var policy = ProfileTransferSqlCarrierPolicy.Specification(name, row.SourceCatalog);
        if (row.SourceSchemaSha256 != policy.SchemaSha256 || row.Fields.Count != policy.Columns.Count) throw Invalid();
        for (var index = 0; index < row.Fields.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name) throw Invalid();
    }
    private static ProfileTransferSqlValue Field(ProfileTransferSqlArchiveRow row, string name) =>
        row.Fields.SingleOrDefault(field => field.Name == name)?.Value ?? throw Invalid();
    private static string? Text(ProfileTransferSqlArchiveRow row, string name, bool optional = false)
    {
        var value = Field(row, name);
        if (optional && value.Kind == ProfileTransferSqlValueKind.Null) return null;
        if (value.Kind != ProfileTransferSqlValueKind.Text || value.Text is null || value.NumberBits != 0) throw Invalid();
        return value.Text;
    }
    private static long? Number(ProfileTransferSqlArchiveRow row, string name, long minimum, long maximum, bool optional = false)
    {
        var value = Field(row, name);
        if (optional && value.Kind == ProfileTransferSqlValueKind.Null) return null;
        if (value.Kind != ProfileTransferSqlValueKind.Integer || value.Text is not null || value.NumberBits < minimum || value.NumberBits > maximum) throw Invalid();
        return value.NumberBits;
    }
    private static uint? OptionalUid(ProfileTransferSqlArchiveRow row, string name, bool allowZero = false) =>
        Number(row, name, allowZero ? 0 : 1, uint.MaxValue, true) is { } value ? checked((uint)value) : null;
    private static int? OptionalCount(ProfileTransferSqlArchiveRow row, string name) =>
        Number(row, name, 0, ImapHistoryInput.MaximumUidSpan, true) is { } value ? checked((int)value) : null;
    public static uint[] ParseUids(string value, uint after, uint through)
    {
        if (value is null || value.Length is < 1 or > 2817 || value[0] != ',' || value[^1] != ',') throw Invalid();
        if (value == ",") return Array.Empty<uint>();
        var found = new List<uint>(ImapHistoryInput.MaximumUidSpan); var start = 1; var prior = after;
        for (var position = 1; position < value.Length; position++)
        {
            if (value[position] != ',') continue;
            var scalar = value.AsSpan(start, position - start);
            if (scalar.Length is < 1 or > 10 || scalar[0] == '0') throw Invalid();
            foreach (var c in scalar) if (c is < '0' or > '9') throw Invalid();
            if (!uint.TryParse(scalar, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
                uid <= prior || uid > through || found.Count == ImapHistoryInput.MaximumUidSpan) throw Invalid();
            found.Add(uid); prior = uid; start = position + 1;
        }
        if (start != value.Length) throw Invalid();
        return found.ToArray();
    }
    public static long MetadataBytes(ImapHistoryIntervalRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return checked((long)Bytes(row.SessionId) + Bytes(row.PageId) + Bytes(row.ObservedUids) +
            Bytes(row.IncomingSummaryId) + Bytes(row.DeclineReason) + Bytes(row.CandidateMessageId) +
            Bytes(row.ResolutionPageId) + 28);
    }
    public static long MetadataBytes(ImapHistorySession session)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(session.Source);
        return checked((long)Bytes(session.SessionId) + Bytes(session.Source.ProfileEpoch) + Bytes(session.Source.AccountId) +
            Bytes(session.Source.AccountIncarnationId) + Bytes(session.Source.LocalFolderId) +
            Bytes(session.Source.FolderProviderPath) + Bytes(session.Source.WriterGeneration) + 56);
    }
    private static int Bytes(string? value) => value is null ? 0 : Utf8.GetByteCount(value);
    public static void ValidateRecord(ImapHistoryIntervalRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ImapHistoryInput.Hex(row.SessionId); ImapHistoryInput.Hex(row.PageId);
        if (!Enum.IsDefined(row.RowKind) || row.ExpectedRevision is < 1 or > long.MaxValue - 2 ||
            row.UidValidity == 0 || row.HighWaterExclusive == 0 || row.AfterUid >= row.HighWaterExclusive ||
            row.AfterUid == uint.MaxValue || row.ThroughUid != Math.Min((ulong)row.HighWaterExclusive - 1,
                (ulong)row.AfterUid + ImapHistoryInput.MaximumUidSpan)) throw Invalid();
        _ = Timestamp(row.ObservedAt);
        if (row.RowKind == ImapHistoryIntervalKind.PageHeader)
        {
            if (row.ObservedUid != 0 || row.ObservedUids is null || row.ObservedCount is null || row.AppliedCount is null || row.NotAppliedCount is null ||
                row.ObservedCount is < 0 or > ImapHistoryInput.MaximumUidSpan || row.AppliedCount is < 0 or > ImapHistoryInput.MaximumUidSpan ||
                row.NotAppliedCount is < 0 or > ImapHistoryInput.MaximumUidSpan || row.AppliedCount + row.NotAppliedCount != row.ObservedCount ||
                row.IncomingSummaryId is not null || row.DeclineReason is not null || row.CandidateMessageId is not null ||
                row.ParentKind is not null || row.ParentUid is not null || row.ResolutionPageId is not null ||
                row.ResolutionKind is not null || row.ResolutionUid is not null ||
                ParseUids(row.ObservedUids, row.AfterUid, row.ThroughUid).Length != row.ObservedCount) throw Invalid();
        }
        else
        {
            if (row.ObservedUid <= row.AfterUid || row.ObservedUid > row.ThroughUid || row.ObservedUids is not null ||
                row.ObservedCount is not null || row.AppliedCount is not null || row.NotAppliedCount is not null ||
                row.IncomingSummaryId is null || row.DeclineReason is not ("PendingDestination" or "ObsoleteOrConflictingRoute" or
                    "ReviewPendingMove" or "ReviewUnverifiableEpoch" or "ReviewDerivedIdentityConflict" or
                    "ReviewUnconfirmedRetainedIdentity" or "ReviewAbsentQueuedOperation") || row.ParentKind != 0 || row.ParentUid != 0) throw Invalid();
            ImapHistoryInput.Hex(row.IncomingSummaryId, 64);
            if (row.CandidateMessageId is not null) ImapHistoryInput.Text(row.CandidateMessageId);
            if (row.ResolutionPageId is null)
            { if (row.ResolutionKind is not null || row.ResolutionUid is not null) throw Invalid(); }
            else
            { ImapHistoryInput.Hex(row.ResolutionPageId); if (row.ResolutionKind != 0 || row.ResolutionUid != 0) throw Invalid(); }
        }
        if (MetadataBytes(row) > ImapHistoryInput.MaximumMetadataBytes) throw Invalid();
    }
    // Whole retained-workflow limits are distinct from one session's graph.
    // Callers preflight row/text funding before collecting these bounded models.
    public static void ValidateWholeLedger(IReadOnlyList<ImapHistorySession> sessions,
        IReadOnlyList<ImapHistoryIntervalRecord> rows, string? originalProfileEpoch = null)
    {
        ArgumentNullException.ThrowIfNull(sessions); ArgumentNullException.ThrowIfNull(rows);
        if (sessions.Count > ImapHistoryInput.MaximumSessions ||
            rows.Count > ImapHistoryInput.MaximumPages + ImapHistoryInput.MaximumDeclines) throw Invalid();
        if (originalProfileEpoch is not null) ImapHistoryInput.Hex(originalProfileEpoch);
        var groups = new Dictionary<string, List<ImapHistoryIntervalRecord>>(StringComparer.Ordinal);
        long bytes = 0; var headers = 0; var declines = 0;
        foreach (var session in sessions)
        {
            ImapHistoryInput.Session(session);
            if (originalProfileEpoch is not null && session.TargetActivation == ImapHistoryTargetActivation.LocalOriginal &&
                session.Source.ProfileEpoch != originalProfileEpoch || !groups.TryAdd(session.SessionId, new())) throw Invalid();
            bytes = checked(bytes + MetadataBytes(session));
            if (bytes > ImapHistoryInput.MaximumMetadataBytes) throw Invalid();
        }
        foreach (var row in rows)
        {
            ValidateRecord(row);
            if (!groups.TryGetValue(row.SessionId, out var group)) throw Invalid();
            if (row.RowKind == ImapHistoryIntervalKind.PageHeader) headers++; else declines++;
            if (headers > ImapHistoryInput.MaximumPages || declines > ImapHistoryInput.MaximumDeclines) throw Invalid();
            bytes = checked(bytes + MetadataBytes(row));
            if (bytes > ImapHistoryInput.MaximumMetadataBytes) throw Invalid();
            group.Add(row);
        }
        foreach (var session in sessions) ValidateSessionLedger(session, groups[session.SessionId]);
    }
    public static void ValidateSessionLedger(ImapHistorySession session, IReadOnlyList<ImapHistoryIntervalRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(rows); ImapHistoryInput.Session(session);
        if (rows.Count > ImapHistoryInput.MaximumPages + ImapHistoryInput.MaximumDeclines) throw Invalid();
        long bytes = MetadataBytes(session);
        var pages = new Dictionary<string, ImapHistoryIntervalRecord>(StringComparer.Ordinal);
        var pageUids = new Dictionary<string, uint[]>(StringComparer.Ordinal);
        var declines = new Dictionary<(string Page, uint Uid), ImapHistoryIntervalRecord>();
        foreach (var row in rows)
        {
            ValidateRecord(row); bytes = checked(bytes + MetadataBytes(row));
            if (bytes > ImapHistoryInput.MaximumMetadataBytes || row.SessionId != session.SessionId ||
                row.ExpectedRevision >= session.Revision || row.UidValidity != session.UidValidity ||
                row.HighWaterExclusive != session.HighWaterExclusive) throw Invalid();
            if (row.RowKind == ImapHistoryIntervalKind.PageHeader)
            {
                if (pages.Count == ImapHistoryInput.MaximumPages || !pages.TryAdd(row.PageId, row)) throw Invalid();
                pageUids.Add(row.PageId, ParseUids(row.ObservedUids!, row.AfterUid, row.ThroughUid));
            }
            else if (declines.Count == ImapHistoryInput.MaximumDeclines || !declines.TryAdd((row.PageId, row.ObservedUid), row)) throw Invalid();
        }
        if (pages.Count == 0)
        { if (declines.Count != 0 || session.UidValidity is not null || session.HighWaterExclusive is not null || session.ScannedThroughUid != 0) throw Invalid(); return; }
        var pageDeclineCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var outstandingChanges = new Dictionary<long, int>(); var finalUnresolved = 0;
        foreach (var row in declines.Values)
        {
            if (!pages.TryGetValue(row.PageId, out var page) || row.ExpectedRevision != page.ExpectedRevision ||
                row.UidValidity != page.UidValidity || row.HighWaterExclusive != page.HighWaterExclusive ||
                row.AfterUid != page.AfterUid || row.ThroughUid != page.ThroughUid ||
                Array.BinarySearch(pageUids[row.PageId], row.ObservedUid) < 0) throw Invalid();
            pageDeclineCounts[row.PageId] = checked(pageDeclineCounts.GetValueOrDefault(row.PageId) + 1);
            outstandingChanges[row.ExpectedRevision] = checked(outstandingChanges.GetValueOrDefault(row.ExpectedRevision) + 1);
            if (row.ResolutionPageId is not null)
            {
                if (!pages.TryGetValue(row.ResolutionPageId, out var resolved) ||
                    resolved.ExpectedRevision <= row.ExpectedRevision || resolved.UidValidity != row.UidValidity ||
                    resolved.HighWaterExclusive != row.HighWaterExclusive ||
                    Array.BinarySearch(pageUids[resolved.PageId], row.ObservedUid) < 0 ||
                    declines.ContainsKey((resolved.PageId, row.ObservedUid))) throw Invalid();
                outstandingChanges[resolved.ExpectedRevision] = checked(outstandingChanges.GetValueOrDefault(resolved.ExpectedRevision) - 1);
            }
            else finalUnresolved++;
        }
        uint frontier = 0; long previousRevision = 0; var outstanding = 0;
        foreach (var page in pages.Values.OrderBy(row => row.ExpectedRevision))
        {
            if (page.ExpectedRevision <= previousRevision || page.AfterUid != frontier ||
                pageDeclineCounts.GetValueOrDefault(page.PageId) != page.NotAppliedCount) throw Invalid();
            previousRevision = page.ExpectedRevision;
            outstanding = checked(outstanding + outstandingChanges.GetValueOrDefault(page.ExpectedRevision));
            if (outstanding < 0) throw Invalid();
            if (outstanding == 0) frontier = page.ThroughUid;
        }
        if (outstanding != finalUnresolved || session.ScannedThroughUid != frontier ||
            finalUnresolved != 0 && session.Phase is not (ImapHistoryPhase.Held or ImapHistoryPhase.Paused) ||
            session.Phase == ImapHistoryPhase.ExhaustedAsObserved && finalUnresolved != 0) throw Invalid();
    }
}
