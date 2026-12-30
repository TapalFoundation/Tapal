// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private FormRecoverySession<SettingsNotificationUnfinishedInput>? settingsNotificationRecovery;
    private readonly List<FormRecoverySession<SettingsNotificationUnfinishedInput>> settingsNotificationRetiredSessions = new();
    private readonly List<SettingsNotificationOriginalAction> settingsNotificationActions = new();
    private readonly Dictionary<SettingsNotificationRawField, SettingsNotificationOriginalRawIngress> settingsNotificationRawRequests = new();
    private IReadOnlyList<SettingsNotificationRawIngress> settingsNotificationHistoricalRawIngress = Array.Empty<SettingsNotificationRawIngress>();
    private long settingsNotificationRawRequestOrdinal;
    private readonly List<Task> settingsNotificationOriginalTasks = new();
    private readonly List<Task> settingsNotificationCompletionObservers = new();
    private readonly List<object> settingsNotificationRecoveryOriginalFacts = new();
    private readonly List<ProfileDocumentMutationOwnership.MutationSettlement> settingsNotificationFreshPolicySettlements = new();
    private IReadOnlyList<SettingsNotificationActionObservation> settingsNotificationHistoricalActions = Array.Empty<SettingsNotificationActionObservation>();
    private SettingsNotificationRawFields? settingsNotificationOriginalPolicy, settingsNotificationLatestPolicy;
    private bool settingsNotificationRawDirty, settingsNotificationRecoveryBusy, settingsNotificationRecoveryClosed;
    private bool settingsNotificationNotificationDebt;
    private int settingsNotificationRawIngressDepth, settingsNotificationRawProjectionDepth;
    private long settingsNotificationContextRevision, settingsNotificationActionOrdinal;
    private Exception? settingsNotificationBookkeepingFailure;
    private object? settingsNotificationFirstUnarchivedFact;
    private IAsyncDisposable? settingsNotificationRetainedOperation;
    private ProfileDocumentMutationOwnership.MutationSettlement? settingsNotificationRecoverySettlement;
    private Task? settingsNotificationFullRecoveryTask;
    private Task? settingsNotificationFreshPolicyTask;
    private ProfileDocumentMutationOwnership.MutationSettlement? settingsNotificationLatestFreshPolicySettlement;
    private object? settingsNotificationFreshPolicyResult;
    private Exception? settingsNotificationFreshPolicyFailure, settingsNotificationRecoveryReportingFailure;
    private Exception? settingsNotificationCompletionNotificationFailure;
    private Task? settingsNotificationLatestCompletionObserver;
    private FormRecoverySession<SettingsNotificationUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<SettingsNotificationUnfinishedInput>>>? settingsNotificationReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<SettingsNotificationUnfinishedInput>>? settingsNotificationBoundCheckpoint;
    private SettingsNotificationCloseCapture? settingsNotificationOrdinaryCloseCapture;
    private string settingsNotificationRecoveryStatus = "";

    private sealed record SettingsNotificationCloseCapture(FormRecoverySnapshot<SettingsNotificationUnfinishedInput>? Snapshot,
        SelectedAccountFlight Account, long AccountStorage, long Context, NotificationEditorPresentationWitness Presentation);

    private sealed class SettingsNotificationOriginalAction(SettingsNotificationActionKind kind,
        NotificationPreferences admitted, SettingsNotificationRawFields requested, long ordinal,
        SelectedAccountFlight account, long accountStorage, long context, NotificationEditorPresentationWitness presentation)
    {
        internal readonly SettingsNotificationActionKind Kind = kind;
        internal readonly NotificationPreferences AdmittedPolicy = admitted;
        internal readonly SettingsNotificationRawFields RequestedRaw = requested;
        internal readonly SelectedAccountFlight EntryAccount = account;
        internal readonly long EntryAccountStorage = accountStorage, EntryContext = context;
        internal readonly NotificationEditorPresentationWitness EntryPresentation = presentation;
        internal SettingsNotificationRawFields? BodyBackingRaw;
        internal bool BodyEntered, RefusedBeforeBody;
        internal readonly long Ordinal = ordinal;
        internal FormRecoverySession<SettingsNotificationUnfinishedInput>? Session;
        internal FormRecoverySession<SettingsNotificationUnfinishedInput>.OriginalAction? Frame;
        internal Task? ActualFullTask;
        internal ProfileDocumentMutationOwnership.MutationSettlement? OriginalDomainSettlement;
        internal NotificationPreferences? ReturnedPolicy;
        internal bool ReturnObserved, OriginalVoidBodyReturned;
        internal bool? SoundValidationReturned, BadgeReturned, MailReminderReturned, TaskReminderReturned;
        internal Exception? FirstFailure, ReportingFailure;
        internal object? FirstUnarchivedFact;
        internal readonly List<object> OriginalFacts = new();
        internal readonly List<Exception> ActualFailures = new();
    }
    private sealed class SettingsNotificationOriginalRawIngress(SettingsNotificationRawIngress captured, object? actualRequestedValue)
    {
        internal SettingsNotificationRawIngress Current = captured;
        internal readonly object? ActualRequestedValue = actualRequestedValue;
    }
    private sealed record SettingsNotificationEntryRefusal(SettingsNotificationOriginalAction OriginalReceiver,
        bool BodyEntered, string Reason);

    private bool CanPresentNotificationDraft => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !settingsNotificationRecoveryClosed && statusPresentationActor?.IsHeadless != true &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
    private bool CanAdmitNotificationRawAction => !disposed && !settingsNotificationRecoveryClosed &&
        settingsNotificationRawIngressDepth == 0 && !settingsNotificationRecoveryBusy &&
        Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0 && !HasUnstoredNotificationRequestedInput();
    private bool HasUnstoredNotificationRequestedInput()
    {
        var backing = CaptureNotificationRaw();
        return NotificationRawIngressDescriptions().Any(request => !request.FieldStored &&
            SettingsNotificationUnfinishedWorkContract.ApplyRequestedField(backing, request) != backing);
    }
    private IEnumerable<SettingsNotificationRawIngress> NotificationRawIngressDescriptions() =>
        settingsNotificationHistoricalRawIngress.Where(request => !settingsNotificationRawRequests.ContainsKey(request.Field))
            .Concat(settingsNotificationRawRequests.Values.Select(original => original.Current)).OrderBy(request => request.HistoricalOrdinal);
    private bool HasPendingNotificationRecoveryOwners => settingsNotificationRecoveryBusy ||
        settingsNotificationRetainedOperation is not null || settingsNotificationBookkeepingFailure is not null ||
        settingsNotificationFullRecoveryTask is { IsCompleted: false } || settingsNotificationOriginalTasks.Any(task => !task.IsCompleted) ||
        settingsNotificationFreshPolicySettlements.Any(settlement => !(settlement.ManagedWriterRetirementConfirmed || settlement.KnownOrdinaryUnbound)) ||
        settingsNotificationLatestFreshPolicySettlement is { ManagedWriterRetirementConfirmed: false, KnownOrdinaryUnbound: false } ||
        settingsNotificationActions.Any(action => action.ReportingFailure is not null ||
            action.OriginalDomainSettlement is { } settlement && !(settlement.ManagedWriterRetirementConfirmed || settlement.KnownOrdinaryUnbound));
    private IEnumerable<SettingsNotificationOriginalAction> CurrentNotificationActions =>
        settingsNotificationRecovery is { } session
            ? settingsNotificationActions.Where(action => ReferenceEquals(action.Session, session))
            : Enumerable.Empty<SettingsNotificationOriginalAction>();
    public bool IsNotificationDraftRecoveryConfigured => settingsNotificationUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public string NotificationDraftRecoveryStatus => settingsNotificationRecoveryStatus.Length == 0 && !IsNotificationDraftRecoveryConfigured
        ? NotificationDraftText("held") : settingsNotificationRecoveryStatus;
    public string NotificationDraftCheckLabel => NotificationDraftText("check.label");
    public string NotificationDraftKeepLabel => NotificationDraftText("keep.label");
    public string NotificationDraftResumeLabel => NotificationDraftText("resume.label");
    public string NotificationDraftDiscardLabel => NotificationDraftText("discard.label");
    public string NotificationDraftHelpText => NotificationDraftText("help");
    private string NotificationDraftText(string key) => ShellLocalization["settings.notification-recovery." + key].Text;
    public bool CanCheckNotificationDraft => CanPresentNotificationDraft && !notificationEditorOperationClosed &&
        IsNotificationDraftRecoveryConfigured && !HasPendingNotificationRecoveryOwners && settingsNotificationRawIngressDepth == 0 &&
        Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0;
    public bool CanKeepNotificationDraft => CanCheckNotificationDraft && settingsNotificationRawDirty;
    public bool CanResumeNotificationDraft => CanCheckNotificationDraft && !settingsNotificationRawDirty && !CurrentNotificationActions.Any();
    public bool CanDiscardNotificationDraft => CanKeepNotificationDraft &&
        settingsNotificationHistoricalActions.All(item => item.ReturnObserved && !item.FailedUnknown &&
            (!item.ManagedWriterRetirementRequired || item.ManagedWriterRetirementObserved)) &&
        CurrentNotificationActions.All(action => action.Frame is { OriginalReturnObserved: true, FirstFailure: null } &&
            (action.ActualFullTask is { IsCompletedSuccessfully: true } ||
                action.Kind == SettingsNotificationActionKind.CancelPreview && action.OriginalVoidBodyReturned) && action.FirstFailure is null);

    private SettingsIdentitySelectedAccount? CaptureNotificationDraftAccount() => selectedAccount is null ? null :
        new(selectedAccount.Id, selectedAccount.AccountIncarnationId, selectedAccount.Name,
            selectedAccount.Provider, selectedAccount.Address, selectedAccount.IsUnified, selectedAccount.IsLocalArchive);
    private SettingsNotificationRawFields CaptureNotificationRaw() => SettingsNotificationUnfinishedWorkContract.Describe(CaptureNotificationEditorDraft());
    private SettingsNotificationUnfinishedInput CaptureNotificationUnfinishedInput(SettingsNotificationActionKind kind = SettingsNotificationActionKind.None) =>
        new(1, SelectedSettingsSection, CaptureNotificationDraftAccount(), CaptureNotificationRaw(),
            Array.AsReadOnly(NotificationRawIngressDescriptions().ToArray()),
            settingsNotificationOriginalPolicy, settingsNotificationLatestPolicy, notificationPreferencesRecovered,
            notificationEditorReceiptNeedsReload, notificationEditorObservationNeedsReview,
            notificationPermissionRequestOutcomeUncertain, kind,
            Array.AsReadOnly(settingsNotificationHistoricalActions.Concat(CurrentNotificationActions.Select(action => new SettingsNotificationActionObservation(
                action.Ordinal, action.Kind, action.RequestedRaw, action.BodyBackingRaw, action.BodyEntered, action.RefusedBeforeBody,
                action.ReturnedPolicy is null ? null : SettingsNotificationUnfinishedWorkContract.Describe(action.ReturnedPolicy),
                action.ReturnObserved, action.FirstFailure is not null, action.SoundValidationReturned, action.BadgeReturned,
                action.MailReminderReturned, action.TaskReminderReturned,
                action.OriginalDomainSettlement is { ActualWriter: not null },
                action.OriginalDomainSettlement?.ManagedWriterRetirementConfirmed == true))).ToArray()));

    private FormRecoverySession<SettingsNotificationUnfinishedInput> AcceptNotificationUnfinishedInput(
        SettingsNotificationActionKind kind = SettingsNotificationActionKind.None)
    {
        var input = SettingsNotificationUnfinishedWorkContract.CaptureInput(CaptureNotificationUnfinishedInput(kind));
        if (settingsNotificationRecovery is null)
            settingsNotificationRecovery = new(this, input, settingsNotificationUnfinishedWorkService?.Store);
        else settingsNotificationRecovery.AcceptInput(input);
        return settingsNotificationRecovery;
    }
    private void InvalidateNotificationUnfinishedInput()
    {
        settingsNotificationContextRevision = checked(settingsNotificationContextRevision + 1);
        settingsNotificationOrdinaryCloseCapture = null;
    }
    private void CaptureAcceptedNotificationUnfinishedInput()
    {
        settingsNotificationRawDirty = true; settingsNotificationNotificationDebt = true;
        settingsNotificationOrdinaryCloseCapture = null;
        try { AcceptNotificationUnfinishedInput(); }
        catch (Exception error) { settingsNotificationBookkeepingFailure ??= error; throw; }
    }
    private SettingsNotificationOriginalRawIngress CaptureNotificationRequestedRaw<T>(string name, T requested)
    {
        if (!Enum.TryParse<SettingsNotificationRawField>(name, out var field) || !Enum.IsDefined(field))
            throw new InvalidOperationException("This original notification field has no declared raw request projection.");
        var before = CaptureNotificationRaw();
        var sound = requested is NotificationSoundSelection selection ? selection : null;
        var ordinal = checked(settingsNotificationRawRequestOrdinal + 1);
        var captured = new SettingsNotificationRawIngress(ordinal, field, (object?)requested as string,
            requested is bool flag ? flag : null, sound is null ? null : (int)sound.Mode,
            sound?.AssetName, before, before, false, false, false);
        var original = new SettingsNotificationOriginalRawIngress(captured, requested);
        settingsNotificationRawRequests[field] = original; settingsNotificationRawRequestOrdinal = ordinal;
        try { CaptureAcceptedNotificationUnfinishedInput(); }
        catch (Exception)
        {
            original.Current = original.Current with { FailedUnknown = true }; throw;
        }
        return original;
    }
    private void ObserveNotificationRawStore(SettingsNotificationOriginalRawIngress? original)
    {
        if (original is null) return;
        original.Current = original.Current with { BackingAfter = CaptureNotificationRaw(), FieldStored = true };
        if (settingsNotificationRawRequests.TryGetValue(original.Current.Field, out var current) && ReferenceEquals(current, original))
            CaptureAcceptedNotificationUnfinishedInput();
    }
    private void SettleNotificationRawIngress(SettingsNotificationOriginalRawIngress? original, Exception? failure)
    {
        if (original is null) return;
        original.Current = original.Current with { BackingAfter = CaptureNotificationRaw(), ReturnObserved = failure is null, FailedUnknown = failure is not null };
        if (settingsNotificationRawRequests.TryGetValue(original.Current.Field, out var current) && ReferenceEquals(current, original) && !settingsNotificationRecoveryClosed)
            CaptureAcceptedNotificationUnfinishedInput();
    }
    private bool MayChangeNotificationDraftAccount(AccountNodeViewModel? next)
    {
        InvalidateNotificationUnfinishedInput();
        if (CanChangeNotificationDraftAccount(next)) return true;
        settingsNotificationRecoveryStatus = NotificationDraftText("account-held"); settingsNotificationNotificationDebt = true;
        return false;
    }
    private bool CanChangeNotificationDraftAccount(AccountNodeViewModel? next) => ReferenceEquals(next, selectedAccount) ||
        settingsNotificationRawIngressDepth == 0 && !settingsNotificationRawDirty && !HasPendingNotificationRecoveryOwners;
    private void OnNotificationDraftAccountStored()
    {
        settingsNotificationOriginalPolicy = settingsNotificationLatestPolicy;
        RotateNotificationRecoverySession();
    }
    private void RotateNotificationRecoverySession()
    {
        var prior = settingsNotificationRecovery;
        var next = new FormRecoverySession<SettingsNotificationUnfinishedInput>(this,
            SettingsNotificationUnfinishedWorkContract.CaptureInput(CaptureNotificationUnfinishedInput() with {
                ActionObservations = Array.Empty<SettingsNotificationActionObservation>() }), settingsNotificationUnfinishedWorkService?.Store);
        if (prior is not null) { settingsNotificationRetiredSessions.Add(prior); prior.CloseInput(); }
        settingsNotificationRecovery = next; settingsNotificationReadFrame = null; settingsNotificationBoundCheckpoint = null;
        settingsNotificationHistoricalActions = Array.Empty<SettingsNotificationActionObservation>();
        settingsNotificationRawRequests.Clear();
        settingsNotificationHistoricalRawIngress = Array.Empty<SettingsNotificationRawIngress>();
        settingsNotificationOrdinaryCloseCapture = null;
    }
    private void RecordNotificationReturnedPolicy(NotificationPreferences policy, bool recovered)
    {
        if (!recovered)
        {
            settingsNotificationLatestPolicy = SettingsNotificationUnfinishedWorkContract.Describe(policy);
            if (!settingsNotificationRawDirty) settingsNotificationOriginalPolicy = settingsNotificationLatestPolicy;
        }
        if (settingsNotificationRawDirty)
            try { AcceptNotificationUnfinishedInput(); }
            catch (Exception error) { settingsNotificationBookkeepingFailure ??= error; settingsNotificationNotificationDebt = true; }
    }
    private void StoreFreshNotificationAppliedReceipt(NotificationPreferences policy)
    {
        // The actual returned policy updates only the existing callback-free
        // applied baseline. Historical raw and action facts stay separate.
        SaveNotificationSettingsDraft(policy);
        notificationSettingsReceiptRevision = checked(notificationSettingsReceiptRevision + 1);
    }

    private SettingsNotificationOriginalAction? CaptureNotificationOriginalAction(SettingsNotificationActionKind kind)
    {
        if (kind == SettingsNotificationActionKind.None || statusPresentationActor?.IsHeadless == true) return null;
        var ordinal = checked(settingsNotificationActionOrdinal + 1);
        var admitted = CaptureNotificationEditorDraft();
        var original = new SettingsNotificationOriginalAction(kind, admitted, SettingsNotificationUnfinishedWorkContract.Describe(admitted), ordinal,
            CaptureSelectedAccountFlight(), selectedAccountStorageRevision, settingsNotificationContextRevision, CaptureNotificationEditorPresentation());
        settingsNotificationActions.Add(original); settingsNotificationActionOrdinal = ordinal;
        return original;
    }
    private bool WillCaptureNotificationSubmission(SettingsNotificationActionKind kind) =>
        kind != SettingsNotificationActionKind.None &&
        (!(kind is SettingsNotificationActionKind.Load or SettingsNotificationActionKind.CancelPreview) || settingsNotificationRawDirty);
    private bool TryAdmitNotificationFramedAction(SettingsNotificationActionKind kind)
    {
        if (!WillCaptureNotificationSubmission(kind)) return true;
        var descriptions = settingsNotificationHistoricalActions.Count + CurrentNotificationActions.Count();
        var submissions = settingsNotificationRecovery?.Current.ImmutablePayload.Submissions.Count ?? 0;
        if (descriptions < SettingsNotificationUnfinishedWorkContract.MaximumActionDescriptions &&
            submissions < SettingsNotificationUnfinishedWorkContract.MaximumActionDescriptions) return true;
        // Refusal precedes the original receiver, shared frame and producer. An
        // existing full history can still be checked, kept and safely resolved.
        settingsNotificationRecoveryStatus = NotificationDraftText("action-capacity");
        settingsNotificationNotificationDebt = true;
        try { if (CanPresentNotificationDraft) NotifyNotificationDraftRecovery(); }
        catch (Exception error)
        {
            settingsNotificationCompletionNotificationFailure ??= error;
            settingsNotificationNotificationDebt = true; throw;
        }
        return false;
    }
    private bool OwnsNotificationOriginalActionEntry(SettingsNotificationOriginalAction original) =>
        CanAdmitNotificationRawAction && original.EntryContext == settingsNotificationContextRevision &&
        original.EntryAccountStorage == selectedAccountStorageRevision && OwnsSelectedAccountFlight(original.EntryAccount) &&
        OwnsNotificationEditorPresentation(original.EntryPresentation);
    private void RecordNotificationActionBodyEntry(SettingsNotificationOriginalAction? original, NotificationPreferences actualBacking)
    {
        if (original is null) return;
        original.BodyBackingRaw = SettingsNotificationUnfinishedWorkContract.Describe(actualBacking);
    }
    private void CaptureNotificationActualSubmission(SettingsNotificationOriginalAction? original)
    {
        if (original is null) return;
        if (!WillCaptureNotificationSubmission(original.Kind)) return;
        if (original.Frame is not null) throw new InvalidOperationException("This notification action already owns its exact submitted raw input.");
        var input = SettingsNotificationUnfinishedWorkContract.CaptureInput(CaptureNotificationUnfinishedInput(original.Kind) with { Raw = original.RequestedRaw });
        if (settingsNotificationRecovery is null) settingsNotificationRecovery = new(this, input, settingsNotificationUnfinishedWorkService?.Store);
        else settingsNotificationRecovery.AcceptInput(input);
        var session = original.Session = settingsNotificationRecovery;
        // Pure read history cannot make a clean editor dirty. Explicit Apply or
        // Reset, and reads alongside real entered work, remain checkpointed.
        if (original.Kind is SettingsNotificationActionKind.Apply or SettingsNotificationActionKind.Reset) settingsNotificationRawDirty = true;
        try { original.Frame = session.CaptureSubmission(original); }
        catch (Exception error) { original.ReportingFailure ??= error; settingsNotificationBookkeepingFailure ??= error; throw; }
        if (original.ActualFullTask is { } full) session.RetainActionTask(original.Frame, full);
    }
    private void RetainNotificationOriginalFact(SettingsNotificationOriginalAction? action, object fact)
    {
        if (action is null) return;
        action.FirstUnarchivedFact ??= fact;
        try { action.OriginalFacts.Add(fact); if (ReferenceEquals(action.FirstUnarchivedFact, fact)) action.FirstUnarchivedFact = null; }
        catch (Exception error) { action.ReportingFailure ??= error; settingsNotificationBookkeepingFailure ??= error; }
    }
    private void RecordNotificationOriginalFailure(SettingsNotificationOriginalAction? action, object receiver, Exception error)
    {
        if (action is null) return;
        action.FirstFailure ??= error;
        try
        {
            action.ActualFailures.Add(error);
            if (action.Frame is { } frame) action.Session!.RecordActionFailure(frame, receiver, error);
        }
        catch (Exception reporting) { action.ReportingFailure ??= reporting; settingsNotificationBookkeepingFailure ??= reporting; }
    }
    private void RecordNotificationOriginalReturn(SettingsNotificationOriginalAction? action, object? returned)
    {
        if (action is null) return;
        action.ReturnObserved = true;
        if (returned is NotificationPreferences policy) action.ReturnedPolicy = policy;
        try { if (action.Frame is { } frame) action.Session!.ObserveActionReturn(frame, returned); }
        catch (Exception error) { action.ReportingFailure ??= error; settingsNotificationBookkeepingFailure ??= error; }
    }
    private ProfileDocumentMutationOwnership.MutationSettlement? RetainNotificationDomainSettlement(SettingsNotificationOriginalAction? action)
    {
        if (action is null || ProfileDocumentMutationOwnership.GetActualRetirementDomain(notificationPreferenceService) is null) return null;
        var actual = new ProfileDocumentMutationOwnership.MutationSettlement();
        action.OriginalDomainSettlement = actual; RetainNotificationOriginalFact(action, actual);
        RequireNotificationOriginalReporting(action); return actual;
    }
    private void RequireNotificationOriginalReporting(SettingsNotificationOriginalAction? action)
    {
        if (action?.ReportingFailure is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    private void CaptureNotificationOriginalActionSettlement(SettingsNotificationOriginalAction? action)
    {
        if (action?.Frame is null || !ReferenceEquals(action.Session, settingsNotificationRecovery) ||
            settingsNotificationRecoveryClosed) return;
        try { AcceptNotificationUnfinishedInput(); }
        catch (Exception error)
        {
            settingsNotificationBookkeepingFailure ??= error;
            RecordNotificationOriginalFailure(action, action, error);
            throw;
        }
    }
    private void RetainNotificationOriginalFullTask(SettingsNotificationOriginalAction? action, Task actual)
    {
        if (action is not null) action.ActualFullTask = actual;
        settingsNotificationFirstUnarchivedFact ??= actual;
        try
        {
            settingsNotificationOriginalTasks.Add(actual);
            if (ReferenceEquals(settingsNotificationFirstUnarchivedFact, actual)) settingsNotificationFirstUnarchivedFact = null;
            if (action is null) return;
            RetainNotificationOriginalFact(action, actual);
            if (action.Frame is { } frame) action.Session!.RetainActionTask(frame, actual);
        }
        catch (Exception error) { settingsNotificationBookkeepingFailure ??= error; if (action is not null) action.ReportingFailure ??= error; throw; }
    }
    private void RetainNotificationRecoveryOriginalFact(object actual)
    {
        settingsNotificationFirstUnarchivedFact ??= actual;
        try
        {
            settingsNotificationRecoveryOriginalFacts.Add(actual);
            if (ReferenceEquals(settingsNotificationFirstUnarchivedFact, actual)) settingsNotificationFirstUnarchivedFact = null;
        }
        catch (Exception error) { settingsNotificationBookkeepingFailure ??= error; throw; }
    }
    private void ObserveNotificationOriginalCompletion(Task actual)
    {
        // Observation is separate from the EXACT encompassing product Task. It
        // makes command captions current only after that Task really settles.
        var observer = settingsNotificationLatestCompletionObserver = ObserveAsync();
        RetainNotificationRecoveryOriginalFact(observer); settingsNotificationCompletionObservers.Add(observer);
        async Task ObserveAsync()
        {
            try { await actual; }
            catch (Exception) { /* Original receiver/Task retains the actual failures. */ }
            if (!CanPresentNotificationDraft) return;
            try
            {
                await InvokeBackgroundOwnedUiTaskAsync(() =>
                {
                    if (CanPresentNotificationDraft) NotifyNotificationDraftRecovery();
                    return Task.CompletedTask;
                });
            }
            catch (Exception error) { settingsNotificationCompletionNotificationFailure ??= error; settingsNotificationNotificationDebt = true; throw; }
        }
    }
    private async Task<(NotificationPreferences Preferences, bool Recovered)> ReadFreshNotificationDraftPolicyAsync()
    {
        var settlement = settingsNotificationLatestFreshPolicySettlement = new ProfileDocumentMutationOwnership.MutationSettlement();
        RetainNotificationRecoveryOriginalFact(settlement);
        settingsNotificationFreshPolicySettlements.Add(settlement);
        var actual = notificationPreferenceService.LoadWithStatusAsync(CancellationToken.None, settlement);
        settingsNotificationFreshPolicyTask = actual;
        RetainNotificationRecoveryOriginalFact(actual);
        try
        {
            var returned = await actual;
            settingsNotificationFreshPolicyResult = returned; RetainNotificationRecoveryOriginalFact(returned);
            if (!(settlement.ManagedWriterRetirementConfirmed || settlement.KnownOrdinaryUnbound))
                throw new InvalidOperationException("The original saved notification policy read retirement remains unconfirmed.");
            return returned;
        }
        catch (Exception error)
        {
            settingsNotificationFreshPolicyFailure ??= error;
            try { RetainNotificationRecoveryOriginalFact(error); }
            catch (Exception reporting) { settingsNotificationRecoveryReportingFailure ??= reporting; }
            throw;
        }
    }

    private bool NotifyNotificationDraftRecovery(Func<bool>? continuation = null)
    {
        var context = settingsNotificationContextRevision; var language = LocalizationCaptionRevision;
        bool Current() => continuation?.Invoke() != false && CanPresentNotificationDraft &&
            context == settingsNotificationContextRevision && language == LocalizationCaptionRevision;
        settingsNotificationNotificationDebt = true;
        foreach (var name in new[] { nameof(NotificationDraftRecoveryStatus), nameof(IsNotificationDraftRecoveryConfigured),
            nameof(CanCheckNotificationDraft), nameof(CanKeepNotificationDraft), nameof(CanResumeNotificationDraft), nameof(CanDiscardNotificationDraft),
            nameof(NotificationDraftCheckLabel), nameof(NotificationDraftKeepLabel), nameof(NotificationDraftResumeLabel),
            nameof(NotificationDraftDiscardLabel), nameof(NotificationDraftHelpText) })
        {
            if (!Current()) return false;
            OnPropertyChanged(name);
        }
        foreach (var command in new[] { CheckNotificationDraftCommand, KeepNotificationDraftCommand, ResumeNotificationDraftCommand, DiscardNotificationDraftCommand })
        {
            if (!Current()) return false;
            command.NotifyCanExecuteChanged();
        }
        if (!Current()) return false;
        settingsNotificationNotificationDebt = false; return true;
    }

    private async Task<FormRecoverySession<SettingsNotificationUnfinishedInput>.Completion<TResult>> RunNotificationRecoveryReservation<TResult>(
        FormRecoverySession<SettingsNotificationUnfinishedInput> session,
        FormRecoverySession<SettingsNotificationUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        if (frame.OriginalOperation is not { } original) return session.Inspect(frame);
        settingsNotificationRetainedOperation = original;
        var settlement = settingsNotificationRecoverySettlement = new ProfileDocumentMutationOwnership.MutationSettlement();
        RetainNotificationRecoveryOriginalFact(original); RetainNotificationRecoveryOriginalFact(settlement);
        try
        {
            var full = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(settingsNotificationUnfinishedWorkService, original, settlement);
            settingsNotificationFullRecoveryTask = full; RetainNotificationRecoveryOriginalFact(full); await full;
            if (settlement.ActualOriginalOperationTask is not Task<TResult> start)
                throw new InvalidOperationException("The original notification recovery Start task is not retained.");
            session.RetainStartTask(frame, start);
            var returned = session.Inspect(frame);
            settingsNotificationRetainedOperation = null; settingsNotificationRecoverySettlement = null;
            return returned;
        }
        catch (Exception error)
        {
            settingsNotificationBookkeepingFailure ??= error;
            if (settlement.ActualOriginalOperationTask is Task<TResult> start) session.RetainStartTask(frame, start);
            try { session.RecordReservationFailure(frame, settlement, error); }
            catch (Exception reporting) { settingsNotificationRecoveryReportingFailure ??= reporting; }
            throw;
        }
    }
    private Task StartNotificationDraftRecovery(Func<FormRecoverySession<SettingsNotificationUnfinishedInput>, Func<bool>, Task> body)
    {
        if (!CanCheckNotificationDraft) return Task.CompletedTask;
        var session = settingsNotificationRecovery ?? AcceptNotificationUnfinishedInput();
        var snapshot = session.Current; var context = settingsNotificationContextRevision;
        var account = CaptureSelectedAccountFlight(); var storage = selectedAccountStorageRevision;
        settingsNotificationRecoveryBusy = true; settingsNotificationOrdinaryCloseCapture = null;
        try { return TrackNotificationEditorOperation(async _ =>
        {
            Exception? first = null;
            try
            {
                bool Current() => CanPresentNotificationDraft && ReferenceEquals(session, settingsNotificationRecovery) &&
                    ReferenceEquals(snapshot, session.Current) && context == settingsNotificationContextRevision &&
                    storage == selectedAccountStorageRevision && OwnsSelectedAccountFlight(account);
                if (Current()) await body(session, Current);
            }
            catch (Exception error) { first = error; throw; }
            finally
            {
                settingsNotificationRecoveryBusy = false;
                try { if (CanPresentNotificationDraft) NotifyNotificationDraftRecovery(); }
                catch (Exception error)
                {
                    settingsNotificationRecoveryReportingFailure ??= error; settingsNotificationNotificationDebt = true;
                    if (first is null) throw;
                }
            }
        }, allowRecoveryOperation: true); }
        catch (Exception error)
        {
            settingsNotificationRecoveryBusy = false; settingsNotificationBookkeepingFailure ??= error;
            try { RetainNotificationRecoveryOriginalFact(error); }
            catch (Exception reporting) { settingsNotificationRecoveryReportingFailure ??= reporting; }
            throw;
        }
    }
    private async Task<bool> ReadNotificationDraftCheckpoint(FormRecoverySession<SettingsNotificationUnfinishedInput> session, Func<bool> current)
    {
        if (!current()) return false;
        settingsNotificationReadFrame = session.ReserveRead();
        var result = await RunNotificationRecoveryReservation(session, settingsNotificationReadFrame);
        if (!current()) return false;
        settingsNotificationRecoveryStatus = NotificationDraftText(result.Disposition != FormRecoveryCompletion.CurrentObservation ? "held" :
            result.ObservedRecord?.State == VersionedDocumentState.Active ? "found" : "empty");
        return result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }
    private async Task KeepNotificationDraftCheckpoint(FormRecoverySession<SettingsNotificationUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadNotificationDraftCheckpoint(session, current) || !current()) return;
        var observed = settingsNotificationReadFrame!.ActualReturnedRecord!;
        if (observed.State == VersionedDocumentState.Active && !MatchesNotificationBoundCheckpoint(settingsNotificationReadFrame.ActualKnownOutcome?.Observation))
        { settingsNotificationRecoveryStatus = NotificationDraftText("other"); return; }
        var id = observed.State == VersionedDocumentState.Active ? observed.RecordIdentity! : Guid.NewGuid().ToString("N");
        var frame = session.ReserveKeep(id);
        var result = await RunNotificationRecoveryReservation(session, frame);
        var expected = settingsNotificationReadFrame.ActualKnownOutcome?.Observation;
        if (result.KnownOutcome is { Disposition: DocumentChangeDisposition.ReplacedVerified, PublishedAndVerified: { } verified } outcome &&
            ReferenceEquals(outcome.MatchedOriginal, expected) && verified.Record.State == VersionedDocumentState.Active &&
            verified.Record.RecordIdentity == id && verified.Record.Revision == (expected?.Record.Revision ?? 0) + 1 &&
            SettingsNotificationUnfinishedWorkDocumentCodec.EquivalentPayload(verified.Record.ImmutablePayload!, frame.Snapshot.ImmutablePayload))
            settingsNotificationBoundCheckpoint = verified;
        if (current()) settingsNotificationRecoveryStatus = NotificationDraftText(result.Disposition == FormRecoveryCompletion.CurrentCheckpoint ? "kept" : "changed");
    }
    [RelayCommand(CanExecute = nameof(CanCheckNotificationDraft))]
    private Task CheckNotificationDraftAsync() => StartNotificationDraftRecovery(async (session, current) => { _ = await ReadNotificationDraftCheckpoint(session, current); });
    [RelayCommand(CanExecute = nameof(CanKeepNotificationDraft))]
    private Task KeepNotificationDraftAsync() => !CanKeepNotificationDraft ? Task.CompletedTask : StartNotificationDraftRecovery(KeepNotificationDraftCheckpoint);
    [RelayCommand(CanExecute = nameof(CanResumeNotificationDraft))]
    private Task ResumeNotificationDraftAsync() => !CanResumeNotificationDraft ? Task.CompletedTask : StartNotificationDraftRecovery(async (session, current) =>
    {
        if (!await ReadNotificationDraftCheckpoint(session, current) || !current() ||
            settingsNotificationReadFrame?.ActualReturnedRecord is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
        var input = SettingsNotificationUnfinishedWorkContract.Capture(payload).ImmutableRawInput;
        var expected = input.LatestReturnedPolicy ?? input.OriginalReturnedPolicy;
        var freshRead = ReadFreshNotificationDraftPolicyAsync();
        RetainNotificationRecoveryOriginalFact(freshRead);
        var fresh = await freshRead;
        if (!current() || fresh.Recovered || expected is null ||
            expected != SettingsNotificationUnfinishedWorkContract.Describe(fresh.Preferences) ||
            input.SelectedAccount != CaptureNotificationDraftAccount())
        { if (current()) settingsNotificationRecoveryStatus = NotificationDraftText("original-changed"); return; }
        if (!session.Resume(settingsNotificationReadFrame)) return;
        settingsNotificationRawDirty = true; settingsNotificationBoundCheckpoint = settingsNotificationReadFrame.ActualKnownOutcome?.Observation;
        settingsNotificationOriginalPolicy = input.OriginalReturnedPolicy; settingsNotificationLatestPolicy = expected;
        settingsNotificationHistoricalActions = input.ActionObservations;
        settingsNotificationRawRequests.Clear();
        settingsNotificationHistoricalRawIngress = input.RawIngress; // descriptions, never recreated original receivers
        settingsNotificationRawRequestOrdinal = input.RawIngress.Count == 0 ? 0 : input.RawIngress[^1].HistoricalOrdinal;
        settingsNotificationActionOrdinal = input.ActionObservations.Count == 0 ? 0 : input.ActionObservations[^1].HistoricalOrdinal;
        StoreFreshNotificationAppliedReceipt(fresh.Preferences);
        var resumedRaw = input.Raw;
        foreach (var request in input.RawIngress)
            if (!request.FieldStored) resumedRaw = SettingsNotificationUnfinishedWorkContract.ApplyRequestedField(resumedRaw, request);
        if (ProjectResumedNotificationRaw(resumedRaw))
            settingsNotificationRecoveryStatus = NotificationDraftText(payload.Submissions.Any(item => item.Description != FormSubmissionDescription.Returned) ? "review-action" : "resumed");
    });
    private bool ProjectResumedNotificationRaw(SettingsNotificationRawFields raw)
    {
        // Complete memory store precedes every observer. These assignments never
        // enter preference writes, permission, preview, import or native effects.
        notificationBadgeMode = raw.BadgeMode!; notificationPrivacyMode = raw.PrivacyMode!; notificationFocusMode = raw.FocusMode!;
        notificationQuietHoursEnabled = raw.QuietHoursEnabled; notificationQuietHoursStart = raw.QuietHoursStart!; notificationQuietHoursEnd = raw.QuietHoursEnd!;
        notifyPriorityPeople = raw.NotifyPriorityPeople; notifyFollowUps = raw.NotifyFollowUps; notifyCleanupSummaries = raw.NotifyCleanupSummaries;
        notifyTransactions = raw.NotifyTransactions; notifyNewslettersAndPromotions = raw.NotifyNewslettersAndPromotions;
        notifyAccountHealth = raw.NotifyAccountHealth; notifySendAndDraftFailures = raw.NotifySendAndDraftFailures;
        notifySecurityAlerts = raw.NotifySecurityAlerts; notifyDailyBrief = raw.NotifyDailyBrief;
        draftNotificationSound = new((NotificationSoundMode)raw.SoundMode, raw.SoundAssetName);
        notificationSoundDraftStorageRevision = checked(notificationSoundDraftStorageRevision + 1);
        notificationSoundIntentRevision = checked(notificationSoundIntentRevision + 1);
        notificationEditorIntentRevision = checked(notificationEditorIntentRevision + 1);
        lastImportedSoundAdmission = null; lastImportedSoundAdmitted = false;
        hasNotificationSettingsPendingChanges = NotificationSettingsHasPendingState();
        if (settingsNotificationRawDirty && settingsNotificationRecovery!.Current.ImmutablePayload.ImmutableRawInput.Raw != CaptureNotificationRaw())
            AcceptNotificationUnfinishedInput(); // explicit Resume's newly stored draft, before every observer
        var snapshot = settingsNotificationRecovery!.Current; var context = settingsNotificationContextRevision;
        foreach (var name in new[] { nameof(NotificationBadgeMode), nameof(NotificationPrivacyMode), nameof(NotificationFocusMode),
            nameof(NotificationQuietHoursEnabled), nameof(NotificationQuietHoursStart), nameof(NotificationQuietHoursEnd),
            nameof(NotifyPriorityPeople), nameof(NotifyFollowUps), nameof(NotifyCleanupSummaries), nameof(NotifyTransactions),
            nameof(NotifyNewslettersAndPromotions), nameof(NotifyAccountHealth), nameof(NotifySendAndDraftFailures),
            nameof(NotifySecurityAlerts), nameof(NotifyDailyBrief), nameof(DraftNotificationSound), nameof(HasImportedDeviceSound),
            nameof(HasNotificationSettingsPendingChanges) })
        {
            if (!CanPresentNotificationDraft || context != settingsNotificationContextRevision || !ReferenceEquals(snapshot, settingsNotificationRecovery.Current)) return false;
            OnPropertyChanged(name);
        }
        return CanPresentNotificationDraft && context == settingsNotificationContextRevision && ReferenceEquals(snapshot, settingsNotificationRecovery.Current);
    }
    [RelayCommand(CanExecute = nameof(CanDiscardNotificationDraft))]
    private Task DiscardNotificationDraftAsync() => !CanDiscardNotificationDraft ? Task.CompletedTask : StartNotificationDraftRecovery(async (session, current) =>
    {
        if (!await ReadNotificationDraftCheckpoint(session, current) || !current()) return;
        // Refuse an unavailable saved-policy read before the explicit original
        // kept document retirement. A failed read leaves its active payload intact.
        var freshRead = ReadFreshNotificationDraftPolicyAsync();
        RetainNotificationRecoveryOriginalFact(freshRead);
        var fresh = await freshRead;
        if (!current() || fresh.Recovered) { if (current()) settingsNotificationRecoveryStatus = NotificationDraftText("held"); return; }
        if (settingsNotificationBoundCheckpoint is not null)
        {
            if (!MatchesNotificationBoundCheckpoint(settingsNotificationReadFrame?.ActualKnownOutcome?.Observation))
            { settingsNotificationRecoveryStatus = NotificationDraftText("changed"); return; }
            var retired = await RunNotificationRecoveryReservation(session, session.ReserveDiscard());
            if (!current() || retired.Disposition != FormRecoveryCompletion.CurrentRetirement) return;
        }
        settingsNotificationRawDirty = false; settingsNotificationBoundCheckpoint = null;
        StoreFreshNotificationAppliedReceipt(fresh.Preferences);
        RecordNotificationReturnedPolicy(fresh.Preferences, recovered: false);
        if (ProjectResumedNotificationRaw(SettingsNotificationUnfinishedWorkContract.Describe(fresh.Preferences)))
        {
            settingsNotificationHistoricalActions = Array.Empty<SettingsNotificationActionObservation>();
            RotateNotificationRecoverySession(); settingsNotificationRecoveryStatus = NotificationDraftText("discarded");
        }
    });
    private bool MatchesNotificationBoundCheckpoint(IObservedDocumentState<FormRecoveryPayload<SettingsNotificationUnfinishedInput>>? observed) =>
        observed is not null && settingsNotificationBoundCheckpoint is { } bound &&
        ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) && ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
        observed.Record.State == bound.Record.State && observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
        observed.Record.Revision == bound.Record.Revision && observed.Record.ImmutablePayload is { } payload &&
        bound.Record.ImmutablePayload is { } original && SettingsNotificationUnfinishedWorkDocumentCodec.EquivalentPayload(payload, original);

    internal async Task<bool> PrepareNotificationDraftOrdinaryDesktopCloseAsync()
    {
        settingsNotificationOrdinaryCloseCapture = null;
        if (!CanPresentNotificationDraft || notificationEditorOperationClosed || HasPendingNotificationRecoveryOwners ||
            settingsNotificationRawIngressDepth != 0 || Volatile.Read(ref selectedAccountSelectionTransitionDepth) != 0) return false;
        if (settingsNotificationRawDirty && settingsNotificationRecovery?.HasCurrentCheckpoint != true)
        {
            if (!CanKeepNotificationDraft) return false;
            await StartNotificationDraftRecovery(KeepNotificationDraftCheckpoint);
        }
        if (!CanPresentNotificationDraft || HasPendingNotificationRecoveryOwners || settingsNotificationRawDirty &&
            (settingsNotificationNotificationDebt || settingsNotificationRecovery?.HasCurrentCheckpoint != true)) return false;
        settingsNotificationOrdinaryCloseCapture = new(settingsNotificationRecovery?.Current, CaptureSelectedAccountFlight(),
            selectedAccountStorageRevision, settingsNotificationContextRevision, CaptureNotificationEditorPresentation());
        return true;
    }
    internal bool TryConsumeNotificationDraftOrdinaryDesktopClose() => settingsNotificationOrdinaryCloseCapture is { } captured &&
        CanPresentNotificationDraft && !notificationEditorOperationClosed && !HasPendingNotificationRecoveryOwners && settingsNotificationRawIngressDepth == 0 &&
        Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0 && ReferenceEquals(captured.Snapshot, settingsNotificationRecovery?.Current) &&
        captured.Context == settingsNotificationContextRevision && captured.AccountStorage == selectedAccountStorageRevision &&
        OwnsSelectedAccountFlight(captured.Account) && OwnsNotificationEditorPresentation(captured.Presentation) &&
        (!settingsNotificationRawDirty || !settingsNotificationNotificationDebt && settingsNotificationRecovery?.HasCurrentCheckpoint == true);
    internal void ReleaseNotificationDraftOrdinaryDesktopClose() => settingsNotificationOrdinaryCloseCapture = null;
    private Task CloseNotificationDraftRecoveryOwnership()
    {
        settingsNotificationRecoveryClosed = true; settingsNotificationRecovery?.CloseInput();
        foreach (var session in settingsNotificationRetiredSessions) session.CloseInput();
        return Task.WhenAll(settingsNotificationOriginalTasks.Concat(settingsNotificationCompletionObservers)
            .Concat(settingsNotificationFullRecoveryTask is { } task ? new[] { task } : Array.Empty<Task>())
            .Concat(settingsNotificationFirstUnarchivedFact is Task partial ? new[] { partial } : Array.Empty<Task>())
            .Concat(settingsNotificationLatestCompletionObserver is { } last ? new[] { last } : Array.Empty<Task>()));
    }
}
