using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class RuleOriginalContinuityStoreCoordinator
{
    private sealed partial class RetainedLease
    {
        public override Task<RuleOriginalContinuityStoreCheckpoint> PublishTerminalOutcomeAsync(
            RuleOriginalContinuityStoreCheckpoint exactKnownCheckpoint,
            CancellationToken cancellationToken) => Admit(async () =>
        {
            ArgumentNullException.ThrowIfNull(exactKnownCheckpoint);
            RequireTerminalPredecessor(exactKnownCheckpoint);
            var before = history!;
            var current = CurrentOriginal();
            RuleOriginalExecutionObservation? currentObserved = null;
            // Read through the already retained actual borrowed connection.
            // No writer phase or new Data/native lease surrounds these reads.
            // Every entry and the complete combined count are reconciled; no
            // history prefix, pending original or synthetic reason is accepted.
            foreach (var original in before.Originals)
            {
                RequireTerminalPredecessor(exactKnownCheckpoint);
                if (original.Request.ProfileFingerprint != Owner.Binding.ProfileFingerprint ||
                    original.Request.DatabaseEpoch != Owner.Binding.DatabaseEpoch ||
                    original.Stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or
                        RuleContinuityAnchorStage.TerminalPublication) || !IsKnownOriginal(original)) throw Held();
                var observed = await ObserveAsync(original.Request,
                    before.Header.JournalHeadFloor, before.Originals.Count).ConfigureAwait(false);
                RequireTerminalPredecessor(exactKnownCheckpoint);
                RequireExactTerminalFacts(original, observed);
                if (ReferenceEquals(original, current)) currentObserved = observed;
            }
            RequireTerminalPredecessor(exactKnownCheckpoint);
            if (!ReferenceEquals(history, before) || currentObserved is null) throw Held();
            var terminal = RuleContinuityWholeMarkerCodec.CaptureObservedOutcome(current,
                RuleContinuityAnchorStage.TerminalPublication, Timestamp(), currentObserved,
                current.HeldReason);
            RequireSameTerminalOutcome(current, terminal);
            var proposed = BuildCandidate(terminal, before.Header.JournalHeadFloor, append: false);
            if (proposed.Header.JournalHeadFloor != before.Header.JournalHeadFloor ||
                proposed.Header.Sequence != checked(before.Header.Sequence + 1) ||
                proposed.Originals.Count != before.Originals.Count) throw Held();
            // Complete bounded marker and both finite anchor candidates are
            // preflighted by the existing publisher before native intent. It
            // revokes the old ACK, joins actual intent/file/final readbacks and
            // retains the one exact new latest checkpoint, or poisons the lease.
            var checkpoint = await PublishAsync(proposed).ConfigureAwait(false);
            if (!OwnsCheckpoint(checkpoint) || history?.Header.Stage !=
                    RuleContinuityAnchorStage.TerminalPublication ||
                history.Header.PublicationPending || history.Header.CurrentOriginalId != OriginalExecutionId ||
                history.Header.JournalHeadFloor != before.Header.JournalHeadFloor ||
                history.Header.Sequence != proposed.Header.Sequence ||
                !ReferenceEquals(checkpoint.Marker, markerReceipt) ||
                !Matches(history, checkpoint.Native.Anchor.Data)) throw Held();
            return checkpoint;
        }, cancellationToken);

        private void RequireTerminalPredecessor(RuleOriginalContinuityStoreCheckpoint exactKnown)
        {
            RequireCurrent();
            if (!OwnsCheckpoint(exactKnown) || history is null || prospective is null ||
                history.Header.Binding != Owner.Binding || history.Header.PublicationPending ||
                history.Header.Stage != RuleContinuityAnchorStage.LocalOutcomeKnown ||
                history.Header.CurrentOriginalId != OriginalExecutionId ||
                history.Originals.Count is < 1 or > RuleContinuityWholeMarkerCodec.MaximumOriginals ||
                exactKnown.Native.Kind != RuleContinuityNativeAcknowledgementKind.PublishedAndReadBack ||
                !ReferenceEquals(exactKnown.Marker, markerReceipt) ||
                !ReferenceEquals(markerReceipt!.Marker, history) ||
                !Matches(history, exactKnown.Native.Anchor.Data)) throw Held();
            var current = CurrentOriginal();
            if (current.Request != prospective.Request ||
                current.Stage != RuleContinuityAnchorStage.LocalOutcomeKnown ||
                current.ObservedJournalHead != history.Header.JournalHeadFloor ||
                !IsKnownOriginal(current)) throw Held();
        }

        private static void RequireExactTerminalFacts(RuleContinuityMarkerOriginal retained,
            RuleOriginalExecutionObservation actual)
        {
            // Format 3 stores its actual Held reason in SQL. It must match,
            // including null for ACK; passing a retained reason to the codec
            // cannot replace this physical field. V1 has no such SQL field;
            // v2's reason is fixed by its strict canonical complete capture.
            if (retained.Request.RosterFormatVersion == 3 &&
                !string.Equals(actual.OriginalUndoHeldReason, retained.HeldReason,
                    StringComparison.Ordinal)) throw Held();
            RequireExactFacts(retained, actual);
            var same = RuleContinuityWholeMarkerCodec.CaptureObservedOutcome(retained,
                retained.Stage, retained.RecordedAtUnixMilliseconds, actual, retained.HeldReason);
            RequireSameTerminalOutcome(retained, same);
        }

        private static void RequireSameTerminalOutcome(RuleContinuityMarkerOriginal retained,
            RuleContinuityMarkerOriginal candidate)
        {
            if (candidate.Request != retained.Request || candidate.Disposition != retained.Disposition ||
                !string.Equals(candidate.HeldReason, retained.HeldReason, StringComparison.Ordinal) ||
                !candidate.Roster.AsSpan().SequenceEqual(retained.Roster) ||
                (candidate.Receipt is null) != (retained.Receipt is null) ||
                candidate.Receipt is not null && !candidate.Receipt.AsSpan().SequenceEqual(retained.Receipt)) throw Held();
        }
    }
}
