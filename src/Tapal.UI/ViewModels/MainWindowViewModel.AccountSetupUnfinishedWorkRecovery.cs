// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly AccountSetupUnfinishedWorkService? accountSetupUnfinishedWorkService;
    private readonly List<OriginalNonSecretSetupAction> accountSetupActions = new();
    private readonly List<OriginalAccountSetupRecoveryOperation> accountSetupRecoveryOperations = new();
    private readonly List<Task> accountSetupRecoveryObservers = new();
    private readonly List<Task> accountSetupTransportReviewTasks = new();
    private AccountSetupTransportRaw? accountSetupRecoveredTransport;
    private readonly Dictionary<string, OriginalAccountSetupTransportIngress> accountSetupTransportLatest = new(StringComparer.Ordinal);
    private readonly List<OriginalAccountSetupTransportIngress> accountSetupTransportRetained = new();
    private FormRecoverySession<AccountSetupUnfinishedInput>? accountSetupRecovery;
    private AccountSetupRaw? accountSetupOriginalBacking;
    private IReadOnlyList<AccountSetupActionDescription> accountSetupHistoricalActions = Array.Empty<AccountSetupActionDescription>();
    private IReadOnlyList<AccountSetupRawIngressDescription> accountSetupImportedIngress = Array.Empty<AccountSetupRawIngressDescription>();
    private IReadOnlyList<AccountSetupRawIngressDescription> accountSetupImportedRetainedIngress = Array.Empty<AccountSetupRawIngressDescription>();
    private IObservedDocumentState<FormRecoveryPayload<AccountSetupUnfinishedInput>>? accountSetupBoundCheckpoint;
    private FormRecoverySession<AccountSetupUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>>? accountSetupReadFrame;
    private long accountSetupRawOrdinal, accountSetupActionOrdinal, accountSetupRecoveryContext;
    private int accountSetupIncludedActionsStart, accountSetupTransportIngressDepth, accountSetupProjectionDepth;
    private bool accountSetupRawDirty, accountSetupTransportDirty, accountSetupRecoveryClosed, accountSetupImportedHeld, accountSetupImportedProjectionUnresolved;
    private Exception? accountSetupRecoveryFailure;
    private Task? accountSetupRecoveryTask;
    private string accountSetupRecoveryStatusKey = "ready";
    private AccountSetupKeepActivity? accountSetupKeepActivity;
    private Exception? accountSetupKeepPresentationFailure;
    private sealed class AccountSetupKeepActivity(Task originalTask, Func<bool> currentSource)
    {
        internal readonly Task OriginalTask = originalTask;
        internal readonly Func<bool> CurrentSource = currentSource;
        internal Exception? NotificationFailure;
    }
    public bool HasAccountSetupKeepActivity => Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
        CanPresentAccountSetupRecovery && accountSetupKeepActivity is { } original &&
        ReferenceEquals(accountSetupRecoveryTask, original.OriginalTask) && original.CurrentSource() &&
        !original.OriginalTask.IsCompleted;
    public string AccountSetupKeepActivityCaption
    {
        get
        {
            var original = accountSetupKeepActivity;
            var locale = ShellLocalization; var language = LocalizationCaptionRevision;
            if (!HasAccountSetupKeepActivity) return "";
            var text = locale["settings.account-setup-recovery.keeping"].Text;
            return ReferenceEquals(accountSetupKeepActivity, original) && HasAccountSetupKeepActivity &&
                ReferenceEquals(ShellLocalization, locale) && language == LocalizationCaptionRevision ? text : "";
        }
    }
    private void RetainAccountSetupKeepPresentationFailure(AccountSetupKeepActivity? original, Exception error)
    {
        accountSetupKeepPresentationFailure ??= error;
        if (original is not null) original.NotificationFailure ??= error;
    }
    private void NotifyAccountSetupKeepActivity(Func<bool> current)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || !current()) return;
        OnPropertyChanged(nameof(HasAccountSetupKeepActivity));
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && current())
            OnPropertyChanged(nameof(AccountSetupKeepActivityCaption));
    }
    internal readonly record struct AccountSetupRecoveryTextPresentation(
        AccountSetupCloseNoticePresentation Close, object? Keep, Task? KeepTask,
        bool KeepActive, object Locale, long Language, string Caption);
    private static string ComposeAccountSetupRecoveryText(string close, string keep) =>
        string.IsNullOrEmpty(close) ? keep : string.IsNullOrEmpty(keep) ? close : close + "\n" + keep;
    internal AccountSetupRecoveryTextPresentation CaptureAccountSetupRecoveryTextPresentation(AccountSetupCloseNoticePresentation close)
    {
        var keep = accountSetupKeepActivity;
        var locale = ShellLocalization; var language = LocalizationCaptionRevision;
        var active = HasAccountSetupKeepActivity;
        return new(close, keep, keep?.OriginalTask, active, locale, language,
            ComposeAccountSetupRecoveryText(close.Caption, AccountSetupKeepActivityCaption));
    }
    internal bool IsCurrentAccountSetupRecoveryTextPresentation(AccountSetupRecoveryTextPresentation original)
    {
        var text = ComposeAccountSetupRecoveryText(original.Close.Caption, AccountSetupKeepActivityCaption);
        return IsCurrentAccountSetupCloseNoticePresentation(original.Close) &&
            ReferenceEquals(accountSetupKeepActivity, original.Keep) &&
            ReferenceEquals(accountSetupKeepActivity?.OriginalTask, original.KeepTask) &&
            original.KeepActive == HasAccountSetupKeepActivity &&
            ReferenceEquals(ShellLocalization, original.Locale) && LocalizationCaptionRevision == original.Language &&
            string.Equals(original.Caption, text, StringComparison.Ordinal);
    }

    private AccountSetupCloseNotice? accountSetupCloseNotice;
    private Exception? accountSetupCloseNoticeNotificationFailure;
    private sealed class AccountSetupCloseNotice(Func<bool> currentSource)
    {
        internal readonly Func<bool> CurrentSource = currentSource;
        internal Exception? FirstFailure, NotificationFailure;
    }
    internal readonly record struct AccountSetupCloseNoticePresentation(
        object? Source, object Locale, long Language, string Caption);

    public bool HasAccountSetupClosePostponedNotice => CanPresentAccountSetupRecovery &&
        accountSetupCloseNotice?.CurrentSource() == true;
    public string AccountSetupClosePostponedCaption
    {
        get
        {
            var original = accountSetupCloseNotice;
            var locale = ShellLocalization; var language = LocalizationCaptionRevision;
            if (!CanPresentAccountSetupRecovery || original?.CurrentSource() != true) return "";
            var text = locale["settings.account-setup-recovery.close-held"].Text;
            return ReferenceEquals(accountSetupCloseNotice, original) && original.CurrentSource() &&
                CanPresentAccountSetupRecovery && ReferenceEquals(ShellLocalization, locale) &&
                language == LocalizationCaptionRevision ? text : "";
        }
    }
    internal AccountSetupCloseNoticePresentation CaptureAccountSetupCloseNoticePresentation() =>
        new(accountSetupCloseNotice, ShellLocalization, LocalizationCaptionRevision, AccountSetupClosePostponedCaption);
    internal bool IsCurrentAccountSetupCloseNoticePresentation(AccountSetupCloseNoticePresentation original)
    {
        var caption = AccountSetupClosePostponedCaption;
        return ReferenceEquals(accountSetupCloseNotice, original.Source) && ReferenceEquals(ShellLocalization, original.Locale) &&
            LocalizationCaptionRevision == original.Language && string.Equals(original.Caption, caption, StringComparison.Ordinal);
    }
    private void NotifyAccountSetupCloseNotice(Func<bool> current)
    {
        if (!current()) return;
        OnPropertyChanged(nameof(HasAccountSetupClosePostponedNotice));
        if (current()) OnPropertyChanged(nameof(AccountSetupClosePostponedCaption));
    }

    // Reached from the existing account/setup/reconnect completion notifier,
    // even when an earlier credential observer failed. This carries no grant.
    private void NotifyAccountSetupCloseNoticeAfterInput()
    {
        var original = accountSetupCloseNotice;
        var keep = accountSetupKeepActivity;
        try
        {
            if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || !CanPresentAccountSetupRecovery) return;
            var actor = statusPresentationActor; var account = selectedAccount;
            var setter = selectedAccountSetterRevision; var selection = selectedAccountSelectionIntentRevision;
            var storage = selectedAccountStorageRevision; var context = accountSetupRecoveryContext;
            var input = Onboarding.SetupInputRevision; var presentation = Onboarding.SetupPresentationRevision;
            var session = accountSetupRecovery; var snapshot = session?.Current; var checkpoint = accountSetupBoundCheckpoint;
            var locale = ShellLocalization; var language = LocalizationCaptionRevision;
            bool Current() => Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
                CanPresentAccountSetupRecovery && ReferenceEquals(accountSetupCloseNotice, original) &&
                ReferenceEquals(accountSetupKeepActivity, keep) && ReferenceEquals(statusPresentationActor, actor) && ReferenceEquals(selectedAccount, account) &&
                setter == selectedAccountSetterRevision && selection == selectedAccountSelectionIntentRevision &&
                storage == selectedAccountStorageRevision && context == accountSetupRecoveryContext &&
                input == Onboarding.SetupInputRevision && presentation == Onboarding.SetupPresentationRevision &&
                ReferenceEquals(accountSetupRecovery, session) && ReferenceEquals(accountSetupRecovery?.Current, snapshot) &&
                ReferenceEquals(accountSetupBoundCheckpoint, checkpoint) && ReferenceEquals(ShellLocalization, locale) &&
                language == LocalizationCaptionRevision;
            try { NotifyAccountSetupKeepActivity(Current); }
            catch (Exception error) { RetainAccountSetupKeepPresentationFailure(keep, error); }
            NotifyAccountSetupCloseNotice(Current);
        }
        catch (Exception error)
        {
            accountSetupCloseNoticeNotificationFailure ??= error;
            if (original is not null) original.NotificationFailure ??= error;
        }
    }

    private AccountSetupCloseCapture? accountSetupOrdinaryClose;
    private sealed record AccountSetupCloseCapture(FormRecoverySnapshot<AccountSetupUnfinishedInput>? Snapshot,
        long Context, long SetupInput, long SetupPresentation, long AccountSelection, long AccountStorage);

    private sealed class OriginalAccountSetupTransportIngress(long ordinal, string field,
        AccountSetupTransportRaw requested, AccountSetupTransportRaw before)
    {
        internal long Ordinal = ordinal;
        internal readonly string Field = field;
        internal readonly AccountSetupTransportRaw Requested = requested, Before = before;
        internal AccountSetupTransportRaw After = before;
        internal bool Active = true, ReturnObserved, SourceCurrentReturnObserved;
        internal Exception? FirstFailure, FinalFailure;
        internal AccountSetupRawIngressDescription Describe() => new(Ordinal, Field, null, null, null,
            Requested, Before, After, ReturnObserved, SourceCurrentReturnObserved, FirstFailure is not null || FinalFailure is not null);
    }
    private sealed class OriginalAccountSetupRecoveryOperation(object frame, object operation)
    {
        internal readonly object Frame = frame, Operation = operation;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task? ActualFullTask;
        internal Exception? FirstFailure, ReportingFailure;
    }

    private bool CanPresentAccountSetupRecovery => CanCaptureOnboardingOperation() &&
        Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0 && Volatile.Read(ref selectedAccountReconnectSecretInputTransitionDepth) == 0 &&
        !accountSetupRecoveryClosed && statusPresentationActor?.IsHeadless != true;
    private bool HasPendingAccountSetupEffects => Onboarding.HasNonSecretSetupIngress || accountSetupTransportIngressDepth != 0 ||
        accountSetupProjectionDepth != 0 || accountSetupActions.Any(original => original.HasPendingEffect) ||
        accountSetupRecoveryOperations.Any(original => original.ActualFullTask is { IsCompleted: false } ||
            original.Settlement.ActualWriter is not null && !original.Settlement.ManagedWriterRetirementConfirmed);
    private bool HasPendingAccountSetupClose => HasPendingAccountSetupEffects || accountSetupRecoveryTask is { IsCompleted: false } ||
        accountSetupRecoveryObservers.Any(task => !task.IsCompleted) || accountSetupTransportReviewTasks.Any(task => !task.IsCompleted) ||
        accountSetupActions.Any(original => original.CompletionObserver is { IsCompleted: false });
    private bool HasHeldAccountSetupRaw => accountSetupRecoveryFailure is not null || accountSetupImportedHeld ||
        Onboarding.NonSecretLatestRequests.Concat(Onboarding.NonSecretRetainedRequests).Any(original =>
            original.OriginalFailure is not null || original.FinalFailure is not null || !original.Active && !original.ReturnObserved) ||
        accountSetupTransportLatest.Values.Concat(accountSetupTransportRetained).Any(original =>
            original.FirstFailure is not null || original.FinalFailure is not null || !original.Active && !original.ReturnObserved);
    private bool HasUnresolvedCurrentSetupInput => accountSetupRecoveryFailure is not null || accountSetupImportedHeld || accountSetupImportedProjectionUnresolved ||
        Onboarding.NonSecretLatestRequests.Any(row => row.OriginalFailure is not null || row.FinalFailure is not null || !row.Active && !row.ReturnObserved) ||
        accountSetupTransportLatest.Values.Any(row => row.FirstFailure is not null || row.FinalFailure is not null || !row.Active && !row.ReturnObserved) ||
        HasUnstoredAccountSetupRequest();
    private bool HasUnstoredAccountSetupRequest()
    {
        var actual = Onboarding.CaptureNonSecretSetupBacking(); var transport = CaptureLiveAccountSetupTransportRaw();
        var latest = Onboarding.NonSecretLatestRequests.Select(row => row.Describe())
            .Concat(accountSetupTransportLatest.Values.Select(row => row.Describe())).Concat(accountSetupImportedIngress);
        return latest.Where(row => !row.SourceCurrentReturnObserved).Any(row => AccountSetupUnfinishedWorkContract.IsSetupField(row.Field) ?
            !AccountSetupUnfinishedWorkContract.RequestedSetupFieldMatchesBacking(row, actual) :
            !AccountSetupUnfinishedWorkContract.RequestedTransportFieldMatchesBacking(row, transport));
    }
    private bool CanStartNonSecretSetupAction => CanPresentAccountSetupRecovery && CanAdmitCredentialInputResolution() && !HasPendingAccountSetupEffects &&
        accountSetupRecoveryTask is not { IsCompleted: false } && !HasUnresolvedCurrentSetupInput;
    private bool CanCheckAccountSetupDraft => CanPresentAccountSetupRecovery && !HasPendingAccountSetupEffects &&
        accountSetupRecoveryTask is not { IsCompleted: false } &&
        accountSetupUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    private bool CanKeepAccountSetupDraft => CanCheckAccountSetupDraft && accountSetupRawDirty && !accountSetupImportedProjectionUnresolved;
    private bool CanRestoreAccountSetupContext => CanAdmitCredentialInputResolution() &&
        CanAdvanceSelectedAccountWithReconnectInput(preserveReconnectInput: false);
    private bool CanResumeAccountSetupDraft => CanCheckAccountSetupDraft && CanRestoreAccountSetupContext && !accountSetupRawDirty &&
        accountSetupActions.Skip(accountSetupIncludedActionsStart).All(original => original.Frame is null);
    private bool CanDiscardAccountSetupDraft => CanCheckAccountSetupDraft && accountSetupRawDirty && CanRestoreAccountSetupContext &&
        !HasHeldAccountSetupRaw && accountSetupImportedRetainedIngress.Count == 0 &&
        accountSetupImportedIngress.All(row => row.ReturnObserved && !row.FailedUnknown) &&
        accountSetupRecovery?.Current.ImmutablePayload.Submissions.All(row => row.Description == FormSubmissionDescription.Returned) != false &&
        accountSetupHistoricalActions.All(AccountSetupUnfinishedWorkContract.HistoricalActionMayBeDiscarded) &&
        accountSetupActions.Skip(accountSetupIncludedActionsStart).All(original =>
            AccountSetupUnfinishedWorkContract.HistoricalActionMayBeDiscarded(original.Describe()));
    public bool IsAccountSetupRecoveryConfigured => accountSetupUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public bool HasAccountSetupRecoveryWork => accountSetupRawDirty || accountSetupBoundCheckpoint is not null ||
        accountSetupReadFrame?.ActualKnownOutcome?.Observation?.Record.State == VersionedDocumentState.Active ||
        HasHeldAccountSetupRaw || HasPendingAccountSetupClose;
    public string AccountSetupDraftRecoveryStatus => ShellLocalization["settings.account-setup-recovery." +
        (!IsAccountSetupRecoveryConfigured ? "unavailable" : HasUnresolvedCurrentSetupInput ? "held" : accountSetupRecoveryStatusKey)].Text;
    public string AccountSetupRecoveredTransportSummary => accountSetupRecoveredTransport?.Baseline is { } baseline ?
        ShellLocalization.Format("settings.account-setup-recovery.transport-review", [baseline.DisplayName ?? baseline.EmailAddress ?? ""]).Text : "";
    public string AccountSetupDraftRecoveryHelp => ShellLocalization["settings.account-setup-recovery.help"].Text +
        (accountSetupHistoricalActions.Select(row => row.Kind).Concat(accountSetupActions.Select(row => row.Kind))
            .Any(kind => AccountSetupUnfinishedWorkContract.VacationPermissionPurpose(kind) is NativeVacationPermissionPurpose.GraphRead or NativeVacationPermissionPurpose.GraphConfigure)
            ? " " + ShellLocalization["settings.vacation.graph.recovery-permission"].Text :
         accountSetupHistoricalActions.Any(row => row.Kind == AccountSetupOriginalActionKind.AuthorizeGmailVacation) ||
            accountSetupActions.Any(row => row.Kind == AccountSetupOriginalActionKind.AuthorizeGmailVacation)
            ? " " + ShellLocalization["settings.vacation.native.recovery-permission"].Text : string.Empty);
    public string AccountSetupDraftCheckLabel => ShellLocalization["settings.unfinished-work.action.check"].Text;
    public string AccountSetupDraftKeepLabel => ShellLocalization["settings.unfinished-work.action.keep"].Text;
    public string AccountSetupDraftResumeLabel => ShellLocalization["settings.unfinished-work.action.resume"].Text;
    public string AccountSetupDraftDiscardLabel => ShellLocalization["settings.unfinished-work.action.discard"].Text;

    private void InitializeAccountSetupRecoveryOwnership()
    {
        accountSetupOriginalBacking = Onboarding.CaptureNonSecretSetupBacking();
        Onboarding.NonSecretSetupRequestStarted += OnNonSecretSetupRequestStarted;
        Onboarding.NonSecretSetupRequestFinished += OnNonSecretSetupRequestFinished;
        Onboarding.SetupInputTransitionExited += OnNonSecretSetupTransitionExited;
    }
    private void OnNonSecretSetupRequestStarted(OnboardingViewModel.NonSecretSetupIngress original)
    {
        accountSetupRawDirty = true; InvalidateAccountSetupRecoveryCapture();
        RetainSupersededImportedSetupIngress(original.Field);
        original.Ordinal = checked(++accountSetupRawOrdinal);
    }
    private void RetainSupersededImportedSetupIngress(string field)
    {
        var superseded = accountSetupImportedIngress.Where(row => row.Field == field).ToArray();
        if (superseded.Length == 0) return;
        accountSetupImportedRetainedIngress = accountSetupImportedRetainedIngress
            .Concat(superseded.Where(row => !row.ReturnObserved || row.FailedUnknown)).OrderBy(row => row.Ordinal).ToArray();
        accountSetupImportedIngress = accountSetupImportedIngress.Where(row => row.Field != field).ToArray();
    }
    private void OnNonSecretSetupRequestFinished(OnboardingViewModel.NonSecretSetupIngress original)
    {
        InvalidateAccountSetupRecoveryCapture();
        try { RefreshAccountSetupRecoveryInput(); NotifyAccountSetupRecovery(); }
        catch (Exception failure) { accountSetupRecoveryFailure ??= failure; original.FinalFailure ??= failure; }
    }
    private void OnNonSecretSetupTransitionExited()
    {
        if (Onboarding.IsSetupInputTransitionActive) return;
        try { NotifyAccountSetupRecovery(); }
        catch (Exception failure)
        {
            accountSetupRecoveryFailure ??= failure; InvalidateAccountSetupRecoveryCapture();
            try { RefreshAccountSetupRecoveryInput(); } catch (Exception) { /* Original direct failure remains retained. */ }
        }
    }
    private void PreflightCurrentAccountSetupAction(OriginalNonSecretSetupAction original)
    {
        if (!ReferenceEquals(original.Session, accountSetupRecovery) || original.Frame is null || original.SubmittedRequest is null)
            throw AccountSetupUnfinishedWorkContract.Held();
        var session = original.Session!; var current = session.Current.ImmutablePayload;
        var prospective = new FormRecoveryPayload<AccountSetupUnfinishedInput>(CaptureAccountSetupUnfinishedInput(),
            current.HistoricalInputVersion, current.HistoricalSubmissionVersion, current.Submissions);
        AccountSetupUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(prospective);
        RefreshAccountSetupRecoveryInput();
    }

    private void InvalidateAccountSetupRecoveryCapture()
    {
        accountSetupCloseNotice = null; // Retire presentation before fallible context arithmetic.
        accountSetupRecoveryContext = checked(accountSetupRecoveryContext + 1); accountSetupOrdinaryClose = null;
    }
    private AccountSetupTransportRaw CaptureAccountSetupTransportRaw() => accountSetupRecoveredTransport ?? CaptureLiveAccountSetupTransportRaw();
    private AccountSetupTransportRaw CaptureLiveAccountSetupTransportRaw() => new(
        AccountSetupUnfinishedWorkContract.Describe(selectedAccountTransportSnapshot),
        selectedAccountImapTransportSecurity, selectedAccountSmtpTransportSecurity);
    private AccountSetupUnfinishedInput CaptureAccountSetupUnfinishedInput(AccountSetupActionDescription? extraAction = null)
    {
        var live = Onboarding.NonSecretLatestRequests.Select(row => row.Describe())
            .Concat(accountSetupTransportLatest.Values.Select(row => row.Describe())).ToArray();
        var fields = live.Select(row => row.Field).ToHashSet(StringComparer.Ordinal);
        var latest = accountSetupImportedIngress.Where(row => !fields.Contains(row.Field)).Concat(live).OrderBy(row => row.Ordinal).ToArray();
        var retained = accountSetupImportedRetainedIngress.Concat(Onboarding.NonSecretRetainedRequests
            .Select(row => row.Describe())).Concat(accountSetupTransportRetained.Select(row => row.Describe())).OrderBy(row => row.Ordinal).ToArray();
        var actions = accountSetupHistoricalActions.Concat(accountSetupActions.Skip(accountSetupIncludedActionsStart)
            .Select(original => original.Describe()));
        if (extraAction is not null) actions = actions.Append(extraAction);
        var capturedActions = actions.OrderBy(row => row.Ordinal).ToArray();
        var schema = capturedActions.Select(row => AccountSetupUnfinishedWorkContract.MinimumSchema(row.Kind))
            .DefaultIfEmpty(AccountSetupUnfinishedWorkContract.CurrentSchemaVersion).Max();
        return new(schema, Onboarding.CaptureNonSecretSetupBacking(),
            accountSetupOriginalBacking ?? Onboarding.CaptureNonSecretSetupBacking(), CaptureAccountSetupTransportRaw(),
            accountSetupImportedHeld || accountSetupRecoveryFailure is not null, Array.AsReadOnly(latest), Array.AsReadOnly(retained),
            Array.AsReadOnly(capturedActions));
    }
    private void RefreshAccountSetupRecoveryInput()
    {
        var input = CaptureAccountSetupUnfinishedInput();
        if (accountSetupRecovery is null) accountSetupRecovery = new(this, input, accountSetupUnfinishedWorkService?.Store);
        else accountSetupRecovery.AcceptInput(input);
    }
    private bool MayAdvanceAccountWithNonSecretSetup(AccountNodeViewModel? replacement, bool originalSameAccountReload) =>
        ReferenceEquals(replacement, selectedAccount) || originalSameAccountReload && IsSameVerifiedReconnectAccount(selectedAccount, replacement) ||
        !accountSetupTransportDirty && accountSetupRecoveredTransport is null && accountSetupTransportIngressDepth == 0 && accountSetupProjectionDepth == 0 &&
        (!accountSetupActions.Any(original => original.HasPendingEffect) ||
            accountSetupActions.Any(original => original.OnboardingOriginal is { ReloadingAccount: true } onboarding &&
                original.ActualLowerReturn is not null && original.ReturnedAccountId == replacement?.Id &&
                OwnsOnboardingSource(onboarding, requireActor: false)));

    private void SetNonSecretTransportInput(string field, MailTransportSecurity? value, Func<bool> originalSetter)
    {
        accountSetupTransportIngressDepth++;
        OriginalAccountSetupTransportIngress? original = null; Exception? primary = null;
        try
        {
            var before = CaptureLiveAccountSetupTransportRaw();
            var request = field == nameof(SelectedAccountImapTransportSecurity) ? before with { IncomingChoice = value } : before with { OutgoingChoice = value };
            original = new(0, field, request, before);
            accountSetupRawDirty = accountSetupTransportDirty = true; InvalidateAccountSetupRecoveryCapture();
            RetainSupersededImportedSetupIngress(field);
            if (accountSetupTransportLatest.TryGetValue(field, out var prior) &&
                (prior.Active || !prior.ReturnObserved || prior.FirstFailure is not null || prior.FinalFailure is not null))
                accountSetupTransportRetained.Add(prior);
            accountSetupTransportLatest[field] = original;
            original.Ordinal = checked(++accountSetupRawOrdinal);
            var returned = originalSetter(); original.SourceCurrentReturnObserved = returned; original.ReturnObserved = true;
            if (returned && accountSetupRecoveredTransport is { } recovered &&
                accountSetupTransportLatest.TryGetValue(field, out var latest) && ReferenceEquals(latest, original))
                accountSetupRecoveredTransport = field == nameof(SelectedAccountImapTransportSecurity) ?
                    recovered with { IncomingChoice = value } : recovered with { OutgoingChoice = value };
        }
        catch (Exception failure) { primary = failure; if (original is not null) original.FirstFailure ??= failure; throw; }
        finally
        {
            if (original is not null)
            {
                original.After = CaptureLiveAccountSetupTransportRaw(); original.Active = false;
                try { RefreshAccountSetupRecoveryInput(); }
                catch (Exception failure) { original.FinalFailure ??= failure; accountSetupRecoveryFailure ??= failure; if (primary is null) primary = failure; }
            }
            accountSetupTransportIngressDepth--;
            try { NotifyAccountSetupRecovery(); }
            catch (Exception failure) { if (original is not null) original.FinalFailure ??= failure; accountSetupRecoveryFailure ??= failure; if (primary is null) primary = failure; }
            if (original is not null && original.ReturnObserved && original.FirstFailure is null && original.FinalFailure is null &&
                accountSetupTransportLatest.TryGetValue(field, out var latest) && !ReferenceEquals(latest, original))
                accountSetupTransportRetained.Remove(original);
            if (primary is not null && original?.FirstFailure is null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        }
    }

    private bool TryResolveRecoveredAccountTransport(StoredImapSmtpAccount actual, Func<bool> originalSource)
    {
        if (accountSetupRecoveredTransport is not { } recovered) return true;
        if (!CanRestoreAccountSetupContext || !originalSource() ||
            recovered.Baseline != AccountSetupUnfinishedWorkContract.Describe(actual)) return false;
        var context = accountSetupRecoveryContext;
        bool Owns() => originalSource() && context == accountSetupRecoveryContext && CanRestoreAccountSetupContext;
        if (!Owns() || !TrySetSelectedAccountImapTransportSecurityOwned(recovered.IncomingChoice, Owns) || !Owns() ||
            !TrySetSelectedAccountSmtpTransportSecurityOwned(recovered.OutgoingChoice, Owns) || !Owns()) return false;
        selectedAccountTransportSnapshot = actual;
        accountSetupRecoveredTransport = null; accountSetupTransportDirty = true; accountSetupRawDirty = true;
        accountSetupRecoveryStatusKey = "resumed"; InvalidateAccountSetupRecoveryCapture(); RefreshAccountSetupRecoveryInput();
        return true;
    }

    private Task StartAccountSetupRecovery(Func<FormRecoverySession<AccountSetupUnfinishedInput>, Func<bool>, Task> body, bool keepInput = false)
    {
        if (!CanCheckAccountSetupDraft) return Task.CompletedTask;
        RefreshAccountSetupRecoveryInput();
        var session = accountSetupRecovery!; var snapshot = session.Current;
        var context = accountSetupRecoveryContext; var input = Onboarding.SetupInputRevision;
        var presentation = Onboarding.SetupPresentationRevision; var account = CaptureSelectedAccountFlight();
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync(); accountSetupRecoveryTask = actual;
        try
        {
            // The original encompassing Task is retained before this fallible
            // presentation capture. Its existing catch releases the same barrier.
            if (keepInput)
            {
                var actor = statusPresentationActor;
                var selection = selectedAccountSelectionIntentRevision; var storage = selectedAccountStorageRevision;
                var accountId = account.Account?.Id; var incarnation = account.Account?.AccountIncarnationId;
                bool CurrentKeepSource() => Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && CanPresentAccountSetupRecovery &&
                    ReferenceEquals(statusPresentationActor, actor) && context == accountSetupRecoveryContext &&
                    input == Onboarding.SetupInputRevision && presentation == Onboarding.SetupPresentationRevision &&
                    OwnsSelectedAccountFlight(account) && selection == selectedAccountSelectionIntentRevision &&
                    storage == selectedAccountStorageRevision && account.Account?.Id == accountId &&
                    account.Account?.AccountIncarnationId == incarnation && ReferenceEquals(session, accountSetupRecovery) &&
                    ReferenceEquals(snapshot, session.Current);
                accountSetupKeepActivity = new(actual, CurrentKeepSource);
            }
            else accountSetupKeepActivity = null;
            var observer = ObserveAsync(actual); accountSetupRecoveryObservers.Add(observer);
            NotifyAccountSetupRecovery();
        }
        catch (Exception error) { accountSetupRecoveryFailure ??= error; start.TrySetException(error); throw; }
        start.TrySetResult(true); return actual;
        async Task RunAsync()
        {
            try
            {
                await start.Task;
                bool Current() => CanPresentAccountSetupRecovery && context == accountSetupRecoveryContext &&
                    input == Onboarding.SetupInputRevision && presentation == Onboarding.SetupPresentationRevision &&
                    OwnsSelectedAccountFlight(account) && ReferenceEquals(session, accountSetupRecovery) && ReferenceEquals(snapshot, session.Current);
                if (Current()) await body(session, Current);
            }
            catch (Exception error) { accountSetupRecoveryFailure ??= error; throw; }
            finally { accountSetupOrdinaryClose = null; }
        }
        async Task ObserveAsync(Task original)
        {
            try { await original; } catch (Exception error) { accountSetupRecoveryFailure ??= error; }
            if (statusPresentationActor is { IsHeadless: true }) return;
            var ui = InvokeBackgroundOwnedUiTaskAsync(() => { if (CanPresentAccountSetupRecovery) NotifyAccountSetupRecovery(); return Task.CompletedTask; });
            try { await ui; } catch (Exception error) { accountSetupRecoveryFailure ??= error; throw; }
        }
    }

    private async Task<FormRecoverySession<AccountSetupUnfinishedInput>.Completion<TResult>> RunAccountSetupDocument<TResult>(
        FormRecoverySession<AccountSetupUnfinishedInput> session, FormRecoverySession<AccountSetupUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        var original = new OriginalAccountSetupRecoveryOperation(frame, operation); accountSetupRecoveryOperations.Add(original);
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(accountSetupUnfinishedWorkService, operation, original.Settlement);
            original.ActualFullTask = actual; await actual;
            if (original.Settlement.ActualOriginalOperationTask is not Task<TResult> start) throw AccountSetupUnfinishedWorkContract.Held();
            session.RetainStartTask(frame, start);
            if (!original.Settlement.ManagedWriterRetirementConfirmed) throw AccountSetupUnfinishedWorkContract.Held();
            return session.Inspect(frame);
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            try
            {
                if (original.Settlement.ActualOriginalOperationTask is Task<TResult> start) session.RetainStartTask(frame, start);
                session.RecordReservationFailure(frame, original, error);
            }
            catch (Exception reporting) { original.ReportingFailure ??= reporting; accountSetupRecoveryFailure ??= reporting; }
            throw;
        }
    }
    private async Task<bool> ReadAccountSetupCheckpoint(FormRecoverySession<AccountSetupUnfinishedInput> session, Func<bool> current)
    {
        accountSetupReadFrame = session.ReserveRead();
        var result = await RunAccountSetupDocument(session, accountSetupReadFrame);
        if (current() && result.Disposition != FormRecoveryCompletion.CurrentObservation) accountSetupRecoveryStatusKey = "held";
        return current() && result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }
    private bool MatchesAccountSetupCheckpoint(IObservedDocumentState<FormRecoveryPayload<AccountSetupUnfinishedInput>>? observed) =>
        observed is not null && accountSetupBoundCheckpoint is { } bound && ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) &&
        ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) && observed.Record.State == bound.Record.State &&
        observed.Record.RecordIdentity == bound.Record.RecordIdentity && observed.Record.Revision == bound.Record.Revision &&
        observed.Record.ImmutablePayload is { } actual && bound.Record.ImmutablePayload is { } original &&
        AccountSetupUnfinishedWorkDocumentCodec.EquivalentPayload(actual, original);
    private async Task KeepAccountSetupCheckpoint(FormRecoverySession<AccountSetupUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadAccountSetupCheckpoint(session, current) || !current()) return;
        var observed = accountSetupReadFrame?.ActualKnownOutcome?.Observation;
        if (accountSetupBoundCheckpoint is null ? observed?.Record.State == VersionedDocumentState.Active : !MatchesAccountSetupCheckpoint(observed))
        { accountSetupRecoveryStatusKey = "resolve-kept"; return; }
        var frame = session.ReserveKeep(accountSetupBoundCheckpoint?.Record.RecordIdentity ?? Guid.NewGuid().ToString("N"));
        var result = await RunAccountSetupDocument(session, frame);
        if (!current()) return;
        if (result.Disposition != FormRecoveryCompletion.CurrentCheckpoint || !session.HasCurrentCheckpoint)
        { accountSetupRecoveryStatusKey = "held"; return; }
        accountSetupBoundCheckpoint = frame.ActualKnownOutcome?.PublishedAndVerified; accountSetupRecoveryStatusKey = "kept";
    }
    [RelayCommand(CanExecute = nameof(CanCheckAccountSetupDraft))]
    private Task CheckAccountSetupDraftAsync() => StartAccountSetupRecovery(async (session, current) =>
    { if (await ReadAccountSetupCheckpoint(session, current) && current()) accountSetupRecoveryStatusKey = accountSetupReadFrame?.ActualKnownOutcome?.Observation?.Record.State == VersionedDocumentState.Active ? "found" : "empty"; });
    [RelayCommand(CanExecute = nameof(CanKeepAccountSetupDraft))]
    private Task KeepAccountSetupDraftAsync() => !CanKeepAccountSetupDraft ? Task.CompletedTask : StartAccountSetupRecovery(KeepAccountSetupCheckpoint, keepInput: true);
    [RelayCommand(CanExecute = nameof(CanResumeAccountSetupDraft))]
    private Task ResumeAccountSetupDraftAsync() => !CanResumeAccountSetupDraft ? Task.CompletedTask : StartAccountSetupRecovery(async (session, current) =>
    {
        if (!await ReadAccountSetupCheckpoint(session, current) || !current() || !CanRestoreAccountSetupContext ||
            accountSetupReadFrame?.ActualKnownOutcome?.Observation is not { } observed || observed.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
        var copied = AccountSetupUnfinishedWorkContract.Capture(payload); var raw = copied.ImmutableRawInput;
        var rawFloor = Math.Max(accountSetupRawOrdinal, raw.RawIngress.Concat(raw.RetainedRawIngress).Select(row => row.Ordinal).DefaultIfEmpty(0).Max());
        var actionFloor = Math.Max(accountSetupActionOrdinal, raw.Actions.Select(row => row.Ordinal).DefaultIfEmpty(0).Max());
        _ = checked(rawFloor + 1); _ = checked(actionFloor + 1);
        if (!current() || !CanRestoreAccountSetupContext) return;
        var projectionAccount = CaptureSelectedAccountFlight(); var projectionIntent = selectedAccountSelectionIntentRevision;
        var projectionStorage = selectedAccountStorageRevision; var projectionActor = statusPresentationActor;
        if (!session.Resume(accountSetupReadFrame)) return;
        accountSetupHistoricalActions = raw.Actions; accountSetupIncludedActionsStart = accountSetupActions.Count;
        accountSetupImportedIngress = raw.RawIngress; accountSetupImportedRetainedIngress = raw.RetainedRawIngress;
        accountSetupImportedHeld = raw.BookkeepingHeld; accountSetupImportedProjectionUnresolved = false; accountSetupOriginalBacking = raw.OriginalBacking;
        accountSetupRawOrdinal = rawFloor; accountSetupActionOrdinal = actionFloor;
        accountSetupBoundCheckpoint = observed; accountSetupRawDirty = true;
        accountSetupRecoveryStatusKey = "resumed";
        var sourceContext = accountSetupRecoveryContext;
        bool OwnsProjection() => CanPresentAccountSetupRecovery && CanRestoreAccountSetupContext &&
            sourceContext == accountSetupRecoveryContext && ReferenceEquals(projectionActor, statusPresentationActor) &&
            OwnsSelectedAccountFlight(projectionAccount) && projectionIntent == selectedAccountSelectionIntentRevision &&
            projectionStorage == selectedAccountStorageRevision;
        accountSetupProjectionDepth++;
        try
        {
            if (!OwnsProjection() || !Onboarding.TryRestoreNonSecretSetupBacking(raw.Backing, OwnsProjection))
            {
                // A known inert descriptor may no longer fit this catalog.
                // Preserve it without rewriting; explicit safe Discard remains
                // separate from genuine bookkeeping/unknown-action holds.
                accountSetupImportedProjectionUnresolved = true; accountSetupRecoveryStatusKey = "held"; return;
            }
            // Imported transport baselines are descriptions. A live original
            // configured row must be explicitly reviewed again before Save.
            if (raw.Transport.Baseline is not null)
            {
                accountSetupRecoveredTransport = raw.Transport;
                accountSetupRecoveryStatusKey = "review-transport";
            }
        }
        finally { accountSetupProjectionDepth--; RefreshAccountSetupRecoveryInput(); }
    });
    [RelayCommand(CanExecute = nameof(CanDiscardAccountSetupDraft))]
    private Task DiscardAccountSetupDraftAsync() => !CanDiscardAccountSetupDraft ? Task.CompletedTask : StartAccountSetupRecovery(async (session, current) =>
    {
        if (!await ReadAccountSetupCheckpoint(session, current) || !current() || !CanRestoreAccountSetupContext) return;
        var observed = accountSetupReadFrame?.ActualKnownOutcome?.Observation;
        if (accountSetupBoundCheckpoint is not null && !MatchesAccountSetupCheckpoint(observed)) return;
        StoredImapSmtpAccount? currentTransport = null;
        if (selectedAccountTransportSnapshot is { } originalTransport)
        {
            var source = CaptureSelectedAccountFlight();
            var originalRead = accountConfigurationStore.ListAsync(CancellationToken.None);
            accountSetupTransportReviewTasks.Add(originalRead);
            var rows = await originalRead;
            if (!current() || !CanRestoreAccountSetupContext || !OwnsSelectedAccountFlight(source)) return;
            currentTransport = rows.SingleOrDefault(row => row.AccountId == originalTransport.AccountId &&
                row.AccountIncarnationId == originalTransport.AccountIncarnationId && row.ProviderProfileId == originalTransport.ProviderProfileId);
            if (currentTransport is null) { accountSetupRecoveryStatusKey = "review-transport"; return; }
        }
        var acknowledgedBoundRetirement = false;
        if (accountSetupBoundCheckpoint is not null)
        {
            var result = await RunAccountSetupDocument(session, session.ReserveDiscard());
            if (!current() || !CanRestoreAccountSetupContext || result.Disposition != FormRecoveryCompletion.CurrentRetirement) return;
            acknowledgedBoundRetirement = true;
        }
        if (!current() || !CanRestoreAccountSetupContext) return;
        // Acknowledge discarding ENTERED details, never prior provider effects,
        // saved configuration or a password. Existing backing remains editable.
        Onboarding.AcknowledgeNonSecretRecoveryDiscard(); accountSetupTransportLatest.Clear(); accountSetupTransportRetained.Clear();
        accountSetupHistoricalActions = Array.Empty<AccountSetupActionDescription>(); accountSetupIncludedActionsStart = accountSetupActions.Count;
        accountSetupImportedIngress = Array.Empty<AccountSetupRawIngressDescription>(); accountSetupImportedRetainedIngress = Array.Empty<AccountSetupRawIngressDescription>();
        accountSetupRawDirty = accountSetupTransportDirty = accountSetupImportedHeld = accountSetupImportedProjectionUnresolved = false;
        accountSetupRecoveredTransport = null;
        var baseline = accountSetupOriginalBacking ?? Onboarding.CaptureNonSecretSetupBacking();
        accountSetupBoundCheckpoint = null;
        if (acknowledgedBoundRetirement || observed?.Record.State != VersionedDocumentState.Active) accountSetupReadFrame = null;
        session.CloseInput(); accountSetupRecovery = null; accountSetupRecoveryStatusKey = "discarded"; InvalidateAccountSetupRecoveryCapture();
        // Old safely settled owners can retire only after the acknowledged
        // draft/session retirement. Failed or actually unsettled originals stay.
        accountSetupActions.RemoveAll(original => !original.HasPendingEffect &&
            original.CompletionObserver is not { IsCompleted: false } &&
            AccountSetupUnfinishedWorkContract.HistoricalActionMayBeDiscarded(original.Describe()));
        accountSetupIncludedActionsStart = accountSetupActions.Count;
        accountSetupRecoveryOperations.RemoveAll(original => original.ActualFullTask is { IsCompletedSuccessfully: true } &&
            original.Settlement.ManagedWriterRetirementConfirmed && original.FirstFailure is null && original.ReportingFailure is null);
        accountSetupRecoveryObservers.RemoveAll(task => task.IsCompletedSuccessfully);
        accountSetupTransportReviewTasks.RemoveAll(task => task.IsCompletedSuccessfully);
        var context = accountSetupRecoveryContext;
        var projectionAccount = CaptureSelectedAccountFlight(); var projectionIntent = selectedAccountSelectionIntentRevision;
        var projectionStorage = selectedAccountStorageRevision; var projectionActor = statusPresentationActor;
        bool OwnsDiscardProjection() => CanPresentAccountSetupRecovery && CanRestoreAccountSetupContext &&
            context == accountSetupRecoveryContext && ReferenceEquals(projectionActor, statusPresentationActor) &&
            OwnsSelectedAccountFlight(projectionAccount) && projectionIntent == selectedAccountSelectionIntentRevision &&
            projectionStorage == selectedAccountStorageRevision;
        accountSetupProjectionDepth++;
        try
        {
            if (!OwnsDiscardProjection()) return;
            _ = Onboarding.TryRestoreNonSecretSetupBacking(baseline, OwnsDiscardProjection);
            // A known catalogue mismatch may prevent restoring that unrelated
            // onboarding baseline. It must not skip current saved transport.
            // Callback-entered newer input/secret still stops this old owner.
            if (!OwnsDiscardProjection()) return;
            selectedAccountTransportSnapshot = currentTransport;
            if (!TrySetSelectedAccountImapTransportSecurityOwned(currentTransport is { } incoming &&
                    MailKitSecurityMapper.IsCredentialTransportSecure(incoming.ImapSecurity) ? incoming.ImapSecurity : null, OwnsDiscardProjection) ||
                !OwnsDiscardProjection() || !TrySetSelectedAccountSmtpTransportSecurityOwned(currentTransport is { } outgoing &&
                    MailKitSecurityMapper.IsCredentialTransportSecure(outgoing.SmtpSecurity) ? outgoing.SmtpSecurity : null, OwnsDiscardProjection) ||
                !OwnsDiscardProjection()) return;
        }
        finally { accountSetupProjectionDepth--; }
    });

    internal async Task<bool> PrepareAccountSetupOrdinaryDesktopCloseAsync()
    {
        accountSetupOrdinaryClose = null;
        if (!CanPresentAccountSetupRecovery || HasPendingAccountSetupClose || !CanRestoreAccountSetupContext) return false;
        // A clean failed Check leaves the existing bytes untouched; it is not
        // entered work and does not permanently veto ordinary Quit.
        if (accountSetupRawDirty && accountSetupRecovery?.HasCurrentCheckpoint != true)
        {
            if (!CanKeepAccountSetupDraft) return false;
            await StartAccountSetupRecovery(KeepAccountSetupCheckpoint, keepInput: true);
            await Task.WhenAll(accountSetupRecoveryObservers.Where(task => !task.IsCompleted));
        }
        if (!CanPresentAccountSetupRecovery || HasPendingAccountSetupClose || !CanRestoreAccountSetupContext ||
            accountSetupRawDirty && accountSetupRecovery?.HasCurrentCheckpoint != true) return false;
        accountSetupOrdinaryClose = new(accountSetupRecovery?.Current, accountSetupRecoveryContext, Onboarding.SetupInputRevision,
            Onboarding.SetupPresentationRevision, selectedAccountSelectionIntentRevision, selectedAccountStorageRevision);
        return true;
    }
    internal bool TryConsumeAccountSetupOrdinaryDesktopClose() => accountSetupOrdinaryClose is { } original &&
        CanPresentAccountSetupRecovery && CanRestoreAccountSetupContext && !HasPendingAccountSetupClose &&
        original.Context == accountSetupRecoveryContext && original.SetupInput == Onboarding.SetupInputRevision &&
        original.SetupPresentation == Onboarding.SetupPresentationRevision && original.AccountSelection == selectedAccountSelectionIntentRevision &&
        original.AccountStorage == selectedAccountStorageRevision && ReferenceEquals(original.Snapshot, accountSetupRecovery?.Current) &&
        (!accountSetupRawDirty || accountSetupRecovery?.HasCurrentCheckpoint == true);
    internal void ReportAccountSetupOrdinaryDesktopCloseHeld()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || !CanPresentAccountSetupRecovery) return;
        // Reporting this refusal cannot renew the old close capture or admit
        // an account action. Retain only the exact current presentation source.
        var actor = statusPresentationActor;
        var account = selectedAccount;
        var accountSetter = selectedAccountSetterRevision;
        var accountInput = selectedAccountSelectionIntentRevision;
        var accountStorage = selectedAccountStorageRevision;
        var context = accountSetupRecoveryContext;
        var input = Onboarding.SetupInputRevision;
        var presentation = Onboarding.SetupPresentationRevision;
        var session = accountSetupRecovery;
        var snapshot = session?.Current;
        var checkpoint = accountSetupBoundCheckpoint;
        var language = LocalizationCaptionRevision;
        var localization = ShellLocalization;
        var priorStatus = Interlocked.Read(ref forwardStatusAssignmentVersion);
        bool SourceCurrent() => !disposed && !accountSetupRecoveryClosed && NativeManagedBridgeLifetime.IsOpen &&
            ReferenceEquals(statusPresentationActor, actor) &&
            ReferenceEquals(selectedAccount, account) && selectedAccountSetterRevision == accountSetter &&
            selectedAccountSelectionIntentRevision == accountInput && selectedAccountStorageRevision == accountStorage &&
            accountSetupRecoveryContext == context && Onboarding.SetupInputRevision == input &&
            Onboarding.SetupPresentationRevision == presentation && ReferenceEquals(accountSetupRecovery, session) &&
            ReferenceEquals(accountSetupRecovery?.Current, snapshot) && ReferenceEquals(accountSetupBoundCheckpoint, checkpoint);
        bool Current() => Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && CanPresentAccountSetupRecovery &&
            SourceCurrent() && LocalizationCaptionRevision == language && ReferenceEquals(ShellLocalization, localization);
        if (!Current()) return;
        var notice = new AccountSetupCloseNotice(SourceCurrent);
        accountSetupCloseNotice = notice;
        Exception? first = null;
        try
        {
            // Preserve the original conditional global headline. The inline
            // reason is independent of later unrelated headline assignments.
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) != priorStatus) return;
            var text = localization["settings.account-setup-recovery.close-held"].Text;
            if (!Current() || Interlocked.Read(ref forwardStatusAssignmentVersion) != priorStatus) return;
            var expectedStatus = unchecked(priorStatus + 1);
            _ = SetStatusText(text, assignment => assignment == expectedStatus && Current());
        }
        catch (Exception error) { first = error; notice.FirstFailure ??= error; throw; }
        finally
        {
            try
            {
                NotifyAccountSetupCloseNotice(() => CanPresentAccountSetupRecovery && SourceCurrent() &&
                    ReferenceEquals(accountSetupCloseNotice, notice));
            }
            catch (Exception reporting)
            {
                notice.NotificationFailure ??= reporting;
                if (first is null) throw; // Preserve the original raw FIRST otherwise.
            }
        }
    }
    internal void ReleaseAccountSetupOrdinaryDesktopClose() => accountSetupOrdinaryClose = null;
    private Task CloseAccountSetupRecoveryOwnership()
    {
        accountSetupKeepActivity = null;
        accountSetupCloseNotice = null;
        accountSetupRecoveryClosed = true; accountSetupRecovery?.CloseInput();
        Onboarding.NonSecretSetupRequestStarted -= OnNonSecretSetupRequestStarted;
        Onboarding.NonSecretSetupRequestFinished -= OnNonSecretSetupRequestFinished;
        Onboarding.SetupInputTransitionExited -= OnNonSecretSetupTransitionExited;
        return Task.WhenAll(accountSetupActions.SelectMany(original => new Task?[] { original.FullTask, original.CoreTask, original.LowerTask,
            original.CompletionObserver, original.Lease.AcquireTask, original.Lease.BodyTask, original.Lease.DisposeTask })
            .Concat(accountSetupRecoveryOperations.SelectMany(original => new Task?[] { original.ActualFullTask,
                original.Settlement.ActualOriginalOperationTask, original.Settlement.ActualActivationTask,
                original.Settlement.ActualProducerTask, original.Settlement.ActualDrainTask, original.Settlement.ActualWriter?.Settlement }))
            .Concat(accountSetupRecoveryObservers).Concat(accountSetupTransportReviewTasks).Append(accountSetupRecoveryTask).Where(task => task is not null).Select(task => task!).Distinct());
    }
    private bool NotifyAccountSetupRecovery(Func<bool>? continuation = null)
    {
        if (!CanPresentAccountSetupRecovery) return false;
        var context = accountSetupRecoveryContext; var language = LocalizationCaptionRevision;
        bool Current() => continuation?.Invoke() != false && CanPresentAccountSetupRecovery && context == accountSetupRecoveryContext && language == LocalizationCaptionRevision;
        var keep = accountSetupKeepActivity;
        try { NotifyAccountSetupKeepActivity(() => Current() && ReferenceEquals(accountSetupKeepActivity, keep)); }
        catch (Exception error) { RetainAccountSetupKeepPresentationFailure(keep, error); }
        foreach (var name in new[] { nameof(IsAccountSetupRecoveryConfigured), nameof(HasAccountSetupRecoveryWork), nameof(AccountSetupDraftRecoveryStatus),
            nameof(AccountSetupDraftRecoveryHelp), nameof(HasAccountSetupClosePostponedNotice), nameof(AccountSetupClosePostponedCaption), nameof(AccountSetupRecoveredTransportSummary), nameof(AccountSetupDraftCheckLabel), nameof(AccountSetupDraftKeepLabel), nameof(AccountSetupDraftResumeLabel), nameof(AccountSetupDraftDiscardLabel) })
        { if (!Current()) return false; OnPropertyChanged(name); }
        foreach (var command in new[] { CheckAccountSetupDraftCommand, KeepAccountSetupDraftCommand, ResumeAccountSetupDraftCommand, DiscardAccountSetupDraftCommand,
            CreateAccountCommand, ReconnectSelectedAccountCommand, SaveSelectedAccountTransportCommand })
        { if (!Current()) return false; command.NotifyCanExecuteChanged(); }
        return Current();
    }

    private TapalFormRecoveryNoMainService? accountSetupNoMainService;
    internal TapalFormRecoveryNoMainService AccountSetupNoMainService =>
        accountSetupNoMainService ??= new TapalFormRecoveryNoMainService();

    /// <summary>
    /// Records a prepared-but-never-entered non-main disposition on the active account-setup
    /// <see cref="FormRecoverySession{AccountSetupUnfinishedInput}"/> using Wave 12G's
    /// <see cref="FormRecoveryNeverEnteredProof"/> contract without fabricating a main Task.
    /// </summary>
    internal FormRecoveryNoMainDispositionReceipt RecordAccountSetupNoMainDisposition(
        FormRecoveryNoMainRole role,
        object preboundMainReceiver,
        object? enteredObserverReceiver = null,
        string? orderedAcknowledgement = null,
        Exception? failure = null,
        bool hasActiveDerivedBorrowOrReader = false,
        bool attemptRetire = false)
    {
        RefreshAccountSetupRecoveryInput();
        var session = accountSetupRecovery!;
        var action = session.CaptureSubmission(preboundMainReceiver);
        var proof = AccountSetupNoMainService.PrebindNoMain(session, action, preboundMainReceiver, role);
        var receipt = AccountSetupNoMainService.ObserveParticipant(
            session,
            action,
            proof,
            enteredObserverReceiver,
            orderedAcknowledgement,
            failure,
            hasPendingCleanupDebt: false,
            hasActiveDerivedBorrowOrReader: hasActiveDerivedBorrowOrReader);
        return attemptRetire
            ? AccountSetupNoMainService.TryRetire(session, action, proof, hasActiveDerivedBorrowOrReader)
            : receipt;
    }
}
