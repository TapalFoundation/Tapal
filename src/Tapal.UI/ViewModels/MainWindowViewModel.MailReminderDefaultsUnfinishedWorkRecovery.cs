// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;
using Innvt.Framework.Abstractions.Recovery;
using System.Globalization;
using Innvt.Framework.Abstractions.Persistence;
using CommunityToolkit.Mvvm.Input;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly MailReminderDefaultsUnfinishedWorkService? mailReminderDefaultsUnfinishedWorkService;
    private FormRecoverySession<MailReminderDefaultsUnfinishedInput>? mailReminderDefaultsRecovery;
    private bool mailReminderDefaultsRecoveryClosed, mailReminderDefaultsRecoveryBusy, mailReminderDefaultsRawDirty;
    private int mailReminderDefaultsRawIngressDepth;
    private long mailReminderDefaultsContextRevision, mailReminderDefaultsRequestOrdinal;
    private object? mailReminderDefaultsOrdinaryCloseCapture;
    private Exception? mailReminderDefaultsBookkeepingFailure;
    private object? mailReminderDefaultsFirstUnarchivedFact;
    private readonly Dictionary<MailReminderDefaultsRawField, OriginalMailReminderDefaultsRawIngress> mailReminderDefaultsRawRequests = new();
    private IReadOnlyList<MailReminderDefaultsRawIngress> mailReminderDefaultsHistoricalRawIngress = Array.Empty<MailReminderDefaultsRawIngress>();
    private readonly List<MailReminderDefaultsOriginalAction> mailReminderDefaultsOriginalActions = new();
    private readonly List<Task> mailReminderDefaultsOriginalTasks = new();
    private IReadOnlyList<MailReminderDefaultsActionObservation> mailReminderDefaultsHistoricalActions = Array.Empty<MailReminderDefaultsActionObservation>();
    private bool mailReminderDefaultsIncludePriorUnframedHistory = true;
    private MailReminderDefaultsConfigurationObservation mailReminderDefaultsOriginalConfiguration = new(MailReminderDefaultsConfigurationKind.Unobserved, null);
    private MailReminderDefaultsConfigurationObservation mailReminderDefaultsLatestConfiguration = new(MailReminderDefaultsConfigurationKind.Unobserved, null);

    private sealed class OriginalMailReminderDefaultsRawIngress(MailReminderDefaultsRawIngress description)
    {
        internal MailReminderDefaultsRawIngress Current = description;
        internal Exception? ActualCallbackFailure;
    }

    private MailReminderDefaultsRawInput CaptureMailReminderDefaultsRaw() =>
        new(reminderDelayDays, followUpDelayDays, followUpNote);

    private bool HasUnstoredMailReminderDefaultsRawRequest
    {
        get
        {
            var backing = CaptureMailReminderDefaultsRaw();
            return MailReminderDefaultsRawIngressDescriptions().Any(request => !request.FieldStored &&
                MailReminderDefaultsUnfinishedWorkContract.ApplyRequestedField(backing, request) != backing);
        }
    }

    private bool CanCreateMailRemindersFromCurrentDefaults() => CanChangeLocalMailReminders() &&
        !disposed && !Volatile.Read(ref startupShutdownRequested) && !mailReminderDefaultsRecoveryClosed &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        mailReminderDefaultsRawIngressDepth == 0 && !mailReminderDefaultsRecoveryBusy &&
        mailReminderDefaultsBookkeepingFailure is null && !HasUnstoredMailReminderDefaultsRawRequest;

    private IEnumerable<MailReminderDefaultsRawIngress> MailReminderDefaultsRawIngressDescriptions() =>
        mailReminderDefaultsHistoricalRawIngress.Where(item => !mailReminderDefaultsRawRequests.ContainsKey(item.Field))
            .Concat(mailReminderDefaultsRawRequests.Values.Select(item => item.Current))
            .OrderBy(item => item.HistoricalOrdinal);

    private MailReminderDefaultsUnfinishedInput CaptureMailReminderDefaultsUnfinishedInput() => new(
        1, SelectedSettingsSection, CaptureMailReminderDefaultsRaw(), mailReminderDraftIntentRevision,
        reminderDelayDaysAssignmentRevision, followUpDelayDaysAssignmentRevision, followUpNoteAssignmentRevision,
        Array.AsReadOnly(MailReminderDefaultsRawIngressDescriptions().ToArray()),
        mailReminderDefaultsOriginalConfiguration, mailReminderDefaultsLatestConfiguration,
        Array.AsReadOnly(mailReminderDefaultsHistoricalActions.Concat(mailReminderDefaultsOriginalActions
            .Where(original => original.Session is null && mailReminderDefaultsIncludePriorUnframedHistory ||
                original.Session is not null && ReferenceEquals(original.Session, mailReminderDefaultsRecovery))
            .Select(original => original.Describe())).ToArray()));

    private void AcceptMailReminderDefaultsUnfinishedInput()
    {
        var input = MailReminderDefaultsUnfinishedWorkContract.CaptureInput(CaptureMailReminderDefaultsUnfinishedInput());
        if (mailReminderDefaultsRecovery is null)
            mailReminderDefaultsRecovery = new(this, input, mailReminderDefaultsUnfinishedWorkService?.Store);
        else mailReminderDefaultsRecovery.AcceptInput(input);
    }

    private bool TrySetTrackedMailReminderDefaultsRawField(
        ref string field, string value, string name, ref long assignmentRevision,
        Func<long> readAssignmentRevision, long originalDraftIntent, bool acceptRaw,
        Func<bool>? originalContinuation = null)
    {
        bool OwnsOriginal() => !disposed && !mailReminderDefaultsRecoveryClosed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            Volatile.Read(ref mailReminderDraftIntentRevision) == originalDraftIntent &&
            originalContinuation?.Invoke() != false;
        if (!acceptRaw)
            return TrySetMailRefreshField(ref field, value, name, ref assignmentRevision, readAssignmentRevision, OwnsOriginal);
        if (disposed || mailReminderDefaultsRecoveryClosed) return false;
        mailReminderDefaultsRawIngressDepth = checked(mailReminderDefaultsRawIngressDepth + 1);
        OriginalMailReminderDefaultsRawIngress? original = null;
        Exception? failure = null;
        try
        {
            mailReminderDefaultsContextRevision = checked(mailReminderDefaultsContextRevision + 1);
            mailReminderDefaultsOrdinaryCloseCapture = null;
            var rawField = name switch
            {
                nameof(ReminderDelayDays) => MailReminderDefaultsRawField.SnoozeDelayDays,
                nameof(FollowUpDelayDays) => MailReminderDefaultsRawField.FollowUpDelayDays,
                nameof(FollowUpNote) => MailReminderDefaultsRawField.FollowUpNote,
                _ => throw new InvalidOperationException("The original reminder field has no raw ingress projection.")
            };
            var before = CaptureMailReminderDefaultsRaw();
            var ordinal = checked(mailReminderDefaultsRequestOrdinal + 1);
            original = new(new(ordinal, rawField, value, before, before, false, false, false));
            RetainMailReminderDefaultsRecoveryFact(original);
            mailReminderDefaultsRawRequests[rawField] = original;
            mailReminderDefaultsRequestOrdinal = ordinal;
            if (!mailReminderDefaultsRawDirty)
                mailReminderDefaultsOriginalConfiguration = mailReminderDefaultsLatestConfiguration with { };
            mailReminderDefaultsRawDirty = true;
            AcceptMailReminderDefaultsUnfinishedInput(); // BEFORE equality, property callbacks or store.
            if (CanPresentMailReminderDefaultsRecovery) _ = NotifyMailReminderDefaultsRecovery();
            var actualOriginal = original;
            return TrySetMailRefreshField(ref field, value, name, ref assignmentRevision, readAssignmentRevision,
                OwnsOriginal, current =>
                {
                    actualOriginal.Current = actualOriginal.Current with
                    {
                        BackingAfter = CaptureMailReminderDefaultsRaw(), FieldStored = true
                    };
                    if (current() && mailReminderDefaultsRawRequests.TryGetValue(rawField, out var latest) &&
                        ReferenceEquals(latest, actualOriginal)) AcceptMailReminderDefaultsUnfinishedInput();
                });
        }
        catch (Exception error)
        {
            failure = error;
            if (original is not null) original.ActualCallbackFailure ??= error;
            throw;
        }
        finally
        {
            try
            {
                if (original is not null)
                {
                    original.Current = original.Current with
                    {
                        BackingAfter = CaptureMailReminderDefaultsRaw(),
                        ReturnObserved = failure is null, FailedUnknown = failure is not null
                    };
                    if (!mailReminderDefaultsRecoveryClosed &&
                        mailReminderDefaultsRawRequests.TryGetValue(original.Current.Field, out var latest) &&
                        ReferenceEquals(latest, original)) AcceptMailReminderDefaultsUnfinishedInput();
                }
            }
            catch (Exception reporting)
            {
                mailReminderDefaultsBookkeepingFailure ??= reporting;
                if (failure is null) throw;
            }
            finally { mailReminderDefaultsRawIngressDepth--; }
            try { if (CanPresentMailReminderDefaultsRecovery) _ = NotifyMailReminderDefaultsRecovery(); }
            catch (Exception reporting)
            {
                mailReminderDefaultsBookkeepingFailure ??= reporting;
                if (failure is null) throw;
            }
        }
    }
}

