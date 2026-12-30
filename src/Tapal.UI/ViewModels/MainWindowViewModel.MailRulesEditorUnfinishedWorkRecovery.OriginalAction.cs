// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly OperationAdmission mailRulesEditorOriginalActionAdmission = new(1);
    private MailRulesEditorOriginalAction? mailRulesEditorFirstUnarchivedAction;
    private OperationAdmission.Reservation? mailRulesEditorFirstUnarchivedOriginalAdmission;
    private Exception? mailRulesEditorFirstUnarchivedOriginalAdmissionAbandonFailure;
    private long mailRulesEditorActionOrdinal;

    // Original refs and local counters remain in memory. The serialized input
    // is a copied description and cannot recreate any of these authorities.
    private sealed record MailRulesEditorOriginalEntry(AccountNodeViewModel? Account, FolderNodeViewModel? Folder,
        MailRuleViewModel? SelectedRow, MailRuleMutationSnapshot? LoadedDocument, bool LoadedDocumentKnown,
        MailRuleEditorOwner? EditorIntent, MailRuleEditorOwner? HeldEditor, long RawIntent, long Context,
        long SelectionAssignment, long NameAssignment, long MatchAssignment, long PatternAssignment,
        long ActionAssignment, long StopAssignment, long EnabledAssignment, long MoveAssignment, long LabelAssignment);

    private MailRulesEditorOriginalEntry CaptureMailRulesEditorOriginalEntry() => new(selectedAccount, selectedFolder,
        selectedMailRule, loadedMailRuleSnapshot, loadedMailRuleSnapshotKnown, lastUserMailRuleEditorIntent, heldMailRuleEditor,
        mailRulesEditorRawIntentOrdinal, mailRulesEditorContextRevision, rulesSelectionAssignment, rulesNameAssignment,
        rulesMatchFieldAssignment, rulesPatternAssignment, rulesActionKindAssignment, rulesStopAssignment,
        rulesEnabledAssignment, rulesMoveAssignment, rulesLabelAssignment);

    private bool OwnsMailRulesEditorOriginalEntry(MailRulesEditorOriginalAction original) =>
        CanEnterMailRulesEditorOriginalAction && !mailRulesEditorRecoveryBusy &&
        ReferenceEquals(original.OriginalHost, this) && ReferenceEquals(original.ActualRuleOwner, mailRuleService) &&
        original.OriginalEntry is { } captured && OwnsMailRulesEditorEntry(captured);

    // The same original references and local counters guard action entry and
    // final ordinary-close confirmation. Record value equality is insufficient.
    private bool OwnsMailRulesEditorEntry(MailRulesEditorOriginalEntry captured) =>
        ReferenceEquals(captured.Account, selectedAccount) && ReferenceEquals(captured.Folder, selectedFolder) &&
        ReferenceEquals(captured.SelectedRow, selectedMailRule) &&
        ReferenceEquals(captured.LoadedDocument, loadedMailRuleSnapshot) && captured.LoadedDocumentKnown == loadedMailRuleSnapshotKnown &&
        ReferenceEquals(captured.EditorIntent, lastUserMailRuleEditorIntent) && ReferenceEquals(captured.HeldEditor, heldMailRuleEditor) &&
        captured.RawIntent == mailRulesEditorRawIntentOrdinal && captured.Context == mailRulesEditorContextRevision &&
        captured.SelectionAssignment == rulesSelectionAssignment && captured.NameAssignment == rulesNameAssignment &&
        captured.MatchAssignment == rulesMatchFieldAssignment && captured.PatternAssignment == rulesPatternAssignment &&
        captured.ActionAssignment == rulesActionKindAssignment && captured.StopAssignment == rulesStopAssignment &&
        captured.EnabledAssignment == rulesEnabledAssignment && captured.MoveAssignment == rulesMoveAssignment &&
        captured.LabelAssignment == rulesLabelAssignment;

    private Task TrackMailRulesEditorOriginalAction(MailRulesEditorOriginalOperation kind,
        Func<MailRulesEditorOriginalAction, Task> originalBody,
        Action<MailRulesEditorOriginalAction>? originalSynchronousSetup = null)
    {
        ArgumentNullException.ThrowIfNull(originalBody);
        if (!CanStartMailRulesEditorAction)
            return Task.CompletedTask;
        var captured = MailRulesEditorUnfinishedWorkContract.CaptureInput(CaptureMailRulesEditorUnfinishedInput());
        var ordinal = checked(mailRulesEditorActionOrdinal + 1);
        var description = new MailRulesEditorSubmittedAction(ordinal, kind, captured.CurrentInput,
            MailRulesEditorOriginalBodyObservation.NotEntered, MailRulesEditorDocumentPublicationObservation.NotInvoked,
            new(false, false, false, false, false, false), null, null, null, null, null, null, false, false, false, false, null, false, null);
        var prospective = captured with { OriginalActions = Array.AsReadOnly(captured.OriginalActions.Append(description).ToArray()) };
        var snapshot = mailRulesEditorRecovery?.Current;
        var inputVersion = snapshot is null ? 1 : checked(snapshot.InputVersion + 1);
        var submissionVersion = snapshot is null ? 1 : checked(snapshot.SubmissionVersion + 1);
        var sharedOrdinal = checked((long)mailRulesEditorOriginalActions.Count(action =>
            ReferenceEquals(action.OriginalSession, mailRulesEditorRecovery)) + 1);
        var submitted = (snapshot?.ImmutablePayload.Submissions ?? Array.Empty<FormSubmittedInput<MailRulesEditorUnfinishedInput>>())
            .Append(new FormSubmittedInput<MailRulesEditorUnfinishedInput>(prospective, inputVersion,
                sharedOrdinal, FormSubmissionDescription.Unknown)).ToArray();
        // Complete payload and version/capacity checks precede creating a live
        // receiver/frame, reserving either action gate, or invoking any body.
        MailRulesEditorUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(
            new(prospective, inputVersion, submissionVersion, Array.AsReadOnly(submitted)));
        if (!mailRulesEditorOriginalActionAdmission.TryReserve(out var admission)) return Task.CompletedTask;
        mailRulesEditorFirstUnarchivedOriginalAdmission ??= admission;
        MailRulesEditorOriginalAction? original = null;
        TaskCompletionSource<bool>? start = null;
        Task? actual = null;
        try
        {
            var entry = CaptureMailRulesEditorOriginalEntry();
            original = new(this, mailRuleService, ordinal, kind, captured.CurrentInput);
            original.RetainOriginalAdmission(admission);
            original.RetainOriginalEntry(entry);
            mailRulesEditorFirstUnarchivedAction ??= original;
            mailRulesEditorOriginalActions.Add(original);
            if (ReferenceEquals(mailRulesEditorFirstUnarchivedAction, original)) mailRulesEditorFirstUnarchivedAction = null;
            mailRulesEditorActionOrdinal = ordinal;
            if (mailRulesEditorRecovery is null)
                mailRulesEditorRecovery = new(this, prospective, mailRulesEditorUnfinishedWorkService?.Store);
            else mailRulesEditorRecovery.AcceptInput(prospective);
            var session = mailRulesEditorRecovery;
            original.RetainSharedAction(session, session.CaptureSubmission(original));
            mailRulesEditorRawDirty = true;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunOriginalAsync(start.Task, original, originalBody);
            original.RetainFullTask(actual);
            // Same actual reservation and Task bind before shared bookkeeping
            // can throw. A bind fault stays retained; there is no fake release.
            original.BindOriginalAdmission(actual);
            if (ReferenceEquals(mailRulesEditorFirstUnarchivedOriginalAdmission, admission))
                mailRulesEditorFirstUnarchivedOriginalAdmission = null;
            session.RetainActionTask(original.SharedAction!, actual);
            ObserveMailRulesEditorOriginalCompletion(actual, original);
            // The native promise/runner belongs to this original UI intent and
            // must exist before native dispatch returns. Full Task and memory
            // reservation are already retained and bound before its callbacks.
            originalSynchronousSetup?.Invoke(original);
            _ = NotifyMailRulesEditorRecovery();
            start.SetResult(true);
            return actual;
        }
        catch (Exception error)
        {
            original?.ObserveActionFailure(error);
            mailRulesEditorBookkeepingFailure ??= error;
            if (actual is null)
            {
                try
                {
                    if (original is null) admission.AbandonBeforeTask();
                    else original.AbandonOriginalAdmissionBeforeTask();
                    if (ReferenceEquals(mailRulesEditorFirstUnarchivedOriginalAdmission, admission))
                        mailRulesEditorFirstUnarchivedOriginalAdmission = null;
                }
                catch (Exception secondary)
                {
                    // The original receiver may not have been constructed.
                    // Keep the real secondary error separately from setup.
                    if (original is null) mailRulesEditorFirstUnarchivedOriginalAdmissionAbandonFailure ??= secondary;
                    else original.ObserveRetirementObservationFailure(secondary);
                    mailRulesEditorBookkeepingFailure ??= secondary;
                }
            }
            else start!.TrySetException(error);
            throw;
        }
    }

    private async Task<(bool Executed, T? Value)> TryInvokeOnCurrentOrHeadlessActorAsync<T>(Func<T> action)
    {
        if (statusPresentationActor is not { IsHeadless: true } ||
            statusPresentationActor.IsCurrentActor)
            return (true, action());
        if (mcpHeadlessHost is null)
            return (false, default);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = mcpHeadlessHost.TrySubmitNormal(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception error) { completion.SetException(error); }
        });
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            return (false, default);
        var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
        if (outcome != StatusActorTurnOutcome.Completed)
            return (false, default);
        return (true, await completion.Task.ConfigureAwait(false));
    }

    private async Task RunOriginalAsync(Task<bool> barrier, MailRulesEditorOriginalAction original,
        Func<MailRulesEditorOriginalAction, Task> originalBody)
    {
        Exception? first = null;
        try
        {
            await barrier;
            var (entered, body) = await TryInvokeOnCurrentOrHeadlessActorAsync<Task?>(() =>
            {
                if (original.ActualNativeAttemptTask is null && !OwnsMailRulesEditorOriginalEntry(original))
                {
                    original.ObserveBeforeBodyRefusal();
                    original.OriginalSession!.ObserveActionReturn(original.SharedAction!, null);
                    return null;
                }
                // The real visible/native original gate/core must record body
                // entry at its actual seam; this wrapper does not invent it.
                original.OriginalBodyInvocationEntered = true;
                Task invoked;
                try { invoked = originalBody(original); }
                catch (Exception error) { original.OriginalBodyInvocationFailure ??= error; throw; }
                original.RetainOriginalBodyTask(invoked);
                return invoked;
            });
            if (!entered)
            {
                if (original.ActualNativeAttemptTask is null)
                {
                    original.ObserveBeforeBodyRefusal();
                    original.OriginalSession!.ObserveActionReturn(original.SharedAction!, null);
                }
                return;
            }
            if (body is not null)
            {
                await body;
                if (original.GenuineBeforeBodyRefusal || original.BodyReturned)
                    _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
                    {
                        original.OriginalSession!.ObserveActionReturn(original.SharedAction!, original.ActualPublicationReturn is { } returned
                            ? (object)returned : original.ActualOriginalApplyReturn);
                        return true;
                    });
                // Normal native handling with no known core outcome remains
                // Unknown; current reply/status never fabricates a body return.
            }
        }
        catch (Exception error) { first = error; original.ObserveActionFailure(error); }
        finally
        {
            // Join every actually retained direct/child operation, including
            // children whose invocation returned before callback bookkeeping
            // failed. Never await this encompassing Task or Dispose twice.
            var joined = new HashSet<Task>();
            while (true)
            {
                var next = ReachedMailRulesActionTasks(original)
                    .Concat(original.ActualOriginalNestedLoads.Concat(original.FirstUnarchivedNestedLoad is { } held
                        ? new[] { held } : Array.Empty<MailRulesEditorOriginalLoad>()).SelectMany(ReachedMailRulesLoadTasks))
                    .Where(task => !ReferenceEquals(task, original.ActualFullActionTask) && !joined.Contains(task)).Distinct().ToArray();
                if (next.Length == 0) break;
                foreach (var task in next)
                {
                    joined.Add(task);
                    try { await task; }
                    catch (Exception error)
                    {
                        first ??= error;
                        original.RetainOriginalGraphFailure(task, error);
                    }
                }
            }
            if (first is not null)
            {
                try { original.OriginalSession!.RecordActionFailure(original.SharedAction!, original, first); }
                catch (Exception reporting) { original.ObserveRetirementObservationFailure(reporting); mailRulesEditorBookkeepingFailure ??= reporting; }
            }
            // Preserve ordered actual secondary graph failures as well as the
            // first body error. A failed report does not skip a later report.
            foreach (var observed in original.OriginalGraphFailures)
            {
                if (ReferenceEquals(observed.Failure, first)) continue;
                try { original.OriginalSession!.RecordActionFailure(original.SharedAction!, observed.ActualTask, observed.Failure); }
                catch (Exception reporting)
                { original.ObserveRetirementObservationFailure(reporting); mailRulesEditorBookkeepingFailure ??= reporting; }
            }
            if (!mailRulesEditorRecoveryClosed && ReferenceEquals(original.OriginalSession, mailRulesEditorRecovery))
                try { AcceptMailRulesEditorUnfinishedInput(); }
                catch (Exception reporting)
                {
                    first ??= reporting; original.ObserveRetirementObservationFailure(reporting);
                    mailRulesEditorBookkeepingFailure ??= reporting;
                    try { original.OriginalSession!.RecordActionFailure(original.SharedAction!, original, reporting); }
                    catch (Exception secondary) { original.ObserveRetirementObservationFailure(secondary); }
                }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private readonly List<Task> mailRulesEditorCompletionObservers = new();
    private Task? mailRulesEditorFirstUnarchivedCompletionObserver;
    private void ObserveMailRulesEditorOriginalCompletion(Task actualFull, MailRulesEditorOriginalAction original) =>
        ObserveMailRulesEditorFinalCommandPublication(actualFull, () =>
        {
            if (ReferenceEquals(original.OriginalSession, mailRulesEditorRecovery))
                AcceptMailRulesEditorUnfinishedInput();
        }, original.ObserveRetirementObservationFailure);

    // Only the final presentation is shared within this product. Each original
    // action/load/recovery owner still retains and awaits its own real work.
    private void ObserveMailRulesEditorFinalCommandPublication(Task actualFull,
        Action? captureReturnedInput = null, Action<Exception>? retainReportingFailure = null)
    {
        mailRulesEditorCompletionObservers.RemoveAll(task => task.IsCompletedSuccessfully);
        mailRulesEditorCompletionPublicationsPending = checked(mailRulesEditorCompletionPublicationsPending + 1);
        var publicationReleased = false;
        var observer = ObserveAsync();
        mailRulesEditorFirstUnarchivedCompletionObserver ??= observer;
        mailRulesEditorCompletionObservers.Add(observer);
        if (ReferenceEquals(mailRulesEditorFirstUnarchivedCompletionObserver, observer))
            mailRulesEditorFirstUnarchivedCompletionObserver = null;
        async Task ObserveAsync()
        {
            try { await actualFull; }
            catch (Exception actualFailure) { RetainMailRulesEditorRecoveryFact(actualFailure); }
            if (statusPresentationActor is { IsHeadless: true }) { ReleasePublication(); return; }
            try
            {
                // This separate observer runs only after the encompassing Task
                // really settled. A body finally cannot claim its own Task is
                // already complete when copying original cleanup descriptors.
                await InvokeBackgroundOwnedUiTaskAsync(() =>
                {
                    if (CanPresentMailRulesEditorRecovery)
                    {
                        captureReturnedInput?.Invoke();
                        ReleasePublication();
                        _ = NotifyMailRulesEditorRecovery();
                    }
                    return Task.CompletedTask;
                });
            }
            catch (Exception reporting)
            {
                mailRulesEditorBookkeepingFailure ??= reporting;
                retainReportingFailure?.Invoke(reporting);
                throw;
            }
            finally { ReleasePublication(); }
        }
        void ReleasePublication()
        {
            if (publicationReleased) return;
            publicationReleased = true;
            mailRulesEditorCompletionPublicationsPending--;
        }
    }
}
