using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public static partial class RuleOriginalExecutionCodec
{
    public const int MaximumSourceSqlRows = 1024;
    public const int MaximumSourceSqlBytes = 2097152;

    /// <summary>Declared historical Rules roster maximum for an exact selected
    /// Main catalog. This pure selection does not admit a source/schema or issue
    /// a read; the caller must first validate the actual catalog and schema.</summary>
    public static int SourceSqlMaximumRosterFormatForSelectedCatalog(int selectedCatalog) => selectedCatalog switch
    {
        94 => 1,
        95 => 2,
        96 or 97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 => 3,
        118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog => 5,
        _ => throw Invalid()
    };

    /// <summary>
    /// Validate actual stored column data for historical serialization. It does
    /// not construct a synthetic effect/native request or manufacture an absent
    /// original minimum head. Callers must separately retain actual read owners.
    /// </summary>
    public static RuleOriginalSourceSqlOriginal CaptureSourceSqlOriginal(
        RuleOriginalSourceSqlRow source, string actualSnapshotEpoch, long actualSnapshotHead)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return CaptureSourceSqlOriginalWithPhysicalOwnership(ownership , source, actualSnapshotEpoch, actualSnapshotHead);
        }

        ArgumentNullException.ThrowIfNull(source);
        if (!LowerHex(actualSnapshotEpoch, 32) || actualSnapshotHead < 0 ||
            !LowerHex(source.ExecutionId, 32) || source.DatabaseEpoch != actualSnapshotEpoch ||
            !LowerHex(source.ProfileFingerprint, 64) || !LowerHex(source.RosterSha256, 64) ||
            source.RosterFormatVersion is not (1 or 2 or 3 or 4 or 5) || !SourceText(source.CreatedAtUtcText, 64) ||
            source.TerminalAtUtcText is not null && !SourceText(source.TerminalAtUtcText, 64)) throw Invalid();
        var rosterBytes = CopyBoundedBytes(source.RosterBytes);
        byte[]? receiptBytes = source.ReceiptBytes is null ? null : CopyBoundedBytes(source.ReceiptBytes);
        try
        {
            if (Hash(rosterBytes) != source.RosterSha256 || (receiptBytes is null) != (source.ReceiptSha256 is null) ||
                receiptBytes is not null && (!LowerHex(source.ReceiptSha256, 64) || Hash(receiptBytes) != source.ReceiptSha256)) throw Invalid();
            var terminal = source.TerminalAtUtcText is not null;
            var pending = source.State == "pending" && !terminal && receiptBytes is null;
            var held = source.State == "held" && terminal && receiptBytes is null;
            var acknowledged = source.State == "acknowledged" && terminal && receiptBytes is not null;
            if (!pending && !held && !acknowledged) throw Invalid();
            string generation, fingerprint; string? account, incarnation, wholeReason = null;
            long? minimum = null; RuleOriginalEncodedRoster? roster = null; RuleOriginalEncodedUndo? undo = null;
            IReadOnlyList<RuleOriginalApplyGroupReceipt> groups = Array.Empty<RuleOriginalApplyGroupReceipt>();
            RuleOriginalExecutionObservationDisposition disposition;
            if (source.RosterFormatVersion is 1 or 2 or 4 or 5)
            {
                if (!LowerHex(source.StoredRequestFingerprint, 64) || source.SourceExecutionId is not null ||
                    source.PriorHeldUndoId is not null || source.ReservationRevision is not null ||
                    source.TerminalRevision is not null || source.StoredHeldReason is not null) throw Invalid();
                if (source.RosterFormatVersion is 1 or 4)
                {
                    if (source.CapturedDisposition is not null || source.GroupCount is < 1 or > MaximumGroups ||
                        source.StoredActionCount is null or < 1 or > MaximumActions) throw Invalid();
                    using var document = ParseBoundedDocument(rosterBytes);
                    roster = ReadRoster(document.RootElement);
                    if(roster.FormatVersion!=source.RosterFormatVersion)throw Invalid();
                    if (!rosterBytes.AsSpan().SequenceEqual(roster.CopyBytes()) || roster.GroupCount != source.GroupCount ||
                        roster.ActionCount != source.StoredActionCount) throw Invalid();
                    generation = roster.Identity.DocumentGeneration; fingerprint = roster.Identity.DocumentFingerprint;
                    account = roster.Identity.AccountId; incarnation = roster.Identity.AccountIncarnationId;
                    if (acknowledged)
                    {
                        using var receipt = ParseBoundedDocument(receiptBytes!);
                        var captured = CaptureAndValidateReceipt(source.ExecutionId, roster.Wire, ReadReceipts(receipt.RootElement,roster.FormatVersion==4));
                        var canonical = Serialize(captured, RuleOriginalExecutionJsonContext.Default.ReceiptV1);
                        try { if (!receiptBytes!.AsSpan().SequenceEqual(canonical)) throw Invalid(); }
                        finally { CryptographicOperations.ZeroMemory(canonical); }
                        groups = Array.AsReadOnly(captured);
                    }
                    disposition = pending ? RuleOriginalExecutionObservationDisposition.OriginalPending :
                        held ? RuleOriginalExecutionObservationDisposition.OriginalHeld : RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal;
                }
                else
                {
                    if (acknowledged || source.GroupCount is < 0 or > MaximumGroups || source.StoredActionCount is null or < 0 or > MaximumActions ||
                        source.CapturedDisposition is null || !TryDecodePreviewCapture(Array.AsReadOnly(rosterBytes), source.RosterSha256, out var capture) ||
                        capture!.ActualFormatVersion != source.RosterFormatVersion || capture.GroupCount != source.GroupCount || capture.ActionCount != source.StoredActionCount || capture.Disposition != source.CapturedDisposition) throw Invalid();
                    generation = capture.DocumentGeneration; fingerprint = capture.DocumentFingerprint;
                    account = null; incarnation = null; wholeReason = capture.WholeReason;
                    disposition = pending ? RuleOriginalExecutionObservationDisposition.OriginalPending : RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect;
                }
            }
            else
            {
                if (source.StoredRequestFingerprint is not null || source.StoredActionCount is not null || source.CapturedDisposition is not null ||
                    source.GroupCount is < 1 or > MaximumGroups || !LowerHex(source.SourceExecutionId, 32) ||
                    source.PriorHeldUndoId is not null && !LowerHex(source.PriorHeldUndoId, 32) ||
                    source.ReservationRevision is not { } reserved || reserved <= 0 || reserved > actualSnapshotHead ||
                    !RuleOriginalUndoCodec.TryDecode(Array.AsReadOnly(rosterBytes), source.RosterSha256, out undo)) throw Invalid();
                var request = undo!.Request; var original = request.SourceOriginal; var identity = request.SourceRosterIdentity;
                if (request.UndoId != source.ExecutionId || original.ExecutionId != source.SourceExecutionId ||
                    original.ProfileFingerprint != source.ProfileFingerprint || original.ExpectedDatabaseEpoch != source.DatabaseEpoch ||
                    original.MinimumJournalHeadRevision > actualSnapshotHead || undo.MoveGroupCount != source.GroupCount ||
                    request.ReviewedPreviousHeldUndoId != source.PriorHeldUndoId) throw Invalid();
                if (pending ? source.TerminalRevision is not null || source.StoredHeldReason is not null :
                    source.TerminalRevision is not { } end || end <= reserved || end > actualSnapshotHead) throw Invalid();
                if (held ? !SourceText(source.StoredHeldReason, MaximumPreviewWholeReasonUtf8Bytes) || string.IsNullOrWhiteSpace(source.StoredHeldReason) :
                    source.StoredHeldReason is not null) throw Invalid();
                if (acknowledged && !RuleOriginalUndoCodec.TryDecodeReceipt(undo, Array.AsReadOnly(receiptBytes!), source.ReceiptSha256!, out _)) throw Invalid();
                generation = identity.DocumentGeneration; fingerprint = identity.DocumentFingerprint;
                account = identity.AccountId; incarnation = identity.AccountIncarnationId;
                minimum = original.MinimumJournalHeadRevision; wholeReason = source.StoredHeldReason;
                disposition = pending ? RuleOriginalExecutionObservationDisposition.OriginalPending :
                    held ? RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld : RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal;
            }
            var frozen = source with { RosterBytes = Array.AsReadOnly((byte[])rosterBytes.Clone()),
                ReceiptBytes = receiptBytes is null ? null : Array.AsReadOnly((byte[])receiptBytes.Clone()) };
            return new(frozen, generation, fingerprint, account, incarnation, minimum, disposition, wholeReason, roster, groups, undo);
        }
        finally { CryptographicOperations.ZeroMemory(rosterBytes); if (receiptBytes is not null) CryptographicOperations.ZeroMemory(receiptBytes); }
    }

    public static RuleOriginalSourceSqlSnapshot CaptureSourceSqlSnapshot(RuleOriginalSourceSqlReadState state,
        int? maximumObservedFormat, string? observedCatalogSha256, string? actualEpoch,
        long? actualHead, int? actualCount, RuleOriginalSourceSqlFault? fault,
        IReadOnlyList<RuleOriginalSourceSqlRow> sourceRows, int? sourceCatalogVersion = null)
    {
        ArgumentNullException.ThrowIfNull(sourceRows);
        if(sourceCatalogVersion is not (null or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) || sourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog && maximumObservedFormat!=5 ||
            sourceCatalogVersion is null && sourceRows.Any(row=>row.RosterFormatVersion==4)) throw Invalid();
        if (!Enum.IsDefined(state) || fault is not null && !Enum.IsDefined(fault.Value) || sourceRows.Count > MaximumSourceSqlRows ||
            (maximumObservedFormat is null) != (observedCatalogSha256 is null) ||
            maximumObservedFormat is not null && (maximumObservedFormat is not (1 or 2 or 3 or 5) || !LowerHex(observedCatalogSha256, 64))) throw Invalid();
        var read = state is RuleOriginalSourceSqlReadState.Complete or RuleOriginalSourceSqlReadState.Incomplete;
        if (read)
        {
            if (maximumObservedFormat is null || !LowerHex(actualEpoch, 32) || actualHead is null or < 0 || actualCount is null or < 0 or > MaximumSourceSqlRows ||
                state == RuleOriginalSourceSqlReadState.Complete && (fault is not null || sourceRows.Count != actualCount) ||
                state == RuleOriginalSourceSqlReadState.Incomplete && (sourceRows.Count > actualCount || fault is null)) throw Invalid();
        }
        else if (sourceRows.Count != 0 || actualEpoch is not null || actualHead is not null || actualCount is not null ||
            state == RuleOriginalSourceSqlReadState.Unobserved && (fault is not null || maximumObservedFormat is not null) ||
            state == RuleOriginalSourceSqlReadState.Unavailable && fault is null) throw Invalid();
        var originals = new RuleOriginalSourceSqlOriginal[sourceRows.Count];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var bytes = checked(8 + (sourceCatalogVersion is null?0:4) + 1 + SourceOptionalIntSize(maximumObservedFormat) + SourceWireTextSize(observedCatalogSha256, 64) +
            SourceWireTextSize(actualEpoch, 32) + SourceOptionalLongSize(actualHead) + SourceOptionalIntSize(actualCount) +
            SourceOptionalIntSize(fault is null ? null : (int)fault.Value) + 4);
        for (var i = 0; i < originals.Length; i++)
        {
            var row = sourceRows[i] ?? throw Invalid();
            if (row.RosterBytes is null || row.RosterFormatVersion > maximumObservedFormat!.Value || !ids.Add(row.ExecutionId) ||
                i != 0 && string.CompareOrdinal(sourceRows[i-1].ExecutionId, row.ExecutionId) >= 0) throw Invalid();
            // The aggregate includes all exact SQL metadata and framing, not
            // just payload bytes. Refuse growth before making frozen copies.
            bytes = checked(bytes + SourceSqlRowWireSize(row));
            if (bytes > MaximumSourceSqlBytes) throw Invalid();
            originals[i] = CaptureSourceSqlOriginal(row, actualEpoch!, actualHead!.Value);
        }
        if (state == RuleOriginalSourceSqlReadState.Complete) RequireWholeSourceSqlUndoHistory(originals);
        return new(state, maximumObservedFormat, observedCatalogSha256, actualEpoch, actualHead, actualCount, fault, originals)
            {SourceCatalogVersion=sourceCatalogVersion};
    }

    private static bool SourceText(string? value, int maximumUtf8Bytes) => value is not null && value.Length is > 0 && value.Length <= maximumUtf8Bytes &&
        value.IndexOf('\0') < 0 && StrictUtf8.GetByteCount(value) <= maximumUtf8Bytes;

    private static int SourceOptionalIntSize(int? value) => value is null ? 1 : 5;
    private static int SourceOptionalLongSize(long? value) => value is null ? 1 : 9;
    private static int SourceWireTextSize(string? value, int maximum)
    { if (value is null) return 4; if (!SourceText(value, maximum)) throw Invalid(); return checked(4 + StrictUtf8.GetByteCount(value)); }
    private static int SourceSqlRowWireSize(RuleOriginalSourceSqlRow row) => checked(4 +
        SourceWireTextSize(row.ExecutionId, 32) + SourceWireTextSize(row.DatabaseEpoch, 32) + SourceWireTextSize(row.ProfileFingerprint, 64) +
        SourceWireTextSize(row.StoredRequestFingerprint, 64) + SourceWireTextSize(row.RosterSha256, 64) + 4 + row.RosterBytes.Count +
        4 + SourceOptionalIntSize(row.StoredActionCount) + SourceWireTextSize(row.State, 12) + SourceWireTextSize(row.ReceiptSha256, 64) +
        4 + (row.ReceiptBytes?.Count ?? 0) + SourceWireTextSize(row.CreatedAtUtcText, 64) + SourceWireTextSize(row.TerminalAtUtcText, 64) +
        SourceOptionalIntSize(row.CapturedDisposition is null ? null : (int)row.CapturedDisposition.Value) +
        SourceWireTextSize(row.SourceExecutionId, 32) + SourceWireTextSize(row.PriorHeldUndoId, 32) +
        SourceOptionalLongSize(row.ReservationRevision) + SourceOptionalLongSize(row.TerminalRevision) +
        SourceWireTextSize(row.StoredHeldReason, MaximumPreviewWholeReasonUtf8Bytes));

    private static void RequireWholeSourceSqlUndoHistory(RuleOriginalSourceSqlOriginal[] rows)
    {
        var byId = rows.ToDictionary(x => x.Row.ExecutionId, StringComparer.Ordinal);
        var previous = new Dictionary<string, RuleOriginalSourceSqlOriginal>(StringComparer.Ordinal);
        var revisions = new HashSet<long>();
        foreach (var entry in rows.Where(x => x.Undo is not null).OrderBy(x => x.Row.ReservationRevision))
        {
            var row = entry.Row; var undo = entry.Undo!; var request = undo.Request;
            if (!revisions.Add(row.ReservationRevision!.Value) || row.TerminalRevision is { } terminal && !revisions.Add(terminal) ||
                !byId.TryGetValue(row.SourceExecutionId!, out var source) || source.Row.RosterFormatVersion != 1 ||
                source.Disposition != RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal ||
                source.Row.ProfileFingerprint != row.ProfileFingerprint || source.Row.DatabaseEpoch != row.DatabaseEpoch ||
                source.Row.StoredRequestFingerprint != request.SourceOriginal.RequestFingerprint || source.Row.RosterSha256 != request.SourceOriginal.ExpectedRosterSha256 ||
                source.Row.ReceiptSha256 != request.SourceReceiptSha256 || source.Roster is not { } roster ||
                roster.Identity != request.SourceRosterIdentity || roster.HeldGroupCount != 0 ||
                source.AcknowledgedGroups.Count != roster.Wire.EligibleGroups.Count) throw Invalid();
            // Pure whole-roster/receipt match. No synthetic original floor or
            // effect observation request is constructed to enter an old API.
            var next = 0;
            for (var group = 0; group < roster.Wire.EligibleGroups.Count; group++)
            {
                var original = roster.Wire.EligibleGroups[group]; var acknowledged = source.AcknowledgedGroups[group];
                var ordinals = Enumerable.Range(0, original.Actions.Count).Where(i => original.Actions[i].Kind == RuleApplyActionKind.MoveToFolder).ToArray();
                if (ordinals.Length == 0) continue;
                if (next >= request.Moves.Count) throw Invalid();
                var move = request.Moves[next++]; var first = acknowledged.Actions[ordinals[0]]; var last = acknowledged.Actions[ordinals[^1]];
                if (move.OriginalGroupOrdinal != group || move.AccountId != original.ExpectedMessage.AccountId || move.MessageId != original.ExpectedMessage.Id ||
                    move.MessageLocalIncarnationToken != original.MessageLocalIncarnationToken || move.ProviderKind != original.ExpectedProviderKind ||
                    move.ExpectedCommittedPlacementGeneration != last.CommittedPlacementGeneration ||
                    move.CurrentFolder.Id != original.Actions[ordinals[^1]].TargetId || move.RestoreFolder.Id != first.PreviousFolderId) throw Invalid();
            }
            if (next != request.Moves.Count) throw Invalid();
            if (previous.TryGetValue(row.SourceExecutionId!, out var prior))
            {
                if (prior.Disposition != RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld ||
                    row.PriorHeldUndoId != prior.Row.ExecutionId || prior.Row.TerminalRevision >= row.ReservationRevision) throw Invalid();
            }
            else if (row.PriorHeldUndoId is not null) throw Invalid();
            previous[row.SourceExecutionId!] = entry;
        }
    }
    private static RuleOriginalSourceSqlOriginal CaptureSourceSqlOriginalWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership,
        RuleOriginalSourceSqlRow source, string actualSnapshotEpoch, long actualSnapshotHead)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!LowerHex(actualSnapshotEpoch, 32) || actualSnapshotHead < 0 ||
            !LowerHex(source.ExecutionId, 32) || source.DatabaseEpoch != actualSnapshotEpoch ||
            !LowerHex(source.ProfileFingerprint, 64) || !LowerHex(source.RosterSha256, 64) ||
            source.RosterFormatVersion is not (1 or 2 or 3 or 4 or 5) || !SourceText(source.CreatedAtUtcText, 64) ||
            source.TerminalAtUtcText is not null && !SourceText(source.TerminalAtUtcText, 64)) throw Invalid();
        var rosterBytes = CopyBoundedBytes(source.RosterBytes);
        byte[]? receiptBytes = source.ReceiptBytes is null ? null : CopyBoundedBytes(source.ReceiptBytes);
        try
        {
            if (Hash(rosterBytes) != source.RosterSha256 || (receiptBytes is null) != (source.ReceiptSha256 is null) ||
                receiptBytes is not null && (!LowerHex(source.ReceiptSha256, 64) || Hash(receiptBytes) != source.ReceiptSha256)) throw Invalid();
            var terminal = source.TerminalAtUtcText is not null;
            var pending = source.State == "pending" && !terminal && receiptBytes is null;
            var held = source.State == "held" && terminal && receiptBytes is null;
            var acknowledged = source.State == "acknowledged" && terminal && receiptBytes is not null;
            if (!pending && !held && !acknowledged) throw Invalid();
            string generation, fingerprint; string? account, incarnation, wholeReason = null;
            long? minimum = null; RuleOriginalEncodedRoster? roster = null; RuleOriginalEncodedUndo? undo = null;
            IReadOnlyList<RuleOriginalApplyGroupReceipt> groups = Array.Empty<RuleOriginalApplyGroupReceipt>();
            RuleOriginalExecutionObservationDisposition disposition;
            if (source.RosterFormatVersion is 1 or 2 or 4 or 5)
            {
                if (!LowerHex(source.StoredRequestFingerprint, 64) || source.SourceExecutionId is not null ||
                    source.PriorHeldUndoId is not null || source.ReservationRevision is not null ||
                    source.TerminalRevision is not null || source.StoredHeldReason is not null) throw Invalid();
                if (source.RosterFormatVersion is 1 or 4)
                {
                    if (source.CapturedDisposition is not null || source.GroupCount is < 1 or > MaximumGroups ||
                        source.StoredActionCount is null or < 1 or > MaximumActions) throw Invalid();
                    using var documentOwner = ownership.Acquire(() => ParseBoundedDocument(rosterBytes), value => value.Dispose());
                    var document = documentOwner.Value;
            try
            {
                    roster = ReadRoster(document.RootElement);
                    if(roster.FormatVersion!=source.RosterFormatVersion)throw Invalid();
                    if (!rosterBytes.AsSpan().SequenceEqual(ownership.Produce(() => roster.CopyBytes()).Value) || roster.GroupCount != source.GroupCount ||
                        roster.ActionCount != source.StoredActionCount) throw Invalid();
                    generation = roster.Identity.DocumentGeneration; fingerprint = roster.Identity.DocumentFingerprint;
                    account = roster.Identity.AccountId; incarnation = roster.Identity.AccountIncarnationId;
                    if (acknowledged)
                    {
                        using var receiptOwner = ownership.Acquire(() => ParseBoundedDocument(receiptBytes!), value => value.Dispose());
                        var receipt = receiptOwner.Value;
            try
            {
                        var captured = CaptureAndValidateReceipt(source.ExecutionId, roster.Wire, ReadReceipts(receipt.RootElement,roster.FormatVersion==4));
                        byte[] canonical;
                        using (ownership.TemporaryOutputs()) canonical = Serialize(captured, RuleOriginalExecutionJsonContext.Default.ReceiptV1);
                        try { if (!receiptBytes!.AsSpan().SequenceEqual(canonical)) throw Invalid(); }
                        catch (Exception body) { ownership.RecordBodyFailure(body); throw; }
                        finally { ownership.Clear(canonical); }
                        groups = Array.AsReadOnly(captured);

            }
            catch (Exception body)
            {
                receiptOwner.RecordBodyFailure(body);
                throw;
            }
                    }
                    disposition = pending ? RuleOriginalExecutionObservationDisposition.OriginalPending :
                        held ? RuleOriginalExecutionObservationDisposition.OriginalHeld : RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal;

            }
            catch (Exception body)
            {
                documentOwner.RecordBodyFailure(body);
                throw;
            }
                }
                else
                {
                    if (acknowledged || source.GroupCount is < 0 or > MaximumGroups || source.StoredActionCount is null or < 0 or > MaximumActions ||
                        source.CapturedDisposition is null || !TryDecodeSourcePreviewWithOwnedBytes(ownership, Array.AsReadOnly(rosterBytes), source.RosterSha256, out var capture) ||
                        capture!.ActualFormatVersion != source.RosterFormatVersion || capture.GroupCount != source.GroupCount || capture.ActionCount != source.StoredActionCount || capture.Disposition != source.CapturedDisposition) throw Invalid();
                    generation = capture.DocumentGeneration; fingerprint = capture.DocumentFingerprint;
                    account = null; incarnation = null; wholeReason = capture.WholeReason;
                    disposition = pending ? RuleOriginalExecutionObservationDisposition.OriginalPending : RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect;
                }
            }
            else
            {
                if (source.StoredRequestFingerprint is not null || source.StoredActionCount is not null || source.CapturedDisposition is not null ||
                    source.GroupCount is < 1 or > MaximumGroups || !LowerHex(source.SourceExecutionId, 32) ||
                    source.PriorHeldUndoId is not null && !LowerHex(source.PriorHeldUndoId, 32) ||
                    source.ReservationRevision is not { } reserved || reserved <= 0 || reserved > actualSnapshotHead ||
                    !RuleOriginalUndoCodec.TryDecode(Array.AsReadOnly(rosterBytes), source.RosterSha256, out undo)) throw Invalid();
                var request = undo!.Request; var original = request.SourceOriginal; var identity = request.SourceRosterIdentity;
                if (request.UndoId != source.ExecutionId || original.ExecutionId != source.SourceExecutionId ||
                    original.ProfileFingerprint != source.ProfileFingerprint || original.ExpectedDatabaseEpoch != source.DatabaseEpoch ||
                    original.MinimumJournalHeadRevision > actualSnapshotHead || undo.MoveGroupCount != source.GroupCount ||
                    request.ReviewedPreviousHeldUndoId != source.PriorHeldUndoId) throw Invalid();
                if (pending ? source.TerminalRevision is not null || source.StoredHeldReason is not null :
                    source.TerminalRevision is not { } end || end <= reserved || end > actualSnapshotHead) throw Invalid();
                if (held ? !SourceText(source.StoredHeldReason, MaximumPreviewWholeReasonUtf8Bytes) || string.IsNullOrWhiteSpace(source.StoredHeldReason) :
                    source.StoredHeldReason is not null) throw Invalid();
                if (acknowledged && !RuleOriginalUndoCodec.TryDecodeReceipt(undo, Array.AsReadOnly(receiptBytes!), source.ReceiptSha256!, out _)) throw Invalid();
                generation = identity.DocumentGeneration; fingerprint = identity.DocumentFingerprint;
                account = identity.AccountId; incarnation = identity.AccountIncarnationId;
                minimum = original.MinimumJournalHeadRevision; wholeReason = source.StoredHeldReason;
                disposition = pending ? RuleOriginalExecutionObservationDisposition.OriginalPending :
                    held ? RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld : RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal;
            }
            var frozen = source with { RosterBytes = Array.AsReadOnly(ownership.Produce(() => (byte[])rosterBytes.Clone(), output: true).Value),
                ReceiptBytes = receiptBytes is null ? null : Array.AsReadOnly(ownership.Produce(() => (byte[])receiptBytes.Clone(), output: true).Value) };
            var produced = new RuleOriginalSourceSqlOriginal(frozen, generation, fingerprint, account, incarnation,
                minimum, disposition, wholeReason, roster, groups, undo);
            ownership.StoreActualProduced(produced);
            return produced;
        }
        catch (Exception body) { ownership.RecordBodyFailure(body); throw; }
        finally { ownership.Clear(rosterBytes); if (receiptBytes is not null) ownership.Clear(receiptBytes); }
    }

    private static bool TryDecodeSourcePreviewWithOwnedBytes(RuleOriginalSourceSqlCodecOwnership.Invocation ownership,
        IReadOnlyList<byte> bytes, string hash, out RuleOriginalEncodedPreviewCapture? capture)
    {
        using var temporaryOutputs = ownership.TemporaryOutputs();
        return TryDecodePreviewCapture(bytes, hash, out capture);
    }

    internal static RuleOriginalSourceSqlSnapshot CreateKnownSourceSqlIncomplete(int maximumObservedFormat,
        string observedCatalogSha256, string actualEpoch, long actualHead, int actualCount,
        RuleOriginalSourceSqlFault fault, RuleOriginalSourceSqlOriginal[] originals, int? sourceCatalogVersion = null)
    {
        // This internal path receives only exact closed values resolved from the
        // same actual owner's registered, settled capture receivers. It preserves
        // known historical data after helper retirement B; it never recaptures bytes.
        if(sourceCatalogVersion is not (null or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) || sourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog && maximumObservedFormat!=5 ||
            sourceCatalogVersion is null && originals.Any(original=>original.Row.RosterFormatVersion==4)) throw Invalid();
        if (!Enum.IsDefined(fault) || maximumObservedFormat is not (1 or 2 or 3 or 5) ||
            !LowerHex(observedCatalogSha256, 64) || !LowerHex(actualEpoch, 32) || actualHead < 0 ||
            actualCount is < 0 or > MaximumSourceSqlRows || originals.Length > actualCount) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var bytes = checked(8 + (sourceCatalogVersion is null?0:4) + 1 + SourceOptionalIntSize(maximumObservedFormat) + SourceWireTextSize(observedCatalogSha256, 64) +
            SourceWireTextSize(actualEpoch, 32) + SourceOptionalLongSize(actualHead) + SourceOptionalIntSize(actualCount) +
            SourceOptionalIntSize((int)fault) + 4);
        for (var index = 0; index < originals.Length; index++)
        {
            var row = originals[index].Row;
            if (row.DatabaseEpoch != actualEpoch || row.RosterFormatVersion > maximumObservedFormat || !ids.Add(row.ExecutionId) ||
                index != 0 && string.CompareOrdinal(originals[index - 1].Row.ExecutionId, row.ExecutionId) >= 0) throw Invalid();
            bytes = checked(bytes + SourceSqlRowWireSize(row));
            if (bytes > MaximumSourceSqlBytes) throw Invalid();
        }
        return new(RuleOriginalSourceSqlReadState.Incomplete, maximumObservedFormat, observedCatalogSha256,
            actualEpoch, actualHead, actualCount, fault, originals){SourceCatalogVersion=sourceCatalogVersion};
    }

}
