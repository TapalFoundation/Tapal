// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>The original selected row and clicked state for one explicit read or flag action.</summary>
public sealed record ExplicitMessageStateSource(
    string AccountId, string LocalAccountGeneration, MailProviderKind ProviderKind,
    string? AccountIncarnationId, string MessageId, string MessageLocalIncarnationToken);

public sealed record MessageStateEffectRequest(
    ExplicitMessageStateSource Source,
    string SourceFolderId,
    RemoteMessageLocation SourceLocation,
    MessageOperationKind Kind,
    bool ExpectedCurrentValue);

public enum MessageStateEffectDisposition { Committed, NoEffect, Unconfirmed }

/// <summary>
/// Committed acknowledges only the atomic local state and optional queue insertion.
/// It does not acknowledge provider replay. CleanupHeld cannot retract that commit.
/// </summary>
public sealed record MessageStateEffectResult(
    MessageStateEffectDisposition Disposition,
    ExplicitMessageStateSource Source,
    MessageOperationKind Kind,
    string? CommittedQueueOperationId,
    string? AttemptedQueueOperationId,
    bool CleanupHeld,
    string? ReviewDetail)
{
    // Transient original failure. This result is not a durable document.
    public Exception? Failure { get; init; }
}
