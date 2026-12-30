// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;

namespace Tapal.App.Services;

public sealed record RulesLedgerPreEffectWitness(
    bool IsAdmitted,
    int ReservedSlotCount,
    int RemainingCapacity,
    int UndoIdentityUtf8Bytes,
    bool ProvenNoEffectWhenCancelledBeforeEffect,
    string? RefusalReason);

public sealed record McpClientsActorTurnReceipt(
    bool IsAdmitted,
    long SerializedSequenceNumber,
    string CallerMode,
    string? RefusalReason);

public sealed record SecretTempPublicationCleanupOutcome(
    bool CleanupConfirmed,
    bool ParentDirectorySynced,
    string TemporaryFilePath,
    bool ReportedCleanRollback,
    string? UnconfirmedReason);

/// <summary>
/// Owns Mail Rules pre-effect cancellation/no-effect capacity witnesses (<c>L1328</c>),
/// serialized McpClients actor turn admission (<c>L1329</c>), and truthful temporary file cleanup
/// classification for FileDevelopmentSecretStore (<c>L1338</c>).
/// </summary>
public sealed class TapalRulesAndHelperOwnershipService
{
    public const int MaximumRulesLedgerSlots = 64;
    public const int MaximumUndoIdentityBytes = 4096;

    private long nextMcpTurnSequence;

    public RulesLedgerPreEffectWitness ReservePreEffectSlot(
        int currentOccupiedSlots,
        int undoIdentityUtf8Bytes,
        bool cancelledBeforeEffect)
    {
        if (undoIdentityUtf8Bytes <= 0 || undoIdentityUtf8Bytes > MaximumUndoIdentityBytes)
        {
            return new(false, currentOccupiedSlots, Math.Max(0, MaximumRulesLedgerSlots - currentOccupiedSlots),
                undoIdentityUtf8Bytes, false, "invalid_undo_identity_byte_budget");
        }

        if (cancelledBeforeEffect)
        {
            // Cancelled empty operations never consume ledger slots!
            return new(true, currentOccupiedSlots, Math.Max(0, MaximumRulesLedgerSlots - currentOccupiedSlots),
                undoIdentityUtf8Bytes, true, null);
        }

        if (currentOccupiedSlots >= MaximumRulesLedgerSlots)
        {
            return new(false, currentOccupiedSlots, 0, undoIdentityUtf8Bytes, false, "rules_ledger_capacity_exhausted");
        }

        var nextOccupied = currentOccupiedSlots + 1;
        return new(true, nextOccupied, MaximumRulesLedgerSlots - nextOccupied, undoIdentityUtf8Bytes, false, null);
    }

    public McpClientsActorTurnReceipt AdmitMcpClientsMutation(
        bool onSerializedActor,
        bool isDisposed,
        string callerMode)
    {
        if (!onSerializedActor || isDisposed)
        {
            return new(false, 0, callerMode, isDisposed ? "actor_disposed" : "off_actor_mutation_refused");
        }

        var seq = System.Threading.Interlocked.Increment(ref nextMcpTurnSequence);
        return new(true, seq, string.IsNullOrWhiteSpace(callerMode) ? "headless" : callerMode.Trim(), null);
    }

    public SecretTempPublicationCleanupOutcome ClassifyTempPublicationCleanup(
        string temporaryFilePath,
        bool unlinkConfirmed,
        bool directoryDurable,
        bool pathWasReplacedExternally)
    {
        var cleanRollback = unlinkConfirmed && directoryDurable && !pathWasReplacedExternally;
        var reason = cleanRollback
            ? null
            : pathWasReplacedExternally
                ? "temp_path_replaced_before_cleanup"
                : !unlinkConfirmed
                    ? "temp_unlink_unconfirmed"
                    : "parent_dir_durability_unconfirmed";

        return new(unlinkConfirmed, directoryDurable, temporaryFilePath, cleanRollback, reason);
    }
}