public sealed partial class MainWindowViewModel
{
    private long mailReminderDefaultsActionOrdinal;

    private bool CanSaveMailReminderDefaultsDraft =>
        CanEnterMailReminderDefaultsOriginalAction && CanChangeLocalMailReminders();

    private bool CanEnterMailReminderDefaultsOriginalAction => !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !mailReminderDefaultsRecoveryClosed &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        !mailReminderDefaultsRecoveryBusy && !HasPendingMailReminderDefaultsOwners &&
        !HasUnstoredMailReminderDefaultsRawRequest;

    private Task TrackMailReminderDefaultsOriginalAction(MailReminderDefaultsActionKind kind,
        Func<MailReminderDefaultsOriginalAction, Task> originalBody)
    {
        if (!CanEnterMailReminderDefaultsOriginalAction ||
            kind != MailReminderDefaultsActionKind.Load && !CanChangeLocalMailReminders()) return Task.CompletedTask;
        var originalIntent = kind == MailReminderDefaultsActionKind.Load
            ? Volatile.Read(ref mailReminderDraftIntentRevision)
            : Interlocked.Increment(ref mailReminderDraftIntentRevision);
        mailReminderDefaultsContextRevision = checked(mailReminderDefaultsContextRevision + 1);
        mailReminderDefaultsOrdinaryCloseCapture = null;
        if (!mailReminderDefaultsRawDirty && kind != MailReminderDefaultsActionKind.Load)
            mailReminderDefaultsOriginalConfiguration = mailReminderDefaultsLatestConfiguration with { };
        var requested = CaptureMailReminderDefaultsRaw();
        var ordinal = checked(mailReminderDefaultsActionOrdinal + 1);
        var input = MailReminderDefaultsUnfinishedWorkContract.CaptureInput(CaptureMailReminderDefaultsUnfinishedInput());
        var framed = kind != MailReminderDefaultsActionKind.Load || mailReminderDefaultsRawDirty;
        var prospectiveInput = input;
        if (framed)
        {
            var prospective = input with
            {
                Actions = Array.AsReadOnly(input.Actions.Append(new MailReminderDefaultsActionObservation(
                    ordinal, kind, requested, null, null, false, false, false,
                    false, null, false, false, false, false, false, false, null, false, false)).ToArray())
            };
            prospectiveInput = prospective;
            var snapshot = mailReminderDefaultsRecovery?.Current;
            var inputVersion = snapshot is null ? 1 : checked(snapshot.InputVersion + 1);
            var submissionVersion = snapshot is null ? 1 : checked(snapshot.SubmissionVersion + 1);
            // Common action ordinals belong to this genuine current session;
            // imported historical ordinals are never adopted as live counters.
            var currentFramedActions = mailReminderDefaultsOriginalActions.Count(original =>
                ReferenceEquals(original.Session, mailReminderDefaultsRecovery) && original.Frame is not null);
            var sharedOrdinal = checked((long)currentFramedActions + 1);
            var submissions = (snapshot?.ImmutablePayload.Submissions ?? Array.Empty<FormSubmittedInput<MailReminderDefaultsUnfinishedInput>>())
                .Append(new FormSubmittedInput<MailReminderDefaultsUnfinishedInput>(prospective,
                    inputVersion, sharedOrdinal, FormSubmissionDescription.Unknown)).ToArray();
            MailReminderDefaultsUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(
                new(prospective, inputVersion, submissionVersion, Array.AsReadOnly(submissions)));
        }
        // All complete prospective capture/encoding/budget/counter work above
        // precedes the original receiver, shared frame and producer admission.
        var original = new MailReminderDefaultsOriginalAction(ordinal, kind, requested, originalIntent,
            mailReminderDefaultsContextRevision, reminderDelayDaysAssignmentRevision,
            followUpDelayDaysAssignmentRevision, followUpNoteAssignmentRevision,
            Interlocked.Read(ref forwardStatusAssignmentVersion),
            Volatile.Read(ref selectedMessageReminderStatusIntentRevision), SelectedMessage);
        mailReminderDefaultsFirstUnarchivedFact ??= original;
        try
        {
            mailReminderDefaultsOriginalActions.Add(original);
            if (ReferenceEquals(mailReminderDefaultsFirstUnarchivedFact, original)) mailReminderDefaultsFirstUnarchivedFact = null;
            mailReminderDefaultsActionOrdinal = ordinal;
            if (framed)
            {
                if (mailReminderDefaultsRecovery is null)
                    mailReminderDefaultsRecovery = new(this, prospectiveInput, mailReminderDefaultsUnfinishedWorkService?.Store);
                else mailReminderDefaultsRecovery.AcceptInput(prospectiveInput);
                original.Session = mailReminderDefaultsRecovery;
                original.Frame = original.Session.CaptureSubmission(original);
                mailReminderDefaultsRawDirty = true;
            }
        }
        catch (Exception error)
        {
            original.BookkeepingFailure ??= error;
            mailReminderDefaultsBookkeepingFailure ??= error;
            throw;
        }
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        try
        {
            original.ActualFullTask = actual;
            original.RetainBeforeContinuation(actual);
            mailReminderDefaultsOriginalTasks.Add(actual);
            if (original.Frame is not null) original.Session!.RetainActionTask(original.Frame, actual);
            ObserveMailReminderDefaultsCompletion(actual);
        }
        catch (Exception error)
        {
            original.RecordFailure(error, fullTail: true);
            mailReminderDefaultsBookkeepingFailure ??= error;
            start.TrySetException(error);
            throw;
        }
        start.TrySetResult(true);
        return actual;

        async Task RunAsync()
        {
            Exception? first = null;
            try
            {
                await start.Task;
                var (entered, bodyTask) = await TryInvokeOnCurrentOrHeadlessActorAsync<Task?>(() =>
                {
                    if (!OwnsMailReminderDefaultsOriginalEntry(original))
                    {
                        original.RefusedBeforeProducer = true;
                        if (original.Frame is not null)
                            original.Session!.ObserveActionReturn(original.Frame, null);
                        original.FullReturnObserved = true;
                        return null;
                    }
                    original.BodyEntered = true;
                    original.BodyBackingRaw = CaptureMailReminderDefaultsRaw();
                    var invoked = originalBody(original);
                    original.RetainBeforeContinuation(invoked);
                    return invoked;
                });
                if (!entered)
                {
                    original.RefusedBeforeProducer = true;
                    if (original.Frame is not null)
                        original.Session!.ObserveActionReturn(original.Frame, null);
                    original.FullReturnObserved = true;
                    return;
                }
                if (bodyTask is null) return;
                await bodyTask;
                _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
                {
                    original.FullReturnObserved = true;
                    if (original.Frame is not null && !original.Frame.OriginalReturnObserved)
                        original.Session!.ObserveActionReturn(original.Frame, null);
                    return true;
                });
            }
            catch (Exception error)
            {
                first = error;
                original.RecordFailure(error, fullTail: true);
                if (original.Frame is not null)
                    try { original.Session!.RecordActionFailure(original.Frame, original, error); }
                    catch (Exception reporting) { original.BookkeepingFailure ??= reporting; mailReminderDefaultsBookkeepingFailure ??= reporting; }
                throw;
            }
            finally
            {
                if (!mailReminderDefaultsRecoveryClosed && original.Frame is not null &&
                    ReferenceEquals(original.Session, mailReminderDefaultsRecovery))
                    try { AcceptMailReminderDefaultsUnfinishedInput(); }
                    catch (Exception reporting)
                    {
                        original.BookkeepingFailure ??= reporting;
                        mailReminderDefaultsBookkeepingFailure ??= reporting;
                        try { original.Session!.RecordActionFailure(original.Frame, original, reporting); }
                        catch (Exception secondary) { original.BookkeepingFailure ??= secondary; }
                        if (first is null) throw;
                    }
            }
        }
    }

    private bool OwnsMailReminderDefaultsOriginalEntry(MailReminderDefaultsOriginalAction original) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) && !mailReminderDefaultsRecoveryClosed &&
        mailReminderDefaultsRawIngressDepth == 0 && !mailReminderDefaultsRecoveryBusy &&
        mailReminderDefaultsBookkeepingFailure is null &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        original.OriginalRawIntent == Volatile.Read(ref mailReminderDraftIntentRevision) &&
        original.OriginalContext == mailReminderDefaultsContextRevision &&
        original.SnoozeAssignment == Volatile.Read(ref reminderDelayDaysAssignmentRevision) &&
        original.FollowUpAssignment == Volatile.Read(ref followUpDelayDaysAssignmentRevision) &&
        original.NoteAssignment == Volatile.Read(ref followUpNoteAssignmentRevision);
}

