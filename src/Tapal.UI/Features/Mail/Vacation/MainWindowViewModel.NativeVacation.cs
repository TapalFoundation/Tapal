// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record NativeVacationReview(NativeVacationObservation Observation, NativeVacationChange Change,
        VacationReplyWindow? EnteredWindow, GraphVacationUnfinishedRaw? GraphInput, Func<bool> Current);
    private sealed record NativeVacationPermissionReview(NativeVacationPermissionPurpose Purpose, Func<bool> Current);
    private NativeVacationObservation? nativeVacationObservation;
    private Func<bool>? nativeVacationObservationCurrent, nativeVacationResultCurrent;
    private NativeVacationPermissionReview? nativeVacationPermissionReview;
    private NativeVacationReview? nativeVacationReview;
    private NativeVacationAccountResult? nativeVacationLastResult;
    private bool nativeVacationBusy;
    private Task? nativeVacationPresentationTask; // SAME encompassing Task; never a provider/retirement grant.
    private int nativeVacationReviewTransitionDepth;
    private string nativeVacationStatusKey = "not-checked";
    private CancellationTokenSource? nativeVacationCancellation;
    private string graphVacationInternalText = "", graphVacationExternalText = "", graphVacationStartUtc = "", graphVacationEndUtc = "";
    private bool graphVacationReplaceInternal, graphVacationReplaceExternal, graphVacationRawTouched;
    private GraphExternalReplyAudience? graphVacationAudience;

    private static readonly HashSet<string> GraphVacationTextKeys = new(StringComparer.Ordinal)
    {
        "title", "intro", "help", "not-checked", "historical", "checking", "completed-stale", "completed-stale-attention",
        "check", "permission", "apply", "review-accessibility", "presentation-held", "no-cas", "permission-confirmed", "permission-needed",
        "observed-status", "held", "unknown", "readback-held", "input-required", "account-changed", "build-unavailable", "connection-held",
        "local-identity-held", "principal-held", "scope-held", "remote-changed", "cancelled", "read-failed", "read-permission-needed", "read-permission-unknown"
    };
    private string VacationText(string key) => ShellLocalization[
        (IsNativeVacationGraph && GraphVacationTextKeys.Contains(key) ? "settings.vacation.graph." : "settings.vacation.native.") + key].Text;
    private string GraphVacationText(string key) => ShellLocalization["settings.vacation.graph." + key].Text;
    public bool IsNativeVacationGmail => selectedAccount?.Provider == MailProviderKind.Gmail.ToString();
    public bool IsNativeVacationGraph => selectedAccount?.Provider == MailProviderKind.MicrosoftGraph.ToString();
    public bool IsNativeVacationSupportedProvider => IsNativeVacationGmail || IsNativeVacationGraph;
    private MailProviderKind? SelectedNativeVacationProvider => IsNativeVacationGmail ? MailProviderKind.Gmail :
        IsNativeVacationGraph ? MailProviderKind.MicrosoftGraph : null;
    public string NativeVacationTitle => IsNativeVacationSupportedProvider ? VacationText("title") : ShellLocalization["settings.vacation.native.unsupported-title"].Text;
    public string NativeVacationIntro => IsNativeVacationSupportedProvider ? VacationText("intro") : ShellLocalization["settings.vacation.native.unsupported"].Text;
    public string NativeVacationHelp => VacationText("help");
    public string NativeVacationNoCas => VacationText("no-cas");
    public string NativeVacationCheckLabel => VacationText("check");
    public string NativeVacationPermissionLabel => VacationText("permission");
    public string NativeVacationApplyLabel => VacationText("apply");
    public string NativeVacationReviewAccessibility => VacationText("review-accessibility");
    public string NativeVacationContinuePermissionLabel => nativeVacationPermissionReview?.Purpose == NativeVacationPermissionPurpose.GmailConfigure
        ? VacationText("continue-google") : GraphVacationText("continue-microsoft");
    public string NativeVacationStatus
    {
        get
        {
            if (!IsNativeVacationSupportedProvider) return ShellLocalization["settings.vacation.native.unsupported"].Text;
            var key = nativeVacationStatusKey;
            if (key == "review-ready" && !HasNativeVacationReview && !HasNativeVacationPermissionReview) key = "review-stale";
            // Managed completion retires a progress caption only; no provider/lease conclusion.
            if (key == "checking" && !nativeVacationBusy && nativeVacationPresentationTask is { IsCompleted: true }) key = "completed-stale";
            if (key is not ("checking" or "review-ready" or "review-cancelled" or "review-stale" or "presentation-held" or "completed-stale" or "completed-stale-attention") &&
                nativeVacationLastResult is not null && nativeVacationResultCurrent?.Invoke() != true) key = "historical";
            return VacationText(key);
        }
    }
    public string NativeVacationDetail => nativeVacationResultCurrent?.Invoke() == true && nativeVacationLastResult is { } result &&
        !string.Equals(result.DetailKey, nativeVacationStatusKey, StringComparison.Ordinal) ? VacationText(result.DetailKey) : "";
    public bool HasNativeVacationDetail => NativeVacationDetail.Length != 0;
    public string NativeVacationObserved
    {
        get
        {
            if (nativeVacationObservationCurrent?.Invoke() != true || nativeVacationObservation is not { } observed) return "";
            return observed.Settings switch
            {
                NativeVacationSettings.Gmail g => ShellLocalization.Format("settings.vacation.native.observed", [observed.Account.EmailAddress,
                    VacationText(g.Value.IsEnabled ? "enabled" : "off"), g.Value.StartsAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "—",
                    g.Value.EndsAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "—", VacationText(observed.HasChangePermission ? "permission-confirmed" : "permission-needed")]).Text,
                NativeVacationSettings.Graph g => ShellLocalization.Format("settings.vacation.graph.observed", [observed.Account.EmailAddress,
                    GraphVacationText("state-" + g.Value.Status.ToString().ToLowerInvariant()), GraphAudienceText(g.Value.Audience),
                    GraphTime(g.Value.StartsAt), GraphTime(g.Value.EndsAt), VacationText(observed.HasChangePermission ? "permission-confirmed" : "permission-needed")]).Text,
                _ => ""
            };
        }
    }
    public bool HasNativeVacationReview => nativeVacationReview is { } review && review.Current();
    public bool HasNativeVacationPermissionReview => nativeVacationPermissionReview?.Current() == true;
    public string NativeVacationPermissionText => nativeVacationPermissionReview is not { } permission || !permission.Current() ? "" :
        ShellLocalization.Format(permission.Purpose switch
        {
            NativeVacationPermissionPurpose.GraphRead => "settings.vacation.graph.permission-review-read",
            NativeVacationPermissionPurpose.GraphConfigure => "settings.vacation.graph.permission-review-write",
            _ => "settings.vacation.native.permission-review"
        }, [selectedAccount!.Address]).Text;
    public string NativeVacationReviewText
    {
        get
        {
            if (nativeVacationReview is not { } review || !review.Current()) return "";
            if (review.Change.IsDisable)
                return ShellLocalization.Format(review.Change.Provider == MailProviderKind.Gmail
                    ? "settings.vacation.native.disable-review" : "settings.vacation.graph.disable-review", [review.Observation.Account.EmailAddress]).Text;
            return review.Change switch
            {
                NativeVacationChange.Gmail g when review.Observation.Settings is NativeVacationSettings.Gmail previous =>
                    ShellLocalization.Format("settings.vacation.native.review", [review.Observation.Account.EmailAddress,
                        review.EnteredWindow!.Value.StartsAt.ToString("O", CultureInfo.InvariantCulture), review.EnteredWindow.Value.EndsAt.ToString("O", CultureInfo.InvariantCulture),
                        g.Settings.StartsAtUtc!.Value.ToString("O", CultureInfo.InvariantCulture), g.Settings.EndsAtUtc!.Value.ToString("O", CultureInfo.InvariantCulture),
                        g.Settings.Subject, g.Settings.PlainTextBody, previous.Value.HasHtmlBody ? VacationText("html-warning") : ""]).Text,
                NativeVacationChange.Graph g when review.Observation.Settings is NativeVacationSettings.Graph previous && review.GraphInput is { } input =>
                    ShellLocalization.Format("settings.vacation.graph.review", [review.Observation.Account.EmailAddress,
                        input.StartUtc ?? "", input.EndUtc ?? "", GraphTime(g.Update.Requested.StartsAt), GraphTime(g.Update.Requested.EndsAt),
                        GraphAudienceText(g.Update.Requested.Audience), previous.Value.InternalReplyMessage ?? GraphVacationText("unknown-message"),
                        g.Update.ReplaceInternalMessage ? input.InternalText ?? "" : GraphVacationText("keep-existing"),
                        previous.Value.ExternalReplyMessage ?? GraphVacationText("unknown-message"),
                        g.Update.ReplaceExternalMessage ? input.ExternalText ?? "" : GraphVacationText("keep-existing")]).Text,
                _ => ""
            };
        }
    }
    private string GraphAudienceText(GraphExternalReplyAudience audience) => GraphVacationText(audience switch
    { GraphExternalReplyAudience.None => "outside-none", GraphExternalReplyAudience.ContactsOnly => "outside-contacts", _ => "outside-all" });
    private static string GraphTime(GraphAutomaticReplyTime? time) => time is null ? "—" : time.DateTime + " · " + time.TimeZone;
    public bool IsGraphVacationPersonal => nativeVacationObservationCurrent?.Invoke() == true &&
        nativeVacationObservation?.Account.MicrosoftPrincipal?.TenantId == MicrosoftOAuthPrincipal.ConsumerTenantId;
    public bool CanCheckNativeVacation => CanStartNativeVacation;
    public bool CanReviewNativeVacation => CanStartNativeVacation && nativeVacationObservation is { HasChangePermission: true } && nativeVacationObservationCurrent?.Invoke() == true;
    public bool CanDisableNativeVacation => CanReviewNativeVacation && (nativeVacationObservation!.Settings switch
    { NativeVacationSettings.Gmail g => g.Value.IsEnabled, NativeVacationSettings.Graph g => g.Value.Status != GraphAutomaticReplyStatus.Disabled, _ => false });
    public bool CanApplyNativeVacation => CanStartNativeVacation && HasNativeVacationReview;
    public bool CanAuthorizeNativeVacation => CanStartNativeVacation && CanStartNonSecretSetupAction && AllowsAppEffect(TapalAppEffect.ProviderMailChanges);
    public bool CanAuthorizeNativeVacationRead => CanAuthorizeNativeVacation && IsNativeVacationGraph;
    public bool CanContinueNativeVacationPermission => CanAuthorizeNativeVacation && HasNativeVacationPermissionReview;
    public bool CanCancelNativeVacationCheck => nativeVacationBusy && nativeVacationCancellation is not null;
    private bool CanStartNativeVacation => CanAdmitSettingsSenderRecovery && Dispatcher.UIThread.CheckAccess() &&
        statusPresentationActor is { IsHeadless: false, IsCurrentActor: true } && IsSettingsSection && IsSettingsComposingSection && !senderSettingsViewNeedsReview &&
        Volatile.Read(ref senderSettingsProjectionOwner) == 0 && !nativeVacationBusy && !IsAccountLifecycleBusy &&
        !HasPendingAccountSetupEffects && !HasPendingSettingsSenderWork && IsNativeVacationSupportedProvider &&
        selectedAccount is { IsUnified: false, IsLocalArchive: false } account && !string.IsNullOrWhiteSpace(account.AccountIncarnationId);

    // The SAME original source owner. Raw/history restoration never creates reviews.
    private Func<bool> CaptureNativeVacationSource()
    {
        var selected = CaptureSelectedAccountFlight(); var intent = selectedAccountSelectionIntentRevision;
        var storage = selectedAccountStorageRevision; var context = settingsSenderContextRevision;
        var pane = senderSettingsPaneRevision; var input = senderSettingsVacationRevision; var actor = statusPresentationActor;
        return () => Dispatcher.UIThread.CheckAccess() && CanAdmitSettingsSenderRecovery && settingsSenderRawIngressDepth == 0 &&
            Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0 && ReferenceEquals(actor, statusPresentationActor) &&
            actor is { IsHeadless: false, IsCurrentActor: true } && intent == selectedAccountSelectionIntentRevision &&
            storage == selectedAccountStorageRevision && context == settingsSenderContextRevision && pane == senderSettingsPaneRevision &&
            input == senderSettingsVacationRevision && IsSettingsSection && IsSettingsComposingSection && !senderSettingsViewNeedsReview &&
            Volatile.Read(ref senderSettingsProjectionOwner) == 0 && OwnsSelectedAccountFlight(selected);
    }
    private static bool IsGraphVacationRawProperty(string name) => name is nameof(GraphVacationInternalText) or nameof(GraphVacationExternalText) or
        nameof(GraphVacationReplaceInternal) or nameof(GraphVacationReplaceExternal) or nameof(GraphVacationAudience) or nameof(GraphVacationStartUtc) or nameof(GraphVacationEndUtc);
    public string GraphVacationInternalText { get => graphVacationInternalText; set => SetSenderSetting(ref graphVacationInternalText, value, nameof(GraphVacationInternalText), ref senderSettingsVacationRevision); }
    public string GraphVacationExternalText { get => graphVacationExternalText; set => SetSenderSetting(ref graphVacationExternalText, value, nameof(GraphVacationExternalText), ref senderSettingsVacationRevision); }
    public bool GraphVacationReplaceInternal { get => graphVacationReplaceInternal; set => SetSenderSetting(ref graphVacationReplaceInternal, value, nameof(GraphVacationReplaceInternal), ref senderSettingsVacationRevision); }
    public bool GraphVacationReplaceExternal { get => graphVacationReplaceExternal; set => SetSenderSetting(ref graphVacationReplaceExternal, value, nameof(GraphVacationReplaceExternal), ref senderSettingsVacationRevision); }
    public string GraphVacationStartUtc { get => graphVacationStartUtc; set => SetSenderSetting(ref graphVacationStartUtc, value, nameof(GraphVacationStartUtc), ref senderSettingsVacationRevision); }
    public string GraphVacationEndUtc { get => graphVacationEndUtc; set => SetSenderSetting(ref graphVacationEndUtc, value, nameof(GraphVacationEndUtc), ref senderSettingsVacationRevision); }
    public GraphExternalReplyAudience? GraphVacationAudience { get => graphVacationAudience; set => SetSenderSetting(ref graphVacationAudience, value, nameof(GraphVacationAudience), ref senderSettingsVacationRevision); }
    public bool GraphVacationOutsideNone { get => graphVacationAudience == GraphExternalReplyAudience.None; set { if (value) GraphVacationAudience = GraphExternalReplyAudience.None; } }
    public bool GraphVacationOutsideContacts { get => graphVacationAudience == GraphExternalReplyAudience.ContactsOnly; set { if (value) GraphVacationAudience = GraphExternalReplyAudience.ContactsOnly; } }
    public bool GraphVacationOutsideAll { get => graphVacationAudience == GraphExternalReplyAudience.All; set { if (value) GraphVacationAudience = GraphExternalReplyAudience.All; } }
    private GraphVacationUnfinishedRaw? CaptureGraphVacationRaw(SettingsSenderSubmissionKind kind) =>
        !graphVacationRawTouched && (int)kind <= (int)SettingsSenderSubmissionKind.DisableGmailVacation ? null :
        new(graphVacationInternalText, graphVacationExternalText, graphVacationReplaceInternal, graphVacationReplaceExternal,
            graphVacationAudience, graphVacationStartUtc, graphVacationEndUtc);
    private void RestoreGraphVacationRaw(GraphVacationUnfinishedRaw? input)
    {
        graphVacationRawTouched = input is not null;
        graphVacationInternalText = input?.InternalText ?? ""; graphVacationExternalText = input?.ExternalText ?? "";
        graphVacationReplaceInternal = input?.ReplaceInternal == true; graphVacationReplaceExternal = input?.ReplaceExternal == true;
        graphVacationAudience = input?.Audience; graphVacationStartUtc = input?.StartUtc ?? ""; graphVacationEndUtc = input?.EndUtc ?? "";
    }

    [RelayCommand(CanExecute = nameof(CanCheckNativeVacation))]
    private Task CheckNativeVacationAsync()
    {
        if (settingsSenderRawIngressDepth != 0 || !CanCheckNativeVacation) return Task.CompletedTask;
        nativeVacationReview = null; nativeVacationPermissionReview = null;
        return StartNativeVacationAsync(null, CaptureNativeVacationSource());
    }
    [RelayCommand(CanExecute = nameof(CanReviewNativeVacation))]
    private void ReviewNativeVacation()
    {
        if (nativeVacationReviewTransitionDepth != 0 || !CanReviewNativeVacation) return;
        if (nativeVacationObservation!.Settings is NativeVacationSettings.Gmail)
        {
            if (!GmailVacationReplyPolicy.TryCaptureScheduled(vacationReplySubject, vacationReplyBody,
                vacationReplyStart, vacationReplyEnd, DateTimeOffset.UtcNow, out var plan, out _))
            { nativeVacationReview = null; nativeVacationStatusKey = "input-required"; NotifyNativeVacation(); return; }
            OpenNativeVacationReview(new NativeVacationChange.Gmail(plan!.ToProviderSettings()), new VacationReplyWindow(plan.StartsAt, plan.EndsAt));
            return;
        }
        var input = CaptureGraphVacationRaw(SettingsSenderSubmissionKind.ApplyGraphVacation)!;
        if (IsGraphVacationPersonal && input.ReplaceInternal ||
            !GraphAutomaticReplyPolicy.TryCaptureScheduled(input.InternalText, input.ExternalText, input.ReplaceInternal, input.ReplaceExternal,
                input.Audience, input.StartUtc, input.EndUtc, DateTimeOffset.UtcNow, out var graphPlan))
        { nativeVacationReview = null; nativeVacationStatusKey = "input-required"; NotifyNativeVacation(); return; }
        var observed = ((NativeVacationSettings.Graph)nativeVacationObservation.Settings).Value;
        OpenNativeVacationReview(new NativeVacationChange.Graph(graphPlan!.ApplyTo(observed)), graphPlan.Window, input);
    }
    [RelayCommand(CanExecute = nameof(CanDisableNativeVacation))]
    private void ReviewDisableNativeVacation()
    {
        if (nativeVacationReviewTransitionDepth != 0 || !CanDisableNativeVacation) return;
        NativeVacationChange change = nativeVacationObservation!.Settings switch
        {
            NativeVacationSettings.Gmail g => new NativeVacationChange.Gmail(g.Value with { IsEnabled = false }),
            NativeVacationSettings.Graph g => new NativeVacationChange.Graph(new(g.Value with { Status = GraphAutomaticReplyStatus.Disabled }, false, false, true)),
            _ => throw new InvalidOperationException("The observed reply provider is unsupported.")
        };
        OpenNativeVacationReview(change);
    }
    private void OpenNativeVacationReview(NativeVacationChange change, VacationReplyWindow? enteredWindow = null, GraphVacationUnfinishedRaw? graphInput = null)
    {
        var observation = nativeVacationObservation!; var current = CaptureNativeVacationSource();
        nativeVacationReviewTransitionDepth++;
        try
        {
            nativeVacationPermissionReview = null;
            nativeVacationReview = new(observation, change, enteredWindow, graphInput, () => current() && ReferenceEquals(nativeVacationObservation, observation));
            nativeVacationStatusKey = "review-ready"; NotifyNativeVacation();
        }
        finally { nativeVacationReviewTransitionDepth--; }
    }
    [RelayCommand(CanExecute = nameof(CanApplyNativeVacation))]
    private Task ApplyNativeVacationAsync()
    {
        if (nativeVacationReviewTransitionDepth != 0 || !CanApplyNativeVacation || nativeVacationReview is not { } review) return Task.CompletedTask;
        nativeVacationReview = null;
        return StartNativeVacationAsync(review, review.Current);
    }
    [RelayCommand]
    private void CancelNativeVacationReview()
    {
        if (nativeVacationBusy) return;
        nativeVacationReview = null; nativeVacationPermissionReview = null;
        nativeVacationStatusKey = "review-cancelled"; NotifyNativeVacation();
    }
    [RelayCommand(CanExecute = nameof(CanCancelNativeVacationCheck))]
    private void CancelNativeVacationCheck() => nativeVacationCancellation?.Cancel();
    [RelayCommand(CanExecute = nameof(CanAuthorizeNativeVacation))]
    private void ReviewNativeVacationPermission() => OpenNativeVacationPermission(IsNativeVacationGmail
        ? NativeVacationPermissionPurpose.GmailConfigure : NativeVacationPermissionPurpose.GraphConfigure);
    [RelayCommand(CanExecute = nameof(CanAuthorizeNativeVacationRead))]
    private void ReviewNativeVacationReadPermission() => OpenNativeVacationPermission(NativeVacationPermissionPurpose.GraphRead);
    private void OpenNativeVacationPermission(NativeVacationPermissionPurpose purpose)
    {
        if (settingsSenderRawIngressDepth != 0 || nativeVacationReviewTransitionDepth != 0 || !CanAuthorizeNativeVacation ||
            (purpose == NativeVacationPermissionPurpose.GmailConfigure ? !IsNativeVacationGmail : !IsNativeVacationGraph)) return;
        nativeVacationReviewTransitionDepth++;
        try
        {
            nativeVacationReview = null; nativeVacationPermissionReview = new(purpose, CaptureNativeVacationSource());
            nativeVacationStatusKey = "review-ready"; NotifyNativeVacation();
        }
        finally { nativeVacationReviewTransitionDepth--; }
    }
    [RelayCommand(CanExecute = nameof(CanContinueNativeVacationPermission))]
    private Task ContinueNativeVacationPermissionAsync()
    {
        if (nativeVacationReviewTransitionDepth != 0 || !CanContinueNativeVacationPermission || nativeVacationPermissionReview is not { } review) return Task.CompletedTask;
        nativeVacationPermissionReview = null; nativeVacationReview = null;
        nativeVacationObservation = null; nativeVacationObservationCurrent = null;
        var kind = review.Purpose switch
        {
            NativeVacationPermissionPurpose.GraphRead => AccountSetupOriginalActionKind.AuthorizeGraphVacationRead,
            NativeVacationPermissionPurpose.GraphConfigure => AccountSetupOriginalActionKind.AuthorizeGraphVacationConfigure,
            _ => AccountSetupOriginalActionKind.AuthorizeGmailVacation
        };
        var actual = TrackNonSecretSetupAction(kind, async original =>
        {
            if (!review.Current() || !AllowsAppEffect(TapalAppEffect.ProviderMailChanges)) { original.RefusedBeforeBody = true; return; }
            original.NativeVacationPurposeCurrent = review.Current;
            await ReconnectSelectedAccountWithCapturedInputsAsync(original);
        });
        NotifyNativeVacation();
        return actual;
    }

    private Task StartNativeVacationAsync(NativeVacationReview? review, Func<bool> source)
    {
        if (!CanStartNativeVacation || !source()) return Task.CompletedTask;
        if (review is not null && !AllowsAppEffect(TapalAppEffect.ProviderMailChanges)) return Task.CompletedTask;
        var selected = selectedAccount!; var accountId = selected.Id; var incarnation = selected.AccountIncarnationId!;
        var provider = SelectedNativeVacationProvider!.Value;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actor = statusPresentationActor;
        SenderSettingsMutationOwner? originalOwner = null;
        bool MayPublishCompletion() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) && !mailContentActorHandoffUnavailable &&
            !senderSettingsOperationClosed && !settingsSenderRecoveryClosed &&
            ReferenceEquals(statusPresentationActor, actor) && actor is { IsHeadless: false };
        bool OnOriginalActor() => MayPublishCompletion() && Dispatcher.UIThread.CheckAccess() && actor!.IsCurrentActor;
        Task actual;
        Task completion;
        try
        {
            actual = StartSenderSettingsMutationAsync(async owner =>
            {
                originalOwner = owner; // Original admission invokes this before its start-barrier await.
                if (!await start.Task || !source() || !OwnsSenderSettingsMutation(owner))
                { RecordSettingsSenderKnownRefusal(owner); return; }
                if (owner.UnfinishedAction is not { } action) return;
                var settlement = new AccountSetupActionSettlement(); action.OriginalNativeVacationSettlement = settlement;
                RetainSettingsSenderOriginalFact(action, settlement); RequireSettingsSenderActionReporting(owner);
                using var cancellation = new CancellationTokenSource(); nativeVacationCancellation = cancellation;
                nativeVacationBusy = true; nativeVacationStatusKey = "checking";
                Exception? primary = null;
                try
                {
                    NotifyNativeVacation();
                    if (!source() || !OwnsSenderSettingsMutation(owner))
                    { RecordSettingsSenderKnownRefusal(owner); return; }
                    bool Current() => source() && OwnsSenderSettingsMutation(owner) &&
                        (review is null || AllowsAppEffect(TapalAppEffect.ProviderMailChanges));
                    var lower = review is null
                        ? accountSetupService.ReadNativeVacationObservedAsync(accountId, incarnation, provider, Current, settlement, cancellation.Token)
                        : accountSetupService.ChangeNativeVacationObservedAsync(review.Observation, review.Change, Current, settlement, cancellation.Token);
                    action.OriginalNativeVacationTask = lower; RetainSettingsSenderOriginalFact(action, lower);
                    var result = await lower;
                    action.OriginalNativeVacationReturn = result; // Actual ACK/unknown/cleanup BEFORE UI callbacks.
                    RecordSettingsSenderActionReturn(owner, result);
                    if (!Current()) return;
                    nativeVacationLastResult = result; nativeVacationResultCurrent = source;
                    nativeVacationObservation = result.Observation;
                    nativeVacationObservationCurrent = result.Observation is null || result.CleanupNeedsAttention ||
                        !settlement.LeaseRetirementObserved ? null : source;
                    nativeVacationStatusKey = result.CleanupNeedsAttention ? "cleanup" : result.Outcome switch
                    {
                        NativeVacationAccountOutcome.Observed => "observed-status",
                        NativeVacationAccountOutcome.Changed => "changed",
                        NativeVacationAccountOutcome.UnknownAfterWrite => "unknown",
                        NativeVacationAccountOutcome.ReturnedNeedsReview => "readback-held",
                        _ => "held"
                    };
                }
                catch (Exception error)
                {
                    primary = error; RecordSettingsSenderActionFailure(owner, action, error);
                    if (source())
                    {
                        nativeVacationLastResult = null; nativeVacationResultCurrent = null;
                        nativeVacationObservation = null; nativeVacationObservationCurrent = null; nativeVacationStatusKey = "cleanup";
                    }
                    throw;
                }
                finally
                {
                    nativeVacationBusy = false;
                    if (ReferenceEquals(nativeVacationCancellation, cancellation)) nativeVacationCancellation = null;
                    try { if (source()) NotifyNativeVacation(); }
                    catch (Exception notification) when (primary is not null)
                    { action.ReportingFailure ??= notification; RecordSettingsSenderActionFailure(owner, action, notification); }
                }
            }, requiresLiveView: true, unfinishedKind: provider == MailProviderKind.Gmail
                ? review is null ? SettingsSenderSubmissionKind.ReadGmailVacation : review.Change.IsDisable ? SettingsSenderSubmissionKind.DisableGmailVacation : SettingsSenderSubmissionKind.ApplyGmailVacation
                : review is null ? SettingsSenderSubmissionKind.ReadGraphVacation : review.Change.IsDisable ? SettingsSenderSubmissionKind.DisableGraphVacation : SettingsSenderSubmissionKind.ApplyGraphVacation);
            if (originalOwner is not null) nativeVacationPresentationTask = actual;
            completion = CompleteNativeVacationPresentationAsync(actual, originalOwner, source, MayPublishCompletion, OnOriginalActor);
            if (originalOwner?.UnfinishedAction is { } action)
            {
                action.OriginalNativeVacationCompletionTask = completion; // SAME returned Task before fallible retention/start release.
                RetainSettingsSenderOriginalFact(action, completion);
            }
        }
        catch { start.TrySetResult(false); throw; }
        start.TrySetResult(true); // Business and completion Tasks are retained before any provider entry.
        return completion;
    }
    private async Task CompleteNativeVacationPresentationAsync(Task original, SenderSettingsMutationOwner? originalOwner,
        Func<bool> source, Func<bool> mayPublish, Func<bool> onOriginalActor)
    {
        Exception? first = null;
        try { await original; } catch (Exception error) { first = error; }
        if (originalOwner is { } owner && mayPublish())
        {
            var action = owner.UnfinishedAction;
            Exception? callbackFailure = null;
            var notificationsReturned = false;
            var benignlyRevoked = false;
            string? presentationStatus = onOriginalActor() ? nativeVacationStatusKey : null;
            bool CurrentTurn() => onOriginalActor() && ReferenceEquals(nativeVacationPresentationTask, original);
            bool OwnsPresentation() => CurrentTurn() && owner.Mutation == senderSettingsMutationRevision;
            void RetainFailure(Exception actual)
            {
                callbackFailure ??= actual;
                if (action is not null)
                {
                    action.OriginalNativeVacationCompletionFailure ??= actual;
                    action.ReportingFailure ??= actual;
                }
            }
            void RetainCurrentNotificationDebt()
            {
                if (!OwnsPresentation() || nativeVacationReview is not null || nativeVacationPermissionReview is not null ||
                    !string.Equals(nativeVacationStatusKey, presentationStatus, StringComparison.Ordinal)) return;
                settingsSenderRecoveryNotificationDebt = true;
                // Only this operation's own status may change. A later review,
                // cancellation or validation message keeps its presentation.
                if (presentationStatus is "checking" or "observed-status" or "changed" or "held" or "unknown" or
                    "readback-held" or "cleanup" or "completed-stale" or "completed-stale-attention")
                    nativeVacationStatusKey = "presentation-held";
            }
            try
            {
                var published = await PublishSenderSettingsOnActorAsync(() =>
                {
                    if (!CurrentTurn()) { benignlyRevoked = true; return; }
                    try
                    {
                        // This retires presentation only. Stale input still
                        // forbids provider-field or permission projection.
                        if (owner.Mutation == senderSettingsMutationRevision && !source() &&
                            nativeVacationStatusKey == "checking" && nativeVacationReview is null && nativeVacationPermissionReview is null)
                        {
                            var result = action?.OriginalNativeVacationReturn;
                            var lease = action?.OriginalNativeVacationSettlement;
                            var attention = first is not null || result?.CleanupNeedsAttention == true ||
                                result?.Outcome is NativeVacationAccountOutcome.UnknownAfterWrite or NativeVacationAccountOutcome.ReturnedNeedsReview ||
                                lease is not null && (lease.AcquireEntered && !lease.AcquireReturned ||
                                    lease.ActualLease is not null && !lease.LeaseRetirementObserved);
                            nativeVacationStatusKey = attention ? "completed-stale-attention" : "completed-stale";
                        }
                        presentationStatus = nativeVacationStatusKey;
                        NotifyNativeVacation(CurrentTurn);
                        if (!CurrentTurn()) { benignlyRevoked = true; return; }
                        notificationsReturned = true;
                        if (action is not null) action.OriginalNativeVacationCompletionNotificationsReturned = true;
                    }
                    catch (Exception actual)
                    {
                        RetainFailure(actual); // SAME receiver BEFORE the original publisher can catch it.
                        throw;
                    }
                });
                if (action is not null) action.OriginalNativeVacationCompletionPublished = published;
                var publicationConfirmed = action?.OriginalNativeVacationCompletionPublished ?? published;
                var notificationConfirmed = action?.OriginalNativeVacationCompletionNotificationsReturned ?? notificationsReturned;
                if ((!publicationConfirmed || !notificationConfirmed) && !benignlyRevoked)
                    RetainCurrentNotificationDebt(); // False has no fabricated exception/cause/domain meaning.
                var reportedFailure = action?.OriginalNativeVacationCompletionFailure ?? callbackFailure;
                if (reportedFailure is not null) ExceptionDispatchInfo.Capture(reportedFailure).Throw();
            }
            catch (Exception actual)
            {
                RetainFailure(actual);
                RetainCurrentNotificationDebt();
                first = first is null ? actual : new AggregateException(first, actual);
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private async Task JoinOriginalNativeVacationActionsAsync(Task registeredBusiness)
    {
        Exception? first = null;
        // Close captures this existing registration under the original gate.
        // Its settlement covers admission before Frame/completion binding;
        // the completion helper itself is deliberately outside registration.
        await Join(registeredBusiness).ConfigureAwait(false);
        for (var i = 0; i < settingsSenderActions.Count; i++)
        {
            var action = settingsSenderActions[i];
            if (action.Kind is not (SettingsSenderSubmissionKind.ReadGmailVacation or SettingsSenderSubmissionKind.ApplyGmailVacation or
                    SettingsSenderSubmissionKind.DisableGmailVacation or SettingsSenderSubmissionKind.ReadGraphVacation or
                    SettingsSenderSubmissionKind.ApplyGraphVacation or SettingsSenderSubmissionKind.DisableGraphVacation) && action.OriginalNativeVacationCompletionTask is null) continue;
            await Join(action.Frame?.ActualFullTask).ConfigureAwait(false);
            await Join(action.OriginalNativeVacationTask).ConfigureAwait(false);
            await Join(action.OriginalNativeVacationCompletionTask).ConfigureAwait(false);
            if (action.OriginalNativeVacationSettlement is { } retirement &&
                (retirement.AcquireEntered && !retirement.AcquireReturned || retirement.ActualLease is not null && !retirement.LeaseRetirementObserved))
            {
                var failure = retirement.AcquireFailure ?? retirement.DisposeFailure ??
                    new InvalidOperationException("The original provider account lease retirement is unconfirmed.");
                first = first is null ? failure : new AggregateException(first, failure);
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        async Task Join(Task? task)
        {
            if (task is null) return;
            try { await task.ConfigureAwait(false); }
            catch (Exception error) { first = first is null ? error : new AggregateException(first, error); }
        }
    }
    private void NotifyNativeVacation(Func<bool>? continuation = null)
    {
        bool Current() => continuation?.Invoke() != false && !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
        foreach (var name in new[] { nameof(IsNativeVacationSupportedProvider), nameof(IsNativeVacationGraph), nameof(IsNativeVacationGmail),
            nameof(IsGraphVacationPersonal), nameof(NativeVacationTitle), nameof(NativeVacationIntro), nameof(NativeVacationHelp), nameof(NativeVacationNoCas),
            nameof(NativeVacationCheckLabel), nameof(NativeVacationPermissionLabel), nameof(NativeVacationApplyLabel), nameof(NativeVacationReviewAccessibility),
            nameof(NativeVacationContinuePermissionLabel), nameof(CanAuthorizeNativeVacationRead),
            nameof(GraphVacationOutsideNone), nameof(GraphVacationOutsideContacts), nameof(GraphVacationOutsideAll), nameof(NativeVacationStatus), nameof(NativeVacationDetail), nameof(HasNativeVacationDetail), nameof(NativeVacationObserved),
            nameof(HasNativeVacationReview), nameof(NativeVacationReviewText), nameof(HasNativeVacationPermissionReview),
            nameof(NativeVacationPermissionText), nameof(CanCheckNativeVacation), nameof(CanReviewNativeVacation),
            nameof(CanDisableNativeVacation), nameof(CanApplyNativeVacation), nameof(CanAuthorizeNativeVacation),
            nameof(CanContinueNativeVacationPermission), nameof(CanCancelNativeVacationCheck) })
        { if (!Current()) return; OnPropertyChanged(name); }
        if (!Current()) return; CheckNativeVacationCommand.NotifyCanExecuteChanged();
        if (!Current()) return; ReviewNativeVacationCommand.NotifyCanExecuteChanged();
        if (!Current()) return; ReviewDisableNativeVacationCommand.NotifyCanExecuteChanged();
        if (!Current()) return; ApplyNativeVacationCommand.NotifyCanExecuteChanged();
        if (!Current()) return; ReviewNativeVacationPermissionCommand.NotifyCanExecuteChanged();
        if (!Current()) return; ReviewNativeVacationReadPermissionCommand.NotifyCanExecuteChanged();
        if (!Current()) return; ContinueNativeVacationPermissionCommand.NotifyCanExecuteChanged();
        if (!Current()) return; CancelNativeVacationCheckCommand.NotifyCanExecuteChanged();
    }
}
