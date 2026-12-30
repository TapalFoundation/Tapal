// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using System.Globalization;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ReplyDeadlineUnfinishedWorkService? replyDeadlineUnfinishedWorkService;
    private FormRecoverySession<ReplyDeadlineUnfinishedInput>? replyDeadlineRecovery;
    private FormRecoverySession<ReplyDeadlineUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>>? replyDeadlineReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>? replyDeadlineBoundCheckpoint;
    private FormRecoverySnapshot<ReplyDeadlineUnfinishedInput>? replyDeadlineBoundSnapshot;
    private ReplyWatchDeadlineDraft? replyDeadlineAcceptedDraft;
    private FormRecoverySession<ReplyDeadlineUnfinishedInput>? replyDeadlineAcceptedSession;
    private ReplyDeadlineUnfinishedInput? replyDeadlineRecoveredInput;
    private readonly List<OriginalReplyDeadlineRecoveryCommand> replyDeadlineRecoveryTasks = new();
    private const int MaximumRetainedReplyDeadlineRecoveryOwners = 32;
    private bool replyDeadlineRecoveryBusy, replyDeadlineRecoveryClosed;
    private OriginalReplyDeadlineRecoveryCommand? replyDeadlineCapabilityPreview;
    private MailReplyWatchAction? replyDeadlineActionCapabilityPreview;
    private long replyDeadlineRecoveryEpoch;
    private Task? replyDeadlineRecoveryCloseTask;
    private string replyDeadlineRecoveryStatusKey = "ready";

    private sealed class OriginalReplyDeadlineRecoveryOperation
    {
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task? Full;
        internal Exception? FirstFailure, ReportingFailure;
    }
    private enum ReplyDeadlineRecoveryKind { Check, Keep, Resume, Discard }
    private sealed class OriginalReplyDeadlineRecoveryCommand
    {
        internal readonly List<OriginalReplyDeadlineRecoveryOperation> ProfileOwners = new();
        internal readonly FormRecoverySession<ReplyDeadlineUnfinishedInput> Session;
        internal readonly ReplyDeadlineRecoveryKind Kind;
        internal Task? Full, CalendarFull;
        internal Exception? PresentationFailure;
        internal Exception? FinalReportingFailure;
        internal IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>? KnownObservation;
        internal bool ReviewedPresentationFailure;
        internal OriginalReplyDeadlineRecoveryCommand(FormRecoverySession<ReplyDeadlineUnfinishedInput> session,
            ReplyDeadlineRecoveryKind kind) { Session = session; Kind = kind; }
    }
    private readonly List<OriginalReplyDeadlineRecoveryOperation> replyDeadlineRecoveryOperations = new();

    private static ReplyDeadlineUnfinishedInput EmptyReplyDeadlineRecoveryInput() =>
        new(1, string.Empty, null, null, string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, 1, null);

    private bool TryReadRecoveredReplyDeadlineDraft(MailReplyWatch watch, TimeZoneInfo zone,
        CultureInfo culture, out ReplyDeadlineUnfinishedInput recovered)
    {
        recovered = null!;
        var candidate = replyDeadlineRecoveredInput;
        if (candidate?.OriginalWatch is not { } original ||
            !MailReplyWatchInput.SequenceMatches([watch], [original]) ||
            candidate.ZoneId != zone.Id || candidate.CultureName != culture.Name ||
            candidate.ShortDatePattern != culture.DateTimeFormat.ShortDatePattern ||
            candidate.DateSeparator != culture.DateTimeFormat.DateSeparator ||
            candidate.CalendarType != culture.DateTimeFormat.Calendar.GetType().FullName ||
            candidate.TwoDigitYearMax != culture.DateTimeFormat.Calendar.TwoDigitYearMax)
            return false;
        recovered = candidate;
        return true;
    }

    private FormRecoverySession<ReplyDeadlineUnfinishedInput> EnsureReplyDeadlineRecovery()
    {
        if (replyDeadlineRecovery is not null) return replyDeadlineRecovery;
        return replyDeadlineRecovery = new(this, EmptyReplyDeadlineRecoveryInput(),
            replyDeadlineUnfinishedWorkService?.Store);
    }

    private static ReplyDeadlineUnfinishedInput DescribeReplyDeadlineDraft(ReplyWatchDeadlineDraft draft,
        ReplyDeadlineSubmittedObservation? submitted = null) =>
        ReplyDeadlineUnfinishedWorkContract.CaptureInput(new(1, draft.DateText, draft.Time?.Ticks,
            draft.Watch, draft.Zone.Id, draft.Culture.Name, draft.Culture.DateTimeFormat.ShortDatePattern,
            draft.Culture.DateTimeFormat.DateSeparator,
            draft.Culture.DateTimeFormat.Calendar.GetType().FullName ?? string.Empty,
            draft.Culture.DateTimeFormat.Calendar.TwoDigitYearMax, submitted));

    private bool MatchesCurrentReplyDeadlineInput(ReplyWatchDeadlineDraft draft)
    {
        if (!ReferenceEquals(replyDeadlineAcceptedDraft, draft) ||
            !ReferenceEquals(replyDeadlineAcceptedSession, replyDeadlineRecovery) ||
            replyDeadlineRecovery?.Current.ImmutablePayload.ImmutableRawInput is not { } input ||
            input.SchemaVersion != 1 || input.DateText != draft.DateText ||
            input.TimeTicks != draft.Time?.Ticks || input.OriginalWatch is not { } watch ||
            !MailReplyWatchInput.SequenceMatches([draft.Watch], [watch]) ||
            input.ZoneId != draft.Zone.Id || input.CultureName != draft.Culture.Name ||
            input.ShortDatePattern != draft.Culture.DateTimeFormat.ShortDatePattern ||
            input.DateSeparator != draft.Culture.DateTimeFormat.DateSeparator ||
            input.CalendarType != draft.Culture.DateTimeFormat.Calendar.GetType().FullName ||
            input.TwoDigitYearMax != draft.Culture.DateTimeFormat.Calendar.TwoDigitYearMax)
            return false;
        return true;
    }

    private void AcceptReplyDeadlineRecoveryInput(ReplyWatchDeadlineDraft draft)
    {
        // The new visible raw input revokes the previous close receipt before
        // strict UTF-8/size capture can refuse. Keep the raw draft in memory so
        // the user can correct it without restoring an older persisted value.
        replyDeadlineAcceptedDraft = null;
        replyDeadlineAcceptedSession = null;
        replyDeadlineBoundSnapshot = null;
        replyDeadlineOrdinaryCloseCapture = null;
        try
        {
            var input = DescribeReplyDeadlineDraft(draft);
            var session = EnsureReplyDeadlineRecovery();
            session.AcceptInput(input);
            replyDeadlineAcceptedDraft = draft;
            replyDeadlineAcceptedSession = session;
            replyDeadlineRecoveryStatusKey = "edited";
        }
        catch (InvalidDataException)
        {
            replyDeadlineRecoveryStatusKey = "input-needs-review";
        }
    }

    private bool CanUseReplyDeadlineRecoveryCore(bool presentationPreview) =>
        !disposed && !replyDeadlineRecoveryClosed &&
        replyDeadlineUnfinishedWorkService?.IsConfiguredForCurrentProfile == true &&
        CanCheckReplyDeadlineOrdinaryClose &&
        statusPresentationActor is { IsCurrentActor: true, IsHeadless: false } &&
        !replyDeadlineRecoveryBusy &&
        HasReplyDeadlineRecoveryCapacity(presentationPreview) &&
        !HasRunningReplyDeadlineAction(presentationPreview) &&
        (ReplyDeadlineRecoveryTasksReviewable() ||
         presentationPreview && ReplyDeadlineCapabilityPreviewReady());
    private bool CanUseReplyDeadlineRecovery => CanUseReplyDeadlineRecoveryCore(presentationPreview: true);
    private bool CanStartReplyDeadlineRecovery => CanUseReplyDeadlineRecoveryCore(presentationPreview: false);
    private bool HasRunningReplyDeadlineAction(bool presentationPreview = false)
    {
        bool Running(MailReplyWatchAction? action) =>
            !(presentationPreview && ReferenceEquals(action, replyDeadlineActionCapabilityPreview) &&
                action is not null && ActionCapabilityPreviewReady(action)) &&
            (action is { Running: true } || action?.Full is { IsCompleted: false });
        if (Running(replyDeadlineSubmittedAction) ||
            currentReplyWatchAction is { SubmittedDeadlineDraft: not null } current && Running(current))
            return true;
        for (var i = 0; i < replyDeadlineDisplacedActions.Count; ++i)
            if (Running(replyDeadlineDisplacedActions[i])) return true;
        for (var i = 0; i < replyWatchDebt.Count; ++i)
            if (replyWatchDebt[i].SubmittedDeadlineDraft is not null && Running(replyWatchDebt[i])) return true;
        return false;
    }

    private static bool ActionCapabilityPreviewReady(MailReplyWatchAction action) =>
        action.DeadlinePhysicalFull is { IsCompletedSuccessfully: true } &&
        action.DeadlinePreMailPresentationFailure is { } error &&
        action.PresentationFailure is null &&
        action.DeadlineEditorPublication is { IsCompletedSuccessfully: true } &&
        IsExactPreMailDeadlinePresentationFailure(action, error);
    private bool HasReplyDeadlineRecoveryCapacity(bool presentationPreview)
    {
        var retainedCommands = replyDeadlineRecoveryTasks.Count(command =>
            command.Full is not { IsCompletedSuccessfully: true });
        // The final owned notification occurs before its original Full can
        // complete. Only a clean, physically settled success leaves this
        // roster; a callback-only fault remains one of the finite 32 debts.
        if (presentationPreview && replyDeadlineCapabilityPreview is { } pending &&
            pending.Full is { IsCompleted: false } &&
            pending.CalendarFull is { IsCompletedSuccessfully: true } &&
            pending.PresentationFailure is null && pending.FinalReportingFailure is null &&
            pending.ProfileOwners.All(owner => owner.Full is { IsCompletedSuccessfully: true } &&
                owner.FirstFailure is null && owner.ReportingFailure is null &&
                owner.Settlement.ManagedWriterRetirementConfirmed))
            --retainedCommands;
        return retainedCommands < MaximumRetainedReplyDeadlineRecoveryOwners &&
            replyDeadlineRecoveryOperations.Count(owner => owner.Full is not { IsCompletedSuccessfully: true } ||
            owner.FirstFailure is not null || owner.ReportingFailure is not null ||
            !owner.Settlement.ManagedWriterRetirementConfirmed) < MaximumRetainedReplyDeadlineRecoveryOwners;
    }
    public bool IsReplyDeadlineRecoveryConfigured =>
        replyDeadlineUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public string ReplyDeadlineRecoveryStatus =>
        ShellLocalization["mail.awaiting.custom-recovery." +
            (!IsReplyDeadlineRecoveryConfigured ? "unavailable" :
             replyDeadlineSubmittedAction?.DeadlineOutcomeCheckpointFailure is not null ||
             replyDeadlineSubmittedAction?.DeadlineNativeCheckpointFailure is not null ||
             !HasReplyDeadlineRecoveryCapacity(presentationPreview: true)
                ? "held" : replyDeadlineRecoveryStatusKey)].Text;
    public string ReplyDeadlineRecoveryHelp => ShellLocalization[IsReplyDeadlineRecoveryConfigured
        ? "mail.awaiting.custom-recovery.help" : "mail.awaiting.custom-recovery.unavailable-help"].Text;
    public string ReplyDeadlineCheckLabel => ShellLocalization["mail.awaiting.custom-recovery.check"].Text;
    public string ReplyDeadlineKeepLabel => ShellLocalization["mail.awaiting.custom-recovery.keep"].Text;
    public string ReplyDeadlineResumeLabel => ShellLocalization["mail.awaiting.custom-recovery.resume"].Text;
    public string ReplyDeadlineDiscardLabel => ShellLocalization["mail.awaiting.custom-recovery.discard"].Text;
    public string ReplyDeadlineRecoveredText => replyDeadlineRecoveredInput?.DateText ?? string.Empty;

    private bool CanCheckReplyDeadlineRecovery => CanUseReplyDeadlineRecovery;
    private bool CanKeepReplyDeadlineRecovery => CanUseReplyDeadlineRecovery &&
        replyWatchDeadlineDraft is { } draft && OwnsReplyDeadlineDraft(draft) &&
        MatchesCurrentReplyDeadlineInput(draft);
    private bool CanResumeReplyDeadlineRecovery => CanUseReplyDeadlineRecovery &&
        ReplyDeadlineRecoveryTasksRetired() &&
        replyWatchDeadlineDraft is null;
    private bool CanDiscardReplyDeadlineRecovery => CanUseReplyDeadlineRecovery &&
        replyDeadlineBoundCheckpoint is not null;

    private bool ReplyDeadlineRecoveryTasksRetired()
    {
        for (var i = 0; i < replyDeadlineRecoveryTasks.Count; ++i)
        {
            var command = replyDeadlineRecoveryTasks[i];
            if (command.Full is not { } full ||
                !full.IsCompletedSuccessfully &&
                !(command.ReviewedPresentationFailure && IsExactRetiredPresentationFailure(command))) return false;
        }
        for (var i = 0; i < replyDeadlineRecoveryOperations.Count; ++i)
        {
            var owner = replyDeadlineRecoveryOperations[i];
            if (owner.Full is not { IsCompletedSuccessfully: true } || owner.FirstFailure is not null ||
                owner.ReportingFailure is not null ||
                !owner.Settlement.ManagedWriterRetirementConfirmed) return false;
        }
        return true;
    }

    private static bool IsExactRetiredPresentationFailure(OriginalReplyDeadlineRecoveryCommand command) =>
        command.Full is { IsFaulted: true } && command.CalendarFull is { IsCompletedSuccessfully: true } &&
        command.PresentationFailure is { } presentation && command.FinalReportingFailure is null &&
        command.KnownObservation is not null &&
        command.Full.Exception?.InnerException is { } recorded && ReferenceEquals(recorded, presentation) &&
        command.ProfileOwners.Count != 0 && command.ProfileOwners.All(owner =>
            owner.Full is { IsCompletedSuccessfully: true } && owner.FirstFailure is null &&
            owner.ReportingFailure is null && owner.Settlement.ManagedWriterRetirementConfirmed);

    private bool ReplyDeadlineRecoveryTasksReviewable()
    {
        foreach (var command in replyDeadlineRecoveryTasks)
            if (command.Full is not { } full || !full.IsCompletedSuccessfully &&
                !IsExactRetiredPresentationFailure(command)) return false;
        foreach (var owner in replyDeadlineRecoveryOperations)
            if (owner.Full is not { IsCompletedSuccessfully: true } || owner.FirstFailure is not null ||
                owner.ReportingFailure is not null || !owner.Settlement.ManagedWriterRetirementConfirmed)
                return false;
        return true;
    }

    private bool ReplyDeadlineCapabilityPreviewReady()
    {
        var pending = replyDeadlineCapabilityPreview;
        if (pending is null || pending.CalendarFull is not { IsCompletedSuccessfully: true } ||
            pending.Full is not { IsCompleted: false } ||
            pending.ProfileOwners.Any(owner => owner.Full is not { IsCompletedSuccessfully: true } ||
                owner.FirstFailure is not null || owner.ReportingFailure is not null ||
                !owner.Settlement.ManagedWriterRetirementConfirmed)) return false;
        foreach (var command in replyDeadlineRecoveryTasks)
            if (!ReferenceEquals(command, pending) && command.Full is not { IsCompletedSuccessfully: true } &&
                !(command.ReviewedPresentationFailure && IsExactRetiredPresentationFailure(command))) return false;
        return true;
    }

    private void PruneRetiredReplyDeadlineRecoveryOwners()
    {
        // Only wholly successful original owners can leave the close graph.
        // A faulted or uncertain profile/parent operation remains retained.
        replyDeadlineRecoveryTasks.RemoveAll(command => command.Full is { IsCompletedSuccessfully: true });
        replyDeadlineRecoveryOperations.RemoveAll(owner =>
            owner.Full is { IsCompletedSuccessfully: true } && owner.FirstFailure is null &&
            owner.ReportingFailure is null && owner.Settlement.ManagedWriterRetirementConfirmed);
    }

    private bool HasExactKeptReplyDeadlineDraft(ReplyWatchDeadlineDraft draft) =>
        ReferenceEquals(replyWatchDeadlineDraft, draft) &&
        MatchesCurrentReplyDeadlineInput(draft) &&
        replyDeadlineRecovery is { HasCurrentCheckpoint: true } session &&
        ReferenceEquals(replyDeadlineBoundSnapshot, session.Current) &&
        replyDeadlineBoundCheckpoint is { Record: { State: VersionedDocumentState.Active,
            ImmutablePayload: not null } } &&
        ReplyDeadlineRecoveryTasksRetired() &&
        !replyDeadlineRecoveryBusy;

    private Task CloseReplyDeadlineRecoveryOwnership()
    {
        if (replyDeadlineRecoveryCloseTask is { } previous) return previous;
        replyDeadlineRecoveryClosed = true;
        replyDeadlineRecovery?.CloseInput();
        var commands = replyDeadlineRecoveryTasks.ToArray();
        var operations = replyDeadlineRecoveryOperations.ToArray();
        // The Save action has its own original Full, distinct from its Calendar
        // physical parent. Keep every submitted action whose pointer or debt
        // still exists, even when an exact later review retired its UI gate.
        var submitted = new HashSet<MailReplyWatchAction>();
        void Retain(MailReplyWatchAction? action)
        {
            if (action?.SubmittedDeadlineDraft is not null) submitted.Add(action);
        }
        Retain(replyDeadlineSubmittedAction);
        Retain(currentReplyWatchAction);
        foreach (var action in replyDeadlineDisplacedActions) Retain(action);
        foreach (var action in replyWatchDebt) Retain(action);
        return replyDeadlineRecoveryCloseTask = CloseReplyDeadlineRecoveryCommandsAsync(
            commands, operations, submitted.ToArray());
    }

    private static async Task CloseReplyDeadlineRecoveryCommandsAsync(
        OriginalReplyDeadlineRecoveryCommand[] commands, OriginalReplyDeadlineRecoveryOperation[] operations,
        MailReplyWatchAction[] submitted)
    {
        Exception? first = null;
        // Each original was already entered and retained. Join all, even when one faults.
        foreach (var command in commands)
            if (command.Full is { } full)
                try { await full; }
                catch (Exception error)
                {
                    if (!command.ReviewedPresentationFailure || !IsExactRetiredPresentationFailure(command) ||
                        !ReferenceEquals(error, command.PresentationFailure)) first ??= error;
                }
        foreach (var owner in operations)
            if (owner.Full is { } full)
                try { await full; }
                catch (Exception error) { first ??= error; }
        foreach (var action in submitted)
            if (action.Full is { } full)
                try { await full; }
                catch (Exception error)
                {
                    if (!IsReviewedPreMailDeadlinePresentationFailure(action) ||
                        !ReferenceEquals(error, action.DeadlinePreMailPresentationFailure)) first ??= error;
                }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private bool NotifyReplyDeadlineRecovery(Func<bool> current, Action<Exception>? callbackFailure = null)
    {
        foreach (var name in new[] { nameof(IsReplyDeadlineRecoveryConfigured), nameof(ReplyDeadlineRecoveryStatus),
            nameof(ReplyDeadlineRecoveryHelp), nameof(ReplyDeadlineCheckLabel), nameof(ReplyDeadlineKeepLabel),
            nameof(ReplyDeadlineResumeLabel), nameof(ReplyDeadlineDiscardLabel), nameof(ReplyDeadlineRecoveredText) })
        {
            if (!current()) return false;
            try { OnPropertyChanged(name); }
            catch (Exception error) { callbackFailure?.Invoke(error); throw; }
        }
        foreach (var command in new[] { CheckReplyDeadlineRecoveryCommand, KeepReplyDeadlineRecoveryCommand,
            ResumeReplyDeadlineRecoveryCommand, DiscardReplyDeadlineRecoveryCommand,
            SaveReplyWatchDeadlineCommand })
        {
            if (!current()) return false;
            try { command.NotifyCanExecuteChanged(); }
            catch (Exception error) { callbackFailure?.Invoke(error); throw; }
        }
        return current();
    }

    private bool NotifyKnownReplyDeadlineRecovery(OriginalReplyDeadlineRecoveryCommand? command,
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>? known,
        Func<bool> current)
    {
        if (command is null) return NotifyReplyDeadlineRecovery(current);
        command.KnownObservation = known;
        // Only these post-result UI callbacks can become reviewed presentation
        // debt. Predicate, transport, pre-result and profile faults cannot.
        return NotifyReplyDeadlineRecovery(current, error => command.PresentationFailure ??= error);
    }

    private Task StartReplyDeadlineRecovery(ReplyDeadlineRecoveryKind kind,
        Func<FormRecoverySession<ReplyDeadlineUnfinishedInput>, Func<bool>,
            OriginalReplyDeadlineRecoveryCommand, Task> body)
    {
        if (!CanStartReplyDeadlineRecovery) return Task.CompletedTask;
        PruneRetiredReplyDeadlineRecoveryOwners();
        if (replyDeadlineRecoveryTasks.Count >= MaximumRetainedReplyDeadlineRecoveryOwners ||
            replyDeadlineRecoveryOperations.Count >= MaximumRetainedReplyDeadlineRecoveryOwners)
        {
            replyDeadlineRecoveryStatusKey = "held";
            _ = NotifyReplyDeadlineRecovery(() => CanStartReplyDeadlineRecovery);
            return Task.CompletedTask;
        }
        var actor = statusPresentationActor;
        var session = EnsureReplyDeadlineRecovery();
        var command = new OriginalReplyDeadlineRecoveryCommand(session, kind);
        var snapshot = session.Current;
        var edit = replyWatchDeadlineEditIntent;
        var action = mailReplyWatchActionIntent;
        var draft = replyWatchDeadlineDraft;
        var epoch = checked(++replyDeadlineRecoveryEpoch);
        replyDeadlineRecoveryBusy = true;
        replyDeadlineOrdinaryCloseCapture = null;
        bool Current() => !disposed && !replyDeadlineRecoveryClosed &&
            ReferenceEquals(statusPresentationActor, actor) &&
            actor is { IsCurrentActor: true, IsHeadless: false } &&
            ReferenceEquals(replyDeadlineRecovery, session) &&
            ReferenceEquals(session.Current, snapshot) &&
            epoch == replyDeadlineRecoveryEpoch &&
            edit == replyWatchDeadlineEditIntent && action == mailReplyWatchActionIntent &&
            ReferenceEquals(replyWatchDeadlineDraft, draft);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var innerStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calendarFull = StartCalendarEditMutationOwned(async () =>
        {
            Exception? first = null;
            try
            {
                await start.Task;
                if (await PublishMailContentRefreshProjectionAsync(Current, CancellationToken.None))
                {
                    // The command's original Task is started under the existing
                    // Calendar invocation marker and retained before it can settle.
                    var original = body(session, Current, command);
                    innerStarted.TrySetResult(original);
                    await original;
                }
                else innerStarted.TrySetResult(Task.CompletedTask);
            }
            catch (Exception error) { first = error; innerStarted.TrySetException(error); }
            finally
            {
                replyDeadlineRecoveryBusy = false;
                try { await PublishMailContentRefreshProjectionAsync(() =>
                {
                    bool CanReport() => !disposed && !replyDeadlineRecoveryClosed &&
                        ReferenceEquals(statusPresentationActor, actor) &&
                        actor is { IsCurrentActor: true, IsHeadless: false } &&
                        epoch == replyDeadlineRecoveryEpoch &&
                        ReferenceEquals(replyDeadlineRecovery, session) &&
                        edit == replyWatchDeadlineEditIntent && action == mailReplyWatchActionIntent &&
                        ReferenceEquals(replyWatchDeadlineDraft, draft);
                    if (first is not null && CanReport()) replyDeadlineRecoveryStatusKey = "held";
                    return CanReport() && NotifyReplyDeadlineRecovery(CanReport);
                }, CancellationToken.None); }
                catch (Exception reporting)
                {
                    command.FinalReportingFailure ??= reporting;
                    first = first is null ? reporting :
                        ReferenceEquals(first, reporting) ? first : new AggregateException(first, reporting);
                }
            }
            // A post-result presentation callback is still a failed command.
            // It does not make the already-retired profile operation uncertain.
            if (first is not null && !IsPresentationOnlyCalendarFailure(command, first))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        });
        command.CalendarFull = calendarFull;
        if (calendarFull.IsCompleted)
        {
            // An already closed parent did not enter the gated producer.
            replyDeadlineRecoveryBusy = false;
            command.Full = calendarFull;
            replyDeadlineRecoveryTasks.Add(command);
            return calendarFull;
        }
        var originalFull = JoinReplyDeadlineRecoveryCommandAsync(command, innerStarted.Task,
            calendarFull, () => Current());
        command.Full = originalFull;
        try
        {
            replyDeadlineRecoveryTasks.Add(command); // Both original command and Calendar physical Full are retained.
            _ = NotifyReplyDeadlineRecovery(() => Current());
            start.TrySetResult();
        }
        catch (Exception error)
        {
            // The producer has not been released. Return the already-retained
            // original Full so the failed start notification is observed by
            // the command and the Calendar close through their own joins.
            start.TrySetException(error);
        }
        return originalFull;
    }

    private static bool IsPresentationOnlyCalendarFailure(OriginalReplyDeadlineRecoveryCommand command,
        Exception error) => ReferenceEquals(command.PresentationFailure, error) &&
        command.FinalReportingFailure is null &&
        command.KnownObservation is not null && command.ProfileOwners.Count != 0 &&
        command.ProfileOwners.All(owner => owner.Full is { IsCompletedSuccessfully: true } &&
            owner.FirstFailure is null && owner.ReportingFailure is null &&
            owner.Settlement.ManagedWriterRetirementConfirmed);

    private async Task JoinReplyDeadlineRecoveryCommandAsync(OriginalReplyDeadlineRecoveryCommand command,
        Task<Task> innerStarted, Task calendarFull, Func<bool> current)
    {
        Exception? innerFailure = null, calendarFailure = null;
        try { await await innerStarted; }
        catch (Exception error) { innerFailure = error; }
        try { await calendarFull; }
        catch (Exception error) { calendarFailure = error; }
        if (calendarFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(calendarFailure).Throw();
        if (innerFailure is not null)
        {
            // Its original Full has not completed yet. Give the current live
            // actor one owned capability publication for an exact retired
            // callback-only failure; direct command intake still uses the
            // strict, non-preview predicate until this Full actually faults.
            if (ReferenceEquals(innerFailure, command.PresentationFailure) &&
                IsPresentationOnlyCalendarFailure(command, innerFailure))
            {
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!current()) return false;
                        replyDeadlineCapabilityPreview = command;
                        try { return NotifyReplyDeadlineRecovery(current); }
                        finally { replyDeadlineCapabilityPreview = null; }
                    }, CancellationToken.None);
                }
                catch (Exception notification)
                {
                    throw new AggregateException(innerFailure, notification);
                }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(innerFailure).Throw();
        }
        var reviewed = new List<OriginalReplyDeadlineRecoveryCommand>();
        var reviewedActions = new List<MailReplyWatchAction>();
        try
        {
            var delivered = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!current()) return false;
                if (command.KnownObservation is not null &&
                    (command.Kind is ReplyDeadlineRecoveryKind.Check or ReplyDeadlineRecoveryKind.Keep or
                        ReplyDeadlineRecoveryKind.Discard))
                    ReviewExactReplyDeadlinePresentationDebts(command, reviewed, reviewedActions);
                replyDeadlineCapabilityPreview = command;
                try { return NotifyReplyDeadlineRecovery(current); }
                finally { replyDeadlineCapabilityPreview = null; }
            }, CancellationToken.None);
            if (!delivered)
            {
                foreach (var prior in reviewed) prior.ReviewedPresentationFailure = false;
                foreach (var prior in reviewedActions) prior.DeadlinePreMailPresentationReviewed = false;
            }
        }
        catch
        {
            // The reviewing command did not complete its own Full. No newer
            // command can enter while that Full is unsettled; undo this memory
            // acknowledgement without changing any original faulted Task.
            foreach (var prior in reviewed) prior.ReviewedPresentationFailure = false;
            foreach (var prior in reviewedActions) prior.DeadlinePreMailPresentationReviewed = false;
            throw;
        }
    }

    private void ReviewExactReplyDeadlinePresentationDebts(OriginalReplyDeadlineRecoveryCommand completed,
        List<OriginalReplyDeadlineRecoveryCommand> reviewed,
        List<MailReplyWatchAction> reviewedActions)
    {
        var latest = completed.KnownObservation!;
        var reviewingRead = completed.Kind == ReplyDeadlineRecoveryKind.Check;
        foreach (var prior in replyDeadlineRecoveryTasks)
        {
            if (ReferenceEquals(prior, completed) || prior.ReviewedPresentationFailure ||
                !ReferenceEquals(prior.Session, completed.Session) ||
                !IsExactRetiredPresentationFailure(prior) || prior.KnownObservation is not { } old ||
                (reviewingRead
                    ? prior.Kind is not (ReplyDeadlineRecoveryKind.Check or ReplyDeadlineRecoveryKind.Discard) ||
                      !CanReviewReplyDeadlineReadObservation(old, latest)
                    : !CanReviewReplyDeadlineObservation(old, latest))) continue;
            prior.ReviewedPresentationFailure = true;
            reviewed.Add(prior);
        }
        var actions = new HashSet<MailReplyWatchAction>();
        void Consider(MailReplyWatchAction? action)
        {
            if (action?.SubmittedDeadlineDraft is not null) actions.Add(action);
        }
        Consider(replyDeadlineSubmittedAction);
        Consider(currentReplyWatchAction);
        foreach (var action in replyDeadlineDisplacedActions) Consider(action);
        foreach (var action in replyWatchDebt) Consider(action);
        foreach (var prior in actions)
        {
            if (reviewingRead || prior.DeadlinePreMailPresentationReviewed ||
                !ReferenceEquals(prior.DeadlineRecoverySession, completed.Session) ||
                !IsRetiredPreMailDeadlinePresentationFailure(prior) ||
                prior.DeadlinePreMailKnownCheckpoint is not { } old ||
                !CanReviewReplyDeadlineObservation(old, latest)) continue;
            prior.DeadlinePreMailPresentationReviewed = true;
            reviewedActions.Add(prior);
        }
    }

    private static bool CanReviewReplyDeadlineObservation(
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> old,
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> latest)
    {
        if (!ReferenceEquals(old.OriginalIssuer, latest.OriginalIssuer) ||
            !ReferenceEquals(old.OriginalGeneration, latest.OriginalGeneration)) return false;
        var older = old.Record; var newer = latest.Record;
        if (older.State != VersionedDocumentState.Absent &&
            older.RecordIdentity != newer.RecordIdentity) return false;
        if (older.Revision is long oldRevision &&
            (newer.Revision is not long newRevision || newRevision < oldRevision)) return false;
        if (older.Revision != newer.Revision) return true;
        if (older.State != newer.State ||
            (older.ImmutablePayload is null) != (newer.ImmutablePayload is null)) return false;
        return older.ImmutablePayload is not { } oldPayload ||
            newer.ImmutablePayload is not { } newPayload ||
            ReplyDeadlineUnfinishedWorkDocumentCodec.EquivalentPayload(oldPayload, newPayload);
    }

    // A fresh explicit Check can acknowledge only an earlier Check/Discard
    // presentation failure. It does not grant conditional write authority:
    // the Check's own observed record, including a genuine successor, is shown.
    private static bool CanReviewReplyDeadlineReadObservation(
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> old,
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> latest)
    {
        if (!ReferenceEquals(old.OriginalIssuer, latest.OriginalIssuer) ||
            !ReferenceEquals(old.OriginalGeneration, latest.OriginalGeneration)) return false;
        var older = old.Record; var newer = latest.Record;
        if (older.Revision is long oldRevision)
            return newer.Revision is long newRevision &&
                (newRevision > oldRevision || newRevision == oldRevision &&
                    SameExactReplyDeadlineObservation(old, latest));
        // Two revisionless observations may both be the same absence. Any
        // different record must have a real later revision to prove progress.
        if (newer.Revision is long) return true;
        return SameExactReplyDeadlineObservation(old, latest);
    }

    private static bool SameExactReplyDeadlineObservation(
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> old,
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> latest)
    {
        if (!ReferenceEquals(old.OriginalIssuer, latest.OriginalIssuer) ||
            !ReferenceEquals(old.OriginalGeneration, latest.OriginalGeneration)) return false;
        var older = old.Record; var newer = latest.Record;
        if (older.Revision != newer.Revision ||
            older.State != newer.State || older.RecordIdentity != newer.RecordIdentity ||
            (older.ImmutablePayload is null) != (newer.ImmutablePayload is null)) return false;
        return older.ImmutablePayload is not { } oldPayload ||
            newer.ImmutablePayload is not { } newPayload ||
            ReplyDeadlineUnfinishedWorkDocumentCodec.EquivalentPayload(oldPayload, newPayload);
    }

    private async Task<FormRecoverySession<ReplyDeadlineUnfinishedInput>.Completion<TResult>>
        RunReplyDeadlineRecoveryOperation<TResult>(FormRecoverySession<ReplyDeadlineUnfinishedInput> session,
            FormRecoverySession<ReplyDeadlineUnfinishedInput>.Reservation<TResult> frame,
            OriginalReplyDeadlineRecoveryCommand? command = null,
            MailReplyWatchAction? submittedAction = null) where TResult : class
    {
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        var owner = new OriginalReplyDeadlineRecoveryOperation();
        replyDeadlineRecoveryOperations.Add(owner);
        command?.ProfileOwners.Add(owner);
        submittedAction?.DeadlinePreMailProfileOwners.Add(owner);
        try
        {
            owner.Full = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                replyDeadlineUnfinishedWorkService, operation, owner.Settlement);
            await owner.Full;
            if (owner.Settlement.ActualOriginalOperationTask is not Task<TResult> actualStart)
                throw new InvalidOperationException("The original deadline recovery Start Task is missing.");
            session.RetainStartTask(frame, actualStart);
            if (!owner.Settlement.ManagedWriterRetirementConfirmed)
                throw new InvalidOperationException("The original deadline recovery writer retirement remains unconfirmed.");
            return session.Inspect(frame);
        }
        catch (Exception error)
        {
            owner.FirstFailure ??= error;
            try
            {
                if (owner.Settlement.ActualOriginalOperationTask is Task<TResult> actualStart)
                    session.RetainStartTask(frame, actualStart);
                session.RecordReservationFailure(frame, owner, error);
            }
            catch (Exception reporting) { owner.ReportingFailure ??= reporting; }
            throw;
        }
    }

    private async Task<bool> ReadReplyDeadlineCheckpoint(FormRecoverySession<ReplyDeadlineUnfinishedInput> session,
        Func<bool> current, OriginalReplyDeadlineRecoveryCommand? command = null,
        MailReplyWatchAction? submittedAction = null)
    {
        var frame = session.ReserveRead();
        replyDeadlineReadFrame = frame;
        var result = await RunReplyDeadlineRecoveryOperation(session, frame, command, submittedAction);
        return await PublishMailContentRefreshProjectionAsync(() =>
            current() && result.Disposition == FormRecoveryCompletion.CurrentObservation,
            CancellationToken.None);
    }

    private bool MatchesReplyDeadlineCheckpoint(
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>? observed)
    {
        if (observed is null || replyDeadlineBoundCheckpoint is not { } bound) return false;
        return ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) &&
            ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
            observed.Record.State == bound.Record.State &&
            observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
            observed.Record.Revision == bound.Record.Revision &&
            observed.Record.ImmutablePayload is { } first && bound.Record.ImmutablePayload is { } second &&
            ReplyDeadlineUnfinishedWorkDocumentCodec.EquivalentPayload(first, second);
    }

    private async Task<bool> KeepReplyDeadlineCheckpoint(FormRecoverySession<ReplyDeadlineUnfinishedInput> session,
        Func<bool> current, OriginalReplyDeadlineRecoveryCommand? command = null,
        MailReplyWatchAction? submittedAction = null)
    {
        if (!await ReadReplyDeadlineCheckpoint(session, current, command, submittedAction)) return false;
        FormRecoverySession<ReplyDeadlineUnfinishedInput>.Reservation<DocumentChangeOutcome<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>>? frame = null;
        var admitted = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!current() || replyDeadlineReadFrame?.ActualKnownOutcome?.Observation is not { } observed ||
                replyDeadlineBoundCheckpoint is not null && !MatchesReplyDeadlineCheckpoint(observed) ||
                replyDeadlineBoundCheckpoint is null && observed.Record.State == VersionedDocumentState.Active)
                return false;
            var identity = replyDeadlineBoundCheckpoint?.Record.RecordIdentity ?? Guid.NewGuid().ToString("N");
            frame = session.ReserveKeep(identity);
            return true;
        }, CancellationToken.None);
        if (!admitted || frame is null) return false;
        var result = await RunReplyDeadlineRecoveryOperation(session, frame, command, submittedAction);
        return await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!current() || result.Disposition != FormRecoveryCompletion.CurrentCheckpoint ||
                !session.HasCurrentCheckpoint) return false;
            replyDeadlineBoundCheckpoint = frame.ActualKnownOutcome?.PublishedAndVerified;
            replyDeadlineBoundSnapshot = session.Current;
            replyDeadlineRecoveryStatusKey = "kept";
            var known = frame.ActualKnownOutcome?.PublishedAndVerified;
            if (submittedAction is not null)
            {
                submittedAction.DeadlinePreMailKnownCheckpoint = known;
                // A callback may edit the raw draft and revoke the live
                // checkpoint before throwing. Capture the bound point fact
                // before the first callback; future Save/close still recheck
                // the current draft and session independently.
                var boundAtPublication = known is { Record.State: VersionedDocumentState.Active } &&
                    session.HasCurrentCheckpoint &&
                    ReferenceEquals(replyDeadlineBoundCheckpoint, known) &&
                    ReferenceEquals(replyDeadlineBoundSnapshot, session.Current) &&
                    ReferenceEquals(submittedAction.DeadlineSubmittedSnapshot, session.Current);
                return NotifyReplyDeadlineRecovery(current,
                    error =>
                    {
                        submittedAction.DeadlinePreMailPresentationFailure ??= error;
                        if (boundAtPublication)
                            submittedAction.DeadlinePreMailCheckpointBoundAtFailure = true;
                    });
            }
            return NotifyKnownReplyDeadlineRecovery(command, known, current);
        }, CancellationToken.None);
    }

    // This is the Save command's original pre-Mail boundary. The complete
    // intended submission is protected and its profile writer retired before
    // the existing Mail route/Doc24 writer can be entered.
    private async Task<bool> PrepareReplyDeadlineSubmissionBeforeWriteAsync(ReplyWatchDeadlineDraft draft,
        MailReplyWatchAction action, Func<bool> ownsOffer)
    {
        FormRecoverySession<ReplyDeadlineUnfinishedInput>? prepared = null;
        FormRecoverySnapshot<ReplyDeadlineUnfinishedInput>? submittedSnapshot = null;
        StatusPresentationActorBinding? originalActor = null;
        var admitted = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!ownsOffer() || replyDeadlineRecoveryBusy ||
                replyDeadlineUnfinishedWorkService?.IsConfiguredForCurrentProfile != true ||
                !TryResolveReplyDeadline(draft, out var requested, out _)) return false;
            if (!ReplyDeadlineRecoveryTasksRetired()) return false;
            PruneRetiredReplyDeadlineRecoveryOwners();
            if (replyDeadlineRecoveryTasks.Count >= MaximumRetainedReplyDeadlineRecoveryOwners ||
                replyDeadlineRecoveryOperations.Count > MaximumRetainedReplyDeadlineRecoveryOwners - 6)
                return false;
            var described = DescribeReplyDeadlineDraft(draft,
                new(requested, false, false, false, false, false, null));
            prepared = new(this, described, replyDeadlineUnfinishedWorkService.Store);
            var submission = prepared.CaptureSubmission(action);
            prepared.RetainActionTask(submission, action.Full);
            ReplyDeadlineUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(
                prepared.Current.ImmutablePayload);
            if (!ownsOffer()) return false;
            if (replyDeadlineRecovery is { } previous)
            {
                previous.CloseInput();
            }
            replyDeadlineRecovery = prepared;
            replyDeadlineAcceptedDraft = draft;
            replyDeadlineAcceptedSession = prepared;
            action.DeadlineRecoverySession = prepared;
            action.DeadlineRecoverySubmission = submission;
            action.DeadlineSubmittedInput = described;
            submittedSnapshot = prepared.Current;
            originalActor = statusPresentationActor;
            action.DeadlineSubmittedSnapshot = submittedSnapshot;
            action.DeadlineRecoveryActor = originalActor;
            replyDeadlineOrdinaryCloseCapture = null;
            return true;
        }, CancellationToken.None);
        if (!admitted || prepared is null) return false;
        var verified = await KeepReplyDeadlineCheckpoint(prepared, ownsOffer, submittedAction: action);
        action.DeadlineSubmittedCheckpointVerified = verified &&
            submittedSnapshot is not null && ReferenceEquals(prepared.Current, submittedSnapshot) &&
            ReferenceEquals(action.DeadlineRecoveryActor, originalActor);
        return action.DeadlineSubmittedCheckpointVerified;
    }

    private bool OwnsReplyDeadlineOutcomeCheckpoint(MailReplyWatchAction action,
        FormRecoverySession<ReplyDeadlineUnfinishedInput> session,
        StatusPresentationActorBinding? actor) =>
        !disposed && !replyDeadlineRecoveryClosed &&
        ReferenceEquals(statusPresentationActor, actor) && actor is { IsCurrentActor: true } &&
        ReferenceEquals(replyDeadlineRecovery, session) &&
        ReferenceEquals(replyDeadlineSubmittedAction, action) &&
        ReferenceEquals(replyWatchDeadlineDraft, action.SubmittedDeadlineDraft) &&
        action.SubmittedDeadlineDraft?.EditIntent == replyWatchDeadlineEditIntent;

    // The Mail result is already a point fact when this method starts. Its
    // recovery update is a separate conditional profile operation; refusal or
    // cleanup debt cannot turn the known Mail result into a non-effect.
    private async Task<bool> RecordReplyDeadlineWriteOutcomeAsync(MailReplyWatchAction action,
        MailReplyWatchWriteResult result)
    {
        if (action.DeadlineRecoverySession is not { } session ||
            action.DeadlineRecoverySubmission is null ||
            action.DeadlineSubmittedInput is not { } submitted ||
            action.DeadlineSubmittedSnapshot is not { } snapshot) return false;
        // The returned Mail write belongs to the original action's lower child.
        // The captured Save action has a void Full task, so reporting this value
        // through FormRecoverySession.ObserveActionReturn would misidentify its
        // receiver. Keep the exact lower result on the Mail action and copy its
        // bounded point facts into the conditional document instead.
        if (!ReferenceEquals(session.Current, snapshot)) return false;
        var mutation = action.Mutation;
        var observed = new ReplyDeadlineSubmittedObservation(submitted.Submitted!.RequestedDeadlineAtUtc,
            mutation.BodyTask is not null, mutation.WriteReturned, result.Written,
            mutation.ReadbackReturned,
            mutation.RetirementFailure is not null ||
            mutation.ProfileSettlement.ActualWriter is not null &&
            !mutation.ProfileSettlement.ManagedWriterRetirementConfirmed, null);
        var copied = ReplyDeadlineUnfinishedWorkContract.CaptureInput(submitted with { Submitted = observed });
        var actor = action.DeadlineRecoveryActor;
        bool StillOriginalAction() => OwnsReplyDeadlineOutcomeCheckpoint(action, session, actor);
        var staged = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!StillOriginalAction() ||
                !ReferenceEquals(session.Current.ImmutablePayload.ImmutableRawInput, submitted)) return false;
            session.AcceptInput(copied);
            action.DeadlineSubmittedInput = copied;
            return StillOriginalAction();
        }, CancellationToken.None);
        return staged && await KeepReplyDeadlineCheckpoint(session, StillOriginalAction);
    }

    // A second conditional checkpoint records only returned native facts. The
    // first Mail-result checkpoint remains intact if this later stage is held.
    private async Task<bool> RecordReplyDeadlineNativeOutcomeAsync(MailReplyWatchAction action)
    {
        if (action.DeadlineRecoverySession is not { } session ||
            action.DeadlineSubmittedInput is not { Submitted: { KnownWritten: true } submitted } input)
            return false;
        var observation = action.DeadlineObservation;
        var returned = action.DeadlineReconciliation is { IsCompletedSuccessfully: true } task
            ? task.Result : null;
        var attempts = observation?.Attempts.Select(item => new ReplyDeadlineNativeAttemptFact(
            item.Identifier, item.Generation, item.ProbeReturned is not null,
            item.ProbeAcceptedForGeneration, item.NativeReturned is not null,
            item.NativeAcceptedForGeneration, item.CancelReturned,
            item.PostCancelProbeReturned is not null, item.ReceiptConfirmed)).ToArray() ?? [];
        var native = new ReplyDeadlineNativeOutcomeFact(action.DeadlineReconciliation is not null,
            returned is not null, returned?.Reconciled == true,
            returned?.WaitingCount, returned?.ScheduledCount, returned?.HeldCount,
            Array.AsReadOnly(attempts));
        var copied = ReplyDeadlineUnfinishedWorkContract.CaptureInput(input with
            { Submitted = submitted with { Native = native } });
        var actor = action.DeadlineRecoveryActor;
        bool StillOriginalAction() => OwnsReplyDeadlineOutcomeCheckpoint(action, session, actor);
        var staged = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!StillOriginalAction() ||
                !ReferenceEquals(session.Current.ImmutablePayload.ImmutableRawInput, input)) return false;
            session.AcceptInput(copied);
            action.DeadlineSubmittedInput = copied;
            return StillOriginalAction();
        }, CancellationToken.None);
        return staged && await KeepReplyDeadlineCheckpoint(session, StillOriginalAction);
    }

    [RelayCommand(CanExecute = nameof(CanCheckReplyDeadlineRecovery), FlowExceptionsToTaskScheduler = true)]
    private Task CheckReplyDeadlineRecovery() => !CanStartReplyDeadlineRecovery ? Task.CompletedTask :
        StartReplyDeadlineRecovery(ReplyDeadlineRecoveryKind.Check, async (session, current, command) =>
        {
            if (!await ReadReplyDeadlineCheckpoint(session, current, command)) return;
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!current()) return false;
                replyDeadlineRecoveryStatusKey = replyDeadlineReadFrame?.ActualKnownOutcome?.Observation?.Record.State ==
                    VersionedDocumentState.Active ? "found" : "empty";
                return NotifyKnownReplyDeadlineRecovery(command,
                    replyDeadlineReadFrame?.ActualKnownOutcome?.Observation, current);
            }, CancellationToken.None);
        });

    [RelayCommand(CanExecute = nameof(CanKeepReplyDeadlineRecovery), FlowExceptionsToTaskScheduler = true)]
    private Task KeepReplyDeadlineRecovery() => !CanStartReplyDeadlineRecovery ||
        !CanKeepReplyDeadlineRecovery ? Task.CompletedTask :
        StartReplyDeadlineRecovery(ReplyDeadlineRecoveryKind.Keep, async (session, current, command) =>
        { _ = await KeepReplyDeadlineCheckpoint(session, current, command); });

    [RelayCommand(CanExecute = nameof(CanResumeReplyDeadlineRecovery), FlowExceptionsToTaskScheduler = true)]
    private Task ResumeReplyDeadlineRecovery() => !CanStartReplyDeadlineRecovery ||
        !CanResumeReplyDeadlineRecovery ? Task.CompletedTask :
        StartReplyDeadlineRecovery(ReplyDeadlineRecoveryKind.Resume, async (session, current, command) =>
        {
            if (!await ReadReplyDeadlineCheckpoint(session, current, command)) return;
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!current() || replyDeadlineReadFrame?.ActualKnownOutcome?.Observation is not { } observed ||
                    observed.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload })
                    return false;
                var recovered = ReplyDeadlineUnfinishedWorkContract.Capture(payload).ImmutableRawInput;
                if (!session.Resume(replyDeadlineReadFrame)) return false;
                replyDeadlineRecoveredInput = recovered; // Inert: no selected watch or save admission.
                replyDeadlineBoundCheckpoint = observed;
                replyDeadlineBoundSnapshot = null; // Resume is inert, not a new verified Keep.
                replyDeadlineRecoveryStatusKey = "resumed";
                return NotifyReplyDeadlineRecovery(() => !disposed && ReferenceEquals(replyDeadlineRecoveredInput, recovered));
            }, CancellationToken.None);
        });

    [RelayCommand(CanExecute = nameof(CanDiscardReplyDeadlineRecovery), FlowExceptionsToTaskScheduler = true)]
    private Task DiscardReplyDeadlineRecovery() => !CanStartReplyDeadlineRecovery ||
        !CanDiscardReplyDeadlineRecovery ? Task.CompletedTask :
        StartReplyDeadlineRecovery(ReplyDeadlineRecoveryKind.Discard, async (session, current, command) =>
        {
            if (!await ReadReplyDeadlineCheckpoint(session, current, command)) return;
            FormRecoverySession<ReplyDeadlineUnfinishedInput>.Reservation<DocumentChangeOutcome<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>>? frame = null;
            var admitted = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!current() || !MatchesReplyDeadlineCheckpoint(replyDeadlineReadFrame?.ActualKnownOutcome?.Observation))
                    return false;
                frame = session.ReserveDiscard();
                return true;
            }, CancellationToken.None);
            if (!admitted || frame is null) return;
            var result = await RunReplyDeadlineRecoveryOperation(session, frame, command);
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!current() || result.Disposition != FormRecoveryCompletion.CurrentRetirement) return false;
                replyDeadlineBoundCheckpoint = null;
                replyDeadlineBoundSnapshot = null;
                replyDeadlineRecoveredInput = null;
                replyDeadlineRecoveryStatusKey = "discarded";
                return NotifyKnownReplyDeadlineRecovery(command,
                    frame.ActualKnownOutcome?.PublishedAndVerified, current);
            }, CancellationToken.None);
        });
}