public sealed partial class MainWindowViewModel
{
    private long mailReminderDefaultsStatusRevision;

    private bool OwnsMailReminderDefaultsOriginalContext(MailReminderDefaultsOriginalAction original) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) && !mailReminderDefaultsRecoveryClosed &&
        !mailReminderDefaultsRecoveryBusy && mailReminderDefaultsRawIngressDepth == 0 &&
        mailReminderDefaultsBookkeepingFailure is null &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        original.OriginalRawIntent == Volatile.Read(ref mailReminderDraftIntentRevision) &&
        original.OriginalContext == mailReminderDefaultsContextRevision;

    private bool OwnsMailReminderDefaultsOriginalPresentation(MailReminderDefaultsOriginalAction original) =>
        OwnsMailReminderDefaultsOriginalContext(original) &&
        original.LastOwnedForwardStatusVersion == Interlocked.Read(ref forwardStatusAssignmentVersion);

    private bool TrySetMailReminderDefaultsStatus(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref mailReminderDefaultsStatus, value, nameof(MailReminderDefaultsStatus),
            ref mailReminderDefaultsStatusRevision,
            () => Volatile.Read(ref mailReminderDefaultsStatusRevision), owns,
            current => _ = NotifyMailSettingsSummariesChanged(current));

    private bool PublishMailReminderDefaultsHeadline(
        MailReminderDefaultsOriginalAction original, string headline)
    {
        if (!OwnsMailReminderDefaultsOriginalPresentation(original)) return false;
        var proposed = unchecked(original.LastOwnedForwardStatusVersion + 1);
        if (!SetStatusText(headline, assignment => assignment == proposed &&
                OwnsMailReminderDefaultsOriginalContext(original))) return false;
        original.LastOwnedForwardStatusVersion = proposed;
        return OwnsMailReminderDefaultsOriginalPresentation(original);
    }

    private bool PublishMailReminderDefaultsResult(
        MailReminderDefaultsOriginalAction original, MailReminderPreferences preferences, bool reset)
    {
        bool Current() => OwnsMailReminderDefaultsOriginalPresentation(original);
        var summary = BuildMailReminderDefaultsStatus(preferences);
        var headline = reset ? "Reminder defaults reset" : "Reminder defaults saved";
        return Current() && TrySetMailReminderDefaultsStatus(summary, Current) &&
            PublishMailReminderDefaultsHeadline(original, headline) &&
            AddAuditOwned("User", headline, summary, Current) && NotifySettingsOverviewChanged(Current);
    }

    private void PublishMailReminderDefaultsHeld(
        MailReminderDefaultsOriginalAction original, Exception error)
    {
        bool Current() => OwnsMailReminderDefaultsOriginalPresentation(original);
        if (!Current() || !TrySetMailReminderDefaultsStatus(
                "Private reminder defaults are held until secure storage is restored. The original file was left unchanged.",
                Current) || !PublishMailReminderDefaultsHeadline(original, "Reminder defaults need secure storage")) return;
        if (!AddAuditOwned("TAPAL", "Reminder defaults held", error.GetType().Name, Current)) return;
        _ = NotifySettingsOverviewChanged(Current);
    }

    // The unchanged validator supplies parsing/range policy. Its proposed
    // optional failure publisher preserves existing message-action callers.
    private bool PublishMailReminderDefaultsInvalidDelay(
        MailReminderDefaultsOriginalAction original, string detail)
    {
        bool Current() => OwnsMailReminderDefaultsOriginalPresentation(original);
        if (!Current()) return false;
        bool OwnsOriginalMessage() => Current() && ReferenceEquals(original.OriginalSelectedMessage, SelectedMessage);
        if (OwnsOriginalMessage() && Volatile.Read(ref selectedMessageReminderStatusIntentRevision) == original.OriginalSelectedStatusIntent &&
            !SetSelectedMessageReminderStatusCore(detail, null, OwnsOriginalMessage, original.OriginalSelectedStatusIntent)) return false;
        return TrySetMailReminderDefaultsStatus(detail, Current) &&
            PublishMailReminderDefaultsHeadline(original, "Reminder delay is invalid");
    }

    private void CaptureMailReminderDefaultsActualPreferences(
        MailReminderDefaultsOriginalAction original, MailReminderPreferences preferences)
    {
        original.ActualReturnedPreferences = preferences;
        original.DomainReturnObserved = true;
        original.RetainBeforeContinuation(preferences);
        var described = MailReminderPreferenceService.CaptureReturnedPreferences(preferences);
        mailReminderDefaultsLatestConfiguration = new(MailReminderDefaultsConfigurationKind.PreferencesReturned, described);
        if (!mailReminderDefaultsRawDirty && original.Kind == MailReminderDefaultsActionKind.Load)
            mailReminderDefaultsOriginalConfiguration = mailReminderDefaultsLatestConfiguration with { };
    }

    private bool ApplyMailReminderDefaultsReturnedPreferences(
        MailReminderDefaultsOriginalAction original, MailReminderPreferences preferences)
    {
        if (!OwnsMailReminderDefaultsOriginalContext(original)) return false;
        if (!TrySetTrackedMailReminderDefaultsRawField(ref reminderDelayDays,
                preferences.SnoozeDelayDays.ToString(CultureInfo.InvariantCulture),
                nameof(ReminderDelayDays), ref reminderDelayDaysAssignmentRevision,
                () => Volatile.Read(ref reminderDelayDaysAssignmentRevision), original.OriginalRawIntent, acceptRaw: false,
                originalContinuation: () => OwnsMailReminderDefaultsOriginalContext(original))) return false;
        if (!OwnsMailReminderDefaultsOriginalContext(original)) return false;
        if (!TrySetTrackedMailReminderDefaultsRawField(ref followUpDelayDays,
                preferences.FollowUpDelayDays.ToString(CultureInfo.InvariantCulture),
                nameof(FollowUpDelayDays), ref followUpDelayDaysAssignmentRevision,
                () => Volatile.Read(ref followUpDelayDaysAssignmentRevision), original.OriginalRawIntent, acceptRaw: false,
                originalContinuation: () => OwnsMailReminderDefaultsOriginalContext(original))) return false;
        return OwnsMailReminderDefaultsOriginalContext(original) &&
            TrySetTrackedMailReminderDefaultsRawField(ref followUpNote, preferences.FollowUpNote,
                nameof(FollowUpNote), ref followUpNoteAssignmentRevision,
                () => Volatile.Read(ref followUpNoteAssignmentRevision), original.OriginalRawIntent, acceptRaw: false,
                originalContinuation: () => OwnsMailReminderDefaultsOriginalContext(original)) &&
            OwnsMailReminderDefaultsOriginalContext(original);
    }

    private async Task SaveMailReminderDefaultsOriginalBodyAsync(MailReminderDefaultsOriginalAction original)
    {
        var raw = original.RequestedRaw;
        if (!TryReadReminderDelay(raw.SnoozeDelayDays!, "snooze", out var snooze,
                publishFailure: detail => PublishMailReminderDefaultsInvalidDelay(original, detail)) ||
            !TryReadReminderDelay(raw.FollowUpDelayDays!, "follow-up", out var followUp,
                publishFailure: detail => PublishMailReminderDefaultsInvalidDelay(original, detail)))
        {
            original.RefusedBeforeProducer = true;
            return;
        }
        original.ParsedSave = new(snooze, followUp, raw.FollowUpNote);
        if (!OwnsMailReminderDefaultsOriginalEntry(original) || !CanChangeLocalMailReminders())
        {
            original.RefusedBeforeProducer = true;
            return;
        }
        var settlement = original.RetainLowerSettlement();
        MailReminderPreferences returned;
        try
        {
            original.ProducerInvocationEntered = true;
            var lower = mailReminderPreferenceService.SaveAsync(snooze, followUp, raw.FollowUpNote!,
                CancellationToken.None, settlement);
            original.ActualLowerTask = lower;
            original.RetainBeforeContinuation(lower);
            returned = await lower;
        }
        catch (Exception error) when (IsPrivateDocumentFailure(error))
        {
            _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
            {
                RecordMailReminderDefaultsHandledLowerFailure(original, error);
                PublishMailReminderDefaultsHeld(original, error);
                return true;
            });
            return;
        }
        _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
        {
            CaptureMailReminderDefaultsActualPreferences(original, returned);
            if (ApplyMailReminderDefaultsReturnedPreferences(original, returned))
                _ = PublishMailReminderDefaultsResult(original, returned, reset: false);
            return true;
        });
    }

    private async Task ResetMailReminderDefaultsOriginalBodyAsync(MailReminderDefaultsOriginalAction original)
    {
        if (!OwnsMailReminderDefaultsOriginalEntry(original) || !CanChangeLocalMailReminders())
        {
            original.RefusedBeforeProducer = true;
            return;
        }
        var reset = original.RetainResetObservation();
        MailReminderPreferences returned;
        try
        {
            original.ProducerInvocationEntered = true;
            var lower = mailReminderPreferenceService.ResetAsync(CancellationToken.None, reset);
            original.ActualLowerTask = lower;
            original.RetainBeforeContinuation(lower);
            returned = await lower;
        }
        catch (Exception error) when (IsPrivateDocumentFailure(error))
        {
            _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
            {
                RecordMailReminderDefaultsHandledLowerFailure(original, error);
                PublishMailReminderDefaultsHeld(original, error);
                return true;
            });
            return;
        }
        _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
        {
            CaptureMailReminderDefaultsActualPreferences(original, returned);
            if (ApplyMailReminderDefaultsReturnedPreferences(original, returned))
                _ = PublishMailReminderDefaultsResult(original, returned, reset: true);
            return true;
        });
    }

    private async Task LoadMailReminderDefaultsOriginalBodyAsync(
        MailReminderDefaultsOriginalAction original, CancellationToken cancellationToken)
    {
        var settlement = original.RetainLowerSettlement();
        MailReminderPreferences returned;
        try
        {
            original.ProducerInvocationEntered = true;
            var lower = mailReminderPreferenceService.LoadAsync(cancellationToken, settlement);
            original.ActualLowerTask = lower;
            original.RetainBeforeContinuation(lower);
            returned = await lower;
        }
        catch (Exception error) when (IsPrivateDocumentFailure(error))
        {
            _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
            {
                RecordMailReminderDefaultsHandledLowerFailure(original, error);
                var fallback = MailReminderPreferenceService.Defaults();
                original.RetainBeforeContinuation(fallback);
                mailReminderDefaultsLatestConfiguration = new(MailReminderDefaultsConfigurationKind.SyntheticFallback, fallback);
                if (original.OriginalRawIntent == 0 && !mailReminderDefaultsRawDirty)
                    _ = ApplyMailReminderDefaultsReturnedPreferences(original, fallback);
                PublishMailReminderDefaultsHeld(original, error);
                return true;
            });
            return;
        }
        _ = await TryInvokeOnCurrentOrHeadlessActorAsync(() =>
        {
            CaptureMailReminderDefaultsActualPreferences(original, returned);
            // Keep the completed original startup rule: a read cannot overwrite an
            // edit or explicit Save/Reset even when the read started after it.
            if (original.OriginalRawIntent == 0 && !mailReminderDefaultsRawDirty &&
                !ApplyMailReminderDefaultsReturnedPreferences(original, returned)) return true;
            bool Current() => OwnsMailReminderDefaultsOriginalPresentation(original);
            if (!Current() || !TrySetMailReminderDefaultsStatus(BuildMailReminderDefaultsStatus(returned), Current)) return true;
            _ = NotifySettingsOverviewChanged(Current);
            return true;
        });
    }

    private void RecordMailReminderDefaultsHandledLowerFailure(
        MailReminderDefaultsOriginalAction original, Exception error)
    {
        original.RecordFailure(error, fullTail: false);
        mailReminderDefaultsLatestConfiguration = new(MailReminderDefaultsConfigurationKind.HeldForReview, null);
        if (original.Frame is null) return;
        try { original.Session!.RecordActionFailure(original.Frame, (object?)original.ActualLowerTask ?? original, error); }
        catch (Exception reporting)
        {
            original.BookkeepingFailure ??= reporting;
            mailReminderDefaultsBookkeepingFailure ??= reporting;
            throw;
        }
    }
}

