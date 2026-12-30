using System.Security.Cryptography;
using Tapal.Core.Contracts;
using static Tapal.Platform.RuleContinuityMarkerFileSession;

namespace Tapal.Platform;

public static partial class RuleContinuityWholeMarkerCodec
{
    // Independent finite archive budget; active SQL originals still have their
    // existing 1024 limit. The one 2MiB writer bounds the complete aggregate.
    public const int MaximumArchivedCohorts = 1024;
    public const int MaximumArchivedOriginals = 1024;
    private static readonly byte[] ArchiveMagic = "TRWM0004"u8.ToArray();
    private static readonly byte[] CohortMagic = "TRAC0001"u8.ToArray();

    /// <summary>Canonical data only. Existing publishers cannot add/change archives.</summary>
    public static RuleContinuityWholeMarker Capture(RuleContinuityMarkerHeader header,
        IReadOnlyList<RuleContinuityMarkerOriginal> activeOriginals,
        IReadOnlyList<RuleContinuityArchivedHistoryCohort> archivedCohorts)
    {
        ArgumentNullException.ThrowIfNull(archivedCohorts);
        if (archivedCohorts.Count == 0) return Capture(header, activeOriginals);
        var active = Capture(header, activeOriginals);
        var bytes = EncodeArchiveFrame(active.Bytes, archivedCohorts);
        try { return DecodeArchivedFrame(bytes); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(bytes); }
    }

    /// <summary>
    /// Freeze a source snapshot and its distinct source SQL observations. This
    /// method performs no read/export/fence and issues no trusted receipt. A
    /// future authenticated export must retain actual complete reads and prove
    /// format3 SQL reason equality; a mismatch here remains historical data.
    /// </summary>
    public static RuleContinuityArchivedHistoryCohort CaptureArchivedSource(
        RuleContinuityWholeMarker source, long exportedAtUnixMilliseconds,
        RuleArchiveSourceSqlReadState sqlRead, long? sqlHead, int? sqlCount,
        IReadOnlyList<RuleContinuityArchivedSqlOriginal> sqlOriginals,
        RuleOriginalExecutionObservationDisposition? unavailableDisposition = null)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(sqlOriginals);
        var active = Capture(source.Header, source.Originals);
        using var writer = new Writer();
        try
        { writer.Raw(CohortMagic); writer.Blob(active.Bytes);
            writer.Hex(source.Sha256, 64); writer.Int(source.ArchivedCohorts.Count);
            foreach (var inherited in source.ArchivedCohorts) writer.Hex(inherited.Sha256, 64);
            writer.Long(exportedAtUnixMilliseconds); writer.Byte((byte)sqlRead);
            WriteOptionalLong(writer, sqlHead); WriteOptionalInt(writer, sqlCount);
            WriteOptionalInt(writer, unavailableDisposition is null ? null : (int)unavailableDisposition.Value);
            if (sqlOriginals.Count > MaximumOriginals * 2) throw Invalid();
            writer.Int(sqlOriginals.Count);
            foreach (var row in sqlOriginals) WriteArchivedSql(writer, row ?? throw Invalid());
            var bytes = writer.Finish();
            try { return DecodeArchivedCohort(bytes, source.ArchivedCohorts.ToDictionary(x => x.Sha256, StringComparer.Ordinal)); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
            finally { MarkerResourceContext.ZeroMemory(bytes); }
        }
        catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
    }

