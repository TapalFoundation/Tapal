// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly OperationAdmission mailRulesEditorRecoveryAdmission = new(1);
    private readonly List<Task> mailRulesEditorRecoveryTasks = new();
    private readonly List<object> mailRulesEditorRecoveryFacts = new();
    private readonly List<OriginalMailRulesEditorRecoveryOperation> mailRulesEditorRecoveryOperations = new();
    private object? mailRulesEditorFirstUnarchivedRecoveryFact;
    private bool mailRulesEditorRecoveryBusy;
    private Task? mailRulesEditorFirstUnarchivedRecoveryTask;
    private OperationAdmission.Reservation? mailRulesEditorFirstUnarchivedRecoveryAdmission;
    private Exception? mailRulesEditorFirstUnarchivedRecoveryAdmissionAbandonFailure;
    private readonly List<OriginalMailRulesRecoveryReservation> mailRulesEditorRecoveryReservations = new();

    // Original memory accounting only. It neither admits a file producer nor
    // proves conditional-store or physical/native retirement.
    private sealed class OriginalMailRulesRecoveryReservation(OperationAdmission.Reservation original)
    {
        internal readonly OperationAdmission.Reservation OriginalReservation = original;
        internal Task? ActualFullTask;
        internal bool BindEntered, BindReturned;
        internal Exception? BindFailure, AbandonFailure;
        internal void BindActual(Task actual)
        {
            if (!ReferenceEquals(ActualFullTask, actual) || BindEntered)
                throw new InvalidOperationException("Bind the same original Rules recovery Task once.");
            BindEntered = true;
            try { OriginalReservation.Bind(actual); BindReturned = true; }
            catch (Exception error) { BindFailure ??= error; throw; }
        }
        internal void AbandonBeforeActualTask()
        {
            if (ActualFullTask is not null)
                throw new InvalidOperationException("Keep a returned Rules recovery Task and its reservation.");
            try { OriginalReservation.AbandonBeforeTask(); }
            catch (Exception error) { AbandonFailure ??= error; throw; }
        }
    }
    private string mailRulesEditorRecoveryStatusKey = "";
    private FormRecoverySession<MailRulesEditorUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<MailRulesEditorUnfinishedInput>>>? mailRulesEditorReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<MailRulesEditorUnfinishedInput>>? mailRulesEditorBoundCheckpoint;

    private sealed class OriginalMailRulesEditorRecoveryOperation(object frame, object operation)
    {
        internal readonly object OriginalFrame = frame, ActualOperation = operation;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal bool InvocationEntered, InvocationReturned;
        internal Task? ActualFullTask;
        internal Exception? FirstFailure, ReportingFailure, ActualOperationFailure;
    }

    private void RetainMailRulesEditorRecoveryFact(object original)
    {
        mailRulesEditorFirstUnarchivedRecoveryFact ??= original;
        try
        {
            mailRulesEditorRecoveryFacts.Add(original);
            if (ReferenceEquals(mailRulesEditorFirstUnarchivedRecoveryFact, original))
                mailRulesEditorFirstUnarchivedRecoveryFact = null;
        }
        catch (Exception error) { mailRulesEditorBookkeepingFailure ??= error; throw; }
    }

    private bool CanPresentMailRulesEditorRecovery => !disposed && !startupShutdownRequested &&
        !mailRulesEditorRecoveryClosed &&
        (statusPresentationActor is null || statusPresentationActor is { IsCurrentActor: true, IsHeadless: false });

    private bool HasUnsettledMailRulesEditorRecoveryOwners => HasUnsettledMailRulesEditorRecoveryOperations ||
        mailRulesEditorCompletionObservers.Any(task => !task.IsCompleted || task.IsFaulted);

    // UI final notifications can enable a new command after the real input
    // projection returned. Ordinary close still joins the complete observer.
    private int mailRulesEditorCompletionPublicationsPending;
    private bool HasUnsettledMailRulesEditorRecoveryOperations => mailRulesEditorRecoveryBusy ||
        mailRulesEditorRecoveryTasks.Any(task => !task.IsCompleted) ||
        mailRulesEditorCompletionPublicationsPending != 0 ||
        mailRulesEditorCompletionObservers.Any(task => task.IsFaulted || task.IsCanceled) ||
        mailRulesEditorFirstUnarchivedCompletionObserver is not null ||
        mailRulesEditorFirstUnarchivedRecoveryTask is not null || mailRulesEditorFirstUnarchivedRecoveryFact is not null ||
        mailRulesEditorFirstUnarchivedRecoveryAdmission is not null ||
        mailRulesEditorFirstUnarchivedRecoveryAdmissionAbandonFailure is not null ||
        mailRulesEditorRecoveryReservations.Any(owner => !owner.BindReturned || owner.BindFailure is not null ||
            owner.AbandonFailure is not null || owner.ActualFullTask is not { IsCompleted: true }) ||
        mailRulesEditorRecoveryOperations.Any(owner => owner.ReportingFailure is not null ||
            owner.InvocationEntered && (!owner.InvocationReturned || owner.ActualFullTask is not { IsCompleted: true } ||
                !owner.Settlement.ManagedWriterRetirementConfirmed));

    private bool CanCheckMailRulesEditorDraft => CanPresentMailRulesEditorRecovery &&
        !HasUnsettledMailRulesEditorOriginalOwners && !HasUnsettledMailRulesEditorRecoveryOperations &&
        mailRulesEditorPendingImportedInput is null &&
        mailRulesEditorUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    private bool CanKeepMailRulesEditorDraft => CanCheckMailRulesEditorDraft && mailRulesEditorRawDirty;

    private Task StartMailRulesEditorRecovery(
        Func<FormRecoverySession<MailRulesEditorUnfinishedInput>, Func<bool>, Task> body)
    {
        if (!CanCheckMailRulesEditorDraft || !mailRulesEditorRecoveryAdmission.TryReserve(out var admission))
            return Task.CompletedTask;
        mailRulesEditorFirstUnarchivedRecoveryAdmission ??= admission;
        OriginalMailRulesRecoveryReservation? originalReservation = null;
        TaskCompletionSource<bool>? entry = null;
        Task? actual = null;
        try
        {
            originalReservation = new(admission);
            RetainMailRulesEditorRecoveryFact(originalReservation);
            mailRulesEditorRecoveryReservations.Add(originalReservation);
            RetireSupersededMailRulesEditorSuccessOnlyOwners();
            AcceptMailRulesEditorUnfinishedInput();
            var session = mailRulesEditorRecovery!;
            var snapshot = session.Current;
            MailRulesEditorUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(snapshot.ImmutablePayload);
            var context = mailRulesEditorContextRevision;
            var raw = mailRulesEditorRawIntentOrdinal;
            var account = selectedAccount;
            var folder = selectedFolder;
            mailRulesEditorRecoveryBusy = true;
            entry = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunAsync(entry.Task, session, snapshot, context, raw, account, folder);
            originalReservation.ActualFullTask = actual;
            mailRulesEditorFirstUnarchivedRecoveryTask = actual;
            // Bind before list/shared bookkeeping can fail. Both genuine
            // direct references stay held if the original Bind throws.
            originalReservation.BindActual(actual);
            if (ReferenceEquals(mailRulesEditorFirstUnarchivedRecoveryAdmission, admission))
                mailRulesEditorFirstUnarchivedRecoveryAdmission = null;
            mailRulesEditorRecoveryTasks.Add(actual);
            RetainMailRulesEditorRecoveryFact(actual);
            mailRulesEditorFirstUnarchivedRecoveryTask = null;
            ObserveMailRulesEditorFinalCommandPublication(actual);
            _ = NotifyMailRulesEditorRecovery();
            entry.SetResult(true);
            return actual;
        }
        catch (Exception error)
        {
            mailRulesEditorBookkeepingFailure ??= error;
            if (actual is null)
            {
                // No encompassing Task or conditional producer was invoked.
                // Genuine memory-only Abandon is distinct from store cleanup.
                mailRulesEditorRecoveryBusy = false;
                try
                {
                    if (originalReservation is null) admission.AbandonBeforeTask();
                    else originalReservation.AbandonBeforeActualTask();
                    if (ReferenceEquals(mailRulesEditorFirstUnarchivedRecoveryAdmission, admission))
                        mailRulesEditorFirstUnarchivedRecoveryAdmission = null;
                }
                catch (Exception secondary)
                {
                    // Constructor failure leaves no receiver-local holder; the
                    // original reservation and this secondary failure stay live.
                    if (originalReservation is null) mailRulesEditorFirstUnarchivedRecoveryAdmissionAbandonFailure ??= secondary;
                    mailRulesEditorBookkeepingFailure ??= secondary;
                }
            }
            else entry!.TrySetException(error);
            throw;
        }

        async Task RunAsync(Task<bool> barrier, FormRecoverySession<MailRulesEditorUnfinishedInput> session,
            FormRecoverySnapshot<MailRulesEditorUnfinishedInput> snapshot, long context, long raw,
            AccountNodeViewModel? account, FolderNodeViewModel? folder)
        {
            try
            {
                await barrier;
                await InvokeBackgroundOwnedUiTaskAsync(async () =>
                {
                    bool Current() => CanPresentMailRulesEditorRecovery && mailRulesEditorRawIngressDepth == 0 &&
                        context == mailRulesEditorContextRevision && raw == mailRulesEditorRawIntentOrdinal &&
                        ReferenceEquals(account, selectedAccount) && ReferenceEquals(folder, selectedFolder) &&
                        ReferenceEquals(session, mailRulesEditorRecovery) && ReferenceEquals(snapshot, session.Current);
                    if (Current()) await body(session, Current);
                });
            }
            catch (Exception error) { mailRulesEditorBookkeepingFailure ??= error; throw; }
            finally
            {
                // The actual full-completion observer publishes command state;
                // callbacks here could replace the original operation failure.
                mailRulesEditorRecoveryBusy = false;
            }
        }
    }

    private async Task<FormRecoverySession<MailRulesEditorUnfinishedInput>.Completion<TResult>>
        RunMailRulesEditorRecoveryOperation<TResult>(FormRecoverySession<MailRulesEditorUnfinishedInput> session,
            FormRecoverySession<MailRulesEditorUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        RetainMailRulesEditorRecoveryFact(frame);
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        var owner = new OriginalMailRulesEditorRecoveryOperation(frame, operation);
        RetainMailRulesEditorRecoveryFact(owner);
        mailRulesEditorRecoveryOperations.Add(owner);
        try
        {
            owner.InvocationEntered = true;
            var actual = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                mailRulesEditorUnfinishedWorkService, operation, owner.Settlement);
            owner.ActualFullTask = actual;
            owner.InvocationReturned = true;
            Exception? retentionFailure = null;
            try { RetainMailRulesEditorRecoveryFact(actual); }
            catch (Exception error)
            {
                retentionFailure = error;
                owner.FirstFailure ??= error;
                owner.ReportingFailure ??= error;
            }
            // This actual operation was already created. A bookkeeping fault
            // cannot let its encompassing recovery owner return before it.
            try { await actual; }
            catch (Exception error)
            {
                owner.ActualOperationFailure ??= error;
                if (retentionFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retentionFailure).Throw();
                throw;
            }
            if (retentionFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retentionFailure).Throw();
            if (owner.Settlement.ActualOriginalOperationTask is not Task<TResult> originalStart)
                throw new InvalidOperationException("Keep the original Rules recovery operation; its Start Task is absent.");
            session.RetainStartTask(frame, originalStart);
            if (!owner.Settlement.ManagedWriterRetirementConfirmed)
                throw new InvalidOperationException("Keep the original Rules input; writer retirement is unconfirmed.");
            return session.Inspect(frame);
        }
        catch (Exception error)
        {
            owner.FirstFailure ??= error;
            try
            {
                if (owner.Settlement.ActualOriginalOperationTask is Task<TResult> originalStart)
                    session.RetainStartTask(frame, originalStart);
                session.RecordReservationFailure(frame, owner, error);
            }
            catch (Exception reporting) { owner.ReportingFailure ??= reporting; mailRulesEditorBookkeepingFailure ??= reporting; }
            throw;
        }
    }

    private async Task<bool> ReadMailRulesEditorCheckpoint(
        FormRecoverySession<MailRulesEditorUnfinishedInput> session, Func<bool> current)
    {
        mailRulesEditorReadFrame = session.ReserveRead();
        RetainMailRulesEditorRecoveryFact(mailRulesEditorReadFrame);
        var result = await RunMailRulesEditorRecoveryOperation(session, mailRulesEditorReadFrame);
        return current() && result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }

    private bool MatchesMailRulesEditorBoundCheckpoint(
        IObservedDocumentState<FormRecoveryPayload<MailRulesEditorUnfinishedInput>>? observed) =>
        observed is not null && mailRulesEditorBoundCheckpoint is { } bound &&
        ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) &&
        ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
        observed.Record.State == bound.Record.State && observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
        observed.Record.Revision == bound.Record.Revision && observed.Record.ImmutablePayload is { } payload &&
        bound.Record.ImmutablePayload is { } original &&
        MailRulesEditorUnfinishedWorkDocumentCodec.EquivalentPayload(payload, original);

    private async Task KeepMailRulesEditorCheckpoint(
        FormRecoverySession<MailRulesEditorUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadMailRulesEditorCheckpoint(session, current) || !current()) return;
        if (mailRulesEditorBoundCheckpoint is not null &&
            !MatchesMailRulesEditorBoundCheckpoint(mailRulesEditorReadFrame?.ActualKnownOutcome?.Observation)) return;
        var active = mailRulesEditorReadFrame?.ActualKnownOutcome?.Observation?.Record;
        if (mailRulesEditorBoundCheckpoint is null && active?.State == VersionedDocumentState.Active) return;
        var identity = mailRulesEditorBoundCheckpoint?.Record.RecordIdentity ?? Guid.NewGuid().ToString("N");
        var frame = session.ReserveKeep(identity);
        RetainMailRulesEditorRecoveryFact(frame);
        var result = await RunMailRulesEditorRecoveryOperation(session, frame);
        if (!current() || result.Disposition != FormRecoveryCompletion.CurrentCheckpoint || !session.HasCurrentCheckpoint) return;
        mailRulesEditorBoundCheckpoint = frame.ActualKnownOutcome?.PublishedAndVerified;
        mailRulesEditorRecoveryStatusKey = "kept";
    }

    [RelayCommand(CanExecute = nameof(CanKeepMailRulesEditorDraft))]
    private Task KeepMailRulesEditorDraftAsync() => !CanKeepMailRulesEditorDraft ? Task.CompletedTask :
        StartMailRulesEditorRecovery(KeepMailRulesEditorCheckpoint);

    [RelayCommand(CanExecute = nameof(CanCheckMailRulesEditorDraft))]
    private Task CheckMailRulesEditorDraftAsync() => !CanCheckMailRulesEditorDraft ? Task.CompletedTask :
        StartMailRulesEditorRecovery(async (session, current) =>
        {
            if (!await ReadMailRulesEditorCheckpoint(session, current) || !current()) return;
            mailRulesEditorRecoveryStatusKey = mailRulesEditorReadFrame?.ActualKnownOutcome?.Observation?.Record.State ==
                VersionedDocumentState.Active ? "available" : "none";
        });

    // Real forced-close source must also retain its original full action and
    // late child finally joins. This helper joins only actual returned Tasks;
    // normal completion never grants physical retirement or safe Discard.
    private Task? mailRulesEditorRecoveryCloseTask;
    private Task CloseMailRulesEditorRecoveryOwnership() =>
        mailRulesEditorRecoveryCloseTask ??= CloseMailRulesEditorRecoveryCoreAsync();

    private async Task CloseMailRulesEditorRecoveryCoreAsync()
    {
        mailRulesEditorRecoveryClosed = true;
        Exception? first = null;
        try { mailRulesEditorRecovery?.CloseInput(); } catch (Exception error) { first ??= error; }
        // Each actual action already awaits its own finite lower/reload/native
        // children. Join those genuine encompassing parents before disposal.
        var tasks = CaptureMailRulesEditorOriginalTasksForClose().Concat(mailRulesEditorRecoveryTasks)
            .Concat(mailRulesEditorCompletionObservers)
            .Concat(mailRulesEditorRecoveryReservations.Select(owner => owner.ActualFullTask))
            .Concat(mailRulesEditorRecoveryOperations.SelectMany(owner => new Task?[] { owner.ActualFullTask,
                owner.Settlement.ActualOriginalOperationTask, owner.Settlement.ActualActivationTask,
                owner.Settlement.ActualProducerTask, owner.Settlement.ActualDrainTask }))
            .Concat(new Task?[] { mailRulesEditorFirstUnarchivedRecoveryTask,
                mailRulesEditorFirstUnarchivedRecoveryFact as Task, mailRulesEditorFirstUnarchivedCompletionObserver })
            .Where(task => task is not null).Select(task => task!).Distinct().ToList();
        try { tasks.Add(mailRulesEditorRecoveryAdmission.CloseAdmission()); } catch (Exception error) { first ??= error; }
        try { tasks.Add(mailRulesEditorOriginalActionAdmission.CloseAdmission()); } catch (Exception error) { first ??= error; }
        try { await Task.WhenAll(tasks); } catch (Exception error) { first ??= error; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

}