public sealed partial class MainWindowViewModel
{
    private readonly List<FormRecoverySession<MailReminderDefaultsUnfinishedInput>> mailReminderDefaultsRetiredSessions = new();
    private readonly List<object> mailReminderDefaultsRecoveryOriginalFacts = new();
    private readonly List<OriginalMailReminderDefaultsRecoveryOperation> mailReminderDefaultsRecoveryOperations = new();
    private Task? mailReminderDefaultsFullRecoveryTask;
    private FormRecoverySession<MailReminderDefaultsUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>>>? mailReminderDefaultsReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>>? mailReminderDefaultsBoundCheckpoint;

    private sealed class OriginalMailReminderDefaultsRecoveryOperation(object originalFrame, object originalOperation)
    {
        internal readonly object Frame = originalFrame, Operation = originalOperation;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task? ActualFullTask;
        internal Exception? FirstFailure, ReportingFailure;
    }

    private bool CanPresentMailReminderDefaultsRecovery => !disposed && !mailReminderDefaultsRecoveryClosed &&
        !Volatile.Read(ref startupShutdownRequested) &&
        (statusPresentationActor is null || statusPresentationActor is { IsCurrentActor: true, IsHeadless: false });

    private bool HasPendingMailReminderDefaultsOwners => mailReminderDefaultsRawIngressDepth != 0 ||
        mailReminderDefaultsBookkeepingFailure is not null ||
        mailReminderDefaultsOriginalTasks.Any(task => !task.IsCompleted) ||
        mailReminderDefaultsFullRecoveryTask is { IsCompleted: false } ||
        mailReminderDefaultsOriginalActions.Any(action =>
            action.ActualLowerTask is { IsCompleted: false } ||
            action.OriginalDomainSettlement is { ActualWriter: not null, ManagedWriterRetirementConfirmed: false } ||
            action.OriginalReset?.Outer is { ActualWriter: not null, ManagedWriterRetirementConfirmed: false } ||
            action.OriginalReset?.NestedSave is { ActualWriter: not null, ManagedWriterRetirementConfirmed: false } ||
            action.OriginalReset?.ActualNestedSaveTask is { IsCompleted: false } || action.BookkeepingFailure is not null) ||
        mailReminderDefaultsRecoveryOperations.Any(owner => owner.ActualFullTask is { IsCompleted: false } ||
            !owner.Settlement.ManagedWriterRetirementConfirmed || owner.ReportingFailure is not null) ||
        mailReminderDefaultsDiscardReads.Any(owner => owner.ActualFullTask is { IsCompleted: false } ||
            !(owner.Settlement.ManagedWriterRetirementConfirmed || owner.Settlement.KnownOrdinaryUnbound));

