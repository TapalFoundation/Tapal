using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class RuleContinuityMarkerFileSession
{
    // Dedicated internal intent interstitial. Ordinary pending publication still
    // requires a final nonpending candidate and cannot append/release a restore.
    internal Task<RuleContinuityMarkerResult> PublishSupportedRestoreHeldAsync(
        RuleContinuityMarkerAcknowledgement exactPrior,
        RuleContinuityNativeItemReceipt exactIntent, RuleContinuityNativeItemReceipt exactKey,
        RuleContinuityWholeMarker candidate, IRuleSupportedRestoreTargetIssuer trustedIssuer,
        RuleSupportedRestoreTargetLease actualTarget)
    {
        ArgumentNullException.ThrowIfNull(exactPrior); ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(trustedIssuer); ArgumentNullException.ThrowIfNull(actualTarget);
        bool Owns() => ReferenceEquals(actualTarget.Issuer, trustedIssuer) &&
            actualTarget.TargetBinding == native.Binding && actualTarget.IsCurrentlyOwned &&
            trustedIssuer.OwnsTargetLease(actualTarget);
        if (!Owns()) throw RuleContinuityWholeMarkerCodec.Invalid();
        return Admit(() => ExecuteAsync(exactIntent, exactKey, exactPrior, candidate, null,
            restoreOwnership: Owns), CancellationToken.None);
    }
    private static bool MatchesRestoreFencePredecessor(RuleContinuityWholeMarker prior,
        RuleContinuityWholeMarker proposed, RuleContinuityAnchorData actualIntent)
    {
        var before = prior.Header; var after = proposed.Header;
        return before.Stage == RuleContinuityAnchorStage.Ready && !before.PublicationPending &&
            before.Sequence == 1 && before.JournalHeadFloor == 0 && before.CurrentOriginalId is null &&
            prior.Originals.Count == 0 && proposed.Originals.Count == 0 &&
            after.Stage == RuleContinuityAnchorStage.SupportedRestoreHeld && after.PublicationPending &&
            after.Sequence == before.Sequence + 1 && after.JournalHeadFloor == 0 && after.CurrentOriginalId is null &&
            after.Binding == before.Binding && after.AuthorityGeneration == before.AuthorityGeneration &&
            after.MarkerKeyBindingSha256 == before.MarkerKeyBindingSha256 && MatchesAnchor(proposed, actualIntent) &&
            // Require the entire canonical empty target, including absence of
            // archived cohorts in a future codec. No effect prefix is adopted.
            RuleContinuityWholeMarkerCodec.Capture(before, Array.Empty<RuleContinuityMarkerOriginal>()).Sha256 == prior.Sha256 &&
            RuleContinuityWholeMarkerCodec.Capture(after, Array.Empty<RuleContinuityMarkerOriginal>()).Sha256 == proposed.Sha256;
    }
}
