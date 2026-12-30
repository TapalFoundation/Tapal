using System.Security.Cryptography;
using Tapal.Core.Contracts;
using static Tapal.Platform.RuleContinuityMarkerFileSession;

namespace Tapal.Platform;

public static partial class RuleContinuityWholeMarkerCodec
{
    public static RuleContinuityMarkerOriginal CapturePreviewOriginal(
        RuleOriginalPreviewCaptureRequest request, RuleContinuityAnchorStage stage,
        long recordedAtUnixMilliseconds, RuleOriginalExecutionObservationDisposition disposition,
        long observedHead)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(request.Capture);
        var bytes = MarkerResourceContext.ProduceBuffer(() => request.Capture.CopyBytes());
        try
        {
            var header = new RuleContinuityMarkerRequest(request.ExecutionId, request.ProfileFingerprint,
                request.RequestFingerprint, request.Capture.DocumentGeneration, request.Capture.DocumentFingerprint,
                null, null, request.Capture.Sha256, request.ExpectedDatabaseEpoch,
                request.MinimumJournalHeadRevision, request.Capture.GroupCount) { RosterFormatVersion = request.Capture.ActualFormatVersion };
            return ValidateCapturedPreviewOriginal(header, stage, recordedAtUnixMilliseconds, disposition,
                observedHead, request.Capture.WholeReason, bytes, null);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(bytes); }
    }

    public static RuleContinuityMarkerOriginal CaptureKnownPreviewOutcome(
        RuleContinuityMarkerOriginal prior, long recordedAtUnixMilliseconds,
        RuleOriginalPreviewCaptureResult actualKnownResult)
    {
        ArgumentNullException.ThrowIfNull(prior); ArgumentNullException.ThrowIfNull(actualKnownResult);
        if (!RuleOriginalExecutionCodec.IsPreviewCaptureFormat(prior.Request.RosterFormatVersion) || actualKnownResult.ExecutionId != prior.Request.ExecutionId ||
            actualKnownResult.DatabaseEpoch != prior.Request.DatabaseEpoch ||
            actualKnownResult.RequestFingerprint != prior.Request.RequestFingerprint ||
            actualKnownResult.CaptureSha256 != prior.Request.RosterSha256 ||
            actualKnownResult.Disposition != prior.CapturedPreview!.Disposition ||
            actualKnownResult.Capture.Sha256 != prior.Request.RosterSha256 ||
            actualKnownResult.Capture.ActualFormatVersion != prior.Request.RosterFormatVersion) throw Invalid();
        var bytes = MarkerResourceContext.ProduceBuffer(() => actualKnownResult.Capture.CopyBytes());
        try
        {
            if (!bytes.AsSpan().SequenceEqual(prior.Roster)) throw Invalid();
            return ValidateCapturedPreviewOriginal(prior.Request, RuleContinuityAnchorStage.LocalOutcomeKnown,
                recordedAtUnixMilliseconds, RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect,
                actualKnownResult.JournalHeadRevision, prior.HeldReason, prior.Roster, null);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally { MarkerResourceContext.ZeroMemory(bytes); }
    }

    private static RuleContinuityMarkerOriginal ValidateCapturedPreviewOriginal(
        RuleContinuityMarkerRequest request, RuleContinuityAnchorStage stage, long timestamp,
        RuleOriginalExecutionObservationDisposition disposition, long head, string? heldReason,
        byte[] roster, byte[]? receipt)
    {
        if (!RuleOriginalExecutionCodec.IsPreviewCaptureFormat(request.RosterFormatVersion) || !Hex(request.ExecutionId, 32) ||
            !Hex(request.ProfileFingerprint, 64) || !Hex(request.RequestFingerprint, 64) ||
            !Hex(request.DocumentGeneration, 32) || !Hex(request.DocumentFingerprint, 64) ||
            request.AccountId is not null || request.AccountIncarnationId is not null ||
            !Hex(request.RosterSha256, 64) || !Hex(request.DatabaseEpoch, 32) ||
            request.MinimumJournalHeadRevision < 0 || request.CompletePreviewGroupCount is < 0 or > RuleOriginalExecutionCodec.MaximumGroups ||
            timestamp < 0 || head < request.MinimumJournalHeadRevision || receipt is not null ||
            heldReason is null || heldReason.Length == 0 || Utf8.GetByteCount(heldReason) > MaximumHeldReasonUtf8Bytes ||
            stage is not (RuleContinuityAnchorStage.Prepared or RuleContinuityAnchorStage.Reserved or
            RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication or
            RuleContinuityAnchorStage.SupportedRestoreHeld) ||
            disposition is not (RuleOriginalExecutionObservationDisposition.OriginalPending or
            RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect) ||
            disposition == RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect &&
            stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication or
            RuleContinuityAnchorStage.SupportedRestoreHeld) ||
            disposition == RuleOriginalExecutionObservationDisposition.OriginalPending &&
            stage is (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication) ||
            !RuleOriginalExecutionCodec.TryDecodePreviewCapture(Array.AsReadOnly(roster), request.RosterSha256, out var captured) ||
            captured!.ActualFormatVersion != request.RosterFormatVersion || captured.DocumentGeneration != request.DocumentGeneration || captured.DocumentFingerprint != request.DocumentFingerprint ||
            captured.GroupCount != request.CompletePreviewGroupCount || captured.WholeReason != heldReason) throw Invalid();
        // The whole canonical v2 capture is retained; no v1 account or effect
        // facts are fabricated and no ACK/MayStart is accepted for this format.
        return new(request, stage, timestamp, disposition, head, heldReason, MarkerResourceContext.ProduceBuffer(() => (byte[])roster.Clone()), null, null, captured);
    }
}