    private bool CanKeepMailReminderDefaultsDraft => CanPresentMailReminderDefaultsRecovery &&
        !mailReminderDefaultsRecoveryBusy && !HasPendingMailReminderDefaultsOwners && mailReminderDefaultsRawDirty &&
        mailReminderDefaultsUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;

    private bool CanResumeMailReminderDefaultsDraft => CanPresentMailReminderDefaultsRecovery &&
        !mailReminderDefaultsRecoveryBusy && !HasPendingMailReminderDefaultsOwners && !mailReminderDefaultsRawDirty &&
        mailReminderDefaultsUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;

    private bool CanDiscardMailReminderDefaultsDraft => CanKeepMailReminderDefaultsDraft &&
        mailReminderDefaultsHistoricalActions.All(action => action.FullReturnObserved && !action.FailedUnknown &&
            (!action.OuterManagedRetirementRequired || action.OuterManagedRetirementObserved) &&
            (!action.NestedManagedRetirementRequired || action.NestedManagedRetirementObserved)) &&
        mailReminderDefaultsOriginalActions.All(action => action.FullReturnObserved && action.BodyFailure is null &&
            action.FullTailFailure is null && action.BookkeepingFailure is null &&
            (action.OriginalDomainSettlement is null || action.OriginalDomainSettlement.ManagedWriterRetirementConfirmed || action.OriginalDomainSettlement.KnownOrdinaryUnbound) &&
            (action.OriginalReset is null || action.OriginalReset.ManagedWriterRetirementConfirmed ||
                action.OriginalReset.Outer.KnownOrdinaryUnbound && action.OriginalReset.NestedSave.KnownOrdinaryUnbound && action.OriginalReset.ActualNestedSaveTask is { IsCompleted: true }));

    private void RetainMailReminderDefaultsRecoveryFact(object actual)
    {
        mailReminderDefaultsFirstUnarchivedFact ??= actual;
        try
        {
            mailReminderDefaultsRecoveryOriginalFacts.Add(actual);
            if (ReferenceEquals(mailReminderDefaultsFirstUnarchivedFact, actual)) mailReminderDefaultsFirstUnarchivedFact = null;
        }
        catch (Exception error) { mailReminderDefaultsBookkeepingFailure ??= error; throw; }
    }

    private Task StartMailReminderDefaultsRecovery(
        Func<FormRecoverySession<MailReminderDefaultsUnfinishedInput>, Func<bool>, Task> body)
    {
        if (!CanPresentMailReminderDefaultsRecovery || mailReminderDefaultsRecoveryBusy || HasPendingMailReminderDefaultsOwners)
            return Task.CompletedTask;
        if (mailReminderDefaultsRecovery is null) AcceptMailReminderDefaultsUnfinishedInput();
        var session = mailReminderDefaultsRecovery!;
        var snapshot = session.Current;
        var context = mailReminderDefaultsContextRevision;
        var intent = Volatile.Read(ref mailReminderDraftIntentRevision);
        mailReminderDefaultsRecoveryBusy = true;
        mailReminderDefaultsOrdinaryCloseCapture = null;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        mailReminderDefaultsFullRecoveryTask = actual;
        try
        {
            RetainMailReminderDefaultsRecoveryFact(actual);
            ObserveMailReminderDefaultsCompletion(actual);
            if (CanPresentMailReminderDefaultsRecovery) _ = NotifyMailReminderDefaultsRecovery();
        }
        catch (Exception error) { start.TrySetException(error); throw; }
        start.TrySetResult(true);
        return actual;

        async Task RunAsync()
        {
            try
            {
                await start.Task;
                await InvokeBackgroundOwnedUiTaskAsync(async () =>
                {
                    bool Current() => CanPresentMailReminderDefaultsRecovery &&
                        mailReminderDefaultsRawIngressDepth == 0 &&
                        context == mailReminderDefaultsContextRevision && intent == Volatile.Read(ref mailReminderDraftIntentRevision) &&
                        ReferenceEquals(session, mailReminderDefaultsRecovery) && ReferenceEquals(snapshot, session.Current);
                    if (Current()) await body(session, Current);
                });
            }
            catch (Exception error) { mailReminderDefaultsBookkeepingFailure ??= error; throw; }
            finally { mailReminderDefaultsRecoveryBusy = false; mailReminderDefaultsOrdinaryCloseCapture = null; }
        }
    }

