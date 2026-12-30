using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using static Tapal.Platform.RuleContinuityMarkerFileSession;

namespace Tapal.Platform;

/// <summary>Strict canonical binary framing plus existing version-1 whole roster/receipt validation. All output remains data.</summary>
public static partial class RuleContinuityWholeMarkerCodec
{
    public const int MaximumOriginals = 1024;
    public const int MaximumPlaintextBytes = 2 * 1024 * 1024;
    public const int MaximumHeldReasonUtf8Bytes = 8192;
    public const int MaximumAccountIdUtf8Bytes = 512;
    private static readonly byte[] Magic = "TRWM0001"u8.ToArray();
    private static readonly byte[] PreviewMagic = "TRWM0002"u8.ToArray();
    private static readonly byte[] UndoMagic = "TRWM0003"u8.ToArray();
    private static readonly byte[] FutureExecutionMagic = "TRWM0007"u8.ToArray();
    private static readonly byte[] FuturePreviewMagic = "TRWM0006"u8.ToArray();
    private static readonly byte[] BoundedAccountIdMagic = "TRWM0008"u8.ToArray();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool ValidAccountId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.IndexOf('\0') < 0 &&
        Utf8.GetByteCount(value) <= MaximumAccountIdUtf8Bytes;

    public static RuleContinuityMarkerOriginal CaptureOriginal(
        RuleOriginalApplyRequest request, RuleOriginalEncodedRoster roster,
        RuleContinuityAnchorStage stage, long recordedAtUnixMilliseconds,
        RuleOriginalExecutionObservationDisposition disposition, long observedHead,
        RuleOriginalEncodedReceipt? receipt = null, string? heldReason = null)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(roster);
        // Re-encode the complete supplied request, not only an eligible prefix.
        var complete = request.FutureOrigin is null ? RuleOriginalExecutionCodec.EncodeRoster(request.ExpectedDocumentGeneration,
            request.ExpectedDocumentFingerprint, request.ExpectedAccountIncarnationId,request.Plans, request.HeldSources) :
            RuleOriginalExecutionCodec.EncodeFutureRoster(request.ExpectedDocumentGeneration,request.ExpectedDocumentFingerprint,
                request.ExpectedAccountIncarnationId,request.Plans,request.FutureOrigin);
        var supplied = MarkerResourceContext.ProduceBuffer(() => roster.CopyBytes()); var captured = MarkerResourceContext.ProduceBuffer(() => complete.CopyBytes());
        byte[]? receiptBytes = null;
        try
        {
            if (!supplied.AsSpan().SequenceEqual(captured) ||
                request.ExpectedRosterSha256 != complete.Sha256 ||
                request.CompletePreviewGroupCount != complete.GroupCount) throw Invalid();
            var header = new RuleContinuityMarkerRequest(request.ExecutionId, request.ProfileFingerprint,
                request.RequestFingerprint, request.ExpectedDocumentGeneration,
                request.ExpectedDocumentFingerprint, complete.Identity.AccountId,
                request.ExpectedAccountIncarnationId, complete.Sha256, request.ExpectedDatabaseEpoch,
                request.MinimumJournalHeadRevision, request.CompletePreviewGroupCount){RosterFormatVersion=complete.FormatVersion};
            receiptBytes = receipt is null ? null : MarkerResourceContext.ProduceBuffer(() => receipt.CopyBytes());
            return ValidateOriginal(header, stage, recordedAtUnixMilliseconds, disposition,
                observedHead, heldReason, captured, receiptBytes);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally
        {
            MarkerResourceContext.ZeroMemory(supplied); MarkerResourceContext.ZeroMemory(captured);
            if (receiptBytes is not null) MarkerResourceContext.ZeroMemory(receiptBytes);
        }
    }

