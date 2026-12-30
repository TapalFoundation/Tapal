using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IRuleOriginalContinuityCompositionWitness
{
    private IRuleOriginalContinuityStoreIssuer? boundRuleOriginalContinuityIssuer;

    // Configuration only; an operation still needs its actual retained lease.
    public bool HasBoundRuleOriginalContinuityIssuer(IRuleOriginalContinuityStoreIssuer issuer) =>
        issuer is not null && ReferenceEquals(Volatile.Read(ref boundRuleOriginalContinuityIssuer), issuer) &&
        options.RequiredExistingProfile is { } selected && selected == issuer.Binding;

    /// <summary>
    /// Trusted composition selects one actual original Rules coordinator. No
    /// provider is selected by default; rebinding cannot replace a live issuer.
    /// This does not initialize/enroll a profile or activate the legacy caller.
    /// </summary>
    public void BindRuleOriginalContinuityIssuer(IRuleOriginalContinuityStoreIssuer issuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        var prior = Interlocked.CompareExchange(ref boundRuleOriginalContinuityIssuer, issuer, null);
        if (prior is not null && !ReferenceEquals(prior, issuer))
            throw new InvalidOperationException("The original Rules store has a different continuity issuer.");
    }

    private static void RequireOriginalRuleContinuityCheckpoint(
        IRuleOriginalContinuityStoreIssuer issuer,
        RuleOriginalContinuityStoreLease lease,
        RuleOriginalContinuityStoreContext context,
        RuleOriginalContinuityStoreCheckpoint checkpoint,
        RuleContinuityAnchorStage stage,
        long actualJournalHead,
        ref long previousSequence)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(checkpoint);
        var request = context.Request;
        var anchor = checkpoint.Native.Anchor.Data;
        var original = anchor.Original;
        if (!ReferenceEquals(lease.Issuer, issuer) || !ReferenceEquals(lease.Context, context) ||
            !issuer.OwnsLease(lease) || !lease.OwnsCheckpoint(checkpoint) ||
            checkpoint.Native.Kind != RuleContinuityNativeAcknowledgementKind.PublishedAndReadBack ||
            anchor.Stage != stage || anchor.PublicationPending ||
            anchor.Binding != issuer.Binding ||
            anchor.Binding.ProfileFingerprint != request.ProfileFingerprint ||
            anchor.Binding.DatabaseEpoch != request.ExpectedDatabaseEpoch ||
            anchor.JournalHeadFloor != actualJournalHead ||
            anchor.Sequence <= previousSequence ||
            original is null || original.ExecutionId != request.ExecutionId ||
            original.RequestSha256 != request.RequestFingerprint ||
            original.RosterSha256 != request.ExpectedRosterSha256 ||
            checkpoint.Marker.Binding != anchor.Binding ||
            checkpoint.Marker.WholeMarkerSha256 != anchor.WholeMarkerSha256 ||
            checkpoint.Marker.MarkerKeyBindingSha256 != anchor.MarkerKeyBindingSha256)
            throw new InvalidOperationException("The exact original Rules continuity checkpoint is held.");
        // Sequence and SQL journal head are separate domains. This advances only
        // the former, after validating the exact acknowledged SQL-head value.
        previousSequence = anchor.Sequence;
    }
}