    private async Task<FormRecoverySession<MailReminderDefaultsUnfinishedInput>.Completion<TResult>> RunMailReminderDefaultsRecoveryOperation<TResult>(
        FormRecoverySession<MailReminderDefaultsUnfinishedInput> session,
        FormRecoverySession<MailReminderDefaultsUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        RetainMailReminderDefaultsRecoveryFact(frame);
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        var owner = new OriginalMailReminderDefaultsRecoveryOperation(frame, operation);
        RetainMailReminderDefaultsRecoveryFact(owner);
        mailReminderDefaultsRecoveryOperations.Add(owner);
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                mailReminderDefaultsUnfinishedWorkService, operation, owner.Settlement);
            owner.ActualFullTask = actual;
            RetainMailReminderDefaultsRecoveryFact(actual);
            await actual;
            if (owner.Settlement.ActualOriginalOperationTask is not Task<TResult> actualStart)
                throw new InvalidOperationException("The original reminder recovery Start Task is missing.");
            session.RetainStartTask(frame, actualStart);
            if (!owner.Settlement.ManagedWriterRetirementConfirmed)
                throw new InvalidOperationException("The original reminder recovery writer retirement remains unconfirmed.");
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
            catch (Exception reporting) { owner.ReportingFailure ??= reporting; mailReminderDefaultsBookkeepingFailure ??= reporting; }
            throw;
        }
    }

    private async Task<bool> ReadMailReminderDefaultsCheckpoint(
        FormRecoverySession<MailReminderDefaultsUnfinishedInput> session, Func<bool> current)
    {
        mailReminderDefaultsReadFrame = session.ReserveRead();
        RetainMailReminderDefaultsRecoveryFact(mailReminderDefaultsReadFrame);
        var result = await RunMailReminderDefaultsRecoveryOperation(session, mailReminderDefaultsReadFrame);
        return current() && result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }

    private bool MatchesMailReminderDefaultsBoundCheckpoint(
        IObservedDocumentState<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>>? observed) =>
        observed is not null && mailReminderDefaultsBoundCheckpoint is { } bound &&
        ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) &&
        ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
        observed.Record.State == bound.Record.State && observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
        observed.Record.Revision == bound.Record.Revision && observed.Record.ImmutablePayload is { } payload &&
        bound.Record.ImmutablePayload is { } original &&
        MailReminderDefaultsUnfinishedWorkDocumentCodec.EquivalentPayload(payload, original);

    private async Task KeepMailReminderDefaultsCheckpoint(
        FormRecoverySession<MailReminderDefaultsUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadMailReminderDefaultsCheckpoint(session, current) || !current()) return;
        if (mailReminderDefaultsBoundCheckpoint is not null &&
            !MatchesMailReminderDefaultsBoundCheckpoint(mailReminderDefaultsReadFrame?.ActualKnownOutcome?.Observation)) return;
        var active = mailReminderDefaultsReadFrame?.ActualKnownOutcome?.Observation?.Record;
        if (mailReminderDefaultsBoundCheckpoint is null && active?.State == VersionedDocumentState.Active) return;
        var identity = mailReminderDefaultsBoundCheckpoint?.Record.RecordIdentity ?? Guid.NewGuid().ToString("N");
        var frame = session.ReserveKeep(identity);
        RetainMailReminderDefaultsRecoveryFact(frame);
        var result = await RunMailReminderDefaultsRecoveryOperation(session, frame);
        if (!current() || result.Disposition != FormRecoveryCompletion.CurrentCheckpoint || !session.HasCurrentCheckpoint) return;
        mailReminderDefaultsBoundCheckpoint = frame.ActualKnownOutcome?.PublishedAndVerified;
        mailReminderDefaultsRecoveryStatusKey = "kept";
    }

    private Task CloseMailReminderDefaultsRecoveryOwnership()
    {
        mailReminderDefaultsRecoveryClosed = true;
        mailReminderDefaultsRecovery?.CloseInput();
        foreach (var session in mailReminderDefaultsRetiredSessions) session.CloseInput();
        static Task? LowerForClose(MailReminderDefaultsOriginalAction action, Task? lower) =>
            lower is { IsFaulted: true } &&
            action.ActualFullTask is { IsCompletedSuccessfully: true } &&
            action.BodyFailure is { } handled && IsPrivateDocumentFailure(handled)
                ? null : lower;
        var actual = mailReminderDefaultsOriginalTasks.Concat(mailReminderDefaultsOriginalActions
            .SelectMany(action => new Task?[] { action.ActualFullTask, LowerForClose(action, action.ActualLowerTask),
                LowerForClose(action, action.OriginalReset?.ActualNestedSaveTask) })).Concat(mailReminderDefaultsRecoveryOperations
            .SelectMany(owner => new Task?[] { owner.ActualFullTask, owner.Settlement.ActualOriginalOperationTask }))
            .Concat(mailReminderDefaultsDiscardReads.Select(owner => (Task?)owner.ActualFullTask))
            .Concat(mailReminderDefaultsCompletionObservers)
            .Concat(new Task?[] { mailReminderDefaultsFullRecoveryTask, mailReminderDefaultsFirstUnarchivedFact as Task })
            .Where(task => task is not null).Select(task => task!).Distinct().ToArray();
        return Task.WhenAll(actual);
    }
}

public sealed partial class MainWindowViewModel
{
    private sealed record MailReminderDefaultsOrdinaryCloseCapture(
        FormRecoverySnapshot<MailReminderDefaultsUnfinishedInput>? Snapshot, long Context, long RawIntent,
        long SnoozeAssignment, long FollowUpAssignment, long NoteAssignment);
    private sealed class OriginalMailReminderDefaultsDiscardRead
    {
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task<MailReminderPreferences>? ActualFullTask;
        internal MailReminderPreferences? ActualReturnedPreferences;
        internal Exception? FirstFailure;
    }
    private readonly List<OriginalMailReminderDefaultsDiscardRead> mailReminderDefaultsDiscardReads = new();

    [RelayCommand(CanExecute = nameof(CanKeepMailReminderDefaultsDraft))]
    private Task KeepMailReminderDefaultsDraftAsync() => !CanKeepMailReminderDefaultsDraft
        ? Task.CompletedTask : StartMailReminderDefaultsRecovery(KeepMailReminderDefaultsCheckpoint);

