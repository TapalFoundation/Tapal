// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public enum CleaningOperationBatchState
{
    Completed,
    Partial,
    Cancelled
}

public enum CleaningOperationItemState
{
    QueuedForProviderReplay,
    CompletedLocalOnly,
    Skipped,
    Failed,
    Cancelled,
    EffectUnconfirmed
}

public sealed record CleaningOperationBatchItem(
    string MessageId,
    string AccountId,
    string OperationKind,
    CleaningOperationItemState State,
    string Detail,
    string? QueueOperationId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OriginalCleaningReplayWitness? OriginalReplayWitness { get; init; }
}

public sealed record CleaningOperationBatchRecord(
    string Id,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string GroupId,
    string GroupTitle,
    string ActionKey,
    string ActionLabel,
    CleaningOperationBatchState State,
    int RequestedCount,
    int CompletedCount,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<CleaningOperationBatchItem> Items)
{
    // Legacy batches lack this source-row scope. Per-sender actions can have
    // fewer item receipts than participating accounts, so item IDs alone are
    // insufficient for authorizing a whole-batch native alert.
    public IReadOnlyList<string>? SourceAccountIds { get; init; }

    // Additive v1 field: historical encrypted batches deserialize as zero.
    // An unconfirmed effect is never counted as failed or resolved.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int UnconfirmedCount { get; init; }

    // A known local effect remains known when its issuer cleanup fails, but
    // the original overlap admission stays held for explicit review.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanupHeld { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OriginalCleaningCohortBatchLink? CohortLink { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailSubscriptionCurrentActionBatchReceipt? CurrentActionsReceipt { get; set; }
}

public sealed record CleaningOperationBatchDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningOperationBatchRecord> Batches);

// A planned skip is admission to the original selected cohort, never authority
// to mutate a row. Existing v1/v2 rows omit this value.
public enum CleaningMovePlannedSkipReason
{
    None,
    NoMatchingDestination,
    AmbiguousDestination,
    AccountUnavailable,
    ReadOnlyAccount,
    AlreadyAtDestination,
    SourceRouteUnavailable,
    ProviderIdentityUnavailable,
    UnverifiedLocalRow
}

/// <summary>
/// The selected scope frozen before any Cleaning Assistant effect. This is an
/// admission record only: it does not prove an item committed or permit replay.
/// </summary>
public sealed record CleaningOperationBatchActiveIntent(
    string Id,
    DateTimeOffset AdmittedAtUtc,
    string GroupId,
    string GroupTitle,
    string ActionKey,
    string ActionLabel,
    IReadOnlyList<CleaningOperationBatchIntentItem> Items,
    IReadOnlyList<string> SenderAddresses)
{
    // New all-account Move admissions retain accounts with no eligible effect
    // rows too. Historical v1/v2 intents omit this member and keep their
    // original row-derived scope interpretation.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ApprovedAccountIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OriginalCleaningCohortBatchLink? CohortLink { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailSubscriptionCurrentActionPlan? CurrentActionsPlan { get; set; }
}

/// <summary>
/// The exact row, operation, and resolved destination that admission covers.
/// Null destination IDs mean that this operation does not use that destination.
/// </summary>
public sealed record CleaningOperationBatchIntentItem(
    string AccountId,
    string MessageId,
    string OperationKind,
    string? TargetFolderId,
    string? TargetLabelId,
    string? TargetProviderPath,
    string? TargetDisplayName)
{
    // Missing fields are the original v1 intent row. Keep those encrypted
    // active intents readable and held; version 2 admits a typed move and
    // version 3 retains a strict non-executable planned skip.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ExactMoveScopeVersion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedLocalIncarnationToken { get; init; }

    // Includes source folder/kind/path/provider ID and destination kind/path.
    // TargetFolderId above binds the account-specific destination row.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageMoveExpectedRoute? ExpectedMoveRoute { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExpectsProviderReplay { get; init; }

    // This is the selected writer's value identity. The opaque selection with
    // its private connection selectors must still be retained in memory and
    // reacquired as the same writer by the future effect caller.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueueCreationIdentity? SelectedQueueWriterIdentity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CleaningMovePlannedSkipReason PlannedSkipReason { get; init; }
}

public sealed record CleaningOperationBatchActiveIntentDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningOperationBatchActiveIntent> Intents);

/// <summary>
/// AlreadyPresent means an identical ID and scope was retained. It is not a
/// command to resume, repeat, or infer the result of any side effect.
/// </summary>
public sealed record CleaningOperationBatchAdmissionResult(
    CleaningOperationBatchActiveIntent Intent,
    bool NewlyAdmitted);
