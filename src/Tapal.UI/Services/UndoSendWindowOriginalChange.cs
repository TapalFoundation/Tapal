// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Recovery;

namespace Tapal.App.Services;

// Live Tapal receiver for ONE original Apply or Reset. Nothing in this object
// starts, retries, cancels or disposes a producer. Its portable projection is
// descriptive and never reconstructs this receiver, its Tasks or writer rights.
internal sealed class UndoSendWindowOriginalChange
{
    internal UndoSendWindowOriginalChange(object originalHost,
        UndoSendWindowPreferenceService actualPreferenceOwner, long historicalSequence,
        UndoSendWindowSubmittedOperation operation, UndoSendWindowRawInput completeInputAtEntry,
        int? originalParsedSeconds)
    {
        ArgumentNullException.ThrowIfNull(originalHost);
        ArgumentNullException.ThrowIfNull(actualPreferenceOwner);
        ArgumentNullException.ThrowIfNull(completeInputAtEntry);
        if (historicalSequence <= 0 || !Enum.IsDefined(operation) ||
            operation == UndoSendWindowSubmittedOperation.Reset && originalParsedSeconds is not null ||
            originalParsedSeconds is { } seconds && !UndoSendWindowPreferenceService.IsAllowed(seconds))
            throw new ArgumentException("The original Undo Send request must retain its exact supported shape.");
        OriginalHost = originalHost; ActualPreferenceOwner = actualPreferenceOwner;
        HistoricalSequence = historicalSequence; Operation = operation;
        InputAtEntry = completeInputAtEntry; OriginalParsedSeconds = originalParsedSeconds;
    }

    internal object OriginalHost { get; }
    internal UndoSendWindowPreferenceService ActualPreferenceOwner { get; }
    internal long HistoricalSequence { get; }
    internal UndoSendWindowSubmittedOperation Operation { get; }
    internal UndoSendWindowRawInput InputAtEntry { get; }
    internal int? OriginalParsedSeconds { get; }
    internal FormRecoverySession<UndoSendWindowUnfinishedInput>.OriginalAction? SharedOriginalAction { get; private set; }
    internal Task? ActualFullActionTask { get; private set; }
    internal Task<UndoSendWindowPreferences>? ActualApplyTask { get; private set; }
    internal Task<UndoSendWindowResetResult>? ActualResetTask { get; private set; }
    internal Task? FirstConflictingFullActionTask { get; private set; }
    internal Task<UndoSendWindowPreferences>? FirstConflictingApplyTask { get; private set; }
    internal Task<UndoSendWindowResetResult>? FirstConflictingResetTask { get; private set; }
    internal UndoSendWindowPreferences? ActualApplyReturn { get; private set; }
    internal UndoSendWindowResetResult? ActualResetReturn { get; private set; }
    internal UndoSendWindowPreferences? FirstConflictingApplyReturn { get; private set; }
    internal UndoSendWindowResetResult? FirstConflictingResetReturn { get; private set; }
    internal ProfileDocumentMutationOwnership.MutationSettlement? OriginalDomainSettlement { get; private set; }
    internal Exception? OriginalDomainFailure { get; private set; }
    internal Exception? OriginalActionFailure { get; private set; }
    internal bool RefusedBeforeOriginalService { get; private set; }
    internal bool OriginalProducerEntryObserved { get; private set; }

    // Record original invocation BEFORE it can throw without returning a Task.
    // Absence of a returned Task never proves the service was not entered.
    internal ProfileDocumentMutationOwnership.MutationSettlement RetainOriginalDomainSettlement()
    {
        if (OriginalDomainSettlement is not null)
            throw new InvalidOperationException("One original action cannot replace its writer settlement.");
        return OriginalDomainSettlement = new(); // retained BEFORE lower admission/producer entry
    }
    internal bool OriginalDomainManagedRetired { get; private set; }
    internal Exception? OriginalRetirementObservationFailure { get; private set; }
    internal void ObserveOriginalManagedRetirement()
    {
        try { OriginalDomainManagedRetired = OriginalDomainSettlement?.ManagedWriterRetirementConfirmed == true; }
        catch (Exception error)
        { OriginalRetirementObservationFailure ??= error; OriginalDomainManagedRetired = false; }
    }
    internal bool HasGenuineReturnedDomainAndRetirement => OriginalProducerEntryObserved && OriginalDomainManagedRetired &&
        OriginalDomainFailure is null && FirstConflictingApplyTask is null && FirstConflictingResetTask is null &&
        FirstConflictingApplyReturn is null && FirstConflictingResetReturn is null &&
        (Operation == UndoSendWindowSubmittedOperation.Apply
            ? ActualApplyTask is { IsCompletedSuccessfully: true } && ReferenceEquals(ActualApplyTask.Result, ActualApplyReturn)
            : ActualResetTask is { IsCompletedSuccessfully: true } && ReferenceEquals(ActualResetTask.Result, ActualResetReturn));

    internal void ObserveOriginalProducerEntry()
    {
        if (OriginalProducerEntryObserved || RefusedBeforeOriginalService ||
            Operation == UndoSendWindowSubmittedOperation.Apply && OriginalParsedSeconds is null)
            throw new InvalidOperationException("The original producer entry cannot be replayed or inferred.");
        OriginalProducerEntryObserved = true;
    }