    [RelayCommand(CanExecute = nameof(CanResumeMailReminderDefaultsDraft))]
    private Task ResumeMailReminderDefaultsDraftAsync() => !CanResumeMailReminderDefaultsDraft
        ? Task.CompletedTask : StartMailReminderDefaultsRecovery(async (session, current) =>
    {
        if (!await ReadMailReminderDefaultsCheckpoint(session, current) || !current() ||
            mailReminderDefaultsReadFrame?.ActualKnownOutcome?.Observation is not { } observed ||
            observed.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
        var captured = MailReminderDefaultsUnfinishedWorkContract.Capture(payload);
        var input = captured.ImmutableRawInput;
        // Fallible local label/capture checks precede common Resume and backing
        // replacement. Imported labels are descriptions, never live counters.
        var lastActionLabel = Math.Max(mailReminderDefaultsActionOrdinal,
            input.Actions.Select(action => action.HistoricalOrdinal).DefaultIfEmpty(0).Max());
        var lastRawLabel = Math.Max(mailReminderDefaultsRequestOrdinal,
            input.RawIngress.Select(ingress => ingress.HistoricalOrdinal).DefaultIfEmpty(0).Max());
        _ = checked(lastActionLabel + 1); _ = checked(lastRawLabel + 1);
        if (!current() || !session.Resume(mailReminderDefaultsReadFrame)) return;
        mailReminderDefaultsHistoricalActions = input.Actions;
        mailReminderDefaultsIncludePriorUnframedHistory = false;
        mailReminderDefaultsHistoricalRawIngress = input.RawIngress;
        mailReminderDefaultsRawRequests.Clear();
        mailReminderDefaultsActionOrdinal = lastActionLabel;
        mailReminderDefaultsRequestOrdinal = lastRawLabel;
        mailReminderDefaultsOriginalConfiguration = input.OriginalConfiguration;
        mailReminderDefaultsLatestConfiguration = input.LatestConfiguration;
        mailReminderDefaultsBoundCheckpoint = observed;
        mailReminderDefaultsRawDirty = true;
        _ = ProjectMailReminderDefaultsResumedRaw(input.Raw);
        mailReminderDefaultsRecoveryStatusKey = input.Actions.Any(action => !action.FullReturnObserved || action.FailedUnknown ||
            action.OuterManagedRetirementRequired && !action.OuterManagedRetirementObserved ||
            action.NestedManagedRetirementRequired && !action.NestedManagedRetirementObserved) ? "history-held" : "resumed";
    });

    private bool ProjectMailReminderDefaultsResumedRaw(MailReminderDefaultsRawInput raw)
    {
        if (!CanPresentMailReminderDefaultsRecovery || mailReminderDefaultsRawIngressDepth != 0) return false;
        var intent = Interlocked.Increment(ref mailReminderDraftIntentRevision);
        var context = mailReminderDefaultsContextRevision = checked(mailReminderDefaultsContextRevision + 1);
        mailReminderDefaultsOrdinaryCloseCapture = null;
        reminderDelayDays = raw.SnoozeDelayDays!;
        followUpDelayDays = raw.FollowUpDelayDays!;
        followUpNote = raw.FollowUpNote!;
        Interlocked.Increment(ref reminderDelayDaysAssignmentRevision);
        Interlocked.Increment(ref followUpDelayDaysAssignmentRevision);
        Interlocked.Increment(ref followUpNoteAssignmentRevision);
        // An explicit inert Resume changes only the three typed backing values;
        // no validator, Save/Reset, reminder schedule or permission is entered.
        AcceptMailReminderDefaultsUnfinishedInput();
        var snapshot = mailReminderDefaultsRecovery!.Current;
        bool Current() => CanPresentMailReminderDefaultsRecovery && context == mailReminderDefaultsContextRevision &&
            intent == Volatile.Read(ref mailReminderDraftIntentRevision) &&
            ReferenceEquals(snapshot, mailReminderDefaultsRecovery.Current);
        foreach (var name in new[] { nameof(ReminderDelayDays), nameof(FollowUpDelayDays), nameof(FollowUpNote) })
        {
            if (!Current()) return false;
            OnPropertyChanged(name);
        }
        return Current() && NotifyMailSettingsSummariesChanged(Current);
    }

    [RelayCommand(CanExecute = nameof(CanDiscardMailReminderDefaultsDraft))]
    private Task DiscardMailReminderDefaultsDraftAsync() => !CanDiscardMailReminderDefaultsDraft
        ? Task.CompletedTask : StartMailReminderDefaultsRecovery(async (session, current) =>
    {
        if (!await ReadMailReminderDefaultsCheckpoint(session, current) || !current()) return;
        if (mailReminderDefaultsBoundCheckpoint is null &&
            mailReminderDefaultsReadFrame?.ActualKnownOutcome?.Observation?.Record.State == VersionedDocumentState.Active) return;
        if (mailReminderDefaultsBoundCheckpoint is not null &&
            !MatchesMailReminderDefaultsBoundCheckpoint(mailReminderDefaultsReadFrame?.ActualKnownOutcome?.Observation)) return;
        var owner = new OriginalMailReminderDefaultsDiscardRead();
        RetainMailReminderDefaultsRecoveryFact(owner);
        mailReminderDefaultsDiscardReads.Add(owner);
        MailReminderPreferences returned;
        try
        {
            var actual = mailReminderPreferenceService.LoadAsync(CancellationToken.None, owner.Settlement);
            owner.ActualFullTask = actual;
            RetainMailReminderDefaultsRecoveryFact(actual);
            returned = await actual;
            owner.ActualReturnedPreferences = returned;
            RetainMailReminderDefaultsRecoveryFact(returned);
            if (!(owner.Settlement.ManagedWriterRetirementConfirmed || owner.Settlement.KnownOrdinaryUnbound))
                throw new InvalidOperationException("The original saved reminder read retirement remains unconfirmed.");
        }
        catch (Exception error) { owner.FirstFailure ??= error; throw; }
        var preferences = MailReminderPreferenceService.CaptureReturnedPreferences(returned);
        if (!current()) return;
        if (mailReminderDefaultsBoundCheckpoint is not null)
        {
            var frame = session.ReserveDiscard();
            RetainMailReminderDefaultsRecoveryFact(frame);
            var result = await RunMailReminderDefaultsRecoveryOperation(session, frame);
            if (!current() || result.Disposition != FormRecoveryCompletion.CurrentRetirement) return;
        }
        mailReminderDefaultsBoundCheckpoint = null;
        mailReminderDefaultsRawDirty = false;
        mailReminderDefaultsHistoricalActions = Array.Empty<MailReminderDefaultsActionObservation>();
        mailReminderDefaultsIncludePriorUnframedHistory = false;
        mailReminderDefaultsHistoricalRawIngress = Array.Empty<MailReminderDefaultsRawIngress>();
        mailReminderDefaultsRawRequests.Clear();
        mailReminderDefaultsOriginalConfiguration = new(MailReminderDefaultsConfigurationKind.PreferencesReturned, preferences);
        mailReminderDefaultsLatestConfiguration = mailReminderDefaultsOriginalConfiguration with { };
        RotateMailReminderDefaultsRecoverySession();
        _ = ProjectMailReminderDefaultsResumedRaw(new(preferences.SnoozeDelayDays.ToString(System.Globalization.CultureInfo.InvariantCulture),
            preferences.FollowUpDelayDays.ToString(System.Globalization.CultureInfo.InvariantCulture), preferences.FollowUpNote));
        mailReminderDefaultsRecoveryStatusKey = "discarded";
    });

    private void RotateMailReminderDefaultsRecoverySession()
    {
        if (mailReminderDefaultsRecovery is { } previous)
        {
            RetainMailReminderDefaultsRecoveryFact(previous);
            mailReminderDefaultsRetiredSessions.Add(previous);
            previous.CloseInput();
        }
        mailReminderDefaultsRecovery = null;
        AcceptMailReminderDefaultsUnfinishedInput();
    }

    internal async Task<bool> PrepareMailReminderDefaultsOrdinaryDesktopCloseAsync()
    {
        mailReminderDefaultsOrdinaryCloseCapture = null;
        // A settled clean editor never borrows a storage failure as a Quit veto.
        if (!CanPresentMailReminderDefaultsRecovery || HasPendingMailReminderDefaultsOwners || mailReminderDefaultsRecoveryBusy) return false;
        if (mailReminderDefaultsRawDirty && mailReminderDefaultsRecovery?.HasCurrentCheckpoint != true)
        {
            if (!CanKeepMailReminderDefaultsDraft) return false;
            await StartMailReminderDefaultsRecovery(KeepMailReminderDefaultsCheckpoint);
        }
        if (!CanPresentMailReminderDefaultsRecovery || HasPendingMailReminderDefaultsOwners || mailReminderDefaultsRecoveryBusy ||
            mailReminderDefaultsRawDirty && mailReminderDefaultsRecovery?.HasCurrentCheckpoint != true) return false;
        mailReminderDefaultsOrdinaryCloseCapture = new MailReminderDefaultsOrdinaryCloseCapture(mailReminderDefaultsRecovery?.Current,
            mailReminderDefaultsContextRevision, Volatile.Read(ref mailReminderDraftIntentRevision),
            Volatile.Read(ref reminderDelayDaysAssignmentRevision), Volatile.Read(ref followUpDelayDaysAssignmentRevision),
            Volatile.Read(ref followUpNoteAssignmentRevision));
        return true;
    }

    internal bool TryConsumeMailReminderDefaultsOrdinaryDesktopClose() =>
        mailReminderDefaultsOrdinaryCloseCapture is MailReminderDefaultsOrdinaryCloseCapture captured &&
        CanPresentMailReminderDefaultsRecovery && !HasPendingMailReminderDefaultsOwners && !mailReminderDefaultsRecoveryBusy &&
        ReferenceEquals(captured.Snapshot, mailReminderDefaultsRecovery?.Current) &&
        captured.Context == mailReminderDefaultsContextRevision &&
        captured.RawIntent == Volatile.Read(ref mailReminderDraftIntentRevision) &&
        captured.SnoozeAssignment == Volatile.Read(ref reminderDelayDaysAssignmentRevision) &&
        captured.FollowUpAssignment == Volatile.Read(ref followUpDelayDaysAssignmentRevision) &&
        captured.NoteAssignment == Volatile.Read(ref followUpNoteAssignmentRevision) &&
        (!mailReminderDefaultsRawDirty || mailReminderDefaultsRecovery?.HasCurrentCheckpoint == true);

    internal void ReleaseMailReminderDefaultsOrdinaryDesktopClose() => mailReminderDefaultsOrdinaryCloseCapture = null;
}

public sealed partial class MainWindowViewModel
{
    private string mailReminderDefaultsRecoveryStatusKey = "";
    private readonly List<Task> mailReminderDefaultsCompletionObservers = new();
    public bool IsMailReminderDefaultsRecoveryConfigured =>
        mailReminderDefaultsUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public string MailReminderDefaultsRecoveryStatus => ReminderDefaultsRecoveryText(
        mailReminderDefaultsRecoveryStatusKey.Length != 0 ? mailReminderDefaultsRecoveryStatusKey :
        IsMailReminderDefaultsRecoveryConfigured ? "ready" : "held");
    public string MailReminderDefaultsCheckLabel => ReminderDefaultsRecoveryText("check.label");
    public string MailReminderDefaultsKeepLabel => ReminderDefaultsRecoveryText("keep.label");
    public string MailReminderDefaultsResumeLabel => ReminderDefaultsRecoveryText("resume.label");
    public string MailReminderDefaultsDiscardLabel => ReminderDefaultsRecoveryText("discard.label");
    public string MailReminderDefaultsRecoveryHelpText => ReminderDefaultsRecoveryText("help");
    private string ReminderDefaultsRecoveryText(string key) =>
        ShellLocalization["settings.reminder-defaults-recovery." + key].Text;