    /// <summary>Closed bounded source observation, never a retained SQL reader or effect request.</summary>
    public static RuleContinuityArchivedSqlOriginal CaptureArchivedSqlObservation(
        RuleContinuityMarkerRequest request, RuleOriginalExecutionObservation observation)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(observation);
        RequireArchivedRequest(request);
        if (observation.DatabaseEpoch != request.DatabaseEpoch || observation.JournalHeadRevision is not { } head || head < request.MinimumJournalHeadRevision ||
            observation.CompleteJournalRowCount is not { } count || count is < 0 or > MaximumOriginals) throw Invalid();
        if (observation.Disposition == RuleOriginalExecutionObservationDisposition.OriginalMissingHeld)
        {
            if (observation.RosterSha256 is not null || observation.ReceiptSha256 is not null || observation.GroupCount is not null ||
                observation.ActionCount is not null || observation.RosterBytes is not null || observation.ReceiptBytes is not null ||
                observation.RosterFormatVersion is not null || observation.CapturedDisposition is not null || observation.OriginalUndo is not null ||
                observation.OriginalUndoMoves is not null || observation.OriginalUndoHeldReason is not null) throw Invalid();
            // Positive source snapshot absence is retained as source data only.
            // It never proves no call or permits a prospective original/retry.
            return new(request, observation);
        }
        var roster = CopyArchivedBlob(observation.RosterBytes, required: true)!;
        var receipt = CopyArchivedBlob(observation.ReceiptBytes, required: false);
        try
        {
            if (observation.RosterSha256 != request.RosterSha256 || Hash(roster) != request.RosterSha256 ||
                (receipt is null ? observation.ReceiptSha256 is not null : observation.ReceiptSha256 != Hash(receipt))) throw Invalid();
            var stage = observation.Disposition == RuleOriginalExecutionObservationDisposition.OriginalPending
            ? RuleContinuityAnchorStage.Prepared : RuleContinuityAnchorStage.LocalOutcomeKnown;
            string? reason = null;
            if (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(request.RosterFormatVersion))
            {
                if (!RuleOriginalExecutionCodec.TryDecodeHistoricalPreviewCapture(ArchivedExpected(request),
                    request.DocumentGeneration, request.DocumentFingerprint, observation, out var capture)) throw Invalid();
                reason = capture!.WholeReason;
            }
            else if (request.RosterFormatVersion == 1)
            {
                if (observation.RosterFormatVersion is not (null or 1) || observation.CapturedDisposition is not null ||
                    observation.OriginalUndo is not null || observation.OriginalUndoMoves is not null || observation.OriginalUndoHeldReason is not null ||
                    !RuleOriginalExecutionCodec.TryDecodeHistorical(ArchivedExpected(request),
                    new(request.DocumentGeneration, request.DocumentFingerprint, request.AccountId!, request.AccountIncarnationId!), observation, out _)) throw Invalid();
            }
            else reason = observation.OriginalUndoHeldReason;
            var validated = ValidateOriginal(request, stage, 0, observation.Disposition, head, reason, roster, receipt);
            IReadOnlyList<RuleOriginalUndoMoveReceipt>? moves = null;
            if (request.RosterFormatVersion == 3)
            {
                var undo = validated.OriginalUndo!;
                if (observation.RosterFormatVersion != 3 || observation.CapturedDisposition is not null ||
                    observation.GroupCount != undo.MoveGroupCount || observation.ActionCount != undo.MoveGroupCount ||
                    observation.OriginalUndo is not { } suppliedUndo || suppliedUndo.Sha256 != undo.Sha256) throw Invalid();
                if (receipt is not null)
                {
                    if (!RuleOriginalUndoCodec.TryDecodeReceipt(undo, Array.AsReadOnly(receipt), Hash(receipt), out moves) ||
                        observation.OriginalUndoMoves is null || !moves!.SequenceEqual(observation.OriginalUndoMoves)) throw Invalid();
                }
                else
                {
                    if (observation.OriginalUndoMoves is { Count: > 0 }) throw Invalid();
                    moves = observation.OriginalUndoMoves is null ? null : Array.AsReadOnly(Array.Empty<RuleOriginalUndoMoveReceipt>());
                }
            }
            else if (observation.OriginalUndo is not null || observation.OriginalUndoMoves is not null || observation.OriginalUndoHeldReason is not null) throw Invalid();
            // Preserve nullable legacy discriminators, exact observed counts,
            // digest/presence and reason; clone the entire canonical payload.
            return new(request, observation with
            {
                    RosterBytes = MarkerResourceContext.ReadOnlyBuffer(MarkerResourceContext.ProduceBuffer(() => (byte[])roster.Clone())),
                    ReceiptBytes = receipt is null ? null : MarkerResourceContext.ReadOnlyBuffer(MarkerResourceContext.ProduceBuffer(() => (byte[])receipt.Clone())),
                    OriginalUndo = validated.OriginalUndo, OriginalUndoMoves = moves
            });
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(roster); if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt); }
    }

    private static RuleContinuityWholeMarker DecodeArchivedFrame(ReadOnlySpan<byte> source)
    {
        if (source.Length is < 1 or > MaximumPlaintextBytes) throw Invalid();
        var reader = new Reader(source); if (!reader.Fixed(8).SequenceEqual(ArchiveMagic)) throw Invalid();
        var activeBytes = reader.Blob(MaximumPlaintextBytes, required: true)!;
        try
        {
            // No recursive archive frame: the active slice is exactly a legacy
            // canonical v1/v2/v3 marker, preserving its old encoding.
            var active = DecodeLegacy(activeBytes); var count = reader.Int();
            if (count is < 1 or > MaximumArchivedCohorts) throw Invalid();
            var cohorts = new RuleContinuityArchivedHistoryCohort[count];
            var prior = new Dictionary<string, RuleContinuityArchivedHistoryCohort>(StringComparer.Ordinal);
            var keys = new HashSet<(RuleContinuityProfileBinding, string)>(); var originals = 0;
            for (var index = 0; index < count; index++)
            {
                var bytes = reader.Blob(MaximumPlaintextBytes, required: true)!;
                try
                {
                    var cohort = DecodeArchivedCohort(bytes, prior);
                    // Distinct later SQL observations of one unchanged native
                    // source marker are retained as distinct cohort snapshots.
                    // No ID/native-digest-only deduplication discards facts.
                    if (cohort.SourceBinding == active.Header.Binding || !keys.Add((cohort.SourceBinding, cohort.Sha256)) ||
                        !prior.TryAdd(cohort.Sha256, cohort)) throw Invalid();
                    originals = checked(originals + ArchivedUnionCount(cohort));
                    if (originals > MaximumArchivedOriginals) throw Invalid();
                    cohorts[index] = cohort;
                } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
                finally { MarkerResourceContext.ZeroMemory(bytes); }
            }
            if (!reader.Done || active.Header.Stage == RuleContinuityAnchorStage.EnrollmentPending) throw Invalid();
            var owned = MarkerResourceContext.Copy(source);
            return new(active.Header, active.Originals.ToArray(), owned, Hash(owned), cohorts);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(activeBytes); }
    }

    private static RuleContinuityArchivedHistoryCohort DecodeArchivedCohort(ReadOnlySpan<byte> source,
        IReadOnlyDictionary<string, RuleContinuityArchivedHistoryCohort> prior,
        Action<RuleContinuityWholeMarker>? retainDecodedActive = null)
    {
        var reader = new Reader(source); if (!reader.Fixed(8).SequenceEqual(CohortMagic)) throw Invalid();
        var activeBytes = reader.Blob(MaximumPlaintextBytes, required: true)!;
        try
        {
            var active = DecodeLegacy(activeBytes);
            // Only the new mixed decoder supplies its preallocated retirement
            // slot. Original TRAC1/TRWM4 callers preserve the null route.
            retainDecodedActive?.Invoke(active);
            var fullSha = reader.Hex(64); var inheritedCount = reader.Int();
            if (inheritedCount is < 0 or > MaximumArchivedCohorts ||
                inheritedCount != 0 && active.Header.Stage == RuleContinuityAnchorStage.EnrollmentPending) throw Invalid();
            var inherited = new string[inheritedCount]; var inheritedCohorts = new RuleContinuityArchivedHistoryCohort[inheritedCount];
            var inheritedSet = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < inheritedCount; i++)
            {
                inherited[i] = reader.Hex(64);
                if (inheritedSet.Contains(inherited[i]) || !prior.TryGetValue(inherited[i], out var found) ||
                    found.SourceBinding == active.Header.Binding) throw Invalid();
                // Global target membership alone does not prove that this
                // historical source frame is locally closed and ordered. Each
                // already canonical cohort's declared prerequisites must occur
                // earlier in THIS source slice before the cohort is admitted.
                // Finite edge membership checks avoid recursive graph decoding.
                foreach (var prerequisite in found.InheritedCohortSha256s)
                if (!inheritedSet.Contains(prerequisite)) throw Invalid();
                inheritedSet.Add(inherited[i]);
                inheritedCohorts[i] = found;
            }
            var fullBytes = inheritedCount == 0 ? MarkerResourceContext.ProduceBuffer(() => (byte[])activeBytes.Clone()) : EncodeArchiveFrame(activeBytes, inheritedCohorts);
            try { if (Hash(fullBytes) != fullSha) throw Invalid(); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
            finally { MarkerResourceContext.ZeroMemory(fullBytes); }
            var timestamp = reader.Long(); var sqlRead = (RuleArchiveSourceSqlReadState)reader.Byte();
            var sqlHead = ReadOptionalLong(ref reader); var sqlCount = ReadOptionalInt(ref reader);
            var fault = ReadOptionalInt(ref reader); var rowCount = reader.Int();
            if (!Enum.IsDefined(sqlRead) || rowCount is < 0 or > MaximumOriginals * 2 ||
                fault is { } faultValue && (RuleOriginalExecutionObservationDisposition)faultValue is not
                (RuleOriginalExecutionObservationDisposition.Unsupported or RuleOriginalExecutionObservationDisposition.ContinuityHeld or
                RuleOriginalExecutionObservationDisposition.ForeignOriginal or RuleOriginalExecutionObservationDisposition.CorruptOriginal)) throw Invalid();
            if (sqlRead is RuleArchiveSourceSqlReadState.CompleteReadAtExport or RuleArchiveSourceSqlReadState.IncompleteReadAtExport)
            {
                if (sqlHead is null || sqlCount is null or < 0 or > MaximumOriginals ||
                    sqlRead == RuleArchiveSourceSqlReadState.CompleteReadAtExport && fault is not null ||
                    sqlRead == RuleArchiveSourceSqlReadState.IncompleteReadAtExport && rowCount == 0) throw Invalid();
            }
            else if (sqlHead is not null || sqlCount is not null || rowCount != 0 ||
                sqlRead == RuleArchiveSourceSqlReadState.Unobserved && fault is not null) throw Invalid();
            var rows = new RuleContinuityArchivedSqlOriginal[rowCount]; var ids = new HashSet<string>(StringComparer.Ordinal); var present = 0;
            for (var i = 0; i < rowCount; i++)
            {
                rows[i] = ReadArchivedSql(ref reader); var row = rows[i];
                if (!ids.Add(row.Request.ExecutionId) || row.Request.ProfileFingerprint != active.Header.Binding.ProfileFingerprint ||
                    row.Request.DatabaseEpoch != active.Header.Binding.DatabaseEpoch || row.Observation.JournalHeadRevision != sqlHead ||
                    row.Observation.CompleteJournalRowCount != sqlCount) throw Invalid();
                if (row.Observation.Disposition != RuleOriginalExecutionObservationDisposition.OriginalMissingHeld) present++;
            }
            foreach (var original in active.Originals)
            {
                if (original.Request.ProfileFingerprint != active.Header.Binding.ProfileFingerprint || original.Request.DatabaseEpoch != active.Header.Binding.DatabaseEpoch) throw Invalid();
                if (sqlRead == RuleArchiveSourceSqlReadState.CompleteReadAtExport &&
                    !rows.Any(row => row.Request.ExecutionId == original.Request.ExecutionId && row.Request.RosterFormatVersion == original.Request.RosterFormatVersion)) throw Invalid();
            }
            if (!reader.Done || sqlRead == RuleArchiveSourceSqlReadState.CompleteReadAtExport && present != sqlCount ||
                sqlRead == RuleArchiveSourceSqlReadState.IncompleteReadAtExport && present > sqlCount) throw Invalid();
            if (active.Originals.Select(x => (x.Request.ExecutionId, x.Request.RosterFormatVersion))
                .Concat(rows.Select(x => (x.Request.ExecutionId, x.Request.RosterFormatVersion))).Distinct().Count() > MaximumArchivedOriginals) throw Invalid();
            // Validate source SQL Undo ancestry independently of source marker
            // facts, so a newer genuine SQL ACK need not overwrite older native
            // pending data. Unsupported partial/corrupt unions remain held.
            var sqlKnown = rows.Where(row => row.Observation.Disposition != RuleOriginalExecutionObservationDisposition.OriginalMissingHeld)
            .Select(ArchivedSqlCanonicalOriginal).ToArray();
            // A partial source read may have completed an exact Undo row while
            // its source ACK/earlier attempt observation is unavailable. The
            // strict standalone canonical Undo/receipt remains retained data;
            // only complete source SQL coverage can require/prove full ancestry.
            if (sqlRead == RuleArchiveSourceSqlReadState.CompleteReadAtExport) RequireCompleteUndoHistory(sqlKnown);
            return new(active, fullSha, inherited, timestamp, sqlRead, sqlHead, sqlCount,
                fault is null ? null : (RuleOriginalExecutionObservationDisposition)fault.Value, rows, MarkerResourceContext.Copy(source));
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(activeBytes); }
    }

    private static RuleContinuityMarkerOriginal ArchivedSqlCanonicalOriginal(RuleContinuityArchivedSqlOriginal row)
    {
        var o = row.Observation; var stage = o.Disposition == RuleOriginalExecutionObservationDisposition.OriginalPending
        ? RuleContinuityAnchorStage.Prepared : RuleContinuityAnchorStage.LocalOutcomeKnown;
        var reason = row.Request.RosterFormatVersion == 3 ? o.OriginalUndoHeldReason :
        RuleOriginalExecutionCodec.IsPreviewCaptureFormat(row.Request.RosterFormatVersion) ? RuleOriginalExecutionCodec.TryDecodePreviewCapture(o.RosterBytes, row.Request.RosterSha256, out var c) ? c!.WholeReason : throw Invalid() : null;
        var roster = MarkerResourceContext.ProduceBuffer(() => o.RosterBytes!.ToArray()); var receipt = o.ReceiptBytes is null ? null : MarkerResourceContext.ProduceBuffer(() => o.ReceiptBytes.ToArray());
        try { return ValidateOriginal(row.Request, stage, 0, o.Disposition, o.JournalHeadRevision!.Value, reason, roster, receipt); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(roster); if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt); }
    }
    private static int ArchivedUnionCount(RuleContinuityArchivedHistoryCohort cohort) => cohort.SourceActiveMarker.Originals
    .Select(x => (x.Request.ExecutionId, x.Request.RosterFormatVersion)).Concat(cohort.SourceSqlOriginals.Select(x => (x.Request.ExecutionId, x.Request.RosterFormatVersion))).Distinct().Count();
    private static byte[] EncodeArchiveFrame(byte[] active, IReadOnlyList<RuleContinuityArchivedHistoryCohort> cohorts)
    {
        if (cohorts.Count is < 1 or > MaximumArchivedCohorts) throw Invalid();
        using var writer = new Writer();
        try
        { writer.Raw(ArchiveMagic); writer.Blob(active); writer.Int(cohorts.Count);
            foreach (var cohort in cohorts) writer.Blob((cohort ?? throw Invalid()).Bytes);
            return writer.Finish();
        }
        catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
    }
    private static bool PreservesArchivedHistory(RuleContinuityWholeMarker before, RuleContinuityWholeMarker after)
    {
        // Ordinary publication cannot create an archive even under a nominal
        // SupportedRestoreHeld header. A separately configured actual restore
        // owner/publication route is still absent, and stays unsupported.
        if (before.FramingVersion != after.FramingVersion || before.ArchiveEntries.Count != after.ArchiveEntries.Count) return false;
        for (var i = 0; i < before.ArchiveEntries.Count; i++)
        if (!before.ArchiveEntries[i].Bytes.AsSpan().SequenceEqual(after.ArchiveEntries[i].Bytes)) return false;
        return true;
    }

    internal static IReadOnlyList<RuleOriginalInertArchivedHistory> ReadInertArchivedHistory(RuleContinuityWholeMarker marker)
    {
        // Called after an actual target marker/native/key readback. These
        // imported snapshots remain a separate list; no live SQL reader or
        // target original request is constructed for them.
        return Array.AsReadOnly(marker.ArchivedCohorts.Select(cohort =>
        {
                var header = cohort.SourceActiveMarker.Header;
                var native = cohort.SourceActiveMarker.Originals.Select(original =>
            {
                    var groups = original.Request.CompletePreviewGroupCount;
                    var actions = original.Request.RosterFormatVersion == 1 ? original.Facts.Groups.Sum(group => group.Actions.Count) :
                    RuleOriginalExecutionCodec.IsPreviewCaptureFormat(original.Request.RosterFormatVersion) ? original.CapturedPreview!.ActionCount : original.OriginalUndo!.MoveGroupCount;
                    return new RuleOriginalInertArchivedObservation(ArchivedIdentity(original.Request), original.Disposition, original.ObservedJournalHead,
                    null, original.Stage, original.RecordedAtUnixMilliseconds, original.HeldReason, original.Request.RosterSha256,
                    original.Receipt is null ? null : Hash(original.Receipt), groups, actions, original.Request.RosterFormatVersion,
                    original.CapturedPreview?.Disposition, null, MarkerResourceContext.ReadOnlyBuffer(MarkerResourceContext.ProduceBuffer(() => (byte[])original.Roster.Clone())),
                    original.Receipt is null ? null : MarkerResourceContext.ReadOnlyBuffer(MarkerResourceContext.ProduceBuffer(() => (byte[])original.Receipt.Clone())));
            }).ToArray();
                var sql = cohort.SourceSqlOriginals.Select(row =>
            {
                    var observation = row.Observation;
                    var reason = row.Request.RosterFormatVersion == 3 ? observation.OriginalUndoHeldReason :
                    RuleOriginalExecutionCodec.IsPreviewCaptureFormat(row.Request.RosterFormatVersion) && observation.RosterBytes is not null &&
                    RuleOriginalExecutionCodec.TryDecodePreviewCapture(observation.RosterBytes, row.Request.RosterSha256, out var capture) ? capture!.WholeReason : null;
                    return new RuleOriginalInertArchivedObservation(ArchivedIdentity(row.Request), observation.Disposition,
                    observation.JournalHeadRevision!.Value, observation.CompleteJournalRowCount, null, null, reason,
                    observation.RosterSha256, observation.ReceiptSha256, observation.GroupCount, observation.ActionCount,
                    observation.RosterFormatVersion, observation.CapturedDisposition, observation.OriginalUndoMoves is not null,
                    observation.RosterBytes is null ? null : MarkerResourceContext.ReadOnlyBuffer(MarkerResourceContext.ProduceBuffer(() => observation.RosterBytes.ToArray())),
                    observation.ReceiptBytes is null ? null : MarkerResourceContext.ReadOnlyBuffer(MarkerResourceContext.ProduceBuffer(() => observation.ReceiptBytes.ToArray())));
            }).ToArray();
                return new RuleOriginalInertArchivedHistory(cohort.SourceBinding, header.AuthorityGeneration,
                header.MarkerKeyBindingSha256, header.Sequence, header.JournalHeadFloor, header.Stage,
                header.PublicationPending, header.CurrentOriginalId, cohort.SourceWholeMarkerSha256,
                cohort.SourceActiveMarker.Sha256, cohort.Sha256, Array.AsReadOnly(cohort.InheritedCohortSha256s.ToArray()),
                cohort.ExportedAtUnixMilliseconds, cohort.SourceSqlReadState == RuleArchiveSourceSqlReadState.CompleteReadAtExport,
                cohort.SourceSqlReadState == RuleArchiveSourceSqlReadState.Unavailable,
                cohort.SourceSqlReadState == RuleArchiveSourceSqlReadState.IncompleteReadAtExport, cohort.SourceSqlJournalHead,
                cohort.SourceSqlRowCount, cohort.UnavailableSourceDisposition, Array.AsReadOnly(native), Array.AsReadOnly(sql));
        }).ToArray());
    }
    private static RuleOriginalArchivedIdentity ArchivedIdentity(RuleContinuityMarkerRequest r) =>
    new(r.ExecutionId, r.ProfileFingerprint, r.RequestFingerprint, r.DocumentGeneration, r.DocumentFingerprint,
        r.AccountId, r.AccountIncarnationId, r.RosterSha256, r.DatabaseEpoch, r.MinimumJournalHeadRevision,
        r.CompletePreviewGroupCount, r.RosterFormatVersion);

    private static RuleOriginalExecutionObservationRequest ArchivedExpected(RuleContinuityMarkerRequest r) =>
    new(r.ExecutionId, r.ProfileFingerprint, r.RequestFingerprint, r.RosterSha256, r.DatabaseEpoch, r.MinimumJournalHeadRevision);
    private static void RequireArchivedRequest(RuleContinuityMarkerRequest r)
    {
        if (!Hex(r.ExecutionId, 32) || !Hex(r.ProfileFingerprint, 64) || !Hex(r.RequestFingerprint, 64) || !Hex(r.DocumentGeneration, 32) ||
            !Hex(r.DocumentFingerprint, 64) || !Hex(r.RosterSha256, 64) || !Hex(r.DatabaseEpoch, 32) || r.MinimumJournalHeadRevision < 0 ||
            r.RosterFormatVersion is not (1 or 2 or 3 or 5) || r.CompletePreviewGroupCount is < 0 or > RuleOriginalExecutionCodec.MaximumGroups ||
            (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(r.RosterFormatVersion) ? r.AccountId is not null || r.AccountIncarnationId is not null : !Hex(r.AccountId, 32) || !Hex(r.AccountIncarnationId, 32)) ||
            !RuleOriginalExecutionCodec.IsPreviewCaptureFormat(r.RosterFormatVersion) && r.CompletePreviewGroupCount == 0 || r.RosterFormatVersion == 3 && r.RequestFingerprint != r.RosterSha256) throw Invalid();
    }
    private static byte[]? CopyArchivedBlob(IReadOnlyList<byte>? bytes, bool required)
    { if (bytes is null) return required ? throw Invalid() : null; if (bytes.Count is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw Invalid(); return MarkerResourceContext.ProduceBuffer(() => bytes.ToArray()); }
    private static void WriteArchivedRequest(Writer w, RuleContinuityMarkerRequest r)
    {
        RequireArchivedRequest(r); w.Int(r.RosterFormatVersion); w.Hex(r.ExecutionId, 32); w.Hex(r.ProfileFingerprint, 64); w.Hex(r.RequestFingerprint, 64);
        w.Hex(r.DocumentGeneration, 32); w.Hex(r.DocumentFingerprint, 64); w.OptionalHex(r.AccountId, 32); w.OptionalHex(r.AccountIncarnationId, 32);
        w.Hex(r.RosterSha256, 64); w.Hex(r.DatabaseEpoch, 32); w.Long(r.MinimumJournalHeadRevision); w.Int(r.CompletePreviewGroupCount);
    }
    private static RuleContinuityMarkerRequest ReadArchivedRequest(ref Reader r)
    { var format = r.Int(); return new(r.Hex(32), r.Hex(64), r.Hex(64), r.Hex(32), r.Hex(64), r.OptionalHex(32), r.OptionalHex(32), r.Hex(64), r.Hex(32), r.Long(), r.Int()) { RosterFormatVersion = format }; }
    private static void WriteArchivedSql(Writer w, RuleContinuityArchivedSqlOriginal row)
    {
        var frozen = CaptureArchivedSqlObservation(row.Request, row.Observation); var o = frozen.Observation;
        WriteArchivedRequest(w, row.Request); w.Byte((byte)o.Disposition); w.Hex(o.DatabaseEpoch!, 32); w.Long(o.JournalHeadRevision!.Value);
        w.Int(o.CompleteJournalRowCount!.Value); w.OptionalHex(o.RosterSha256, 64); w.OptionalHex(o.ReceiptSha256, 64);
        WriteOptionalInt(w, o.GroupCount); WriteOptionalInt(w, o.ActionCount); WriteOptionalInt(w, o.RosterFormatVersion);
        WriteOptionalInt(w, o.CapturedDisposition is null ? null : (int)o.CapturedDisposition.Value);
        w.Byte(o.OriginalUndoMoves is null ? (byte)0 : (byte)1);
        w.Text(o.OriginalUndoHeldReason, MaximumHeldReasonUtf8Bytes);
        var roster = CopyArchivedBlob(o.RosterBytes, false); var receipt = CopyArchivedBlob(o.ReceiptBytes, false);
        try { w.Blob(roster); w.Blob(receipt); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { if (roster is not null) MarkerResourceContext.ZeroMemory(roster); if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt); }
    }
    private static RuleContinuityArchivedSqlOriginal ReadArchivedSql(ref Reader r)
    {
        var request = ReadArchivedRequest(ref r); var disposition = (RuleOriginalExecutionObservationDisposition)r.Byte();
        var epoch = r.Hex(32); var head = r.Long(); var count = r.Int(); var rosterSha = r.OptionalHex(64); var receiptSha = r.OptionalHex(64);
        var groups = ReadOptionalInt(ref r); var actions = ReadOptionalInt(ref r); var format = ReadOptionalInt(ref r); var captured = ReadOptionalInt(ref r);
        var movesPresent = r.Bool();
        var reason = r.Text(MaximumHeldReasonUtf8Bytes); var roster = r.Blob(RuleOriginalExecutionCodec.MaximumJsonBytes, false); var receipt = r.Blob(RuleOriginalExecutionCodec.MaximumJsonBytes, false);
        try
        {
            RuleOriginalEncodedUndo? undo = null; IReadOnlyList<RuleOriginalUndoMoveReceipt>? moves = null;
            if (format == 3 && roster is not null)
            {
                if (!RuleOriginalUndoCodec.TryDecode(Array.AsReadOnly(roster), rosterSha!, out undo)) throw Invalid();
                if (receipt is not null && !RuleOriginalUndoCodec.TryDecodeReceipt(undo!, Array.AsReadOnly(receipt), receiptSha!, out moves)) throw Invalid();
                if (receipt is null && movesPresent) moves = Array.AsReadOnly(Array.Empty<RuleOriginalUndoMoveReceipt>());
            }
            if (movesPresent != (moves is not null)) throw Invalid();
            var observation = new RuleOriginalExecutionObservation(disposition, epoch, head, rosterSha, receiptSha, groups, actions,
                roster is null ? null : Array.AsReadOnly(roster), receipt is null ? null : Array.AsReadOnly(receipt))
            { CompleteJournalRowCount = count, RosterFormatVersion = format, CapturedDisposition = captured is null ? null : (RuleOriginalPreviewCaptureDisposition)captured.Value,
                OriginalUndo = undo, OriginalUndoMoves = moves, OriginalUndoHeldReason = reason };
            return CaptureArchivedSqlObservation(request, observation);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { if (roster is not null) MarkerResourceContext.ZeroMemory(roster); if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt); }
    }
    private static void WriteOptionalLong(Writer w, long? value) { w.Byte(value is null ? (byte)0 : (byte)1); if (value is { } v) w.Long(v); }
    private static long? ReadOptionalLong(ref Reader r) => r.Bool() ? r.Long() : null;
    private static void WriteOptionalInt(Writer w, int? value) { w.Byte(value is null ? (byte)0 : (byte)1); if (value is { } v) w.Int(v); }
    private static int? ReadOptionalInt(ref Reader r) => r.Bool() ? r.Int() : null;
}
