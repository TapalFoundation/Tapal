// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;

namespace Tapal.Core.Domain;

public enum TrackedSendWatchState { Prepared, Stopped, Activated, Cancelled, ManualReview }
public enum GraphTrackedSendPhaseState
{
    Prepared, CreateMayHaveStarted, DraftCreated, SendMayHaveStarted,
    SendAccepted, SentObserved, CreateNotEntered, SendNotEntered
}
public enum GraphTrackedSendHoldReason { None, UnknownCreate, InvalidDraftResponse, UnknownSend, LocalCustodyHeld }

// Authenticated history only. No value here issues a claim, token, writer,
// original phase receipt, or permission to repeat a provider mutation.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrackedSendIntent(
    [property: JsonRequired] string OperationId,
    [property: JsonRequired] string CorrelationId,
    [property: JsonRequired] int MarkerVersion,
    [property: JsonRequired] string CriticalRevision,
    [property: JsonRequired] string WatchRevision,
    [property: JsonRequired] string WatchId,
    [property: JsonRequired] QueueCreationIdentity CreationIdentity,
    [property: JsonRequired] DateTimeOffset RequestedAtUtc,
    // Both fields describe the COMPLETE marked outer queue payload.
    [property: JsonRequired] int RequestUtf8Length,
    [property: JsonRequired] string RequestSha256,
    [property: JsonRequired] TrackedSendWatchState WatchState,
    [property: JsonRequired] string? GmailResponseMessageId,
    [property: JsonRequired] GraphTrackedSendPhase? Graph,
    // Durable query position only; not a provider phase, choice or permission.
    [property: JsonRequired] long SentCheckOrder)
{
    public const long MaximumSentCheckOrder = long.MaxValue - 1;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphTrackedSendPhase(
    [property: JsonRequired] GraphTrackedSendPhaseState State,
    [property: JsonRequired] string? CreateGeneration,
    [property: JsonRequired] string? SendGeneration,
    [property: JsonRequired] string? ImmutableId,
    [property: JsonRequired] DateTimeOffset? DraftObservedAtUtc,
    [property: JsonRequired] DateTimeOffset? SendAcceptedAtUtc,
    [property: JsonRequired] int? ClaimAttemptCount,
    [property: JsonRequired] DateTimeOffset? ClaimLastAttemptAtUtc,
    [property: JsonRequired] string? ClaimLeaseOwner,
    [property: JsonRequired] GraphTrackedSendHoldReason HoldReason);
