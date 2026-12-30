// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Mail;

namespace Tapal.Core.Domain;

// Pure historical field relations, shared by authenticated Doc24 admission and
// the inert portable projection. Passing this never creates live authority.
public static class GraphTrackedSendPhaseInput
{
    public static bool Valid(GraphTrackedSendPhase? value)
    {
        if (value is null || !ValidHistoricalFields(value.State, value.CreateGeneration, value.SendGeneration,
            value.ImmutableId, value.DraftObservedAtUtc, value.SendAcceptedAtUtc, value.HoldReason)) return false;
        return value.State == GraphTrackedSendPhaseState.Prepared
            ? value.ClaimAttemptCount is null && value.ClaimLastAttemptAtUtc is null && value.ClaimLeaseOwner is null
            : value.ClaimAttemptCount is > 0 && Utc(value.ClaimLastAttemptAtUtc) &&
                Text(value.ClaimLeaseOwner, 4096);
    }

    public static bool ValidHistoricalFields(GraphTrackedSendPhaseState state, string? createGeneration,
        string? sendGeneration, string? immutableId, DateTimeOffset? draftObservedAtUtc,
        DateTimeOffset? sendAcceptedAtUtc, GraphTrackedSendHoldReason holdReason)
    {
        if (!Enum.IsDefined(state) || !Enum.IsDefined(holdReason)) return false;
        if (state == GraphTrackedSendPhaseState.Prepared)
            return createGeneration is null && sendGeneration is null && immutableId is null &&
                draftObservedAtUtc is null && sendAcceptedAtUtc is null && holdReason == GraphTrackedSendHoldReason.None;
        if (!TrackedSendOperationPayloads.IsCanonicalCorrelation(createGeneration)) return false;
        if (state is GraphTrackedSendPhaseState.CreateMayHaveStarted or GraphTrackedSendPhaseState.CreateNotEntered)
            return sendGeneration is null && immutableId is null && draftObservedAtUtc is null &&
                sendAcceptedAtUtc is null && holdReason is not GraphTrackedSendHoldReason.UnknownSend &&
                (state != GraphTrackedSendPhaseState.CreateNotEntered ||
                    holdReason is GraphTrackedSendHoldReason.None or GraphTrackedSendHoldReason.LocalCustodyHeld);
        if (!IsValidImmutableId(immutableId) || !Utc(draftObservedAtUtc) ||
            holdReason is GraphTrackedSendHoldReason.UnknownCreate or GraphTrackedSendHoldReason.InvalidDraftResponse)
            return false;
        if (state == GraphTrackedSendPhaseState.DraftCreated)
            return sendGeneration is null && sendAcceptedAtUtc is null && holdReason is not GraphTrackedSendHoldReason.UnknownSend;
        if (!TrackedSendOperationPayloads.IsCanonicalCorrelation(sendGeneration)) return false;
        return state switch
        {
            GraphTrackedSendPhaseState.SendMayHaveStarted => sendAcceptedAtUtc is null,
            GraphTrackedSendPhaseState.SendNotEntered => sendAcceptedAtUtc is null &&
                holdReason is GraphTrackedSendHoldReason.None or GraphTrackedSendHoldReason.LocalCustodyHeld,
            GraphTrackedSendPhaseState.SendAccepted => Utc(sendAcceptedAtUtc) && holdReason is not GraphTrackedSendHoldReason.UnknownSend,
            GraphTrackedSendPhaseState.SentObserved => sendAcceptedAtUtc is null || Utc(sendAcceptedAtUtc),
            _ => false
        };
    }

    public static bool IsValidImmutableId(string? value) => value is { Length: > 0 and <= GraphTrackedSendCaptureLimits.MaximumImmutableIdCharacters } &&
        Text(value, GraphTrackedSendCaptureLimits.MaximumImmutableIdCharacters * 4);

    private static bool Utc(DateTimeOffset? value) => value is { Offset.Ticks: 0 } && value != default(DateTimeOffset);
    private static bool Text(string? value, int maximumBytes) =>
        MailWireTextInput.Valid(value, maximumBytes);
}
