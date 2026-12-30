// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Services;

namespace Tapal.App.Services;

/// <summary>
/// Restart recovery view produced by <see cref="SyncCursorConflictCoordinator.PrepareRestartRecoverySnapshot"/>.
/// </summary>
public sealed record TapalSyncRestartRecoveryState(
    string StreamId,
    SyncCursorSnapshot SdkCursor,
    SyncCursorSnapshot MaterializedCursor,
    bool RequiresGapRecovery);

/// <summary>
/// Per-stream coordinator hosting Innvt Framework's <see cref="SyncCursorConflictCoordinator"/> (<c>C1472-S05</c>)
/// so SSE hints never advance cursors, transport SDK generation stays separate from materialized store
/// acknowledgements, and financial/audit sync domains never auto-apply last-write-wins.
/// </summary>
public sealed class TapalSyncCursorConflictService
{
    private readonly ConcurrentDictionary<string, SyncCursorConflictCoordinator> coordinators =
        new(StringComparer.Ordinal);

    public SyncCursorConflictCoordinator GetOrCreateCoordinator(
        string streamId,
        SyncCursorSnapshot? initialSdkSnapshot = null,
        SyncCursorSnapshot? initialMaterializedSnapshot = null,
        int maxTrackedEventIds = SyncCursorConflictCoordinator.DefaultMaxTrackedEventIds)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            throw new ArgumentException("Stream ID is required.", nameof(streamId));
        }

        return coordinators.GetOrAdd(
            streamId.Trim(),
            id => new SyncCursorConflictCoordinator(
                id,
                initialSdkSnapshot,
                initialMaterializedSnapshot,
                maxTrackedEventIds));
    }

    public SyncEventAdmissionOutcome EvaluateIncomingEvent(
        string streamId,
        SyncIncomingEventEnvelope envelope,
        DateTimeOffset observedUtc,
        SyncConflictResolutionPolicy requestedEditPolicy = SyncConflictResolutionPolicy.DomainValidatedMerge)
    {
        var coordinator = GetOrCreateCoordinator(streamId);
        return coordinator.EvaluateIncoming(envelope, observedUtc, requestedEditPolicy);
    }

    public SyncCursorSnapshot AcknowledgeMaterializedCursor(
        string streamId,
        string? materializedCursor,
        long sequenceGeneration,
        DateTimeOffset verifiedUtc,
        bool clearResolvedGap = false)
    {
        var coordinator = GetOrCreateCoordinator(streamId);
        return coordinator.AcknowledgeMaterialized(
            materializedCursor,
            sequenceGeneration,
            verifiedUtc,
            clearResolvedGap);
    }

    public TapalSyncRestartRecoveryState PrepareRestartRecovery(string streamId)
    {
        var coordinator = GetOrCreateCoordinator(streamId);
        var (sdkCursor, materializedCursor, requiresGapRecovery) = coordinator.PrepareRestartRecoverySnapshot();
        return new TapalSyncRestartRecoveryState(
            sdkCursor.StreamId,
            sdkCursor,
            materializedCursor,
            requiresGapRecovery);
    }
}