    // The host retains this receiver before CaptureSubmission, its encompassing
    // original Task before binding/releasing the entry barrier, and the actual
    // lower service Task immediately after that original invocation, before await.
    internal void RetainSharedAction(FormRecoverySession<UndoSendWindowUnfinishedInput>.OriginalAction original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (!ReferenceEquals(original.OriginalReceiver, this) || SharedOriginalAction is not null)
            throw new InvalidOperationException("The original Undo Send action receiver cannot be replaced.");
        SharedOriginalAction = original;
    }

    internal void RetainFullActionTask(Task actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualFullActionTask is null) ActualFullActionTask = actual;
        else if (!ReferenceEquals(ActualFullActionTask, actual))
        {
            FirstConflictingFullActionTask ??= actual;
            throw new InvalidOperationException("Keep both actual conflicting encompassing Undo Send Tasks.");
        }
    }

    internal void RetainApplyTask(Task<UndoSendWindowPreferences> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualApplyTask is null) ActualApplyTask = actual;
        else if (!ReferenceEquals(ActualApplyTask, actual))
        {
            FirstConflictingApplyTask ??= actual;
            throw new InvalidOperationException("Keep both original conflicting Apply Tasks.");
        }
        if (Operation != UndoSendWindowSubmittedOperation.Apply || OriginalParsedSeconds is null ||
            ActualResetTask is not null || RefusedBeforeOriginalService || !OriginalProducerEntryObserved)
            throw new InvalidOperationException("The admitted Apply owns exactly its original lower Task.");
    }

    internal void RetainResetTask(Task<UndoSendWindowResetResult> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualResetTask is null) ActualResetTask = actual;
        else if (!ReferenceEquals(ActualResetTask, actual))
        {
            FirstConflictingResetTask ??= actual;
            throw new InvalidOperationException("Keep both original conflicting Reset Tasks.");
        }
        if (Operation != UndoSendWindowSubmittedOperation.Reset ||
            ActualApplyTask is not null || RefusedBeforeOriginalService || !OriginalProducerEntryObserved)
            throw new InvalidOperationException("The admitted Reset owns exactly its original lower Task.");
    }

    // Direct, callback-free first observations. Call these before active-setting
    // projection, raw publication, status, audit or fallible shared bookkeeping.
    internal void ObserveApplyReturn(UndoSendWindowPreferences actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualApplyReturn is null) ActualApplyReturn = actual;
        else if (!ReferenceEquals(ActualApplyReturn, actual))
        {
            FirstConflictingApplyReturn ??= actual;
            throw new InvalidOperationException("Keep both observed conflicting Apply returns.");
        }
        if (ActualApplyTask is null)
            throw new InvalidOperationException("Keep the original Apply return and its lower Task distinct.");
    }

    internal void ObserveResetReturn(UndoSendWindowResetResult actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualResetReturn is null) ActualResetReturn = actual;
        else if (!ReferenceEquals(ActualResetReturn, actual))
        {
            FirstConflictingResetReturn ??= actual;
            throw new InvalidOperationException("Keep both observed conflicting Reset returns.");
        }
        if (ActualResetTask is null)
            throw new InvalidOperationException("Keep the original Reset return and its lower Task distinct.");
    }

    internal void ObserveDomainFailure(Exception original) => OriginalDomainFailure ??= original;
    internal void ObserveActionFailure(Exception original) => OriginalActionFailure ??= original;

    internal void ObserveInvalidApplyBeforeService()
    {
        if (Operation != UndoSendWindowSubmittedOperation.Apply || OriginalParsedSeconds is not null ||
            ActualApplyTask is not null || ActualResetTask is not null || OriginalProducerEntryObserved)
            throw new InvalidOperationException("Only the actual unsupported request can be refused before service entry.");
        RefusedBeforeOriginalService = true;
    }

    internal bool HasGenuineBeforeServiceRefusal => RefusedBeforeOriginalService &&
        !OriginalProducerEntryObserved && ActualApplyTask is null && ActualResetTask is null &&
        OriginalDomainFailure is null && OriginalActionFailure is null &&
        ActualFullActionTask is { IsCompletedSuccessfully: true };

    // A lower Task fault never becomes a no-effect classification. In particular,
    // a body error does not prove hidden writer Drain/Dispose succeeded. Unknown
    // original outcomes remain retained even after a later matching preferences read.
    internal UndoSendWindowSubmittedChange CopyPortableObservation()
    {
        UndoSendWindowPreferences? preferences = null; string? previousPath = null;
        var observation = RefusedBeforeOriginalService
            ? UndoSendWindowChangeObservationKind.RefusedBeforeInvocation
            : !OriginalProducerEntryObserved
                ? UndoSendWindowChangeObservationKind.NotInvoked
                : UndoSendWindowChangeObservationKind.OutcomeUnknown;
        if (ActualApplyReturn is { } applied)
        { preferences = applied with { }; observation = UndoSendWindowChangeObservationKind.PreferencesReturned; }
        if (ActualResetReturn is { } reset)
        {
            preferences = reset.Preferences with { }; previousPath = reset.RetainedPreviousPath;
            observation = UndoSendWindowChangeObservationKind.ResetReturned;
        }
        var retirement = !OriginalProducerEntryObserved
            ? UndoSendWindowManagedRetirementObservationKind.NotEntered
            : OriginalDomainManagedRetired
                ? UndoSendWindowManagedRetirementObservationKind.ManagedWriterRetirementObserved
                : UndoSendWindowManagedRetirementObservationKind.Unconfirmed;
        return new(HistoricalSequence, Operation, InputAtEntry, OriginalParsedSeconds,
            observation, retirement, preferences, previousPath);
    }
}
