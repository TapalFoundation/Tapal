// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Core.Recovery;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer adapter for Wave 12G <see cref="FormRecoveryNoMainDisposition"/>
/// (<c>C100-R1060-N03-S01</c>): authenticates prepared-but-never-entered non-main form actions
/// (such as <c>CloseWinning</c> or <c>RefusedBeforeMainEntry</c>), records entered cleanup observers,
/// ordered acknowledgements, and FIRST failures without fabricating a completed main <see cref="Task"/>,
/// and retires only when zero active derived borrows/readers or unresolved cleanup debt remain.
/// </summary>
public sealed class TapalFormRecoveryNoMainService
{
    public FormRecoveryNeverEnteredProof PrebindNoMain<TInput>(
        FormRecoverySession<TInput> session,
        FormRecoverySession<TInput>.OriginalAction action,
        object preboundMainReceiver,
        FormRecoveryNoMainRole role) where TInput : class
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(preboundMainReceiver);
        return session.PrebindNoMainDispositionReceiver(action, preboundMainReceiver, role);
    }

    public FormRecoveryNoMainDispositionReceipt ObserveParticipant<TInput>(
        FormRecoverySession<TInput> session,
        FormRecoverySession<TInput>.OriginalAction action,
        FormRecoveryNeverEnteredProof proof,
        object? enteredObserverReceiver = null,
        string? orderedAcknowledgement = null,
        Exception? failure = null,
        bool? hasPendingCleanupDebt = null,
        bool hasActiveDerivedBorrowOrReader = false) where TInput : class
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(proof);
        return session.ObserveNoMainParticipant(
            action,
            proof,
            enteredObserverReceiver,
            orderedAcknowledgement,
            failure,
            hasPendingCleanupDebt,
            hasActiveDerivedBorrowOrReader);
    }

    public FormRecoveryNoMainDispositionReceipt TryRetire<TInput>(
        FormRecoverySession<TInput> session,
        FormRecoverySession<TInput>.OriginalAction action,
        FormRecoveryNeverEnteredProof proof,
        bool hasActiveDerivedBorrowOrReader = false) where TInput : class
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(proof);
        return session.TryRetireNoMainDisposition(action, proof, hasActiveDerivedBorrowOrReader);
    }
}
