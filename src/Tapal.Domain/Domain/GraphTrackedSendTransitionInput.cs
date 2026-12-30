// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

public enum GraphTrackedSendTransitionPurpose
{
    CreateEntry, KnownDraftCustody, SendEntry, SendOutcome,
    ConfirmedNotEntered, RefusedBeforeCriticalPublication
}

// Closed data transitions only. Neither passing this nor decoding a historical
// phase issues an original provider task, receiver receipt or remote authority.
public static class GraphTrackedSendTransitionInput
{
    public static bool SameCritical(TrackedSendIntent actual, TrackedSendIntent expected) =>
        (actual with { WatchRevision = expected.WatchRevision, WatchState = expected.WatchState, SentCheckOrder = expected.SentCheckOrder }) == expected &&
        actual.RequestedAtUtc.EqualsExact(expected.RequestedAtUtc);

    public static bool Valid(TrackedSendIntent expected, TrackedSendIntent? proposed,
        GraphTrackedSendTransitionPurpose purpose)
    {
        if (expected.CreationIdentity.ProviderKind != MailProviderKind.MicrosoftGraph ||
            expected.GmailResponseMessageId is not null || !GraphTrackedSendPhaseInput.Valid(expected.Graph)) return false;
        if (purpose == GraphTrackedSendTransitionPurpose.RefusedBeforeCriticalPublication)
            return proposed is null && expected.Graph!.State == GraphTrackedSendPhaseState.Prepared;
        if (proposed is null || !GraphTrackedSendPhaseInput.Valid(proposed.Graph) ||
            !TrackedSendOperationPayloads.IsCanonicalCorrelation(proposed.CriticalRevision) ||
            proposed.CriticalRevision == expected.CriticalRevision ||
            (proposed with { CriticalRevision = expected.CriticalRevision, Graph = expected.Graph,
                WatchRevision = expected.WatchRevision, WatchState = expected.WatchState,
                SentCheckOrder = expected.SentCheckOrder }) != expected ||
            !proposed.RequestedAtUtc.EqualsExact(expected.RequestedAtUtc)) return false;
        var before = expected.Graph!;
        var after = proposed.Graph!;
        if (purpose == GraphTrackedSendTransitionPurpose.CreateEntry)
            return before.State == GraphTrackedSendPhaseState.Prepared &&
                after.State == GraphTrackedSendPhaseState.CreateMayHaveStarted &&
                after.HoldReason == GraphTrackedSendHoldReason.None;
        if (before.CreateGeneration != after.CreateGeneration || before.ClaimAttemptCount != after.ClaimAttemptCount ||
            before.ClaimLastAttemptAtUtc != after.ClaimLastAttemptAtUtc || before.ClaimLeaseOwner != after.ClaimLeaseOwner)
            return false;
        return purpose switch
        {
            GraphTrackedSendTransitionPurpose.KnownDraftCustody =>
                before.State == GraphTrackedSendPhaseState.CreateMayHaveStarted &&
                after.State == GraphTrackedSendPhaseState.DraftCreated && after.HoldReason == GraphTrackedSendHoldReason.None,
            GraphTrackedSendTransitionPurpose.SendEntry =>
                before.State == GraphTrackedSendPhaseState.DraftCreated &&
                after.State == GraphTrackedSendPhaseState.SendMayHaveStarted &&
                before.ImmutableId == after.ImmutableId && before.DraftObservedAtUtc == after.DraftObservedAtUtc &&
                after.HoldReason == GraphTrackedSendHoldReason.None,
            GraphTrackedSendTransitionPurpose.SendOutcome =>
                before.State == GraphTrackedSendPhaseState.SendMayHaveStarted && SameDraftAndSend(before, after) &&
                (after.State == GraphTrackedSendPhaseState.SendAccepted && after.HoldReason == GraphTrackedSendHoldReason.None ||
                 after.State == GraphTrackedSendPhaseState.SendMayHaveStarted && after.HoldReason == GraphTrackedSendHoldReason.UnknownSend),
            GraphTrackedSendTransitionPurpose.ConfirmedNotEntered =>
                (before.State == GraphTrackedSendPhaseState.CreateMayHaveStarted &&
                    after.State == GraphTrackedSendPhaseState.CreateNotEntered ||
                 before.State == GraphTrackedSendPhaseState.SendMayHaveStarted &&
                    after.State == GraphTrackedSendPhaseState.SendNotEntered) &&
                SameDraftAndSend(before, after) && before.SendAcceptedAtUtc == after.SendAcceptedAtUtc &&
                after.HoldReason == GraphTrackedSendHoldReason.None,
            _ => false
        };
    }

    private static bool SameDraftAndSend(GraphTrackedSendPhase before, GraphTrackedSendPhase after) =>
        before.SendGeneration == after.SendGeneration && before.ImmutableId == after.ImmutableId &&
        before.DraftObservedAtUtc == after.DraftObservedAtUtc;
}