    public static RuleContinuityWholeMarker Capture(RuleContinuityMarkerHeader header,
        IReadOnlyList<RuleContinuityMarkerOriginal> originals)
    {
        ArgumentNullException.ThrowIfNull(header); ArgumentNullException.ThrowIfNull(originals);
        if (originals.Count > MaximumOriginals) throw Invalid();
        // The bounded writer refuses growth before allocation/write. Decode
        // reconstructs independently frozen originals from the exact bytes.
        using var writer = new Writer();
        try
        {
            var framedBoundedAccountId = originals.Any(original => original?.Request.AccountId is { } accountId && !Hex(accountId, 32));
            var framedFutureExecution = !framedBoundedAccountId && originals.Any(original => original?.Request.RosterFormatVersion == 4);
            var framedFuturePreview = !framedBoundedAccountId && originals.Any(original => original?.Request.RosterFormatVersion == 5);
            var framedUndo = !framedBoundedAccountId && originals.Any(original => original?.Request.RosterFormatVersion == 3);
            var framedV2 = framedBoundedAccountId || framedFutureExecution || framedFuturePreview || framedUndo || originals.Any(original => original?.Request.RosterFormatVersion == 2);
            writer.Raw(framedBoundedAccountId ? BoundedAccountIdMagic : framedFutureExecution ? FutureExecutionMagic : framedFuturePreview ? FuturePreviewMagic : framedUndo ? UndoMagic : framedV2 ? PreviewMagic : Magic); WriteHeader(writer, header); writer.Int(originals.Count);
            for (var i = 0; i < originals.Count; i++) WriteOriginal(writer, originals[i] ?? throw Invalid(), framedV2, framedBoundedAccountId);
            var bytes = writer.Finish();
            try { return Decode(bytes); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
            finally { MarkerResourceContext.ZeroMemory(bytes); }
        }
        catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
    }

    /// <summary>
    /// Reconcile the same original's complete retained roster and exact SQL
    /// observation as data. This does not reconstruct an Apply request or
    /// grant an imported original permission to run again. A SQL held row does
    /// not expose its earlier reason; absence remains unknown, never invented.
    /// </summary>
    public static RuleContinuityMarkerOriginal CaptureObservedOutcome(
        RuleContinuityMarkerOriginal prior, RuleContinuityAnchorStage stage,
        long recordedAtUnixMilliseconds, RuleOriginalExecutionObservation observation,
        string? actuallyKnownHeldReason = null)
    {
        ArgumentNullException.ThrowIfNull(prior); ArgumentNullException.ThrowIfNull(observation);
        if (observation.DatabaseEpoch != prior.Request.DatabaseEpoch ||
            observation.RosterSha256 != prior.Request.RosterSha256 || observation.JournalHeadRevision is null ||
            observation.RosterBytes is null || observation.RosterBytes.Count != prior.Roster.Length) throw Invalid();
        for (var i = 0; i < prior.Roster.Length; i++)
        if (observation.RosterBytes[i] != prior.Roster[i]) throw Invalid();
        if (prior.Request.RosterFormatVersion == 3)
        {
            if (observation.RosterFormatVersion != 3 || observation.OriginalUndo?.Sha256 != prior.Request.RosterSha256) throw Invalid();
            byte[]? actualReceipt = observation.ReceiptBytes is null ? null : MarkerResourceContext.ProduceBuffer(() => observation.ReceiptBytes.ToArray());
            try
            {
                if (actualReceipt is not null && observation.ReceiptSha256 != Hash(actualReceipt)) throw Invalid();
                return ValidateUndoOriginal(prior.Request, stage, recordedAtUnixMilliseconds, observation.Disposition,
                    observation.JournalHeadRevision.Value, observation.OriginalUndoHeldReason, prior.Roster, actualReceipt);
            } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
            finally { if (actualReceipt is not null) MarkerResourceContext.ZeroMemory(actualReceipt); }
        }
        if (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(prior.Request.RosterFormatVersion))
        {
            if (!RuleOriginalExecutionCodec.TryDecodeHistoricalPreviewCapture(
                new(prior.Request.ExecutionId, prior.Request.ProfileFingerprint, prior.Request.RequestFingerprint,
                prior.Request.RosterSha256, prior.Request.DatabaseEpoch, prior.Request.MinimumJournalHeadRevision),
                prior.Request.DocumentGeneration, prior.Request.DocumentFingerprint, observation, out _)) throw Invalid();
            return ValidateCapturedPreviewOriginal(prior.Request, stage, recordedAtUnixMilliseconds, observation.Disposition,
                observation.JournalHeadRevision.Value, actuallyKnownHeldReason ?? prior.HeldReason, prior.Roster, null);
        }
        byte[]? receipt = null;
        try
        {
            if (observation.ReceiptBytes is { } supplied)
            {
                if (supplied.Count is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw Invalid();
                receipt = MarkerResourceContext.ProduceBuffer(() => new byte[supplied.Count]);
                for (var i = 0; i < receipt.Length; i++) receipt[i] = supplied[i];
                if (observation.ReceiptSha256 != Hash(receipt)) throw Invalid();
            }
            else if (observation.ReceiptSha256 is not null) throw Invalid();
            var result = ValidateOriginal(prior.Request, stage, recordedAtUnixMilliseconds, observation.Disposition,
                observation.JournalHeadRevision.Value, actuallyKnownHeldReason ?? prior.HeldReason, prior.Roster, receipt);
            if (observation.GroupCount != result.Request.CompletePreviewGroupCount ||
                observation.ActionCount != result.Facts.Groups.Sum(group => group.Actions.Count)) throw Invalid();
            return result;
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt); }
    }

    /// <summary>Retain every actually supplied local result fact without turning it into permission to retry.</summary>
    public static RuleContinuityMarkerOriginal CaptureLocalOutcome(
        RuleContinuityMarkerOriginal prior, RuleContinuityAnchorStage stage,
        long recordedAtUnixMilliseconds, RuleOriginalApplyResult actualResult)
    {
        ArgumentNullException.ThrowIfNull(prior); ArgumentNullException.ThrowIfNull(actualResult);
        if (prior.Request.RosterFormatVersion is not (1 or 4) || actualResult.ExecutionId != prior.Request.ExecutionId || actualResult.DatabaseEpoch != prior.Request.DatabaseEpoch ||
            actualResult.RosterSha256 != prior.Request.RosterSha256 || actualResult.HeldSources is null ||
            actualResult.HeldSources.Count != prior.Facts.HeldSources.Count) throw Invalid();
        for (var i = 0; i < actualResult.HeldSources.Count; i++)
        if (actualResult.HeldSources[i] != prior.Facts.HeldSources[i]) throw Invalid();
        byte[]? receipt = null;
        try
        {
            RuleOriginalExecutionObservationDisposition disposition;
            if (actualResult.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal)
            {
                // Private data-only re-encoding from complete retained facts.
                // No RuleOriginalApplyRequest is reconstructed or returned.
                var groups = prior.Facts.Groups.Select(group => new RuleApplyMessagePlan(
                    group.Message with { LocalIncarnationToken = group.MessageLocalIncarnationToken },
                    group.SourceFolder, group.ProviderKind, group.Actions, group.CreationIdentity)).ToArray();
                var roster = prior.Facts.FutureOrigin is null ? RuleOriginalExecutionCodec.EncodeRoster(prior.Request.DocumentGeneration,
                    prior.Request.DocumentFingerprint, prior.Request.AccountIncarnationId!,groups,prior.Facts.HeldSources):
                    RuleOriginalExecutionCodec.EncodeFutureRoster(prior.Request.DocumentGeneration,prior.Request.DocumentFingerprint,
                        prior.Request.AccountIncarnationId!,groups,prior.Facts.FutureOrigin);
                var encoded = MarkerResourceContext.ProduceBuffer(() => roster.CopyBytes());
                try { if (!encoded.AsSpan().SequenceEqual(prior.Roster)) throw Invalid(); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
                finally { MarkerResourceContext.ZeroMemory(encoded); }
                receipt = MarkerResourceContext.ProduceBuffer(() => RuleOriginalExecutionCodec.EncodeAcknowledgedReceipt(prior.Request.ExecutionId, roster, actualResult.Groups).CopyBytes());
                disposition = RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal;
            }
            else if (actualResult.Disposition == RuleOriginalApplyDisposition.HeldAfterReservation)
            {
                if (actualResult.Groups is null || actualResult.Groups.Count != 0) throw Invalid();
                disposition = RuleOriginalExecutionObservationDisposition.OriginalHeld;
            }
            else throw Invalid();
            return ValidateOriginal(prior.Request, stage, recordedAtUnixMilliseconds, disposition,
                actualResult.JournalHeadRevision, actualResult.HeldReason ?? prior.HeldReason, prior.Roster, receipt);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt); }
    }

    internal static RuleContinuityWholeMarker Decode(ReadOnlySpan<byte> source) =>
    source.Length >= MixedArchiveMagic.Length && source[..MixedArchiveMagic.Length].SequenceEqual(MixedArchiveMagic)
    ? DecodeMixedArchiveFrame(source) :
    source.Length >= ArchiveMagic.Length && source[..ArchiveMagic.Length].SequenceEqual(ArchiveMagic)
    ? DecodeArchivedFrame(source) : DecodeLegacy(source);

    private static RuleContinuityWholeMarker DecodeLegacy(ReadOnlySpan<byte> source)
    {
        if (source.Length is < 1 or > MaximumPlaintextBytes) throw Invalid();
        var reader = new Reader(source);
        var framing = reader.Fixed(Magic.Length);
        var framedBoundedAccountId = framing.SequenceEqual(BoundedAccountIdMagic);
        var framedFutureExecution=framing.SequenceEqual(FutureExecutionMagic);
        var framedFuturePreview = framing.SequenceEqual(FuturePreviewMagic);
        var framedUndo = framing.SequenceEqual(UndoMagic);
        var framedV2 = framedBoundedAccountId || framedFutureExecution || framedFuturePreview || framedUndo || framing.SequenceEqual(PreviewMagic);
        if (!framedV2 && !framing.SequenceEqual(Magic)) throw Invalid();
        var binding = new RuleContinuityProfileBinding(reader.Hex(32), reader.Hex(64), reader.Hex(32));
        var generation = reader.Hex(32); var keyBinding = reader.Hex(64);
        var sequence = reader.Long(); var head = reader.Long();
        var stage = (RuleContinuityAnchorStage)reader.Byte(); var pending = reader.Bool();
        var current = reader.OptionalHex(32);
        var header = new RuleContinuityMarkerHeader(binding, generation, keyBinding, sequence, head, stage, pending, current);
        var count = reader.Int();
        if (count is < 0 or > MaximumOriginals) throw Invalid();
        var entries = new RuleContinuityMarkerOriginal[count];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var format = framedV2 ? reader.Int() : 1;
            if (format is not (1 or 2 or 3 or 4 or 5) ||
                format == 4 && !framedFutureExecution && !framedBoundedAccountId ||
                format == 3 && !framedUndo && !framedFuturePreview && !framedFutureExecution && !framedBoundedAccountId ||
                format == 5 && !framedFuturePreview && !framedFutureExecution && !framedBoundedAccountId) throw Invalid();
            var execution = reader.Hex(32); var profile = reader.Hex(64); var fingerprint = reader.Hex(64);
            var document = reader.Hex(32); var documentFingerprint = reader.Hex(64);
            var account = framedBoundedAccountId
                ? reader.Text(MaximumAccountIdUtf8Bytes)
                : format is 1 or 4 ? reader.Hex(32) : reader.OptionalHex(32);
            var incarnation = format is 1 or 4 ? reader.Hex(32) : reader.OptionalHex(32);
            var request = new RuleContinuityMarkerRequest(execution, profile, fingerprint, document, documentFingerprint,
                account, incarnation, reader.Hex(64), reader.Hex(32), reader.Long(), reader.Int()) { RosterFormatVersion = format };
            var originalStage = (RuleContinuityAnchorStage)reader.Byte(); var timestamp = reader.Long();
            var disposition = (RuleOriginalExecutionObservationDisposition)reader.Byte();
            var observedHead = reader.Long(); var reason = reader.Text(MaximumHeldReasonUtf8Bytes);
            var roster = reader.Blob(RuleOriginalExecutionCodec.MaximumJsonBytes, required: true)!;
            var receipt = reader.Blob(RuleOriginalExecutionCodec.MaximumJsonBytes, required: false);
            try
            {
                entries[i] = ValidateOriginal(request, originalStage, timestamp, disposition, observedHead, reason, roster, receipt);
                if (!ids.Add(request.ExecutionId)) throw Invalid();
                var foreign = request.ProfileFingerprint != binding.ProfileFingerprint || request.DatabaseEpoch != binding.DatabaseEpoch;
                if (foreign)
                {
                    // Imported original facts stay in their source domains.
                    // They cannot be adopted into Ready/effect stages, nor may
                    // their foreign SQL head be compared with the target head.
                    if (stage != RuleContinuityAnchorStage.SupportedRestoreHeld || !pending ||
                        originalStage != RuleContinuityAnchorStage.SupportedRestoreHeld) throw Invalid();
                }
                else if (observedHead > head) throw Invalid();
            } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
            finally
            {
                MarkerResourceContext.ZeroMemory(roster);
                if (receipt is not null) MarkerResourceContext.ZeroMemory(receipt);
            }
        }
        if (!reader.Done || framedUndo && !entries.Any(entry => entry.Request.RosterFormatVersion == 3) ||
            framedV2 && !framedUndo && !framedFuturePreview && !framedFutureExecution && !framedBoundedAccountId && !entries.Any(entry => entry.Request.RosterFormatVersion == 2) ||
            framedFuturePreview && !entries.Any(entry => entry.Request.RosterFormatVersion == 5) ||
            framedFutureExecution && !entries.Any(entry=>entry.Request.RosterFormatVersion==4) ||
            framedBoundedAccountId && !entries.Any(entry => entry.Request.AccountId is { } accountId && !Hex(accountId, 32))) throw Invalid();
        RequireCompleteUndoHistory(entries);
        var currentEntry = current is null ? null : entries.SingleOrDefault(entry => entry.Request.ExecutionId == current);
        if (current is not null && (currentEntry is null || currentEntry.Stage != stage)) throw Invalid();
        var tuple = currentEntry is null ? null : new RuleContinuityOriginalData(current!,
            currentEntry.Request.RequestFingerprint, currentEntry.Request.RosterSha256);
        // Reuse the finite stage/tuple/pending rules without confusing independent
        // native sequence and SQL head domains or deriving authority from either.
        if (!RuleContinuityAnchorCodec.TryEncode(new(1, generation, binding, sequence, head,
            new string('0', 64), keyBinding, stage, pending, tuple), out _)) throw Invalid();
        if (stage == RuleContinuityAnchorStage.EnrollmentPending && count != 0) throw Invalid();
        var owned = MarkerResourceContext.Copy(source);
        return new(header, entries, owned, Hash(owned));
    }

