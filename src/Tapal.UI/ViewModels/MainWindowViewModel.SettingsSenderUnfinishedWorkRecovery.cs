// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly FilesPageProducerCoordinator settingsSenderRecoveryProducers = new(1);
    private FormRecoverySession<SettingsSenderUnfinishedInput>? settingsSenderRecovery;
    private readonly List<SettingsSenderOriginalAction> settingsSenderActions = new();
    private readonly List<FormRecoverySession<SettingsSenderUnfinishedInput>> settingsSenderRetiredSessions = new();
    private SenderPreferenceService.ReadSnapshot? settingsSenderOriginalRead, settingsSenderLatestRead;
    private bool settingsSenderRawDirty, settingsSenderRecoveryBusy, settingsSenderRecoveryClosed;
    private bool settingsSenderRecoveryNotificationDebt;
    private long settingsSenderContextRevision;
    private int settingsSenderRawIngressDepth;
    private Exception? settingsSenderRecoveryFailure;
    private object? settingsSenderFirstFailedFrame;
    private IAsyncDisposable? settingsSenderRetainedOperation;
    private ProfileDocumentMutationOwnership.MutationSettlement? settingsSenderRetainedSettlement;
    private Task? settingsSenderRecoveryProducer, settingsSenderFullRecoveryTask;
    private FormRecoverySession<SettingsSenderUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<SettingsSenderUnfinishedInput>>>? settingsSenderReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<SettingsSenderUnfinishedInput>>? settingsSenderBoundCheckpoint;
    private SettingsSenderCloseCapture? settingsSenderOrdinaryCloseCapture;
    private string settingsSenderRecoveryStatus = "";

    private sealed record SettingsSenderCloseCapture(FormRecoverySnapshot<SettingsSenderUnfinishedInput>? Snapshot,
        SelectedAccountFlight Account, long AccountIntent, long Context, long Pane);
    private sealed class SettingsSenderOriginalAction(SettingsSenderSubmissionKind kind,
        FormRecoverySession<SettingsSenderUnfinishedInput> session)
    {
        internal readonly SettingsSenderSubmissionKind Kind = kind;
        internal readonly FormRecoverySession<SettingsSenderUnfinishedInput> Session = session;
        internal long Mutation;
        internal FormRecoverySession<SettingsSenderUnfinishedInput>.OriginalAction? Frame;
        internal Exception? ReportingFailure;
        internal bool KnownNoEffectRefusal;
        internal Task? OriginalDomainTask;
        // Issued with this original action before producer entry. Binding is
        // exact Task custody only, never permission or a successful outcome.
        internal readonly TaskCompletionSource<Task> OriginalTaskBinding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<NativeVacationAccountResult>? OriginalNativeVacationTask;
        internal Task? OriginalNativeVacationCompletionTask; // Exact returned presentation helper; close-only drain, not admission.
        internal AccountSetupActionSettlement? OriginalNativeVacationSettlement;
        internal NativeVacationAccountResult? OriginalNativeVacationReturn;
        // Actual completion-presentation facts, distinct from provider/lease results.
        internal bool? OriginalNativeVacationCompletionPublished;
        internal bool OriginalNativeVacationCompletionNotificationsReturned;
        internal Exception? OriginalNativeVacationCompletionFailure;
        internal ProfileDocumentMutationOwnership.MutationSettlement? OriginalDomainSettlement;
        internal object? FirstUnarchivedFact;
        internal readonly List<object> OriginalFacts = new();
    }

    private bool CanPresentSettingsSenderRecovery => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !settingsSenderRecoveryClosed && statusPresentationActor?.IsHeadless != true &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
    private bool CanAdmitSettingsSenderRecovery => CanPresentSettingsSenderRecovery &&
        !senderSettingsOperationClosed && !mailContentActorHandoffUnavailable && !senderSettingsPrivateStorageHeld;
    private bool HasPendingSettingsSenderWork => settingsSenderRecoveryBusy ||
        settingsSenderRetainedOperation is not null || settingsSenderRecoveryFailure is not null ||
        !senderSettingsOperationJoin.IsCompleted || settingsSenderFullRecoveryTask is { IsCompleted: false } ||
        CurrentSettingsSenderActions.Any(action => action.Frame?.ActualFullTask is not { IsCompleted: true } ||
            action.OriginalDomainSettlement is { } settlement && !IsSettingsSenderManagedDomainRetired(settlement) ||
            action.OriginalNativeVacationSettlement is { } account &&
                (account.AcquireEntered && !account.AcquireReturned || account.ActualLease is not null && !account.LeaseRetirementObserved));
    public bool IsSettingsSenderRecoveryConfigured => settingsSenderUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public string SettingsSenderRecoveryStatus => senderSettingsPrivateStorageHeld ||
        settingsSenderRecoveryStatus.Length == 0 && !IsSettingsSenderRecoveryConfigured
        ? SenderRecoveryText("held") : settingsSenderRecoveryStatus;
    public string SenderDraftCheckLabel => SenderRecoveryText("check.label");
    public string SenderDraftKeepLabel => SenderRecoveryText("keep.label");
    public string SenderDraftResumeLabel => SenderRecoveryText("resume.label");
    public string SenderDraftDiscardLabel => SenderRecoveryText("discard.label");
    public string SenderDraftHelpText => SenderRecoveryText("help") + " " +
        ShellLocalization[graphVacationRawTouched || IsNativeVacationGraph
            ? "settings.vacation.graph.recovery-settings" : "settings.vacation.native.recovery-settings"].Text;
    public bool CanCheckSenderDraft => CanAdmitSettingsSenderRecovery && IsSettingsSenderRecoveryConfigured && !HasPendingSettingsSenderWork;
    public bool CanKeepSenderDraft => CanCheckSenderDraft && settingsSenderRawDirty;
    private IEnumerable<SettingsSenderOriginalAction> CurrentSettingsSenderActions =>
        settingsSenderActions.Where(action => ReferenceEquals(action.Session, settingsSenderRecovery));
    public bool CanResumeSenderDraft => CanCheckSenderDraft && !settingsSenderRawDirty && !CurrentSettingsSenderActions.Any();
    public bool CanDiscardSenderDraft => CanCheckSenderDraft && settingsSenderRawDirty &&
        CurrentSettingsSenderActions.All(action => action.Frame is { OriginalReturnObserved: true } frame &&
            (frame.FirstFailure is null || action.KnownNoEffectRefusal) &&
            frame.ActualFullTask?.IsCompletedSuccessfully == true && action.ReportingFailure is null);
    private string SenderRecoveryText(string key) => ShellLocalization["settings.sender-recovery." + key].Text;

    private static bool IsSenderRawProperty(string name) => name is nameof(SelectedSenderPreference) or
        nameof(SelectedSenderPreferenceKind) or nameof(SenderPreferenceEmail) or nameof(SenderPreferenceNote) or
        nameof(SelectedSenderNotificationPreference) or nameof(SelectedSenderNotificationMode) or
        nameof(SenderNotificationEmail) or nameof(SenderNotificationNote) or nameof(VacationReplyEnabled) or
        nameof(VacationReplySubject) or nameof(VacationReplyBody) or nameof(VacationReplyStart) or nameof(VacationReplyEnd) || IsGraphVacationRawProperty(name);

    private void InvalidateSettingsSenderIntent(string name)
    {
        if (!IsSenderRawProperty(name)) return;
        settingsSenderContextRevision = checked(settingsSenderContextRevision + 1);
        settingsSenderOrdinaryCloseCapture = null;
    }

    // Exact raw fields are already stored; capture BEFORE changed/notification callbacks.
    private void CaptureAcceptedSettingsSenderRaw(string name)
    {
        if (!IsSenderRawProperty(name)) return;
        if (IsGraphVacationRawProperty(name)) graphVacationRawTouched = true;
        settingsSenderRawDirty = true; settingsSenderRecoveryNotificationDebt = true;
        settingsSenderOrdinaryCloseCapture = null;
        try { AcceptSettingsSenderInput(); }
        catch (Exception error) { settingsSenderRecoveryFailure ??= error; throw; }
    }

    private SettingsIdentitySelectedAccount? CaptureSettingsSenderAccount()
    {
        var account = selectedAccount;
        return account is null ? null : new(account.Id, account.AccountIncarnationId, account.Name,
            account.Provider, account.Address, account.IsUnified, account.IsLocalArchive);
    }

    private SettingsSenderUnfinishedInput CaptureSettingsSenderInput(SettingsSenderSubmissionKind kind = SettingsSenderSubmissionKind.None) =>
        new(graphVacationRawTouched || (int)kind > (int)SettingsSenderSubmissionKind.DisableGmailVacation ? 3 :
            (int)kind > (int)SettingsSenderSubmissionKind.ResetVacation ? 2 : 1, SelectedSettingsSection, CaptureSettingsSenderAccount(),
            selectedSenderPreference is null ? null : new(selectedSenderPreference.EmailAddress, selectedSenderPreference.DisplayName,
                selectedSenderPreference.Kind, selectedSenderPreference.Note, selectedSenderPreference.CreatedAtUtc),
            selectedSenderNotificationPreference is null ? null : new(selectedSenderNotificationPreference.EmailAddress,
                selectedSenderNotificationPreference.DisplayName, selectedSenderNotificationPreference.Mode,
                selectedSenderNotificationPreference.Note, selectedSenderNotificationPreference.CreatedAtUtc),
            (int)selectedSenderPreferenceKind, senderPreferenceEmail, senderPreferenceNote,
            selectedSenderNotificationMode, senderNotificationEmail, senderNotificationNote, vacationReplyEnabled,
            vacationReplySubject, vacationReplyBody, vacationReplyStart, vacationReplyEnd,
            settingsSenderOriginalRead, settingsSenderLatestRead, kind)
        { Graph = CaptureGraphVacationRaw(kind) };

    private FormRecoverySession<SettingsSenderUnfinishedInput> AcceptSettingsSenderInput(
        SettingsSenderSubmissionKind kind = SettingsSenderSubmissionKind.None)
    {
        var raw = CaptureSettingsSenderInput(kind);
        if (settingsSenderRecovery is null)
            settingsSenderRecovery = new(this, raw, settingsSenderUnfinishedWorkService?.Store);
        else settingsSenderRecovery.AcceptInput(raw);
        return settingsSenderRecovery;
    }

    private FormRecoverySession<SettingsSenderUnfinishedInput> GetSettingsSenderRecovery() =>
        settingsSenderRecovery ?? AcceptSettingsSenderInput();

    private bool MayChangeSettingsSenderAccount(AccountNodeViewModel? next)
    {
        settingsSenderContextRevision = checked(settingsSenderContextRevision + 1);
        settingsSenderOrdinaryCloseCapture = null;
        if (CanChangeSettingsSenderAccount(next)) return true;
        settingsSenderRecoveryStatus = SenderRecoveryText("account-held"); settingsSenderRecoveryNotificationDebt = true;
        return false;
    }
    private bool CanChangeSettingsSenderAccount(AccountNodeViewModel? next) => ReferenceEquals(next, selectedAccount) ||
        settingsSenderRawIngressDepth == 0 && !settingsSenderRawDirty && !HasPendingSettingsSenderWork;
    private void HoldSettingsSenderAccountTransition()
    {
        settingsSenderOrdinaryCloseCapture = null; settingsSenderRecoveryNotificationDebt = true;
        settingsSenderRecoveryStatus = SenderRecoveryText("account-held");
    }
    private void OnSettingsSenderAccountStored()
    {
        nativeVacationReview = null; nativeVacationPermissionReview = null;
        settingsSenderOriginalRead = settingsSenderLatestRead = null;
        if (settingsSenderRecovery is not null)
            try { RotateSettledSettingsSenderSession(); }
            catch (Exception error) { settingsSenderRecoveryFailure ??= error; settingsSenderRecoveryNotificationDebt = true; }
    }

    // An explicit clean context transition starts a new raw editor while retaining
    // every old original session/frame/Task/failure; portable history is never replayed.
    private void RotateSettledSettingsSenderSession()
    {
        var original = settingsSenderRecovery;
        var next = new FormRecoverySession<SettingsSenderUnfinishedInput>(this,
            CaptureSettingsSenderInput(), settingsSenderUnfinishedWorkService?.Store);
        if (original is not null)
        { settingsSenderRetiredSessions.Add(original); original.CloseInput(); }
        settingsSenderRecovery = next; settingsSenderReadFrame = null;
        settingsSenderBoundCheckpoint = null; settingsSenderOrdinaryCloseCapture = null;
    }

    // A current actual authenticated read is retained separately from the edit's
    // original baseline. Its local revision counters remain historical descriptions.
    private void RecordSettingsSenderReadBaseline(SenderPreferenceService.ReadSnapshot snapshot)
    {
        var document = snapshot.Document;
        var copied = snapshot with { Document = document with {
            Preferences = Array.AsReadOnly(document.Preferences.ToArray()),
            NotificationPreferences = document.NotificationPreferences is null ? null : Array.AsReadOnly(document.NotificationPreferences.ToArray()),
            RemoteContentTrustedSenders = document.RemoteContentTrustedSenders is null ? null : Array.AsReadOnly(document.RemoteContentTrustedSenders.ToArray()) } };
        settingsSenderLatestRead = copied;
        if (!settingsSenderRawDirty) settingsSenderOriginalRead = copied;
        if (settingsSenderRawDirty)
        {
            try { AcceptSettingsSenderInput(); }
            catch (Exception error) { settingsSenderRecoveryFailure ??= error; settingsSenderRecoveryNotificationDebt = true; }
        }
    }

    private SettingsSenderOriginalAction? CaptureSettingsSenderAction(SettingsSenderSubmissionKind? kind)
    {
        if (kind is null || statusPresentationActor?.IsHeadless == true) return null;
        var session = AcceptSettingsSenderInput(kind.Value);
        settingsSenderRawDirty = true; settingsSenderOrdinaryCloseCapture = null;
        var original = new SettingsSenderOriginalAction(kind.Value, session);
        settingsSenderActions.Add(original); // product receiver before shared capture/producer entry
        try { original.Frame = session.CaptureSubmission(original); }
        catch (Exception error)
        {
            original.OriginalTaskBinding.TrySetException(error);
            original.ReportingFailure ??= error; settingsSenderRecoveryFailure ??= error; throw;
        }
        return original;
    }

    private void RecordSettingsSenderActionReturn(SenderSettingsMutationOwner owner, object? actual)
    {
        if (owner.UnfinishedAction is not { Frame: { } frame } action) return;
        try { action.Session.ObserveActionReturn(frame, actual); }
        catch (Exception error) { action.ReportingFailure ??= error; settingsSenderRecoveryFailure ??= error; }
        settingsSenderOrdinaryCloseCapture = null;
    }
    private void RetainSettingsSenderOriginalFact(SenderSettingsMutationOwner owner, object actual)
    {
        if (owner.UnfinishedAction is not { } action) return;
        RetainSettingsSenderOriginalFact(action, actual);
    }
    private void RetainSettingsSenderDomainTask(SenderSettingsMutationOwner owner, Task actual)
    {
        if (owner.UnfinishedAction is not { } action) return;
        action.OriginalDomainTask = actual;
        RetainSettingsSenderOriginalFact(action, actual);
    }
    private ProfileDocumentMutationOwnership.MutationSettlement? RetainSettingsSenderDomainSettlement(SenderSettingsMutationOwner owner)
    {
        if (owner.UnfinishedAction is not { } action ||
            ProfileDocumentMutationOwnership.GetActualRetirementDomain(senderPreferenceService) is null) return null;
        var settlement = new ProfileDocumentMutationOwnership.MutationSettlement();
        action.OriginalDomainSettlement = settlement; // custody BEFORE original lower admission
        RetainSettingsSenderOriginalFact(action, settlement);
        RequireSettingsSenderActionReporting(owner);
        return settlement;
    }
    private static bool IsSettingsSenderManagedDomainRetired(ProfileDocumentMutationOwnership.MutationSettlement settlement) =>
        settlement.ManagedWriterRetirementConfirmed || settlement.KnownOrdinaryUnbound;
    private void RetainSettingsSenderOriginalFact(SettingsSenderOriginalAction action, object actual)
    {
        action.FirstUnarchivedFact ??= actual;
        try
        {
            action.OriginalFacts.Add(actual);
            if (ReferenceEquals(action.FirstUnarchivedFact, actual)) action.FirstUnarchivedFact = null;
        }
        catch (Exception error) { action.ReportingFailure ??= error; settingsSenderRecoveryFailure ??= error; }
    }
    private void RequireSettingsSenderActionReporting(SenderSettingsMutationOwner owner)
    {
        if (owner.UnfinishedAction?.ReportingFailure is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    private void RecordSettingsSenderKnownRefusal(SenderSettingsMutationOwner owner)
    {
        if (owner.UnfinishedAction is { } action) action.KnownNoEffectRefusal = true;
    }
    private void RecordSettingsSenderDomainValidationRefusal(SenderSettingsMutationOwner owner, Exception actual)
    {
        if (owner.UnfinishedAction is { OriginalDomainTask: { IsFaulted: true } task,
                OriginalDomainSettlement: { } settlement } action &&
            task.Exception is { InnerExceptions.Count: 1 } failures &&
            ReferenceEquals(failures.InnerException, actual) && senderPreferenceService.IsUnsubmittedInputFailure(actual) &&
            ReferenceEquals(settlement.BodyFailure, actual) && ReferenceEquals(settlement.FirstReturnedFailure, actual) &&
            IsSettingsSenderManagedDomainRetired(settlement))
            action.KnownNoEffectRefusal = true;
    }
    private void RetainSettingsSenderReadFact(long? mutation, object actual)
    {
        if (mutation is null) return;
        var action = settingsSenderActions.LastOrDefault(item => item.Mutation == mutation);
        if (action is not null) RetainSettingsSenderOriginalFact(action, actual);
    }
    private void RecordSettingsSenderActionFailure(SenderSettingsMutationOwner owner, object originalReceiver, Exception actual)
    {
        if (owner.UnfinishedAction is not { Frame: { } frame } action) return;
        try { action.Session.RecordActionFailure(frame, originalReceiver, actual); }
        catch (Exception error) { action.ReportingFailure ??= error; settingsSenderRecoveryFailure ??= error; }
        settingsSenderOrdinaryCloseCapture = null;
    }

    private bool NotifySettingsSenderRecovery(Func<bool>? continuation = null)
    {
        var context = settingsSenderContextRevision; var pane = senderSettingsPaneRevision;
        var account = selectedAccountSelectionIntentRevision; var language = LocalizationCaptionRevision;
        bool Current() => continuation?.Invoke() != false && CanPresentSettingsSenderRecovery &&
            context == settingsSenderContextRevision && pane == senderSettingsPaneRevision &&
            account == selectedAccountSelectionIntentRevision && language == LocalizationCaptionRevision;
        settingsSenderRecoveryNotificationDebt = true;
        foreach (var name in new[] { nameof(SettingsSenderRecoveryStatus), nameof(IsSettingsSenderRecoveryConfigured),
            nameof(CanCheckSenderDraft), nameof(CanKeepSenderDraft), nameof(CanResumeSenderDraft), nameof(CanDiscardSenderDraft),
            nameof(SenderDraftCheckLabel), nameof(SenderDraftKeepLabel), nameof(SenderDraftResumeLabel),
            nameof(SenderDraftDiscardLabel), nameof(SenderDraftHelpText) })
        { if (!Current()) return false; OnPropertyChanged(name); }
        foreach (var command in new[] { CheckSenderDraftCommand, KeepSenderDraftCommand, ResumeSenderDraftCommand, DiscardSenderDraftCommand })
        { if (!Current()) return false; command.NotifyCanExecuteChanged(); }
        if (!Current()) return false;
        NotifyNativeVacation();
        if (!Current()) return false;
        settingsSenderRecoveryNotificationDebt = false; return true;
    }

    private Task StartSettingsSenderRecovery(Func<FormRecoverySession<SettingsSenderUnfinishedInput>, Func<bool>, Task> body)
    {
        if (!CanCheckSenderDraft) return Task.CompletedTask;
        var session = GetSettingsSenderRecovery();
        var snapshot = session.Current; var account = CaptureSelectedAccountFlight();
        var accountIntent = selectedAccountSelectionIntentRevision; var context = settingsSenderContextRevision;
        settingsSenderRecoveryBusy = true; settingsSenderOrdinaryCloseCapture = null;
        try
        {
            var start = settingsSenderRecoveryProducers.TryStartLatest(flight => RunAsync(flight));
            settingsSenderRecoveryProducer = start.Producer;
            if (start.Producer is null) settingsSenderRecoveryBusy = false;
            return start.Producer ?? Task.CompletedTask;
        }
        catch (Exception error) { settingsSenderRecoveryBusy = false; settingsSenderRecoveryFailure ??= error; throw; }
        async Task RunAsync(FilesPageProducerCoordinator.Flight flight)
        {
            Exception? first = null;
            try
            {
                await InvokeBackgroundOwnedUiTaskAsync(async () =>
                {
                    bool Current() => flight.IsCurrent && !flight.Token.IsCancellationRequested && CanAdmitSettingsSenderRecovery &&
                        ReferenceEquals(session, settingsSenderRecovery) && ReferenceEquals(snapshot, session.Current) &&
                        context == settingsSenderContextRevision && accountIntent == selectedAccountSelectionIntentRevision &&
                        OwnsSelectedAccountFlight(account);
                    if (Current()) await body(session, Current);
                });
            }
            catch (Exception error) { first = error; settingsSenderRecoveryFailure ??= error; throw; }
            finally
            {
                settingsSenderRecoveryBusy = false;
                try { if (CanAdmitSettingsSenderRecovery) NotifySettingsSenderRecovery(); }
                catch (Exception error) when (first is not null)
                { settingsSenderRecoveryFailure ??= error; settingsSenderRecoveryNotificationDebt = true; }
            }
        }
    }

    private async Task<FormRecoverySession<SettingsSenderUnfinishedInput>.Completion<TResult>> RunSettingsSenderRecoveryOperation<TResult>(
        FormRecoverySession<SettingsSenderUnfinishedInput> session,
        FormRecoverySession<SettingsSenderUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        settingsSenderRetainedOperation = operation;
        var settlement = settingsSenderRetainedSettlement = new();
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(settingsSenderUnfinishedWorkService, operation, settlement);
            settingsSenderFullRecoveryTask = actual;
            await actual;
            if (settlement.ActualOriginalOperationTask is not Task<TResult> originalTask)
                throw new InvalidOperationException("The original recovery Start task is not retained.");
            session.RetainStartTask(frame, originalTask);
            var result = session.Inspect(frame);
            settingsSenderRetainedOperation = null; settingsSenderRetainedSettlement = null;
            return result;
        }
        catch (Exception error)
        {
            settingsSenderRecoveryFailure ??= error; settingsSenderFirstFailedFrame ??= frame;
            try
            {
                if (settlement.ActualOriginalOperationTask is Task<TResult> originalTask) session.RetainStartTask(frame, originalTask);
                session.RecordReservationFailure(frame, settlement, error);
            }
            catch (Exception reporting) { settingsSenderRecoveryFailure ??= reporting; }
            throw;
        }
    }

    private async Task<bool> ReadSettingsSenderCheckpoint(FormRecoverySession<SettingsSenderUnfinishedInput> session, Func<bool> current)
    {
        if (!current()) return false;
        settingsSenderReadFrame = session.ReserveRead();
        var result = await RunSettingsSenderRecoveryOperation(session, settingsSenderReadFrame);
        if (!current()) return false;
        settingsSenderRecoveryStatus = SenderRecoveryText(result.Disposition != FormRecoveryCompletion.CurrentObservation
            ? "held" : result.ObservedRecord?.State == VersionedDocumentState.Active ? "found" : "empty");
        return result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }

    private async Task KeepSettingsSenderCheckpoint(FormRecoverySession<SettingsSenderUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadSettingsSenderCheckpoint(session, current) || !current()) return;
        var observed = settingsSenderReadFrame!.ActualReturnedRecord!;
        if (observed.State == VersionedDocumentState.Active && !MatchesSettingsSenderBoundCheckpoint(settingsSenderReadFrame.ActualKnownOutcome?.Observation))
        { settingsSenderRecoveryStatus = SenderRecoveryText("other"); return; }
        var id = observed.State == VersionedDocumentState.Active ? observed.RecordIdentity! : Guid.NewGuid().ToString("N");
        var frame = session.ReserveKeep(id);
        var result = await RunSettingsSenderRecoveryOperation(session, frame);
        // A newer edit can make this completed Keep noncurrent. Preserve its
        // exact owned successor for the NEXT full comparison; never mark the
        // newer editor kept or grant close from the older result.
        var prior = settingsSenderReadFrame.ActualKnownOutcome?.Observation;
        if (result.KnownOutcome is { Disposition: DocumentChangeDisposition.ReplacedVerified, PublishedAndVerified: { } verified } outcome &&
            ReferenceEquals(outcome.MatchedOriginal, prior) && verified.Record.State == VersionedDocumentState.Active &&
            verified.Record.RecordIdentity == id && verified.Record.Revision == (prior?.Record.Revision ?? 0) + 1 &&
            SettingsSenderUnfinishedWorkDocumentCodec.EquivalentPayload(verified.Record.ImmutablePayload!, frame.Snapshot.ImmutablePayload))
            settingsSenderBoundCheckpoint = verified;
        if (current()) settingsSenderRecoveryStatus = SenderRecoveryText(
            result.Disposition == FormRecoveryCompletion.CurrentCheckpoint ? "kept" : "changed");
    }

    [RelayCommand(CanExecute = nameof(CanCheckSenderDraft))]
    private Task CheckSenderDraftAsync() => StartSettingsSenderRecovery(async (session, current) =>
        { _ = await ReadSettingsSenderCheckpoint(session, current); });
    [RelayCommand(CanExecute = nameof(CanKeepSenderDraft))]
    private Task KeepSenderDraftAsync() => !CanKeepSenderDraft ? Task.CompletedTask : StartSettingsSenderRecovery(KeepSettingsSenderCheckpoint);

    [RelayCommand(CanExecute = nameof(CanResumeSenderDraft))]
    private Task ResumeSenderDraftAsync() => !CanResumeSenderDraft ? Task.CompletedTask : StartSettingsSenderRecovery(async (session, current) =>
    {
        if (!await ReadSettingsSenderCheckpoint(session, current) || !current() ||
            settingsSenderReadFrame?.ActualReturnedRecord is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
        var input = SettingsSenderUnfinishedWorkContract.Capture(payload).ImmutableRawInput;
        var claim = input.LatestAuthenticatedRead ?? input.OriginalRead;
        if (claim is null || !SettingsSenderUnfinishedWorkContract.SameAccount(input.SelectedAccount, CaptureSettingsSenderAccount()))
        { settingsSenderRecoveryStatus = SenderRecoveryText("original-changed"); return; }
        var fresh = await senderPreferenceService.ReadSnapshotAsync(CancellationToken.None);
        if (!current() || fresh.MutationWasPending || fresh.MutationIntentRevision != senderPreferenceService.MutationIntentRevision ||
            !SettingsSenderUnfinishedWorkDocumentCodec.EquivalentDocument(claim.Document, fresh.Document))
        { if (current()) settingsSenderRecoveryStatus = SenderRecoveryText("original-changed"); return; }
        if (!session.Resume(settingsSenderReadFrame)) return;
        settingsSenderRawDirty = true; settingsSenderOrdinaryCloseCapture = null;
        settingsSenderBoundCheckpoint = settingsSenderReadFrame.ActualKnownOutcome?.Observation;
        settingsSenderOriginalRead = input.OriginalRead; settingsSenderLatestRead = fresh;
        if (ProjectResumedSettingsSenderInput(input))
            settingsSenderRecoveryStatus = SenderRecoveryText(payload.Submissions.Any(item => item.Description != FormSubmissionDescription.Returned)
                ? "review-save" : "resumed");
    });

    // Store complete raw memory BEFORE any notification. Do not invoke row
    // selection callbacks, date parsing, Save/Reset, trust or alert producers.
    private bool ProjectResumedSettingsSenderInput(SettingsSenderUnfinishedInput input)
    {
        nativeVacationReview = null; nativeVacationPermissionReview = null;
        nativeVacationObservation = null; nativeVacationObservationCurrent = null; nativeVacationResultCurrent = null;
        selectedSenderPreference = input.SelectedSender is null ? null : new(new(input.SelectedSender.Email,
            input.SelectedSender.DisplayName, Enum.Parse<SenderPreferenceKind>(input.SelectedSender.KindOrMode),
            input.SelectedSender.CreatedAtUtc, input.SelectedSender.Note));
        selectedSenderNotificationPreference = input.SelectedInterruption is null ? null : new(new(input.SelectedInterruption.Email,
            input.SelectedInterruption.DisplayName, input.SelectedInterruption.KindOrMode, input.SelectedInterruption.CreatedAtUtc, input.SelectedInterruption.Note));
        selectedSenderPreferenceKind = (SenderPreferenceKind)input.SenderKind;
        senderPreferenceEmail = input.SenderEmail!; senderPreferenceNote = input.SenderNote!;
        selectedSenderNotificationMode = input.InterruptionMode!; senderNotificationEmail = input.InterruptionEmail!;
        senderNotificationNote = input.InterruptionNote!; vacationReplyEnabled = input.VacationEnabled;
        vacationReplySubject = input.VacationSubject!; vacationReplyBody = input.VacationBody!;
        vacationReplyStart = input.VacationStart!; vacationReplyEnd = input.VacationEnd!;
        RestoreGraphVacationRaw(input.Graph); // Raw data only, before any callback/review.
        var version = settingsSenderRecovery!.Current; var context = settingsSenderContextRevision;
        foreach (var name in new[] { nameof(SelectedSenderPreference), nameof(SelectedSenderPreferenceKind), nameof(SenderPreferenceEmail),
            nameof(SenderPreferenceNote), nameof(SelectedSenderNotificationPreference), nameof(SelectedSenderNotificationMode),
            nameof(SenderNotificationEmail), nameof(SenderNotificationNote), nameof(VacationReplyEnabled), nameof(VacationReplySubject),
            nameof(VacationReplyBody), nameof(VacationReplyStart), nameof(VacationReplyEnd),
            nameof(GraphVacationInternalText), nameof(GraphVacationExternalText), nameof(GraphVacationReplaceInternal), nameof(GraphVacationReplaceExternal),
            nameof(GraphVacationStartUtc), nameof(GraphVacationEndUtc), nameof(GraphVacationAudience),
            nameof(GraphVacationOutsideNone), nameof(GraphVacationOutsideContacts), nameof(GraphVacationOutsideAll) })
        {
            if (!CanAdmitSettingsSenderRecovery || context != settingsSenderContextRevision ||
                !ReferenceEquals(version, settingsSenderRecovery.Current)) return false;
            OnPropertyChanged(name);
        }
        return CanAdmitSettingsSenderRecovery && context == settingsSenderContextRevision &&
            ReferenceEquals(version, settingsSenderRecovery.Current);
    }

    [RelayCommand(CanExecute = nameof(CanDiscardSenderDraft))]
    private Task DiscardSenderDraftAsync() => !CanDiscardSenderDraft ? Task.CompletedTask : StartSettingsSenderRecovery(async (session, current) =>
    {
        if (!await ReadSettingsSenderCheckpoint(session, current) || !current()) return;
        if (settingsSenderBoundCheckpoint is not null)
        {
            if (!MatchesSettingsSenderBoundCheckpoint(settingsSenderReadFrame?.ActualKnownOutcome?.Observation))
            { settingsSenderRecoveryStatus = SenderRecoveryText("changed"); return; }
            var result = await RunSettingsSenderRecoveryOperation(session, session.ReserveDiscard());
            if (!current() || result.Disposition != FormRecoveryCompletion.CurrentRetirement)
            { if (current()) settingsSenderRecoveryStatus = SenderRecoveryText("changed"); return; }
        }
        // An unkept local editor may be discarded explicitly without deleting
        // somebody else's already-kept document. Original refresh owns policy.
        settingsSenderRawDirty = false; settingsSenderBoundCheckpoint = null;
        var loaded = await ReloadSenderPreferencesAsync(CancellationToken.None);
        if (current() && loaded && !settingsSenderRawDirty)
        { RotateSettledSettingsSenderSession(); settingsSenderRecoveryStatus = SenderRecoveryText("discarded"); }
    });

    private bool MatchesSettingsSenderBoundCheckpoint(IObservedDocumentState<FormRecoveryPayload<SettingsSenderUnfinishedInput>>? observed) =>
        observed is not null && settingsSenderBoundCheckpoint is { } bound &&
        ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) && ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
        observed.Record.State == bound.Record.State && observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
        observed.Record.Revision == bound.Record.Revision && observed.Record.ImmutablePayload is { } payload &&
        bound.Record.ImmutablePayload is { } original && SettingsSenderUnfinishedWorkDocumentCodec.EquivalentPayload(payload, original);

    private bool CanOwnSettingsSenderOrdinaryClose => CanPresentSettingsSenderRecovery &&
        !senderSettingsOperationClosed && settingsSenderRawIngressDepth == 0 &&
        Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0;
    internal async Task<bool> PrepareSettingsSenderOrdinaryDesktopCloseAsync()
    {
        settingsSenderOrdinaryCloseCapture = null;
        if (!CanOwnSettingsSenderOrdinaryClose || HasPendingSettingsSenderWork) return false;
        if (!settingsSenderRawDirty)
        {
            settingsSenderOrdinaryCloseCapture = new(settingsSenderRecovery?.Current, CaptureSelectedAccountFlight(),
                selectedAccountSelectionIntentRevision, settingsSenderContextRevision, senderSettingsPaneRevision);
            return true;
        }
        if (!CanAdmitSettingsSenderRecovery) return false;
        var session = GetSettingsSenderRecovery();
        if (settingsSenderRawDirty && !session.HasCurrentCheckpoint)
            await StartSettingsSenderRecovery(KeepSettingsSenderCheckpoint);
        if (!CanOwnSettingsSenderOrdinaryClose || !CanAdmitSettingsSenderRecovery || HasPendingSettingsSenderWork || settingsSenderRecoveryNotificationDebt ||
            settingsSenderRawDirty && !session.HasCurrentCheckpoint) return false;
        settingsSenderOrdinaryCloseCapture = new(session.Current, CaptureSelectedAccountFlight(),
            selectedAccountSelectionIntentRevision, settingsSenderContextRevision, senderSettingsPaneRevision);
        return true;
    }
    internal bool TryConsumeSettingsSenderOrdinaryDesktopClose() => settingsSenderOrdinaryCloseCapture is { } capture &&
        CanOwnSettingsSenderOrdinaryClose && !HasPendingSettingsSenderWork &&
        ReferenceEquals(capture.Snapshot, settingsSenderRecovery?.Current) && OwnsSelectedAccountFlight(capture.Account) &&
        capture.AccountIntent == selectedAccountSelectionIntentRevision && capture.Context == settingsSenderContextRevision &&
        capture.Pane == senderSettingsPaneRevision && (!settingsSenderRawDirty ||
            CanAdmitSettingsSenderRecovery && !settingsSenderRecoveryNotificationDebt && settingsSenderRecovery?.HasCurrentCheckpoint == true);
    internal void ReleaseSettingsSenderOrdinaryDesktopClose() => settingsSenderOrdinaryCloseCapture = null;
    private Task CloseSettingsSenderRecoveryOwnership()
    {
        settingsSenderRecoveryClosed = true; settingsSenderRecovery?.CloseInput();
        return settingsSenderRecoveryProducers.CloseAsync();
    }
}
