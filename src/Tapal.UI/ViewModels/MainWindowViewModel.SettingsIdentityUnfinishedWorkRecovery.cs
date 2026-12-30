// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly FilesPageProducerCoordinator settingsIdentityRecoveryProducers = new(1);
    private bool settingsIdentityRecoveryClosed, settingsIdentityRecoveryBusy, settingsIdentitySaveAdmissionStarting;
    private Task? settingsIdentityRecoveryProducer, settingsIdentityActualSaveProducer;
    private long settingsIdentityRawRevision, settingsIdentityContextRevision;
    private bool settingsIdentityRawDirty, settingsIdentityCheckpointDebt, settingsIdentityCloseProofInvalidated;
    private bool settingsIdentityRecoveryNotificationDebt;
    private string settingsIdentityRecoveryStatus = "";
    private Exception? settingsIdentityRecoveryFailure;
    private IAsyncDisposable? settingsIdentityRetainedOperation;
    private ProfileDocumentMutationOwnership.MutationSettlement? settingsIdentityRetainedSettlement;
    private object? settingsIdentityActualRecoveryOutcome;
    private IObservedDocumentState<SettingsIdentityUnfinishedWorkPayload>? settingsIdentityObservation, settingsIdentityBoundCheckpoint;
    private AccountNodeViewModel? settingsIdentityBoundAccount;
    private long settingsIdentityBoundRawRevision, settingsIdentityBoundContextRevision;
    private SettingsIdentityConfigurationObservation settingsIdentityReadBaseline = new(
        SettingsIdentityConfigurationObservationKind.Unobserved, null);
    private SettingsIdentitySubmittedSave? settingsIdentityPriorSave;
    private SettingsIdentitySubmittedSave? settingsIdentityLiveSubmission;
    private SettingsIdentityUnfinishedInput? settingsIdentityAcceptedInput;
    private int settingsIdentityRecoveryProjectionDepth;
    private long settingsIdentityRecoveryProjectionRawRevision;
    private SettingsIdentityOwnerCapture? settingsIdentityOrdinaryCloseCapture;

    private sealed record SettingsIdentityOwnerCapture(
        SelectedAccountFlight Account, long AccountIntent, long EditRevision, long RawRevision,
        long ContextRevision, long PaneRevision, string Section,
        SettingsIdentityUnfinishedWorkPayload Payload);

    private bool CanAdmitSettingsIdentityRecovery => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !settingsIdentityRecoveryClosed && !mailContentActorHandoffUnavailable &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor && !statusPresentationActor.IsHeadless);
    private bool HasPendingSettingsIdentitySave => settingsIdentitySaveAdmissionStarting ||
        settingsIdentityActualSaveProducer is { IsCompleted: false };
    private bool HasUnsettledSettingsIdentityRecovery => settingsIdentityRetainedOperation is not null ||
        settingsIdentityRecoveryFailure is not null;
    private bool HasUnresolvedSettingsIdentitySave => settingsIdentityPriorSave?.Observation is
        SettingsIdentitySaveObservationKind.NotInvoked or SettingsIdentitySaveObservationKind.OutcomeUnknown;
    public bool IsSettingsIdentityRecoveryConfigured => settingsIdentityUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public bool HasKeptIdentityDraft => settingsIdentityObservation?.Record.State == VersionedDocumentState.Active;
    public string SettingsIdentityRecoveryStatus => settingsIdentityRecoveryStatus.Length == 0 && !IsSettingsIdentityRecoveryConfigured
        ? IdentityRecoveryText("held") : settingsIdentityRecoveryStatus;
    public bool CanCheckIdentityDraft => CanAdmitSettingsIdentityRecovery && !ClientSettings.IsIdentityInputTransitionInProgress && IsSettingsComposingSection &&
        IsSettingsIdentityRecoveryConfigured && !settingsIdentityRecoveryBusy && !HasPendingSettingsIdentitySave &&
        !HasUnsettledSettingsIdentityRecovery;
    public bool CanKeepIdentityDraft => CanCheckIdentityDraft && settingsIdentityRawDirty;
    public bool CanResumeIdentityDraft => CanCheckIdentityDraft && !settingsIdentityRawDirty &&
        !HasUnresolvedSettingsIdentitySave;
    public bool CanDiscardIdentityDraft => CanCheckIdentityDraft && !HasUnresolvedSettingsIdentitySave &&
        (settingsIdentityRawDirty || HasKeptIdentityDraft);
    public bool CanSaveIdentitySettings => CanAdmitSettingsIdentityRecovery && settingsIdentityRecoveryProjectionDepth == 0 && !ClientSettings.IsIdentityInputTransitionInProgress && !settingsIdentityRecoveryBusy &&
        !HasPendingSettingsIdentitySave && !HasUnresolvedSettingsIdentitySave;
    public string IdentityDraftCheckLabel => IdentityRecoveryText("check.label");
    public string IdentityDraftKeepLabel => IdentityRecoveryText("keep.label");
    public string IdentityDraftResumeLabel => IdentityRecoveryText("resume.label");
    public string IdentityDraftDiscardLabel => IdentityRecoveryText("discard.label");
    public string IdentityDraftHelpText => IdentityRecoveryText("help");
    private string IdentityRecoveryText(string key) => ShellLocalization["settings.identity-recovery." + key].Text;

    private void InitializeSettingsIdentityRecoveryOwnership()
    {
        ClientSettings.BindIdentityRecoveryCapture(CaptureAcceptedSettingsIdentityRaw, OnSettingsIdentityTransitionExited);
        ClientSettings.PropertyChanged += OnSettingsIdentityRawPublished;
    }

    // The original field has already stored its exact input. This hook is pure
    // memory and runs before its PropertyChanged observers, including throws.
    private void CaptureAcceptedSettingsIdentityRaw(long editRevision, bool ownedProjection)
    {
        if (ownedProjection && settingsIdentityRecoveryProjectionDepth == 0) return;
        // The actual field is already stored. Refuse clean/old-frame credit
        // even if the complete copied frame cannot be captured below.
        settingsIdentityRawDirty = true;
        settingsIdentityCloseProofInvalidated = true;
        settingsIdentityRecoveryNotificationDebt = true;
        settingsIdentityOrdinaryCloseCapture = null;
        settingsIdentityAcceptedInput = null;
        try
        {
            settingsIdentityRawRevision = checked(settingsIdentityRawRevision + 1);
            if (ownedProjection) settingsIdentityRecoveryProjectionRawRevision = settingsIdentityRawRevision;
            settingsIdentityAcceptedInput = CaptureSettingsIdentityInput();
        }
        catch (Exception error)
        {
            settingsIdentityRecoveryFailure ??= error;
            throw;
        }
    }

    // The original setter has released outermost transition custody. This
    // optional presentation tail never replaces its genuine first return/fault.
    private void OnSettingsIdentityTransitionExited()
    {
        try { if (CanAdmitSettingsIdentityRecovery) NotifySettingsIdentityRecovery(); }
        catch (Exception error)
        {
            settingsIdentityRecoveryNotificationDebt = true;
            settingsIdentityRecoveryFailure ??= error;
        }
    }

    private void OnSettingsIdentityRawPublished(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(MailClientSettingsViewModel.SignatureHtml) or nameof(MailClientSettingsViewModel.Aliases) or
            nameof(MailClientSettingsViewModel.RecipientIdentityId) or nameof(MailClientSettingsViewModel.AutomaticCc) or
            nameof(MailClientSettingsViewModel.AutomaticBcc))) return;
        var revision = settingsIdentityRawRevision;
        NotifySettingsIdentityRecovery(() => revision == settingsIdentityRawRevision && CanAdmitSettingsIdentityRecovery);
    }

    private bool NotifySettingsIdentityRecovery(Func<bool>? current = null)
    {
        var raw = settingsIdentityRawRevision; var context = settingsIdentityContextRevision;
        var edit = ClientSettings.IdentityEditRevision; var pane = senderSettingsPaneRevision;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var language = LocalizationCaptionRevision;
        bool Owns() => current?.Invoke() != false && raw == settingsIdentityRawRevision &&
            context == settingsIdentityContextRevision && edit == ClientSettings.IdentityEditRevision &&
            pane == senderSettingsPaneRevision && accountIntent == selectedAccountSelectionIntentRevision &&
            language == LocalizationCaptionRevision && CanAdmitSettingsIdentityRecovery;
        settingsIdentityRecoveryNotificationDebt = true;
        foreach (var property in new[] { nameof(IsSettingsIdentityRecoveryConfigured), nameof(HasKeptIdentityDraft),
            nameof(SettingsIdentityRecoveryStatus), nameof(CanCheckIdentityDraft), nameof(CanKeepIdentityDraft),
            nameof(CanResumeIdentityDraft), nameof(CanDiscardIdentityDraft), nameof(CanSaveIdentitySettings), nameof(IdentityDraftCheckLabel),
            nameof(IdentityDraftKeepLabel), nameof(IdentityDraftResumeLabel), nameof(IdentityDraftDiscardLabel), nameof(IdentityDraftHelpText) })
        {
            if (!Owns()) return false;
            OnPropertyChanged(property);
        }
        foreach (var command in new[] { CheckIdentityDraftCommand, KeepIdentityDraftCommand,
            ResumeIdentityDraftCommand, DiscardIdentityDraftCommand, SaveIdentitySettingsCommand })
        {
            if (!Owns()) return false;
            command.NotifyCanExecuteChanged();
        }
        if (!Owns() || !NotifyIdentityRecipientDefaults(Owns)) return false;
        settingsIdentityRecoveryNotificationDebt = false;
        return true;
    }

    // One unfinished identity at a time. An account attempt still revokes old
    // asynchronous work, but cannot erase A in order to show account B.
    private bool MayChangeSettingsIdentityAccount(AccountNodeViewModel? next)
    {
        settingsIdentityContextRevision = checked(settingsIdentityContextRevision + 1);
        settingsIdentityOrdinaryCloseCapture = null;
        settingsIdentityCloseProofInvalidated |= settingsIdentityRawDirty;
        if (CanChangeSettingsIdentityAccount(next)) return true;
        HoldSettingsIdentityAccountTransition();
        return false;
    }

    private bool CanChangeSettingsIdentityAccount(AccountNodeViewModel? next) => !ClientSettings.IsIdentityInputTransitionInProgress &&
        (ReferenceEquals(next, selectedAccount) ||
         !settingsIdentityRawDirty && !HasPendingSettingsIdentitySave && !settingsIdentityRecoveryBusy &&
         !HasUnsettledSettingsIdentityRecovery && !HasUnresolvedSettingsIdentitySave);

    private void HoldSettingsIdentityAccountTransition()
    {
        settingsIdentityRecoveryStatus = IdentityRecoveryText("account-held");
        settingsIdentityRecoveryNotificationDebt = true;
    }

    private void OnSettingsIdentityAccountStored()
    {
        settingsIdentityReadBaseline = new(SettingsIdentityConfigurationObservationKind.Unobserved, null);
        settingsIdentityAcceptedInput = null;
    }

    private bool HoldIdentityReadForUnfinishedInput() => settingsIdentityRawDirty ||
        HasPendingSettingsIdentitySave || settingsIdentityRecoveryBusy || HasUnresolvedSettingsIdentitySave;

    private SettingsIdentityUnfinishedInput CaptureSettingsIdentityInput()
    {
        var account = selectedAccount;
        var claim = account is null ? null : new SettingsIdentitySelectedAccount(account.Id,
            account.AccountIncarnationId, account.Name, account.Provider, account.Address,
            account.IsUnified, account.IsLocalArchive);
        return new(SelectedSettingsSection, claim, ClientSettings.SignatureHtml, ClientSettings.Aliases,
            settingsIdentityReadBaseline)
        {
            RecipientIdentityId = ClientSettings.RecipientIdentityId,
            AutomaticCc = ClientSettings.AutomaticCc, AutomaticBcc = ClientSettings.AutomaticBcc
        };
    }

    private SettingsIdentityOwnerCapture CaptureSettingsIdentityOwner() => new(
        CaptureSelectedAccountFlight(), selectedAccountSelectionIntentRevision, ClientSettings.IdentityEditRevision,
        settingsIdentityRawRevision, settingsIdentityContextRevision, senderSettingsPaneRevision, SelectedSettingsSection,
        SettingsIdentityUnfinishedWorkContract.Capture(new(SettingsIdentityUnfinishedWorkContract.CurrentSchemaVersion,
            settingsIdentityRawDirty && settingsIdentityAcceptedInput is not null
                ? settingsIdentityAcceptedInput : CaptureSettingsIdentityInput(), settingsIdentityPriorSave)));

    private bool OwnsSettingsIdentityContext(SettingsIdentityOwnerCapture capture) => CanAdmitSettingsIdentityRecovery &&
        selectedAccountSelectionIntentRevision == capture.AccountIntent && OwnsSelectedAccountFlight(capture.Account) &&
        settingsIdentityContextRevision == capture.ContextRevision && senderSettingsPaneRevision == capture.PaneRevision &&
        string.Equals(SelectedSettingsSection, capture.Section, StringComparison.Ordinal);
    private bool OwnsSettingsIdentityInput(SettingsIdentityOwnerCapture capture) => OwnsSettingsIdentityContext(capture) &&
        ClientSettings.IdentityEditRevision == capture.EditRevision && settingsIdentityRawRevision == capture.RawRevision;

    private SettingsIdentitySubmittedSave CaptureSettingsIdentitySubmission(SettingsIdentityUnfinishedInput raw,
        string? signature, IReadOnlyList<string> aliases) =>
        new(raw, new AccountIdentityOverrides(signature, Array.AsReadOnly(aliases.ToArray()))
        {
            RecipientIdentityId = raw.RecipientIdentityId, RecipientCc = raw.AutomaticCc, RecipientBcc = raw.AutomaticBcc
        }, SettingsIdentitySaveObservationKind.NotInvoked, null);

    // Original reads and returned Saves may exceed recovery's declared capture
    // capacity. Retain exact non-secret facts first; bounded Keep may refuse
    // separately without changing the original operation's return or fault.
    private static SettingsIdentityConfigurationSnapshot? CopyOriginalSettingsIdentityConfiguration(StoredImapSmtpAccount? source) =>
        source is null ? null : new(source.AccountId, source.AccountIncarnationId,
            source.ProviderProfileId, source.DisplayName, source.EmailAddress,
            source.Identities is null ? null : Array.AsReadOnly(source.Identities.ToArray()),
            source.Aliases is null ? null : Array.AsReadOnly(source.Aliases.ToArray()))
        { RecipientDefaults = source.RecipientDefaults is null ? null : Array.AsReadOnly(source.RecipientDefaults.ToArray()) };

    // Pure original-read data, copied before any raw projection callback. A
    // baseline is never adopted from a later global configuration/list result.
    private void RecordSettingsIdentityReadBaseline(SelectedAccountFlight owner,
        SettingsIdentityConfigurationObservation baseline)
    {
        if (settingsIdentityRawDirty || !OwnsSelectedAccountFlight(owner)) return;
        settingsIdentityReadBaseline = baseline;
    }

    private Task StartSettingsIdentityRecovery(Func<SettingsIdentityOwnerCapture, Func<bool>, Task> body,
        bool permitOutsidePane = false)
    {
        if (!CanAdmitSettingsIdentityRecovery || ClientSettings.IsIdentityInputTransitionInProgress ||
            settingsIdentityRecoveryBusy || HasPendingSettingsIdentitySave ||
            HasUnsettledSettingsIdentityRecovery || !IsSettingsIdentityRecoveryConfigured ||
            !permitOutsidePane && !IsSettingsComposingSection) return Task.CompletedTask;
        SettingsIdentityOwnerCapture capture;
        try { capture = CaptureSettingsIdentityOwner(); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        { settingsIdentityRecoveryStatus = IdentityRecoveryText("unsupported"); NotifySettingsIdentityRecovery(); return Task.CompletedTask; }
        settingsIdentityRecoveryBusy = true; // before the original admission can call back
        try
        {
            var start = settingsIdentityRecoveryProducers.TryStartLatest(
                flight => RunSettingsIdentityRecoveryProducerAsync(flight, capture, body));
            settingsIdentityRecoveryProducer = start.Producer;
            if (start.Producer is null) settingsIdentityRecoveryBusy = false;
            return start.Producer ?? Task.CompletedTask;
        }
        catch (Exception error)
        { settingsIdentityRecoveryBusy = false; settingsIdentityRecoveryFailure ??= error; throw; }
    }

    private async Task RunSettingsIdentityRecoveryProducerAsync(FilesPageProducerCoordinator.Flight flight,
        SettingsIdentityOwnerCapture capture, Func<SettingsIdentityOwnerCapture, Func<bool>, Task> body)
    {
        try
        {
            await InvokeBackgroundOwnedUiTaskAsync(async () =>
            {
                bool Current() => flight.IsCurrent && !flight.Token.IsCancellationRequested && OwnsSettingsIdentityInput(capture);
                Exception? first = null;
                try { if (Current()) await body(capture, Current); }
                catch (Exception error) { first = error; settingsIdentityRecoveryFailure ??= error; throw; }
                finally
                {
                    settingsIdentityRecoveryBusy = false;
                    try { if (CanAdmitSettingsIdentityRecovery) NotifySettingsIdentityRecovery(); }
                    catch (Exception error) when (first is not null)
                    { settingsIdentityRecoveryFailure ??= error; settingsIdentityRecoveryNotificationDebt = true; }
                }
            });
        }
        catch (Exception error)
        {
            // Dispatch refusal has no body/finally. Its actual producer still
            // settles admission and retains the first failure for closed drain.
            settingsIdentityRecoveryBusy = false;
            settingsIdentityRecoveryFailure ??= error;
            settingsIdentityCloseProofInvalidated = true;
            throw;
        }
    }

    private async Task<TResult> RunSettingsIdentityRecoveryOperation<TResult>(IOriginalDocumentOperation<TResult> operation)
        where TResult : class
    {
        settingsIdentityRetainedOperation = operation;
        settingsIdentityRetainedSettlement = new();
        try
        {
            var returned = await ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                settingsIdentityUnfinishedWorkService, operation, settingsIdentityRetainedSettlement);
            settingsIdentityActualRecoveryOutcome = returned;
            settingsIdentityRetainedOperation = null; settingsIdentityRetainedSettlement = null;
            return returned;
        }
        catch (Exception error)
        { settingsIdentityRecoveryFailure ??= error; settingsIdentityCloseProofInvalidated = true; throw; }
    }

    private async Task<IObservedDocumentState<SettingsIdentityUnfinishedWorkPayload>?> ReadSettingsIdentityCheckpoint(Func<bool> current)
    {
        if (!current() || settingsIdentityUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service ||
            HasUnsettledSettingsIdentityRecovery) return null;
        settingsIdentityCloseProofInvalidated = true;
        var outcome = await RunSettingsIdentityRecoveryOperation(service.Store.ReserveRead());
        if (!current()) return null;
        if (outcome.Disposition != DocumentReadDisposition.Observed || outcome.Observation is not { } observed)
        { settingsIdentityRecoveryStatus = IdentityRecoveryText("held"); return null; }
        settingsIdentityObservation = observed;
        settingsIdentityRecoveryStatus = IdentityRecoveryText(observed.Record.State == VersionedDocumentState.Active ? "found" : "empty");
        return observed;
    }

    private async Task KeepSettingsIdentityCheckpoint(SettingsIdentityOwnerCapture capture, Func<bool> current)
    {
        var fresh = await ReadSettingsIdentityCheckpoint(current);
        if (!current() || fresh is null || settingsIdentityUnfinishedWorkService is not { } service) return;
        var bound = ReferenceEquals(settingsIdentityBoundAccount, capture.Account.Account) ? settingsIdentityBoundCheckpoint : null;
        if (fresh.Record.State == VersionedDocumentState.Active && bound is null)
        { settingsIdentityRecoveryStatus = IdentityRecoveryText("other"); return; }
        var expected = bound ?? fresh;
        var identity = expected.Record.State == VersionedDocumentState.Active ? expected.Record.RecordIdentity! : Guid.NewGuid().ToString("N");
        settingsIdentityCheckpointDebt = true; // before reservation/publication
        var outcome = await RunSettingsIdentityRecoveryOperation(service.Store.ReserveReplace(expected, identity, capture.Payload));
        if (outcome.Disposition != DocumentChangeDisposition.ReplacedVerified || !ReferenceEquals(outcome.MatchedOriginal, expected) ||
            outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Active } published)
        { if (current()) settingsIdentityRecoveryStatus = IdentityRecoveryText("changed"); return; }
        // This exact receiver remains the owned conditional successor even if
        // typing or an equal account intent revoked its presentation meanwhile.
        settingsIdentityObservation = settingsIdentityBoundCheckpoint = published;
        settingsIdentityBoundAccount = capture.Account.Account;
        settingsIdentityBoundRawRevision = capture.RawRevision; settingsIdentityBoundContextRevision = capture.ContextRevision;
        settingsIdentityCheckpointDebt = false;
        if (!current()) return;
        settingsIdentityCloseProofInvalidated = false;
        settingsIdentityRecoveryStatus = IdentityRecoveryText("kept");
    }

    [RelayCommand(CanExecute = nameof(CanCheckIdentityDraft))]
    private Task CheckIdentityDraftAsync() => StartSettingsIdentityRecovery(async (capture, current) =>
        { _ = await ReadSettingsIdentityCheckpoint(current); });

    [RelayCommand(CanExecute = nameof(CanKeepIdentityDraft))]
    private Task KeepIdentityDraftAsync() => !CanKeepIdentityDraft ? Task.CompletedTask :
        StartSettingsIdentityRecovery(KeepSettingsIdentityCheckpoint);

    private async Task<SettingsIdentityConfigurationSnapshot?> ObserveSettingsIdentityOriginal(
        SettingsIdentityUnfinishedInput input, Func<bool> current)
    {
        if (!current() || input.SelectedAccount is not { IsUnified: false, IsLocalArchive: false } claim ||
            string.IsNullOrWhiteSpace(claim.AccountIncarnationId) || selectedAccount is not { } live ||
            live.Id != claim.AccountId || live.AccountIncarnationId != claim.AccountIncarnationId || live.IsUnified || live.IsLocalArchive)
            return null;
        var matches = (await accountConfigurationStore.ListAsync(CancellationToken.None))
            .Where(x => x.AccountId == claim.AccountId).Take(2).ToArray();
        if (!current() || matches.Length != 1 || matches[0].AccountIncarnationId != claim.AccountIncarnationId) return null;
        return SettingsIdentityUnfinishedWorkContract.ConfigurationFrom(matches[0]);
    }

    [RelayCommand(CanExecute = nameof(CanResumeIdentityDraft))]
    private Task ResumeIdentityDraftAsync() => !CanResumeIdentityDraft ? Task.CompletedTask :
        StartSettingsIdentityRecovery(async (capture, current) =>
        {
            var observed = await ReadSettingsIdentityCheckpoint(current);
            if (!current() || observed?.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } borrowed }) return;
            var payload = SettingsIdentityUnfinishedWorkContract.Capture(borrowed);
            var original = await ObserveSettingsIdentityOriginal(payload.CurrentInput, current);
            if (!current()) return;
            if (original is null || !SettingsIdentityUnfinishedWorkContract.EquivalentConfiguration(original,
                    payload.CurrentInput.OriginalConfiguration.Configuration) &&
                !SettingsIdentityUnfinishedWorkContract.EquivalentConfiguration(original, payload.PriorSave?.ReturnedConfiguration))
            { settingsIdentityRecoveryStatus = IdentityRecoveryText("original-changed"); return; }
            var progress = new IdentitySettingsProjectionProgress(capture.EditRevision, identitySettingsStatusRevision);
            settingsIdentityReadBaseline = payload.CurrentInput.OriginalConfiguration;
            settingsIdentityPriorSave = payload.PriorSave; settingsIdentityLiveSubmission = null;
            settingsIdentityRawDirty = true; settingsIdentityCloseProofInvalidated = true;
            settingsIdentityAcceptedInput = CaptureSettingsIdentityInput();
            // The original observed receiver belongs to this explicit Resume,
            // including a partially accepted projection or a throwing observer.
            settingsIdentityObservation = settingsIdentityBoundCheckpoint = observed;
            settingsIdentityBoundAccount = capture.Account.Account;
            settingsIdentityBoundRawRevision = capture.RawRevision;
            settingsIdentityBoundContextRevision = capture.ContextRevision;
            settingsIdentityRecoveryProjectionRawRevision = capture.RawRevision;
            bool Projection() => OwnsSettingsIdentityContext(capture) && settingsIdentityRawRevision == settingsIdentityRecoveryProjectionRawRevision &&
                ClientSettings.IdentityEditRevision == progress.LastOwnedEditRevision;
            settingsIdentityRecoveryProjectionDepth++;
            try
            {
                if (!Projection() || !ClientSettings.TryPublishIdentitySettings(payload.CurrentInput.SignatureHtml!,
                        payload.CurrentInput.Aliases!, capture.EditRevision, Projection, progress.RecordOwnAttempt,
                        payload.CurrentInput.RecipientIdentityId, payload.CurrentInput.AutomaticCc, payload.CurrentInput.AutomaticBcc) || !Projection()) return;
            }
            finally { settingsIdentityRecoveryProjectionDepth--; }
            settingsIdentityObservation = settingsIdentityBoundCheckpoint = observed;
            settingsIdentityBoundAccount = selectedAccount;
            settingsIdentityBoundRawRevision = settingsIdentityRawRevision;
            settingsIdentityBoundContextRevision = settingsIdentityContextRevision;
            // Resume owns the observed receiver, but projected current context
            // is a new complete frame. Only a subsequent verified Keep may
            // certify that frame for ordinary close.
            settingsIdentityCheckpointDebt = false; settingsIdentityCloseProofInvalidated = true;
            settingsIdentityRecoveryStatus = IdentityRecoveryText(HasUnresolvedSettingsIdentitySave ? "review-save" : "resumed");
        });

    [RelayCommand(CanExecute = nameof(CanDiscardIdentityDraft))]
    private Task DiscardIdentityDraftAsync() => !CanDiscardIdentityDraft ? Task.CompletedTask :
        StartSettingsIdentityRecovery(async (capture, current) =>
        {
            var expected = await ReadSettingsIdentityCheckpoint(current);
            if (!current() || expected is null) return;
            if (expected.Record.ImmutablePayload?.PriorSave?.Observation is
                SettingsIdentitySaveObservationKind.NotInvoked or SettingsIdentitySaveObservationKind.OutcomeUnknown)
            { settingsIdentityRecoveryStatus = IdentityRecoveryText("review-save"); return; }
            SettingsIdentityUnfinishedWorkPayload? kept = null;
            if (expected.Record.State == VersionedDocumentState.Active)
            {
                if (expected.Record.ImmutablePayload is not { } borrowed)
                { settingsIdentityRecoveryStatus = IdentityRecoveryText("original-changed"); return; }
                kept = SettingsIdentityUnfinishedWorkContract.Capture(borrowed);
            }
            // An unbound kept A cannot be retired through clean current B.
            // Observe the actual kept claim and its original baseline/returned
            // fact before granting any conditional disposal of that receiver.
            var original = await ObserveSettingsIdentityOriginal(kept?.CurrentInput ?? capture.Payload.CurrentInput, current);
            if (!current()) return;
            if (original is null || kept is not null &&
                !SettingsIdentityUnfinishedWorkContract.EquivalentConfiguration(original, kept.CurrentInput.OriginalConfiguration.Configuration) &&
                !SettingsIdentityUnfinishedWorkContract.EquivalentConfiguration(original, kept.PriorSave?.ReturnedConfiguration))
            { settingsIdentityRecoveryStatus = IdentityRecoveryText("original-changed"); return; }
            if (expected.Record.State == VersionedDocumentState.Active)
            {
                if (settingsIdentityRawDirty && (!ReferenceEquals(settingsIdentityBoundAccount, capture.Account.Account) ||
                    settingsIdentityBoundCheckpoint is null))
                { settingsIdentityRecoveryStatus = IdentityRecoveryText("other"); return; }
                var target = settingsIdentityBoundCheckpoint ?? expected;
                settingsIdentityCheckpointDebt = true;
                var outcome = await RunSettingsIdentityRecoveryOperation(settingsIdentityUnfinishedWorkService!.Store.ReserveRetire(target));
                var retired = outcome.Disposition is DocumentChangeDisposition.RetiredVerified or DocumentChangeDisposition.AlreadyRetiredVerified;
                if (!retired || !ReferenceEquals(outcome.MatchedOriginal, target) ||
                    outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Retired } published)
                { if (current()) settingsIdentityRecoveryStatus = IdentityRecoveryText("changed"); return; }
                settingsIdentityBoundCheckpoint = null; settingsIdentityBoundAccount = null;
                settingsIdentityObservation = published;
                settingsIdentityCheckpointDebt = false;
                if (!current()) return; // a newer raw edit remains dirty and unretired
            }
            var progress = new IdentitySettingsProjectionProgress(capture.EditRevision, identitySettingsStatusRevision);
            settingsIdentityReadBaseline = new(SettingsIdentityConfigurationObservationKind.ConfigurationFound, original);
            settingsIdentityPriorSave = settingsIdentityLiveSubmission = null;
            settingsIdentityRawDirty = true; settingsIdentityCloseProofInvalidated = true;
            settingsIdentityAcceptedInput = CaptureSettingsIdentityInput();
            settingsIdentityRecoveryProjectionRawRevision = capture.RawRevision;
            bool Projection() => OwnsSettingsIdentityContext(capture) && settingsIdentityRawRevision == settingsIdentityRecoveryProjectionRawRevision &&
                ClientSettings.IdentityEditRevision == progress.LastOwnedEditRevision;
            var signature = original.Identities?.FirstOrDefault()?.SignatureHtml ?? string.Empty;
            var aliases = string.Join(", ", NormalizeAliases(original.Aliases ?? [], original.EmailAddress));
            settingsIdentityRecoveryProjectionDepth++;
            try
            {
                if (!Projection() || !ClientSettings.TryPublishIdentitySettings(signature, aliases, capture.EditRevision,
                        Projection, progress.RecordOwnAttempt,
                        OriginalSettingsDefaultsIdentityId(original),
                        OriginalSettingsDefaults(original)?.Cc ?? string.Empty,
                        OriginalSettingsDefaults(original)?.Bcc ?? string.Empty) || !Projection()) return;
            }
            finally { settingsIdentityRecoveryProjectionDepth--; }
            settingsIdentityRawDirty = false; settingsIdentityRawRevision = checked(settingsIdentityRawRevision + 1);
            settingsIdentityAcceptedInput = null;
            settingsIdentityCloseProofInvalidated = false;
            settingsIdentityRecoveryStatus = IdentityRecoveryText("discarded");
        });

    // Ordinary Save keeps working when preparation refuses. The exact original
    // action still owns its admission/fault/close. Unconfirmed preservation is
    // retained debt and never grants an update/close or a retried Save.
    private async Task PrepareSettingsIdentitySaveCheckpoint(SettingsIdentitySubmittedSave submission, Func<bool> current)
    {
        settingsIdentityLiveSubmission = submission; settingsIdentityPriorSave = submission;
        settingsIdentityAcceptedInput = CaptureSettingsIdentityInput();
        settingsIdentityRawDirty = true; settingsIdentityRawRevision = checked(settingsIdentityRawRevision + 1);
        settingsIdentityCloseProofInvalidated = true;
        try
        {
            if (current() && !HasUnsettledSettingsIdentityRecovery && IsSettingsIdentityRecoveryConfigured)
            {
                var capture = CaptureSettingsIdentityOwner();
                await KeepSettingsIdentityCheckpoint(capture, () => current() && OwnsSettingsIdentityInput(capture));
            }
        }
        catch (Exception error)
        {
            if (settingsIdentityRetainedOperation is not null) settingsIdentityRecoveryFailure ??= error;
            if (current()) settingsIdentityRecoveryStatus = IdentityRecoveryText("unsupported");
            settingsIdentityRecoveryNotificationDebt = true;
        } // original Save has its independent first fault
    }

    private void RecordSettingsIdentitySaveInvocation(SettingsIdentitySubmittedSave submission)
    {
        if (!ReferenceEquals(settingsIdentityLiveSubmission, submission)) return;
        settingsIdentityPriorSave = submission with { Observation = SettingsIdentitySaveObservationKind.OutcomeUnknown };
        settingsIdentityRawRevision = checked(settingsIdentityRawRevision + 1);
        settingsIdentityCloseProofInvalidated = true;
    }

    private void RecordSettingsIdentitySaveOutcome(SettingsIdentitySubmittedSave submission,
        SettingsIdentitySaveObservationKind observation, StoredImapSmtpAccount? returned = null)
    {
        if (!ReferenceEquals(settingsIdentityLiveSubmission, submission)) return;
        settingsIdentityPriorSave = submission with { Observation = observation,
            ReturnedConfiguration = CopyOriginalSettingsIdentityConfiguration(returned) };
        settingsIdentityRawRevision = checked(settingsIdentityRawRevision + 1);
        settingsIdentityCloseProofInvalidated = true;
        // The original returned configuration is a fact, not a durable external
        // operation ACK. No automatic retirement erases the exact kept input.
    }

    private async Task KeepSettingsIdentityReturnedFacts(Func<bool> current)
    {
        try
        {
            if (current() && !HasUnsettledSettingsIdentityRecovery && IsSettingsIdentityRecoveryConfigured)
            {
                var capture = CaptureSettingsIdentityOwner();
                await KeepSettingsIdentityCheckpoint(capture, () => current() && OwnsSettingsIdentityInput(capture));
            }
        }
        catch (Exception error)
        {
            if (settingsIdentityRetainedOperation is not null) settingsIdentityRecoveryFailure ??= error;
            if (current()) settingsIdentityRecoveryStatus = IdentityRecoveryText("unsupported");
            settingsIdentityRecoveryNotificationDebt = true;
        }
    }

    private bool IsExactSettingsIdentityInputKept(SettingsIdentityOwnerCapture capture) =>
        !HasUnsettledSettingsIdentityRecovery && !settingsIdentityCheckpointDebt && !settingsIdentityCloseProofInvalidated &&
        !settingsIdentityRecoveryNotificationDebt && ReferenceEquals(settingsIdentityBoundAccount, capture.Account.Account) &&
        settingsIdentityBoundCheckpoint?.Record.State == VersionedDocumentState.Active &&
        settingsIdentityBoundRawRevision == capture.RawRevision && settingsIdentityBoundContextRevision == capture.ContextRevision;

    internal async Task<bool> PrepareSettingsIdentityOrdinaryDesktopCloseAsync()
    {
        settingsIdentityOrdinaryCloseCapture = null;
        if (!CanAdmitSettingsIdentityRecovery || ClientSettings.IsIdentityInputTransitionInProgress ||
            HasPendingSettingsIdentitySave || settingsIdentityRecoveryBusy ||
            HasUnsettledSettingsIdentityRecovery || HasUnresolvedSettingsIdentitySave) return false;
        SettingsIdentityOwnerCapture capture;
        try { capture = CaptureSettingsIdentityOwner(); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        { settingsIdentityRecoveryStatus = IdentityRecoveryText("unsupported"); NotifySettingsIdentityRecovery(); return false; }
        if (!settingsIdentityRawDirty) { settingsIdentityOrdinaryCloseCapture = capture; return true; }
        if (!IsExactSettingsIdentityInputKept(capture))
        {
            await StartSettingsIdentityRecovery(KeepSettingsIdentityCheckpoint, permitOutsidePane: true);
            try { capture = CaptureSettingsIdentityOwner(); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
        }
        if (!OwnsSettingsIdentityInput(capture) || !IsExactSettingsIdentityInputKept(capture))
        { settingsIdentityRecoveryStatus = IdentityRecoveryText("close-held"); NotifySettingsIdentityRecovery(); return false; }
        settingsIdentityOrdinaryCloseCapture = capture; return true;
    }

    internal bool TryConsumeSettingsIdentityOrdinaryDesktopClose() => settingsIdentityOrdinaryCloseCapture is { } capture &&
        OwnsSettingsIdentityInput(capture) && !ClientSettings.IsIdentityInputTransitionInProgress &&
        !HasPendingSettingsIdentitySave && !settingsIdentityRecoveryBusy &&
        !HasUnsettledSettingsIdentityRecovery && !HasUnresolvedSettingsIdentitySave &&
        (!settingsIdentityRawDirty || IsExactSettingsIdentityInputKept(capture));
    internal void ReleaseSettingsIdentityOrdinaryDesktopClose() => settingsIdentityOrdinaryCloseCapture = null;

    private Task CloseSettingsIdentityRecoveryOwnership()
    {
        settingsIdentityRecoveryClosed = true;
        ClientSettings.PropertyChanged -= OnSettingsIdentityRawPublished;
        ClientSettings.UnbindIdentityRecoveryCapture(CaptureAcceptedSettingsIdentityRaw);
        return settingsIdentityRecoveryProducers.CloseAsync();
    }
}