    internal static bool PreservesHistory(RuleContinuityWholeMarker prior, RuleContinuityWholeMarker proposed)
    {
        var old = prior.Header; var next = proposed.Header;
        // This is the ordinary publication contract. A nominal held header or
        // parsed archive cannot enter, continue or release supported restore;
        // that requires a separately configured actual restore owner/publisher.
        if (old.Stage == RuleContinuityAnchorStage.SupportedRestoreHeld ||
            next.Stage == RuleContinuityAnchorStage.SupportedRestoreHeld) return false;
        if (old.Binding != next.Binding || old.AuthorityGeneration != next.AuthorityGeneration ||
            old.MarkerKeyBindingSha256 != next.MarkerKeyBindingSha256 || old.Sequence == long.MaxValue ||
            next.Sequence != old.Sequence + 1 || next.JournalHeadFloor < old.JournalHeadFloor ||
            proposed.Originals.Count < prior.Originals.Count || !PreservesArchivedHistory(prior, proposed)) return false;
        for (var i = 0; i < prior.Originals.Count; i++)
        {
            var before = prior.Originals[i]; var after = proposed.Originals[i];
            if (before.Request != after.Request || !before.Roster.AsSpan().SequenceEqual(after.Roster) ||
                after.ObservedJournalHead < before.ObservedJournalHead ||
                after.RecordedAtUnixMilliseconds < before.RecordedAtUnixMilliseconds ||
                (int)after.Stage < (int)before.Stage) return false;
            // An acknowledged local outcome and its exact facts cannot be erased
            // by a later held/restore stage. Existing held facts also stay retained.
            if (before.Receipt is not null && (after.Receipt is null ||
                !before.Receipt.AsSpan().SequenceEqual(after.Receipt))) return false;
            if (before.HeldReason is not null && before.HeldReason != after.HeldReason) return false;
            if (before.Disposition == RuleOriginalExecutionObservationDisposition.OriginalHeld &&
                after.Disposition == RuleOriginalExecutionObservationDisposition.OriginalPending) return false;
            if ((before.Disposition is RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect or
                RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld or RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal) &&
                after.Disposition != before.Disposition) return false;
        }
        return true;
    }

