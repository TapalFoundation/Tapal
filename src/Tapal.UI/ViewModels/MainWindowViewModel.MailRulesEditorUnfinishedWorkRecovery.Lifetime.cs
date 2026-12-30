// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static bool IsSuccessfulMailRulesRawDescription(MailRulesEditorRequestedInput item) =>
        item.ReturnObserved && !item.FailedUnknown;

    private IEnumerable<MailRulesEditorRequestedInput> MailRulesEditorRawIngressDescriptions()
    {
        var owners = mailRulesEditorRawOwners.Concat(mailRulesEditorRawRequests.Values);
        if (mailRulesEditorFirstUnarchivedRaw is { } held) owners = owners.Append(held);
        // Imported descriptors remain inert. Live original refs, exceptions and
        // Tasks never come from these records. Failed/active superseded requests
        // remain distinct even when another request for the same field wins.
        return mailRulesEditorHistoricalRawIngress.Where(item =>
                !mailRulesEditorRawRequests.ContainsKey(item.Field) || !IsSuccessfulMailRulesRawDescription(item))
            .Concat(owners.Distinct().Where(owner =>
                mailRulesEditorRawRequests.TryGetValue(owner.Current.Field, out var latest) && ReferenceEquals(latest, owner) ||
                !owner.FinalObservationCaptured || !owner.FinalNotificationsReturned || !IsSuccessfulMailRulesRawDescription(owner.Current) ||
                owner.ActualCallbackFailure is not null).Select(owner => owner.Current))
            .OrderBy(item => item.HistoricalRawIntentRevision);
    }

    private void RetireSupersededMailRulesEditorSuccessOnlyOwners()
    {
        if (mailRulesEditorRawIngressDepth != 0) return;
        mailRulesEditorRawOwners.RemoveAll(owner => owner.FinalObservationCaptured && owner.FinalNotificationsReturned &&
            IsSuccessfulMailRulesRawDescription(owner.Current) && owner.ActualCallbackFailure is null &&
            !ReferenceEquals(mailRulesEditorFirstUnarchivedRaw, owner) &&
            (!mailRulesEditorRawRequests.TryGetValue(owner.Current.Field, out var latest) || !ReferenceEquals(latest, owner)));
        // Parent-owned loads stay with the exact admitted action. Only an older
        // unframed successful automatic load, whose real lower writer retired,
        // can leave the global live list. Faults and no-returned-Task stay held.
        var currentGeneration = Volatile.Read(ref mailRulesLoadGeneration);
        mailRulesEditorOriginalLoads.RemoveAll(owner => owner.OriginalParent is null &&
            owner.Generation != currentGeneration && !ReferenceEquals(mailRulesEditorFirstUnarchivedLoad, owner) &&
            owner.ActualFullTask is { IsCompletedSuccessfully: true } && owner.FullReturnObserved &&
            owner.ActualReadTask is { IsCompletedSuccessfully: true } && owner.ReadReturnObserved &&
            owner.ReadInvocationFailure is null && owner.ReadTaskFailure is null &&
            owner.BodyOrProjectionFailure is null && owner.BookkeepingFailure is null && owner.AllReachedManagedTasksSettled);
    }

    private IEnumerable<MailRulesEditorOriginalLoad> ReachedMailRulesEditorOriginalLoads() =>
        mailRulesEditorOriginalLoads.Concat(mailRulesEditorOriginalActions.SelectMany(owner =>
            owner.ActualOriginalNestedLoads.Concat(owner.FirstUnarchivedNestedLoad is { } held ? new[] { held } :
                Array.Empty<MailRulesEditorOriginalLoad>())))
            .Concat(mailRulesEditorFirstUnarchivedLoad is { } first ? new[] { first } : Array.Empty<MailRulesEditorOriginalLoad>())
            .Distinct();

    private static IEnumerable<Task> ReachedMailRulesLoadTasks(MailRulesEditorOriginalLoad owner) =>
        new Task?[] { owner.ActualFullTask, owner.ActualReadTask, owner.FirstConflictingReadTask,
            owner.Settlement.ActualOriginalOperationTask, owner.Settlement.ActualActivationTask,
            owner.Settlement.ActualProducerTask, owner.Settlement.ActualDrainTask }
            .Where(task => task is not null).Select(task => task!);

    private static IEnumerable<Task> ReachedMailRulesActionTasks(MailRulesEditorOriginalAction owner) =>
        new Task?[] { owner.ActualFullActionTask, owner.FirstConflictingFullTask,
            owner.ActualOriginalBodyTask, owner.FirstConflictingBodyTask,
            owner.ActualOriginalCoreTask, owner.FirstConflictingCoreTask, owner.ActualNativeRunnerTask,
            owner.ActualNativeRunnerTask is null ? null : owner.ActualNativeAttemptTask, owner.ActualImportTask, owner.ActualPublicationTask,
            owner.FirstConflictingPublicationTask, owner.ActualOriginalPreparationTask, owner.FirstConflictingPreparationTask,
            owner.ActualOriginalCaptureTask, owner.FirstConflictingCaptureTask, owner.ActualOriginalApplyWriter,
            owner.ActualOriginalApplyCloseTask, owner.FirstConflictingApplyCloseTask,
            owner.OriginalDocumentSettlement?.ActualOriginalOperationTask, owner.OriginalDocumentSettlement?.ActualActivationTask,
            owner.OriginalDocumentSettlement?.ActualProducerTask, owner.OriginalDocumentSettlement?.ActualDrainTask }
            .Where(task => task is not null).Select(task => task!);

    private bool HasUnsettledMailRulesEditorOriginalOwners => mailRulesEditorRawIngressDepth != 0 ||
        mailRulesEditorFirstUnarchivedRaw is not null || mailRulesEditorFirstUnarchivedLoad is not null ||
        mailRulesEditorFirstUnarchivedAction is not null || mailRulesEditorFirstUnarchivedOriginalAdmission is not null ||
        mailRulesEditorFirstUnarchivedOriginalAdmissionAbandonFailure is not null ||
        mailRulesEditorBookkeepingFailure is not null ||
        ReachedMailRulesEditorOriginalLoads().Any(owner => !owner.AllReachedManagedTasksSettled) ||
        mailRulesEditorOriginalActions.Any(owner => owner.ActualFullActionTask is not { IsCompleted: true } ||
            ReachedMailRulesActionTasks(owner).Any(task => !task.IsCompleted) || owner.FirstUnarchivedNestedLoad is not null ||
            owner.OriginalBodyInvocationEntered && owner.ActualOriginalBodyTask is null ||
            owner.OriginalBodyInvocationFailure is not null ||
            owner.OriginalCoreInvocationEntered && owner.ActualOriginalCoreTask is null ||
            owner.OriginalCoreInvocationFailure is not null || owner.FirstUnarchivedGraphFailure is not null ||
            owner.OriginalAdmission is null || !owner.OriginalAdmissionBindReturned ||
            owner.OriginalAdmissionBindingFailure is not null || owner.OriginalAdmissionAbandonFailure is not null ||
            owner.OriginalGraphArchiveFailure is not null ||
            owner.PublicationEntered && (owner.ActualPublicationTask is null ||
                !owner.ManagedDocumentRetirementObserved && owner.OriginalDocumentSettlement?.KnownOrdinaryUnbound != true) ||
            owner.OriginalImportInvocationEntered && (owner.ActualImportTask is null ||
                !owner.ManagedDocumentRetirementObserved && owner.OriginalDocumentSettlement?.KnownOrdinaryUnbound != true) ||
            owner.OriginalApplyOwnersRetirementRequired && !owner.OriginalApplyOwnersRetirementObserved ||
            owner.OriginalPreparationOwnersRequired && !owner.OriginalPreparationOwnersObserved ||
            owner.OriginalRetirementObservationFailure is not null);

    // Snapshot of genuine returned Tasks only. ValueTask disposal is already
    // awaited exactly once by each original owner and is never re-awaited here.
    // Each encompassing action joins its genuinely reached finite children;
    // close joins those same original parents and their final presentation.
    private Task[] CaptureMailRulesEditorOriginalTasksForClose()
    {
        static IEnumerable<Task> ReachedMailRulesLoadTasksForClose(MailRulesEditorOriginalLoad owner)
        {
            var handledPrivateFailure = owner.ActualFullTask is { IsCompletedSuccessfully: true } &&
                owner.ReadTaskFailure is { } handled && IsPrivateDocumentFailure(handled);
            return ReachedMailRulesLoadTasks(owner)
                .Where(task => !handledPrivateFailure || ReferenceEquals(task, owner.ActualFullTask) || !task.IsFaulted);
        }
        return ReachedMailRulesEditorOriginalLoads().SelectMany(ReachedMailRulesLoadTasksForClose)
            .Concat(mailRulesEditorOriginalActions.SelectMany(ReachedMailRulesActionTasks)).Distinct().ToArray();
    }
}