    private bool CanCheckMailReminderDefaultsDraft => CanPresentMailReminderDefaultsRecovery &&
        !mailReminderDefaultsRecoveryBusy && !HasPendingMailReminderDefaultsOwners &&
        IsMailReminderDefaultsRecoveryConfigured;

    [RelayCommand(CanExecute = nameof(CanCheckMailReminderDefaultsDraft))]
    private Task CheckMailReminderDefaultsDraftAsync() => !CanCheckMailReminderDefaultsDraft ? Task.CompletedTask :
        StartMailReminderDefaultsRecovery(async (session, current) =>
        {
            if (!await ReadMailReminderDefaultsCheckpoint(session, current) || !current()) return;
            mailReminderDefaultsRecoveryStatusKey = mailReminderDefaultsReadFrame?.ActualKnownOutcome?.Observation?.Record.State ==
                Innvt.Framework.Abstractions.Persistence.VersionedDocumentState.Active ? "found" : "empty";
        });

    private bool NotifyMailReminderDefaultsRecovery(Func<bool>? continuation = null)
    {
        var context = mailReminderDefaultsContextRevision; var language = LocalizationCaptionRevision;
        bool Current() => continuation?.Invoke() != false && CanPresentMailReminderDefaultsRecovery &&
            context == mailReminderDefaultsContextRevision && language == LocalizationCaptionRevision;
        foreach (var name in new[] { nameof(IsMailReminderDefaultsRecoveryConfigured), nameof(MailReminderDefaultsRecoveryStatus),
            nameof(MailReminderDefaultsCheckLabel), nameof(MailReminderDefaultsKeepLabel), nameof(MailReminderDefaultsResumeLabel),
            nameof(MailReminderDefaultsDiscardLabel), nameof(MailReminderDefaultsRecoveryHelpText) })
        {
            if (!Current()) return false;
            OnPropertyChanged(name);
        }
        foreach (var command in new[] { CheckMailReminderDefaultsDraftCommand, KeepMailReminderDefaultsDraftCommand,
            ResumeMailReminderDefaultsDraftCommand, DiscardMailReminderDefaultsDraftCommand,
            SaveMailReminderDefaultsCommand, ResetMailReminderDefaultsCommand,
            SnoozeSelectedMessageCommand, AddFollowUpReminderCommand })
        {
            if (!Current()) return false;
            command.NotifyCanExecuteChanged();
        }
        return Current();
    }

    private void ObserveMailReminderDefaultsCompletion(Task actualOriginal)
    {
        var observer = ObserveAsync();
        RetainMailReminderDefaultsRecoveryFact(observer);
        mailReminderDefaultsCompletionObservers.Add(observer);
        async Task ObserveAsync()
        {
            try { await actualOriginal; }
            catch (Exception originalFailure) { RetainMailReminderDefaultsRecoveryFact(originalFailure); }
            if (statusPresentationActor is { IsHeadless: true }) return;
            try
            {
                await InvokeBackgroundOwnedUiTaskAsync(() =>
                {
                    if (CanPresentMailReminderDefaultsRecovery) _ = NotifyMailReminderDefaultsRecovery();
                    return Task.CompletedTask;
                });
            }
            catch (Exception reporting)
            {
                mailReminderDefaultsBookkeepingFailure ??= reporting;
                RetainMailReminderDefaultsRecoveryFact(reporting);
                throw;
            }
        }
    }
}