    private static RuleContinuityMarkerOriginal ValidateOriginal(RuleContinuityMarkerRequest request,
        RuleContinuityAnchorStage stage, long timestamp, RuleOriginalExecutionObservationDisposition disposition,
        long head, string? heldReason, byte[] roster, byte[]? receipt)
    {
        if (request.RosterFormatVersion == 3)
        return ValidateUndoOriginal(request, stage, timestamp, disposition, head, heldReason, roster, receipt);
        if (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(request.RosterFormatVersion))
        return ValidateCapturedPreviewOriginal(request, stage, timestamp, disposition, head, heldReason, roster, receipt);
        if (request.RosterFormatVersion is not (1 or 4)) throw Invalid();
        if (!Hex(request.ExecutionId, 32) || !Hex(request.ProfileFingerprint, 64) ||
            !Hex(request.RequestFingerprint, 64) || !Hex(request.DocumentGeneration, 32) ||
            !Hex(request.DocumentFingerprint, 64) || !ValidAccountId(request.AccountId) ||
            !Hex(request.AccountIncarnationId, 32) || !Hex(request.RosterSha256, 64) ||
            !Hex(request.DatabaseEpoch, 32) || request.MinimumJournalHeadRevision < 0 ||
            request.CompletePreviewGroupCount is < 1 or > RuleOriginalExecutionCodec.MaximumGroups ||
            timestamp < 0 || head < request.MinimumJournalHeadRevision ||
            !Enum.IsDefined(stage) || (int)stage < (int)RuleContinuityAnchorStage.Prepared ||
            heldReason is not null && (heldReason.Length == 0 || Utf8.GetByteCount(heldReason) > MaximumHeldReasonUtf8Bytes)) throw Invalid();
        var expected = new RuleOriginalExecutionObservationRequest(request.ExecutionId,
            request.ProfileFingerprint, request.RequestFingerprint, request.RosterSha256,
            request.DatabaseEpoch, request.MinimumJournalHeadRevision);
        // Group/action counts are obtained from the complete canonical roster,
        // not guessed from a digest or current mailbox. This partial uses the
        // established strict historical reader for both roster and receipt.
        var counts = RuleContinuityRosterCounts.Read(roster);
        var observation = new RuleOriginalExecutionObservation(disposition, request.DatabaseEpoch,
            head, request.RosterSha256, receipt is null ? null : Hash(receipt),
            counts.Groups, counts.Actions, Array.AsReadOnly(roster), receipt is null ? null : Array.AsReadOnly(receipt)){RosterFormatVersion=request.RosterFormatVersion};
        if (counts.Groups != request.CompletePreviewGroupCount ||
            !RuleOriginalExecutionCodec.TryDecodeHistorical(expected,
            new(request.DocumentGeneration, request.DocumentFingerprint, request.AccountId!, request.AccountIncarnationId!),
            observation, out var facts) ||
            disposition == RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal &&
            stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication or RuleContinuityAnchorStage.SupportedRestoreHeld) ||
            // A known held SQL result retains its complete original roster
            // and actual reason without an acknowledged effect receipt. Only
            // these known outcomes fit known stages; pending stays unresolved.
            disposition is not (RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal or
            RuleOriginalExecutionObservationDisposition.OriginalHeld) &&
            stage is (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication)) throw Invalid();
        return new(request, stage, timestamp, disposition, head, heldReason,
            MarkerResourceContext.ProduceBuffer(() => (byte[])roster.Clone()), receipt is null ? null : MarkerResourceContext.ProduceBuffer(() => (byte[])receipt.Clone()), facts!);
    }

    private static void WriteHeader(Writer writer, RuleContinuityMarkerHeader header)
    {
        ArgumentNullException.ThrowIfNull(header.Binding);
        if (!Enum.IsDefined(header.Stage)) throw Invalid();
        writer.Hex(header.Binding.InstallationId, 32); writer.Hex(header.Binding.ProfileFingerprint, 64);
        writer.Hex(header.Binding.DatabaseEpoch, 32); writer.Hex(header.AuthorityGeneration, 32);
        writer.Hex(header.MarkerKeyBindingSha256, 64); writer.Long(header.Sequence); writer.Long(header.JournalHeadFloor);
        writer.Byte((byte)header.Stage); writer.Byte(header.PublicationPending ? (byte)1 : (byte)0);
        writer.OptionalHex(header.CurrentOriginalId, 32);
    }
    private static void WriteOriginal(Writer writer, RuleContinuityMarkerOriginal original, bool framedV2, bool framedBoundedAccountId = false)
    {
        var request = original.Request;
        if (framedV2) writer.Int(request.RosterFormatVersion);
        writer.Hex(request.ExecutionId, 32); writer.Hex(request.ProfileFingerprint, 64); writer.Hex(request.RequestFingerprint, 64);
        writer.Hex(request.DocumentGeneration, 32); writer.Hex(request.DocumentFingerprint, 64);
        if (framedBoundedAccountId)
        {
            writer.Text(request.AccountId, MaximumAccountIdUtf8Bytes);
            if (request.RosterFormatVersion is 1 or 4)
                writer.Hex(request.AccountIncarnationId!, 32);
            else
                writer.OptionalHex(request.AccountIncarnationId, 32);
        }
        else if (request.RosterFormatVersion is 1 or 4)
        { writer.Hex(request.AccountId!, 32); writer.Hex(request.AccountIncarnationId!, 32); }
        else
        { writer.OptionalHex(request.AccountId, 32); writer.OptionalHex(request.AccountIncarnationId, 32); }
        writer.Hex(request.RosterSha256, 64); writer.Hex(request.DatabaseEpoch, 32);
        writer.Long(request.MinimumJournalHeadRevision); writer.Int(request.CompletePreviewGroupCount);
        writer.Byte((byte)original.Stage); writer.Long(original.RecordedAtUnixMilliseconds);
        writer.Byte((byte)original.Disposition); writer.Long(original.ObservedJournalHead);
        writer.Text(original.HeldReason, MaximumHeldReasonUtf8Bytes);
        writer.Blob(original.Roster); writer.Blob(original.Receipt);
    }
    internal static string Hash(ReadOnlySpan<byte> bytes)
    {
        var digest = MarkerResourceContext.ProduceBuffer(() => new byte[32]);
        try { SHA256.HashData(bytes, digest); return Convert.ToHexString(digest).ToLowerInvariant(); }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        finally { MarkerResourceContext.ZeroMemory(digest); }
    }
    internal static bool Hex(string? value, int count) => value is not null && value.Length == count &&
    value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static InvalidDataException Invalid()
    {
        var error = new InvalidDataException("Rules whole marker is held.");
        MarkerResourceContext.RecordBodyFailure(error);
        return error;
    }

    private sealed class Writer : IDisposable
    {
        private readonly MarkerResourceGroup backing = new();
        private readonly MarkerResourceSlot? physical;
        private byte[]? actualBuffer;
        private int length;
        internal Writer()
        {
            if (MarkerResourceContext.CurrentResources is { } owner)
            {
                physical = owner.Reserve(_ => backing.DisposeAsync());
                physical.AdoptExternal(this);
            }
        }
        internal void Raw(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > MaximumPlaintextBytes - length) throw Invalid();
            var required = length + bytes.Length;
            if (required > (actualBuffer?.Length ?? 0))
            {
                var capacity = Math.Max(required, Math.Min(MaximumPlaintextBytes,
                    Math.Max(256, (actualBuffer?.Length ?? 0) * 2)));
                // Reserve the exact new backing buffer before allocation. The
                // displaced backing remains retained until its cached zero joins.
                var next = backing.ProduceBuffer(() => new byte[capacity]);
                var old = actualBuffer;
                if (old is not null) old.AsSpan(0, length).CopyTo(next);
                actualBuffer = next;
                if (old is not null)
                try { backing.RetireBuffer(old); }
                catch (Exception error) { MarkerResourceContext.RecordRetirementFailure(error); }
            }
            if (!bytes.IsEmpty) bytes.CopyTo(actualBuffer.AsSpan(length));
            length = required;
        }
        internal void Byte(byte value) { Span<byte> bytes = stackalloc byte[1]; bytes[0] = value; Raw(bytes); }
        internal void Int(int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); Raw(bytes); }
        internal void Long(long value) { if (value < 0) throw Invalid(); Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); Raw(bytes); }
        internal void Hex(string value, int count) { if (!RuleContinuityWholeMarkerCodec.Hex(value, count)) throw Invalid(); Raw(MarkerResourceContext.ProduceBuffer(() => Utf8.GetBytes(value))); }
        internal void OptionalHex(string? value, int count) { Byte(value is null ? (byte)0 : (byte)1); if (value is not null) Hex(value, count); }
        internal void Text(string? value, int maximum)
        { if (value is null) { Int(-1); return; } var count = Utf8.GetByteCount(value); if (count > maximum) throw Invalid(); Int(count); Raw(MarkerResourceContext.ProduceBuffer(() => Utf8.GetBytes(value))); }
        internal void Blob(byte[]? bytes) { Int(bytes?.Length ?? -1); if (bytes is not null) Raw(bytes); }
        internal byte[] Finish()
        {
            var result = MarkerResourceContext.ProduceBuffer(() => new byte[length]);
            if (length != 0) actualBuffer.AsSpan(0, length).CopyTo(result);
            return result;
        }
        public void Dispose()
        {
            var actual = physical?.DisposeAsync().AsTask() ?? backing.DisposeAsync().AsTask();
            try
            {
                if (!actual.IsCompleted) throw new InvalidOperationException("Marker backing retirement remains unsettled.");
                if (actual.Exception is { } failure) ExceptionDispatchInfo.Capture(failure.InnerException ?? failure).Throw();
                if (!actual.IsCompletedSuccessfully) throw new InvalidOperationException("Marker backing retirement is unconfirmed.");
                actualBuffer = null;
            }
            catch (Exception error)
            {
                if (physical is null) throw;
                MarkerResourceContext.RecordRetirementFailure(error);
            }
        }
    }

    private ref struct Reader
    {
        private ReadOnlySpan<byte> remaining;
        internal Reader(ReadOnlySpan<byte> bytes) => remaining = bytes;
        internal bool Done => remaining.IsEmpty;
        internal ReadOnlySpan<byte> Fixed(int count)
        { if (count < 0 || count > remaining.Length) throw Invalid(); var bytes = remaining[..count]; remaining = remaining[count..]; return bytes; }
        internal byte Byte() => Fixed(1)[0];
        internal bool Bool() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Fixed(4));
        internal long Long() { var value = BinaryPrimitives.ReadInt64LittleEndian(Fixed(8)); if (value < 0) throw Invalid(); return value; }
        internal string Hex(int count) { var value = Utf8.GetString(Fixed(count)); if (!RuleContinuityWholeMarkerCodec.Hex(value, count)) throw Invalid(); return value; }
        internal string? OptionalHex(int count) => Byte() switch { 0 => null, 1 => Hex(count), _ => throw Invalid() };
        internal string? Text(int maximum) { var count = Int(); if (count == -1) return null; if (count < 0 || count > maximum) throw Invalid(); return Utf8.GetString(Fixed(count)); }
        internal byte[]? Blob(int maximum, bool required)
        { var count = Int(); if (count == -1 && !required) return null; if (count < 1 || count > maximum) throw Invalid(); return MarkerResourceContext.Copy(Fixed(count)); }
    }
}

// Only count extraction; full strict fields, duplicate/name checks, canonical
// bytes and historical semantics are validated by the established codec above.
internal static class RuleContinuityRosterCounts
{
    internal static (int Groups, int Actions) Read(byte[] bytes)
    {
        if (bytes.Length is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw RuleContinuityWholeMarkerCodec.Invalid();
        using var documentOwner = new MarkerOwnedDisposable<System.Text.Json.JsonDocument>(() => System.Text.Json.JsonDocument.Parse(bytes, new() { MaxDepth = 12 }));
        try
        {
            var document = documentOwner.Value;
            var root = document.RootElement;
            var eligible = root.GetProperty("EligibleGroups"); var held = root.GetProperty("HeldSources");
            var groups = checked(eligible.GetArrayLength() + held.GetArrayLength()); var actions = 0;
            if (groups is < 1 or > RuleOriginalExecutionCodec.MaximumGroups) throw RuleContinuityWholeMarkerCodec.Invalid();
            foreach (var group in eligible.EnumerateArray())
            { actions = checked(actions + group.GetProperty("Actions").GetArrayLength()); if (actions > RuleOriginalExecutionCodec.MaximumActions) throw RuleContinuityWholeMarkerCodec.Invalid(); }
            return (groups, actions);
        }
        catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
    }
}
