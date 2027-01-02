using System.Globalization;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Mime;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record OnboardingStep(string Id, string ShortTitle, string Title, string Body, string Footer);

    private sealed record OnboardingTrustMessage(string Title, string Body, string Detail);

    private enum OnboardingLocalReviewKind { Import, Privacy }

    // This is only the original onboarding owner's presentation visit. It
    // carries no checkpoint, provider, picker, import or privacy-write grant.
    private sealed class OnboardingLocalReviewVisit
    {
        internal required OnboardingLocalReviewKind Kind;
        internal required ShellNavigationItem SettingsNavigation;
        internal required ShellNavigationItem PriorNavigation;
        internal required CompanionRailItemViewModel? PriorCompanion;
        internal required string PriorSection;
        internal required StatusPresentationActorBinding? Actor;
        internal long StateIntent, NavigationIntent, CompanionIntent, SectionRevision;
        internal bool Returning;
        internal Exception? FirstFailure, NotificationFailure;
    }

    private OnboardingLocalReviewVisit? onboardingLocalReviewVisit;

    private bool HasActiveOnboardingLocalReviewRequest =>
        onboardingLocalReviewVisit is { } visit && currentOnboardingState == OnboardingState.Active &&
        onboardingStepIndex == 0 && !disposed &&
        ReferenceEquals(visit.Actor, statusPresentationActor);

    public bool IsOnboardingLocalReviewRequested => HasActiveOnboardingLocalReviewRequest;
    public bool IsOnboardingLocalReviewVisible => HasActiveOnboardingLocalReviewRequest &&
        onboardingLocalReviewVisit is { } visit && ReferenceEquals(selectedNavigationItem, visit.SettingsNavigation) &&
        string.Equals(SelectedSettingsSection, ReviewSettingsSection(visit.Kind), StringComparison.Ordinal);
    public bool IsOnboardingImportReviewVisible => IsOnboardingLocalReviewVisible &&
        onboardingLocalReviewVisit!.Kind == OnboardingLocalReviewKind.Import;
    public bool IsOnboardingPrivacyReviewVisible => IsOnboardingLocalReviewVisible &&
        onboardingLocalReviewVisit!.Kind == OnboardingLocalReviewKind.Privacy;
    public bool IsOnboardingMainNavigationVisible => !HasActiveOnboardingLocalReviewRequest;
    public bool IsOnboardingStatusBarVisible => !HasActiveOnboardingLocalReviewRequest && IsStatusBarVisible;
    public bool IsOnboardingSettingsNavigationVisible => !HasActiveOnboardingLocalReviewRequest;
    public bool IsOnboardingSupportGeneralVisible => !IsOnboardingImportReviewVisible;
    public int OnboardingSettingsContentColumn => HasActiveOnboardingLocalReviewRequest ? 0 : 2;
    public int OnboardingSettingsContentColumnSpan => HasActiveOnboardingLocalReviewRequest ? 3 : 1;
    public double OnboardingSettingsWorkspaceOpacity => IsOnboardingLocalReviewVisible ? 1 : ContentWorkspaceOpacity;
    public bool IsOnboardingSettingsWorkspaceInteractive => IsOnboardingLocalReviewVisible || IsContentWorkspaceVisible;
    public bool CanOpenOnboardingLocalReview => !HasActiveOnboardingLocalReviewRequest && IsOnboardingWizardOpen && IsOnboardingWelcomeStep &&
        !IsAccountSetupBusy && !IsCommandPaletteOpen &&
        !IsShortcutOverlayOpen && !IsComposerOpen && CanCaptureOnboardingOperation();
    public bool CanReturnToOnboardingWelcome => HasActiveOnboardingLocalReviewRequest && CanCaptureOnboardingOperation();

    private static string ReviewSettingsSection(OnboardingLocalReviewKind kind) =>
        kind == OnboardingLocalReviewKind.Import ? SettingsSectionDiagnostics : SettingsSectionPrivacy;

    // Every predicted increment belongs to the original per-field setter.
    // Newer equal/ABA ingress revokes an older callback tail; no late counter
    // sample is accepted as proof of the old request's write.
    private sealed class OnboardingReviewRouteSource(MainWindowViewModel owner, OnboardingOperation original, OnboardingLocalReviewVisit visit)
    {
        internal OnboardingOperation Original { get; } = original;
        internal OnboardingLocalReviewVisit Visit { get; } = visit;
        internal long Navigation = owner.filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        internal long Companion = owner.filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        internal long Section = owner.senderSettingsPaneRevision;
        internal long? NavigationAttempt, CompanionAttempt, SectionAttempt;
        internal bool CurrentFields =>
            (owner.filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == Navigation ||
             NavigationAttempt == owner.filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]) &&
            (owner.filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == Companion ||
             CompanionAttempt == owner.filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]) &&
            (owner.senderSettingsPaneRevision == Section || SectionAttempt == owner.senderSettingsPaneRevision);
        internal bool Current => owner.OwnsOnboardingSource(Original);
    }

    private OnboardingReviewRouteSource CaptureOnboardingReviewRoute(OnboardingOperation original, OnboardingLocalReviewVisit visit)
    {
        var source = new OnboardingReviewRouteSource(this, original, visit);
        var prior = original.OriginalContinuation;
        original.OriginalContinuation = () => prior?.Invoke() != false && source.CurrentFields;
        return source;
    }

    private bool SetOnboardingReviewSection(OnboardingReviewRouteSource source, string value)
    {
        if (!source.Current) return false;
        var next = EqualityComparer<string>.Default.Equals(SelectedSettingsSection, value)
            ? source.Section : checked(source.Section + 1);
        source.SectionAttempt = next;
        try
        {
            return SetOnboardingNavigationOwned(source.Original, ref selectedSettingsSection, value,
                    nameof(SelectedSettingsSection), (section, current) => HandleSelectedSettingsSectionChanged(section, current),
                    retainEnteredAttemptOnFailure: true) &&
                senderSettingsPaneRevision == next && source.Current;
        }
        finally
        {
            // Record only this exact setter's predicted accepted write, even
            // if one of its later callbacks threw. Never sample newest state.
            if (source.Current && senderSettingsPaneRevision == next &&
                EqualityComparer<string>.Default.Equals(SelectedSettingsSection, value))
                source.Visit.SectionRevision = source.Section = next;
            source.SectionAttempt = null;
        }
    }

    private bool SetOnboardingReviewNavigation(OnboardingReviewRouteSource source, ShellNavigationItem value)
    {
        if (!source.Current) return false;
        var next = checked(source.Navigation + 1);
        var changed = !EqualityComparer<ShellNavigationItem>.Default.Equals(selectedNavigationItem, value);
        var paneNext = changed ? checked(source.Section + 1) : source.Section;
        source.NavigationAttempt = next;
        source.SectionAttempt = paneNext; // original navigation handler owns this exact increment
        try
        {
            return SetFilesSurfaceProperty(ref selectedNavigationItem, value,
                FilesSurfaceProperty.SelectedNavigationItem, nameof(SelectedNavigationItem),
                OnSelectedNavigationItemChanged, () => source.Current,
                (navigation, current) => OnSelectedNavigationItemChanged(navigation, current,
                    scopedOnboarding: source.Original)) && source.Current;
        }
        finally
        {
            // The original setter reserves this exact intent before changing
            // callbacks. Retain its entered attempt even if storage did not
            // happen; a later own Back can restore the captured presentation.
            if (source.Current && filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == next)
                source.Visit.NavigationIntent = source.Navigation = next;
            if (source.Current && senderSettingsPaneRevision == paneNext)
                source.Visit.SectionRevision = source.Section = paneNext;
            source.NavigationAttempt = null;
            source.SectionAttempt = null;
        }
    }

    private bool SetOnboardingReviewCompanion(OnboardingReviewRouteSource source, CompanionRailItemViewModel? value)
    {
        if (!source.Current) return false;
        var next = checked(source.Companion + 1);
        source.CompanionAttempt = next;
        try
        {
            return SetSelectedCompanionItemWithContactsReadOwnership(value, () => source.Current) && source.Current;
        }
        finally
        {
            if (source.Current && filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == next)
                source.Visit.CompanionIntent = source.Companion = next;
            source.CompanionAttempt = null;
        }
    }

    private bool OpenOnboardingLocalReviewCore(OnboardingOperation original, OnboardingLocalReviewKind kind)
    {
        if (!OwnsOnboardingSource(original) || !CanOpenOnboardingLocalReview) return false;
        var settings = NavigationItems.FirstOrDefault(item => item.Section == ShellSection.Settings);
        if (settings is null) return false;
        var visit = new OnboardingLocalReviewVisit
        {
            Kind = kind, SettingsNavigation = settings, PriorNavigation = selectedNavigationItem,
            PriorCompanion = selectedCompanionItem, PriorSection = SelectedSettingsSection,
            Actor = original.Actor, StateIntent = original.StateIntent,
            NavigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            CompanionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem],
            SectionRevision = senderSettingsPaneRevision
        };
        var route = CaptureOnboardingReviewRoute(original, visit);
        // The SAME product visit owns partial entry before any borrowed
        // property notification. Failure preserves an explicit neutral Back.
        onboardingLocalReviewVisit = visit;
        Exception? first = null;
        try
        {
            return SetOnboardingReviewSection(route, ReviewSettingsSection(kind)) &&
                SetOnboardingReviewNavigation(route, settings) && SetOnboardingReviewCompanion(route, null) && route.Current;
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            visit.FirstFailure ??= error;
            first = error;
            throw;
        }
        finally
        {
            try { NotifyOnboardingLocalReviewChanged(() => route.Current && ReferenceEquals(onboardingLocalReviewVisit, visit)); }
            catch (Exception reporting)
            {
                // Reporting is an actual separate failure on this SAME
                // operation/visit, not physical retirement debt or a replay.
                original.LocalReviewReportingFailure ??= reporting;
                visit.NotificationFailure ??= reporting;
                original.FirstFailure ??= reporting;
                visit.FirstFailure ??= reporting;
                if (first is null) throw;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }
        }
    }

    private bool ReturnToOnboardingWelcomeCore(OnboardingOperation original, OnboardingLocalReviewVisit expectedVisit)
    {
        if (!OwnsOnboardingSource(original) || !HasActiveOnboardingLocalReviewRequest ||
            !ReferenceEquals(onboardingLocalReviewVisit, expectedVisit)) return false;
        var restorePresentation =
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == expectedVisit.NavigationIntent &&
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == expectedVisit.CompanionIntent &&
            senderSettingsPaneRevision == expectedVisit.SectionRevision &&
            NavigationItems.Any(item => ReferenceEquals(item, expectedVisit.PriorNavigation)) &&
            (expectedVisit.PriorCompanion is null || CompanionRailItems.Any(item => ReferenceEquals(item, expectedVisit.PriorCompanion)));
        var route = CaptureOnboardingReviewRoute(original, expectedVisit);
        Exception? first = null;
        expectedVisit.Returning = true;
        try
        {
            if (restorePresentation &&
                (!SetOnboardingReviewSection(route, expectedVisit.PriorSection) ||
                 !SetOnboardingReviewNavigation(route, expectedVisit.PriorNavigation) ||
                 !SetOnboardingReviewCompanion(route, expectedVisit.PriorCompanion))) return false;
            if (!route.Current || !ReferenceEquals(onboardingLocalReviewVisit, expectedVisit)) return false;
            // Only after the actual restoration returns may this exact visit
            // retire. Any partial failure leaves its current Back receipt.
            onboardingLocalReviewVisit = null;
            return true;
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            expectedVisit.FirstFailure ??= error;
            first = error;
            throw;
        }
        finally
        {
            expectedVisit.Returning = false;
            try { NotifyOnboardingLocalReviewChanged(() => route.Current &&
                (onboardingLocalReviewVisit is null || ReferenceEquals(onboardingLocalReviewVisit, expectedVisit))); }
            catch (Exception reporting)
            {
                // Reporting is an actual separate failure on this SAME
                // operation/visit, not physical retirement debt or a replay.
                original.LocalReviewReportingFailure ??= reporting;
                expectedVisit.NotificationFailure ??= reporting;
                original.FirstFailure ??= reporting;
                expectedVisit.FirstFailure ??= reporting;
                if (first is null) throw;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }
        }
    }

    private void NotifyOnboardingLocalReviewChanged(Func<bool> current)
    {
        Exception? first = null;
        foreach (var name in new[]
        {
            nameof(IsOnboardingLocalReviewRequested), nameof(IsOnboardingLocalReviewVisible), nameof(IsOnboardingImportReviewVisible),
            nameof(IsOnboardingPrivacyReviewVisible), nameof(IsOnboardingMainNavigationVisible),
            nameof(IsOnboardingSettingsNavigationVisible), nameof(IsOnboardingStatusBarVisible), nameof(IsOnboardingSupportGeneralVisible),
            nameof(OnboardingSettingsContentColumn), nameof(OnboardingSettingsContentColumnSpan),
            nameof(OnboardingSettingsWorkspaceOpacity), nameof(IsOnboardingSettingsWorkspaceInteractive),
            nameof(IsMailWorkspaceVisible), nameof(IsOnboardingWizardOpen), nameof(IsMailToolbarVisible),
            nameof(IsResponsiveRightRailVisible), nameof(ResponsiveRightRailPaneWidth),
            nameof(ResponsiveRightRailPaneOpacity), nameof(ResponsiveRightRailContentOpacity),
            nameof(CanOpenOnboardingLocalReview), nameof(CanReturnToOnboardingWelcome)
        })
        {
            if (!current()) break;
            try { OnPropertyChanged(name); } catch (Exception error) { first ??= error; }
        }
        if (current())
            try { NotifyOnboardingShortcutCommandsChanged(current); } catch (Exception error) { first ??= error; }
        if (current())
            try { OpenOnboardingImportReviewCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (current())
            try { OpenOnboardingPrivacyReviewCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (current())
            try { ReturnToOnboardingWelcomeCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanOpenOnboardingLocalReview))]
    private void OpenOnboardingImportReview() =>
        _ = RunSynchronousOnboardingAction(original => OpenOnboardingLocalReviewCore(original, OnboardingLocalReviewKind.Import));

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanOpenOnboardingLocalReview))]
    private void OpenOnboardingPrivacyReview() =>
        _ = RunSynchronousOnboardingAction(original => OpenOnboardingLocalReviewCore(original, OnboardingLocalReviewKind.Privacy));

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanReturnToOnboardingWelcome))]
    private void ReturnToOnboardingWelcome()
    {
        var originalVisit = onboardingLocalReviewVisit;
        if (originalVisit is not null)
            _ = RunSynchronousOnboardingAction(original => ReturnToOnboardingWelcomeCore(original, originalVisit));
    }

    // Immutable action input, separate from the stable visit. It never
    // crosses into native strings; native receives only an opaque ordinal.
    internal sealed class NativeOnboardingReviewInput
    {
        internal required MainWindowViewModel Owner;
        internal required int Mode; // 1 Welcome, 2 imports, 3 Privacy, 4 partial-entry Back only
        internal required object? Visit;
        internal required StatusPresentationActorBinding? Actor;
        internal required object? Operation;
        internal required object? PendingFile;
        internal long Navigation, StateIntent, SetupInput, PrivacyInput, PrivacyPolicy;
        internal long SurfaceNavigation, SurfaceCompanion, Section;
        internal long ImportSource, Picker, ImportPresentation, CalendarImport, MboxPolicyInput;
        internal int Step;
        internal MboxImportPolicy? MboxPolicy;
    }

    internal NativeOnboardingReviewInput? CaptureNativeOnboardingReviewInput()
    {
        AssertNativeAccessibilityActor();
        if (!CanCaptureOnboardingOperation() || !IsFirstRunOnboardingActive ||
            !IsOnboardingWelcomeStep) return null;
        var mode = IsOnboardingImportReviewVisible ? 2 : IsOnboardingPrivacyReviewVisible ? 3 :
            HasActiveOnboardingLocalReviewRequest ? 4 : IsOnboardingWizardOpen ? 1 : 0;
        if (mode == 0) return null;
        return new()
        {
            Owner = this, Mode = mode, Visit = onboardingLocalReviewVisit, Actor = statusPresentationActor,
            Navigation = Interlocked.Read(ref onboardingNavigationRevision),
            StateIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.CurrentOnboardingState],
            SetupInput = Onboarding.SetupInputRevision,
            PrivacyInput = Interlocked.Read(ref privacyChoiceAssignmentRevision), PrivacyPolicy = aiPrivacyRevision,
            SurfaceNavigation = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            SurfaceCompanion = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem],
            Section = senderSettingsPaneRevision, Step = onboardingStepIndex,
            ImportSource = Interlocked.Read(ref mailImportSourceGeneration), Picker = Interlocked.Read(ref mailImportPickerGeneration),
            ImportPresentation = Interlocked.Read(ref mailImportOperationPresentationVersion),
            CalendarImport = Interlocked.Read(ref calendarImportOperationRevision),
            Operation = activeMailImportCts, PendingFile = pendingImportFile, MboxPolicy = selectedMboxImportPolicy,
            MboxPolicyInput = mboxPolicyInputRevision
        };
    }

    internal bool IsCurrentNativeOnboardingReviewInput(NativeOnboardingReviewInput original) =>
        IsCurrentNativeOnboardingReviewInput(original, null);

    private bool IsCurrentNativeOnboardingReviewInputExceptPolicy(NativeOnboardingReviewInput original) =>
        IsCurrentNativeOnboardingReviewInput(original, null, ignorePolicy: true);

    private bool IsCurrentNativeOnboardingReviewInput(NativeOnboardingReviewInput original, long? ownNavigation, bool ignorePolicy = false) =>
        ReferenceEquals(original.Owner, this) && CanCaptureOnboardingOperation() &&
        ReferenceEquals(original.Actor, statusPresentationActor) &&
        ReferenceEquals(original.Visit, onboardingLocalReviewVisit) && IsFirstRunOnboardingActive &&
        onboardingStepIndex == original.Step && Onboarding.SetupInputRevision == original.SetupInput &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.CurrentOnboardingState] == original.StateIntent &&
        (Interlocked.Read(ref onboardingNavigationRevision) == original.Navigation ||
            ownNavigation == Interlocked.Read(ref onboardingNavigationRevision)) &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == original.SurfaceNavigation &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == original.SurfaceCompanion &&
        senderSettingsPaneRevision == original.Section &&
        Interlocked.Read(ref privacyChoiceAssignmentRevision) == original.PrivacyInput && aiPrivacyRevision == original.PrivacyPolicy &&
        Interlocked.Read(ref mailImportSourceGeneration) == original.ImportSource &&
        Interlocked.Read(ref mailImportPickerGeneration) == original.Picker &&
        Interlocked.Read(ref mailImportOperationPresentationVersion) == original.ImportPresentation &&
        Interlocked.Read(ref calendarImportOperationRevision) == original.CalendarImport &&
        ReferenceEquals(activeMailImportCts, original.Operation) && ReferenceEquals(pendingImportFile, original.PendingFile) &&
        (ignorePolicy || selectedMboxImportPolicy == original.MboxPolicy && mboxPolicyInputRevision == original.MboxPolicyInput) &&
        (original.Mode == 1 ? !HasActiveOnboardingLocalReviewRequest && IsOnboardingWizardOpen && IsOnboardingWelcomeStep :
            original.Mode == 2 ? IsOnboardingImportReviewVisible : original.Mode == 3 ? IsOnboardingPrivacyReviewVisible :
            original.Mode == 4 && HasActiveOnboardingLocalReviewRequest && !IsOnboardingLocalReviewVisible);

    internal static bool IsNativeOnboardingReviewActionAllowed(int mode, string action) => mode switch
    {
        1 => action is "onboarding-review-imports" or "onboarding-review-privacy" or "onboarding-review-skip",
        2 => action is "onboarding-review-back" or "settings-diagnostics-stop-import" or
            "settings-diagnostics-request-import-rollback" or "settings-diagnostics-cancel-import-rollback" or
            "settings-diagnostics-confirm-import-rollback" or "settings-diagnostics-choose-import-file" or
            "settings-diagnostics-choose-import-folder" or "settings-diagnostics-import-eml" or
            "settings-diagnostics-import-mbox" or "settings-diagnostics-import-vcard" or
            "settings-diagnostics-import-apple-mail" or "settings-diagnostics-import-thunderbird" or
            "settings-diagnostics-import-mbox-rd" or "settings-diagnostics-import-mbox-o" or
            "settings-diagnostics-import-mbox-thunderbird",
        3 => action is "onboarding-review-back" or "settings-privacy-toggle-remote-content" or
            "settings-privacy-toggle-attachment-confirmation" or "settings-privacy-toggle-local-ai" or
            "settings-privacy-toggle-local-embeddings" or "settings-privacy-retry-save" or "settings-privacy-reset" or
            "settings-privacy-clear-remote-content-trust",
        4 => action == "onboarding-review-back",
        _ => false
    };

    internal bool TryRunNativeOnboardingReviewAction(NativeOnboardingReviewInput input, string actionId)
    {
        AssertNativeAccessibilityActor();
        if (!IsNativeOnboardingReviewActionAllowed(input.Mode, actionId) ||
            !IsCurrentNativeOnboardingReviewInput(input)) return false;
        if (actionId == "onboarding-review-skip")
        {
            var lifetime = NativeManagedBridgeLifetime;
            try
            {
                // Consult the actual command gate without its ExecuteAsync
                // notifications, which can lose the same-call Task return.
                if (!SkipOnboardingCommand.CanExecute(null) || !IsCurrentNativeOnboardingReviewInput(input) ||
                    !lifetime.IsOpen || !lifetime.Work.TryReserve(out var originalNativeWork)) return false;
                // SAME original encompassing Skip task; no outer onboarding
                // capacity-one flight or second Skip/Save implementation.
                var actual = SkipOnboardingAsync();
                originalNativeWork.Bind(actual); // original native Close owns Full before Track
                TrackNativeAccessibilityAction(actual); // pure-lock observation, never custody proof
                return true; // invoked/Task received, not save/completion/retirement ACK
            }
            catch (Exception first)
            {
                // The bridge's inner safe callback catches/logs. Retain the
                // actual error first. An entered/missing return or failed Bind
                // leaves its original reservation held: no abandon or retry.
                lifetime.RetainFailure(first);
                throw;
            }
        }
        if (actionId == "onboarding-review-imports" || actionId == "onboarding-review-privacy")
            return RunSynchronousOnboardingAction(original =>
                OpenOnboardingLocalReviewCore(original, actionId == "onboarding-review-imports" ?
                    OnboardingLocalReviewKind.Import : OnboardingLocalReviewKind.Privacy));
        if (actionId == "onboarding-review-back")
            return input.Visit is OnboardingLocalReviewVisit visit &&
                RunSynchronousOnboardingAction(original => ReturnToOnboardingWelcomeCore(original, visit));
        if (actionId.StartsWith("settings-privacy-", StringComparison.Ordinal))
            return TryRunNativeSettingsPrivacyAction(actionId, input) == true;
        return TryRunNativeSettingsDiagnosticsAction(actionId, input) == true;
    }

    private async Task StartOnboardingLocalReviewNativeActionAsync(
        NativeOnboardingReviewInput input, Func<OnboardingOperation, Task> action, string failureLabel)
    {
        if (!IsCurrentNativeOnboardingReviewInput(input)) return;
        // The actual original Flight is this action's intent. It must not
        // rewrite the separate visit/navigation input merely to start work.
        var original = CaptureOnboardingOperation();
        original.OriginalContinuation = () => IsCurrentNativeOnboardingReviewInput(input);
        var start = onboardingCompletionProducers.TryStartLatest(flight =>
        {
            original.Flight = flight;
            return RunBackgroundOwnedTaskBodyAsync(() => InvokeBackgroundOwnedUiTaskAsync(async () =>
            {
                if (!OwnsOnboardingSource(original)) return;
                var acquired = false;
                Exception? first = null;
                try
                {
                    await nativeDiagnosticsActionLock.WaitAsync();
                    acquired = true;
                    if (!OwnsOnboardingSource(original)) return;
                    // After this actual invocation, always join its exact Task.
                    // Back/new input may revoke reporting, never the entered body.
                    var actual = action(original);
                    original.LocalReviewActionTask = actual;
                    await actual;
                }
                catch (Exception error)
                {
                    original.FirstFailure ??= error;
                    first = error;
                    try
                    {
                        if (OwnsOnboardingSource(original))
                            _ = PublishOnboardingHeadline(original, failureLabel + " needs review; its original result is retained.");
                    }
                    catch (Exception reporting) { original.LocalReviewReportingFailure ??= reporting; }
                    throw;
                }
                finally
                {
                    if (acquired)
                        try { nativeDiagnosticsActionLock.Release(); }
                        catch (Exception cleanup)
                        {
                            original.LocalReviewCleanupFailure ??= cleanup;
                            if (first is null) throw;
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                        }
                }
            }));
        });
        // Await this exact returned producer, never newest native-action state.
        original.LocalReviewProducer = start.Producer;
        if (start.Producer is not null) await start.Producer;
    }

    private void QueueOnboardingLocalReviewNativeAction(NativeOnboardingReviewInput input,
        Func<OnboardingOperation, Task> action, string failureLabel) =>
        TrackNativeAccessibilityAction(StartOnboardingLocalReviewNativeActionAsync(input, action, failureLabel));

    private async Task RunOnboardingLocalReviewPrivacyNativeActionAsync(
        OnboardingOperation original, NativeOnboardingReviewInput input, Func<Task> action, string failureLabel)
    {
        // These are the actual original runner/result handles issued before
        // Attach/Track/start callbacks. A latest-list pointer is not custody.
        if (!IsCurrentNativeOnboardingReviewInput(input)) return;
        Task? runner = null;
        Task<NativeMailAttemptResult>? result = null;
        Exception? first = null;
        try
        {
            _ = QueueNativeMailAction(() => IsCurrentNativeOnboardingReviewInput(input) ? action() : Task.CompletedTask,
                failureLabel, null, out runner, out result);
        }
        catch (Exception error) { original.FirstFailure ??= error; first = error; }
        finally
        {
            // The out handles may already have been issued when a later
            // original Attach/Track callback failed. Retain both regardless.
            original.LocalReviewNativeRunner = runner;
            original.LocalReviewNativeResult = result;
        }
        if (runner is not null)
            try { await runner; }
            catch (Exception error) { original.FirstFailure ??= error; first ??= error; }
        if (result is not null)
            try { _ = await result; }
            catch (Exception error) { original.FirstFailure ??= error; first ??= error; }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static readonly OnboardingStep[] OnboardingSteps =
    [
        new(
            "welcome",
            "Welcome",
            "Welcome to a calmer inbox",
            "Tapal is built for people who want their mailbox cleaned, organized, and explainable without becoming their own mail administrator.",
            "Start with one mailbox and a few clear choices. Cleanup and advanced settings can wait."),
        new(
            "account",
            "Account",
            "Connect one mailbox",
            "Type your email first. Tapal will suggest the calmest setup path and keep sign-in and mail-service details quiet until they are needed.",
            "Start with one mailbox. Privacy choices and advanced details can wait."),
        new(
            "privacy",
            "Privacy",
            "Privacy & security",
            "Tapal keeps mail data on this device by default, protects sign-in secrets with the operating system, and connects directly to your mail service.",
            "These choices control what Tapal can load or suggest. You can change them later in Privacy settings."),
        new(
            "finish",
            "Finish",
            "Ready",
            "Open your mailbox now. Tapal will start with the daily brief. Cleanup and other optional tools stay out of the way until you need them.",
            "Open the mailbox when you are ready. Skipped choices remain available from Settings.")
    ];

    private static readonly OnboardingTrustMessage[] OnboardingTrustMessages =
    [
        new(
            "Built for people with no time",
            "A full inbox should become a few safe decisions, not another job.",
            "Tapal starts with one account, turns backlog into a daily brief, and keeps advanced controls away until they are useful."),
        new(
            "Your mail stays yours",
            "Messages and settings live on this device by default.",
            "Tapal connects to your chosen mail service directly from this app and keeps privacy choices visible before advanced features appear."),
        new(
            "Clean in groups",
            "Newsletters, promotions, old unread mail, and repeated senders become reviewable groups.",
            "Bulk cleanup starts with preview and explanation, so one decision can clean a lot without hiding what will happen."),
        new(
            "No surprise actions",
            "Deleting, moving to junk, and unsubscribing wait for your approval.",
            "Tapal separates preview from action and records what changed without storing private message content in logs."),
        new(
            "Helpful only when asked",
            "Tapal works as a normal mail app without AI.",
            "You choose whether to use local suggestions. Tapal asks before sending, deleting, or changing mail."),
        new(
            "Built on mail standards",
            "Tapal works with the inboxes people already have.",
            "Gmail, Outlook, iCloud, Yahoo, Fastmail, Zoho, GoDaddy, custom domains, IMAP, SMTP, and portable exports stay part of the model."),
        new(
            "Open and inspectable",
            "The roadmap, security notes, and product behavior are visible.",
            "Power users can inspect how Tapal works, while normal users get a simple mail app instead of engineering homework.")
    ];

    private static readonly OnboardingStoryChapterViewModel[] DefaultOnboardingStoryChapters =
    [
        new(
            "One inbox view",
            "Keep your existing mail",
            "Tapal connects to the accounts you already use and gives you one calm working view for search, cleanup, reminders, and decisions.",
            "Tapal works with existing mail accounts. Setup explains which actions each service supports."),
        new(
            "Private by default",
            "Private unless you choose otherwise",
            "Images, attachments, suggestions, and setup checks stay under your control.",
            "Cloud AI is unavailable in this release. Optional suggestions run locally, while mail connects directly to your chosen provider."),
        new(
            "Clean the backlog",
            "Groups before bulk action",
            "Tapal turns newsletters, promotions, old unread mail, bulky threads, and repeated senders into reviewable groups.",
            "Move, archive, junk, delete, mark read, unsubscribe, and rule actions show scope first and wait for approval."),
        new(
            "Trusted help",
            "You stay in control",
            "Tapal shows what a mail action will change and waits for your approval before applying it.",
            "Local helper app access starts paused; review it in Helpers settings if you want to use it."),
        new(
            "Real mail services",
            "Setup without server homework",
            "Setup starts with an email address and reveals service choices, app-password guidance, or custom server details only when useful.",
            "Provider checks stay tucked away until there is something concrete to check or fix.")
    ];

    public bool IsAccountOnboardingStep => string.Equals(OnboardingStepId, "account", StringComparison.OrdinalIgnoreCase);

    public bool IsPrivacyOnboardingStep => string.Equals(OnboardingStepId, "privacy", StringComparison.OrdinalIgnoreCase);

    public bool IsAgentsOnboardingStep => string.Equals(OnboardingStepId, "agents", StringComparison.OrdinalIgnoreCase);

    public bool IsMcpOnboardingStep => string.Equals(OnboardingStepId, "mcp", StringComparison.OrdinalIgnoreCase);

    public bool IsFinishOnboardingStep => string.Equals(OnboardingStepId, "finish", StringComparison.OrdinalIgnoreCase);

    public bool CanGoBackOnboarding => OnboardingStepIndex > 0;

    public bool IsFinalOnboardingStep => OnboardingStepIndex == OnboardingSteps.Length - 1;

    public bool IsSkipCurrentOnboardingVisible =>
        IsFirstRunOnboardingActive &&
        IsOnboardingSetupStep &&
        !IsAccountOnboardingStep &&
        !IsFinalOnboardingStep;

    public bool IsSkipAllOnboardingVisible =>
        IsFirstRunOnboardingActive &&
        IsOnboardingSetupStep &&
        !IsFinalOnboardingStep;

    public string OnboardingPrimaryActionLabel =>
        IsFinalOnboardingStep
            ? OnboardingFinishPrimaryActionLabel
            : IsAccountOnboardingStep && !HasRealAccounts
                ? "Continue without mail"
                : "Next";

    public string OnboardingPrimaryActionHelpText =>
        IsFinalOnboardingStep
            ? "Finish guided setup and open Tapal. Return or Option Right also continues."
            : IsAccountOnboardingStep && !HasRealAccounts
                ? "Continue without connecting mail. The Account step will be marked Skipped and Mail Setup remains available."
                : "Continue to the next setup step. Return or Option Right also continues.";

    private string OnboardingFinishPrimaryActionLabel => HasRealAccounts ? "Open mailbox" : "Open Tapal";

    private string OnboardingFinishTitle => HasRealAccounts ? "Ready" : "Ready to start";

    private string OnboardingFinishBody =>
        HasRealAccounts
            ? "Open your mailbox now. Tapal will start with the daily brief. Cleanup and other optional tools stay out of the way until you need them."
            : "Open Tapal now. Connect Mail stays ready on Home, and no mail syncs or cleanup runs until you add an account.";

    private string OnboardingFinishFooter =>
        HasRealAccounts
            ? "Open the mailbox when you are ready. Skipped choices remain available from Settings."
            : "Open Tapal without connecting mail. Home keeps Connect Mail and Privacy Choices ready.";

    public string OnboardingFinishPanelTitle =>
        HasRealAccounts ? "You can change everything later" : "Start without mail connected";

    public string OnboardingFinishPanelBody =>
        HasRealAccounts
            ? "Add more accounts, adjust helper permissions, review audit history, and open secondary tools after a mailbox is connected."
            : "Tapal will open Home with Connect Mail and Privacy Choices ready. Cleanup, Assistant suggestions, and helper actions wait until a mailbox exists.";

    public string OnboardingFinishPanelDetail =>
        HasRealAccounts
            ? "Tapal opens your mailbox with the daily brief first."
            : "No mail syncs and no cleanup runs until you connect an account.";

    // App-specific request continuity composes the existing retained producer
    // and live UI invocation owner. It never authorizes native physical cleanup.
    private enum OnboardingNavigationAction { Next, SkipStep, SkipAll }
    private long accountSetupRecoveryRevision;

    private sealed class OnboardingOperation
    {
        internal FilesPageProducerCoordinator.Flight? Flight;
        internal required StatusPresentationActorBinding? Actor;
        internal long InputRevision, NavigationRevision, StateIntent, PrivacyRevision, PrivacyInputRevision, PrivacyInputAttempt;
        internal ProviderCapabilityViewModel? ProviderCapability;
        internal long ProviderCapabilityIntent, SetupPresentationRevision, WelcomeTrustRevision, WelcomeStoryRevision;
        internal bool RequiresProviderCapability, SelectingProvider, RequiresSetupPresentation;
        internal Func<bool>? OriginalContinuation;
        internal OnboardingState State;
        internal long AccountIntent;
        internal SelectedAccountFlight Account;
        internal required string[] CompletedSteps, SkippedSteps;
        internal required PersistedPrivacyChoices PrivacyChoices;
        internal int StepIndex;
        internal bool HadRealAccounts;
        internal long BusyRevision, RecoveryRevision, StatusRevision, HeadlineRevision, BusyClaimRevision;
        internal long ComposerRevision, IdentityEditRevision;
        internal bool ReloadingAccount, SettingState;
        internal long StateAttempt, NavigationAttempt;
        internal OnboardingState PriorState, PendingState = OnboardingState.Completed;
        internal Exception? FirstFailure;
        internal AccountSetupResult? SetupResult;
        internal AccountProvisioningResult? ProvisioningResult;
        internal OriginalNonSecretSetupAction? NonSecretOriginalAction;
        internal Task? LocalReviewProducer, LocalReviewActionTask, LocalReviewNativeRunner;
        internal Task<NativeMailAttemptResult>? LocalReviewNativeResult;
        internal Exception? LocalReviewReportingFailure, LocalReviewCleanupFailure;
    }

    private bool CanCaptureOnboardingOperation(bool allowHeadless = false) =>
        !Volatile.Read(ref onboardingOperationsClosed) && NativeManagedBridgeLifetime.IsOpen &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref startupShutdownRequested) &&
        !disposed && !mailContentActorHandoffUnavailable &&
        (statusPresentationActor is null ||
            (allowHeadless || !statusPresentationActor.IsHeadless) && statusPresentationActor.IsCurrentActor) &&
        !Onboarding.IsSetupInputTransitionActive && onboardingNavigationTransitionDepth == 0 &&
        filesSurfaceTransitionDepth == 0;

    private OnboardingOperation CaptureOnboardingOperation(bool captureMutablePresentation = true) => new()
    {
        Actor = statusPresentationActor, InputRevision = Onboarding.SetupInputRevision,
        NavigationRevision = Interlocked.Read(ref onboardingNavigationRevision),
        StateIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.CurrentOnboardingState],
        State = currentOnboardingState, PrivacyRevision = aiPrivacyRevision,
        PrivacyInputRevision = Interlocked.Read(ref privacyChoiceAssignmentRevision),
        ProviderCapability = selectedProviderCapability,
        ProviderCapabilityIntent = Interlocked.Read(ref providerCapabilityIntentRevision),
        SetupPresentationRevision = Onboarding.SetupPresentationRevision,
        WelcomeTrustRevision = Interlocked.Read(ref onboardingTrustAnimationRevision),
        WelcomeStoryRevision = Interlocked.Read(ref onboardingStoryAnimationRevision),
        Account = CaptureSelectedAccountFlight(), AccountIntent = selectedAccountSelectionIntentRevision,
        // Admission may happen outside the presentation actor. Scalar
        // intent capture never enumerates its mutable UI collections there.
        CompletedSteps = captureMutablePresentation ? completedOnboardingStepIds.ToArray() : [],
        SkippedSteps = captureMutablePresentation ? skippedOnboardingStepIds.ToArray() : [],
        PrivacyChoices = CapturePrivacyChoices(), StepIndex = onboardingStepIndex,
        HadRealAccounts = captureMutablePresentation && HasRealAccounts,
        BusyRevision = Interlocked.Read(ref accountSetupBusyRevision),
        RecoveryRevision = Interlocked.Read(ref accountSetupRecoveryRevision),
        StatusRevision = Interlocked.Read(ref accountSetupStatusRefreshRevision),
        HeadlineRevision = Interlocked.Read(ref forwardStatusAssignmentVersion),
        ComposerRevision = Composer.EditRevision, IdentityEditRevision = ClientSettings.IdentityEditRevision
    };

    private bool OwnsOnboardingSource(OnboardingOperation original, bool requireActor = true) =>
        !Volatile.Read(ref onboardingOperationsClosed) && NativeManagedBridgeLifetime.IsOpen &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref startupShutdownRequested) &&
        !disposed && original.OriginalContinuation?.Invoke() != false &&
        ReferenceEquals(statusPresentationActor, original.Actor) &&
        (!requireActor || original.Actor is null || original.Actor.IsCurrentActor) &&
        (original.Flight is null || original.Flight.IsCurrent && !original.Flight.Token.IsCancellationRequested) &&
        (original.SelectingProvider || !Onboarding.IsSetupInputTransitionActive) &&
        Onboarding.SetupInputRevision == original.InputRevision &&
        (!original.RequiresSetupPresentation || Onboarding.SetupPresentationRevision == original.SetupPresentationRevision) &&
        (Interlocked.Read(ref privacyChoiceAssignmentRevision) == original.PrivacyInputRevision ||
            original.PrivacyInputAttempt != 0 &&
            Interlocked.Read(ref privacyChoiceAssignmentRevision) == original.PrivacyInputAttempt) &&
        (!original.RequiresProviderCapability ||
            ReferenceEquals(selectedProviderCapability, original.ProviderCapability) &&
            Interlocked.Read(ref providerCapabilityIntentRevision) == original.ProviderCapabilityIntent) &&
        (Interlocked.Read(ref onboardingNavigationRevision) == original.NavigationRevision ||
            original.NavigationAttempt != 0 && Interlocked.Read(ref onboardingNavigationRevision) == original.NavigationAttempt) &&
        (filesSurfacePropertyIntents[(int)FilesSurfaceProperty.CurrentOnboardingState] == original.StateIntent ||
            original.SettingState && filesSurfacePropertyIntents[(int)FilesSurfaceProperty.CurrentOnboardingState] == original.StateAttempt) &&
        (currentOnboardingState == original.State || original.SettingState &&
            (currentOnboardingState == original.PriorState || currentOnboardingState == original.PendingState)) &&
        aiPrivacyRevision == original.PrivacyRevision &&
        (original.ReloadingAccount || selectedAccountSelectionIntentRevision == original.AccountIntent &&
            OwnsSelectedAccountFlight(original.Account, requireActor));

    private bool OwnsOnboardingPresentation(OnboardingOperation original,
        long? busyAttempt = null, long? recoveryAttempt = null,
        long? statusAttempt = null, long? headlineAttempt = null) => OwnsOnboardingSource(original) &&
        (Interlocked.Read(ref accountSetupBusyRevision) == original.BusyRevision || busyAttempt == Interlocked.Read(ref accountSetupBusyRevision)) &&
        (Interlocked.Read(ref accountSetupRecoveryRevision) == original.RecoveryRevision || recoveryAttempt == Interlocked.Read(ref accountSetupRecoveryRevision)) &&
        (Interlocked.Read(ref accountSetupStatusRefreshRevision) == original.StatusRevision || statusAttempt == Interlocked.Read(ref accountSetupStatusRefreshRevision)) &&
        (Interlocked.Read(ref forwardStatusAssignmentVersion) == original.HeadlineRevision || headlineAttempt == Interlocked.Read(ref forwardStatusAssignmentVersion));

    private bool SetOnboardingNavigationField<T>(ref T field, T value, string name,
        Func<bool>? owns = null, Action<T, Func<bool>>? changed = null)
    {
        if (HasActiveOnboardingLocalReviewRequest && name == nameof(OnboardingStepIndex) &&
            value is int step && step != 0)
            throw new InvalidOperationException("Use Back to Welcome before continuing guided setup.");
        onboardingNavigationTransitionDepth++;
        try
        {
            return TrySetMailRefreshField(ref field, value, name, ref onboardingNavigationRevision,
                () => Interlocked.Read(ref onboardingNavigationRevision), owns ?? (static () => true),
                changed is null ? null : current => changed(value, current));
        }
        finally { onboardingNavigationTransitionDepth--; }
    }

    private bool SetOnboardingStateOwned(OnboardingOperation original, OnboardingState value)
    {
        if (!OwnsOnboardingSource(original)) return false;
        original.PriorState = original.State;
        original.PendingState = value;
        original.StateAttempt = checked(original.StateIntent + 1);
        original.SettingState = true;
        try
        {
            if (!SetFilesSurfaceProperty(ref currentOnboardingState, value,
                    FilesSurfaceProperty.CurrentOnboardingState, nameof(CurrentOnboardingState),
                    OnCurrentOnboardingStateChanged, () => OwnsOnboardingSource(original),
                    (next, current) => OnCurrentOnboardingStateChanged(next, current))) return false;
            original.State = value;
            original.StateIntent = original.StateAttempt;
            return OwnsOnboardingSource(original);
        }
        finally { original.SettingState = false; }
    }

    private bool SetOnboardingNavigationOwned<T>(OnboardingOperation original,
        ref T field, T value, string name, Action<T, Func<bool>>? changed = null,
        bool retainEnteredAttemptOnFailure = false)
    {
        if (!OwnsOnboardingSource(original)) return false;
        var next = checked(original.NavigationRevision + 1);
        original.NavigationAttempt = next;
        try
        {
            if (!SetOnboardingNavigationField(ref field, value, name,
                    () => OwnsOnboardingSource(original), changed)) return false;
            original.NavigationRevision = next;
            return OwnsOnboardingSource(original);
        }
        finally
        {
            // Scoped review retains an exactly entered own intent even when
            // its callback failed before/after storage. This is neither a
            // store ACK nor permission to resume that failed setter later.
            if (retainEnteredAttemptOnFailure &&
                Interlocked.Read(ref onboardingNavigationRevision) == next && OwnsOnboardingSource(original))
                original.NavigationRevision = next;
            original.NavigationAttempt = 0;
        }
    }

    private bool SetOnboardingStepOwned(OnboardingOperation original, int value)
    {
        if (!SetOnboardingNavigationOwned(original, ref onboardingStepIndex, value,
                nameof(OnboardingStepIndex), (next, current) => OnOnboardingStepIndexChanged(next, current))) return false;
        original.StepIndex = value;
        return OwnsOnboardingSource(original);
    }

    private readonly OperationAdmission welcomeAnimationAdmission = new(8);
    private long onboardingTrustAnimationRevision, onboardingStoryAnimationRevision;
    private Exception? welcomeAnimationFirstFailure;
    private Task? welcomeAnimationCloseTask;

    private sealed class WelcomeAnimationOperation
    {
        internal required OnboardingOperation Source;
        internal bool Story;
        internal long Revision;
        internal int TargetIndex;
        internal TimeSpan Duration;
    }

    private long WelcomeAnimationRevision(bool story) => Interlocked.Read(ref
        (story ? ref onboardingStoryAnimationRevision : ref onboardingTrustAnimationRevision));

    private bool OwnsWelcomeAnimation(WelcomeAnimationOperation original, long? attempt = null) =>
        OwnsOnboardingSource(original.Source) && currentOnboardingState == OnboardingState.Active &&
        IsOnboardingOpen && IsOnboardingWelcomeStep &&
        (WelcomeAnimationRevision(original.Story) == original.Revision ||
            attempt is { } expected && WelcomeAnimationRevision(original.Story) == expected);

    private bool SetWelcomeAnimationField<T>(ref T field, T value, string name, bool story,
        Func<bool>? continuation = null, Action<T, Func<bool>>? changed = null) =>
        TrySetMailRefreshField(ref field, value, name,
            ref (story ? ref onboardingStoryAnimationRevision : ref onboardingTrustAnimationRevision),
            () => WelcomeAnimationRevision(story), continuation ?? (static () => true),
            changed is null ? null : current => changed(value, current));

    private bool SetWelcomeAnimationFieldOwned<T>(WelcomeAnimationOperation original,
        ref T field, T value, string name, Action<T, Func<bool>>? changed = null, Func<bool>? continuation = null)
    {
        if (!OwnsWelcomeAnimation(original) || continuation?.Invoke() == false) return false;
        var next = checked(original.Revision + 1);
        if (!SetWelcomeAnimationField(ref field, value, name, original.Story,
                () => OwnsWelcomeAnimation(original, next) && continuation?.Invoke() != false, changed)) return false;
        original.Revision = next;
        return OwnsWelcomeAnimation(original) && continuation?.Invoke() != false;
    }

    private void NotifyWelcomeProperties(Func<bool> current, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (!current()) return;
            OnPropertyChanged(property);
        }
    }

    private bool RestoreWelcomeOpacityOwned(OnboardingOperation source)
    {
        var trust = new WelcomeAnimationOperation { Source = source, Revision = source.WelcomeTrustRevision };
        var story = new WelcomeAnimationOperation { Source = source, Story = true, Revision = source.WelcomeStoryRevision };
        // Both lane intents were captured before Start could call user code.
        // A new animation in that callback is never reset by the old Start.
        return SetWelcomeAnimationFieldOwned(trust, ref onboardingTrustOpacity, 1d, nameof(OnboardingTrustOpacity),
                continuation: () => OwnsWelcomeAnimation(story)) &&
            SetWelcomeAnimationFieldOwned(story, ref onboardingStoryOpacity, 1d, nameof(OnboardingStoryOpacity),
                continuation: () => OwnsWelcomeAnimation(trust));
    }

    private void RetainWelcomeAnimationFailure(Exception failure)
    {
        lock (backgroundOwnedWorkGate) welcomeAnimationFirstFailure ??= failure;
    }

    private async Task<bool> PublishWelcomeAnimationAsync(WelcomeAnimationOperation original, Func<bool> steps)
    {
        Exception? callbackFailure = null;
        var accepted = await PublishMailContentRefreshProjectionAsync(() =>
        {
            using var invocation = new BackgroundOwnedInvocationScope(this);
            try { return OwnsWelcomeAnimation(original) && steps() && OwnsWelcomeAnimation(original); }
            catch (Exception failure) { callbackFailure = failure; throw; }
        }, CancellationToken.None);
        // A receipt's failed outcome is not a substitute for the actual
        // callback exception. Preserve its original fault surface exactly.
        if (callbackFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(callbackFailure).Throw();
        return accepted;
    }

    private async Task RunWelcomeAnimationAsync(WelcomeAnimationOperation original, Task admitted)
    {
        await admitted;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        try
        {
            if (!await PublishWelcomeAnimationAsync(original, () => original.Story
                    ? SetWelcomeAnimationFieldOwned(original, ref onboardingStoryOpacity, 0d, nameof(OnboardingStoryOpacity))
                    : SetWelcomeAnimationFieldOwned(original, ref onboardingTrustOpacity, 0d, nameof(OnboardingTrustOpacity)))) return;
            // The original actual delay remains part of this task even if
            // navigation/close invalidates its later UI publication.
            await Task.Delay(original.Duration);
            _ = await PublishWelcomeAnimationAsync(original, () => original.Story
                ? SetWelcomeAnimationFieldOwned(original, ref currentOnboardingStoryIndex, original.TargetIndex,
                      nameof(CurrentOnboardingStoryIndex), OnCurrentOnboardingStoryIndexChanged) &&
                  SetWelcomeAnimationFieldOwned(original, ref onboardingStoryOpacity, 1d, nameof(OnboardingStoryOpacity))
                : SetWelcomeAnimationFieldOwned(original, ref currentOnboardingTrustIndex, original.TargetIndex,
                      nameof(CurrentOnboardingTrustIndex), OnCurrentOnboardingTrustIndexChanged) &&
                  SetWelcomeAnimationFieldOwned(original, ref onboardingTrustOpacity, 1d, nameof(OnboardingTrustOpacity)));
        }
        catch (Exception failure) { RetainWelcomeAnimationFailure(failure); throw; }
    }

    private async Task StartWelcomeAnimationAsync(bool story, int direction)
    {
        if (!CanCaptureOnboardingOperation(allowHeadless: true) ||
            !IsFirstRunOnboardingActive || !IsOnboardingWelcomeStep) return;
        var revision = Interlocked.Increment(ref
            (story ? ref onboardingStoryAnimationRevision : ref onboardingTrustAnimationRevision));
        var source = CaptureOnboardingOperation();
        var count = story ? OnboardingStoryChapters.Count : OnboardingTrustMessages.Length;
        var index = story ? currentOnboardingStoryIndex : currentOnboardingTrustIndex;
        var original = new WelcomeAnimationOperation
        {
            Source = source, Story = story, Revision = revision,
            TargetIndex = (index + direction + count) % count,
            Duration = story ? OnboardingStepTransitionDuration : OnboardingTrustTransitionDuration
        };
        // Distinct trust/story lanes use the shared bounded admission. They
        // neither cancel one another nor consume Next/Finish capacity.
        if (!welcomeAnimationAdmission.TryReserve(out var reservation))
        {
            using var invocation = new BackgroundOwnedInvocationScope(this);
            if (story) _ = SetWelcomeAnimationFieldOwned(original, ref onboardingStoryOpacity, 1d, nameof(OnboardingStoryOpacity));
            else _ = SetWelcomeAnimationFieldOwned(original, ref onboardingTrustOpacity, 1d, nameof(OnboardingTrustOpacity));
            return;
        }
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task actual;
        try { actual = RunWelcomeAnimationAsync(original, ready.Task); }
        catch { reservation.AbandonBeforeTask(); throw; }
        Exception? registrationFailure = null;
        try { reservation.Bind(actual); }
        catch (Exception failure)
        {
            registrationFailure = failure;
            RetainWelcomeAnimationFailure(failure);
            // Retry only the exact already-returned task. A second failure
            // stays held; no synthetic task or abandonment clears its debt.
            try { reservation.Bind(actual); }
            catch (Exception retryFailure) { RetainWelcomeAnimationFailure(retryFailure); }
        }
        finally { ready.TrySetResult(true); }
        await actual;
        if (registrationFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(registrationFailure).Throw();
    }

    private Task CloseWelcomeAnimationOwnershipAsync()
    {
        lock (backgroundOwnedWorkGate)
            return welcomeAnimationCloseTask ??= JoinWelcomeAnimationSettlementAsync(welcomeAnimationAdmission.CloseAdmission());
    }

    private async Task JoinWelcomeAnimationSettlementAsync(Task settlement)
    {
        await settlement.ConfigureAwait(false);
        Exception? failure;
        lock (backgroundOwnedWorkGate) failure = welcomeAnimationFirstFailure;
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private bool RunSynchronousOnboardingAction(Func<OnboardingOperation, bool> action, string? feedback = null)
    {
        if (disposed || Volatile.Read(ref onboardingOperationsClosed) ||
            Volatile.Read(ref backgroundOwnedWorkClosed) || Volatile.Read(ref startupShutdownRequested) ||
            !NativeManagedBridgeLifetime.IsOpen ||
            statusPresentationActor is { IsCurrentActor: false }) return false;
        // A newer equal or temporarily refused user intent supersedes any
        // older asynchronous completion; refusal does not replay it later.
        Interlocked.Increment(ref onboardingNavigationRevision);
        if (!CanCaptureOnboardingOperation(allowHeadless: true)) return false;
        var original = CaptureOnboardingOperation();
        using var invocation = new BackgroundOwnedInvocationScope(this);
        return OwnsOnboardingSource(original) && action(original) && OwnsOnboardingSource(original) &&
            (feedback is null || PublishOnboardingHeadline(original, feedback));
    }

    private bool StartOnboardingCore(OnboardingOperation original)
    {
        if (HasActiveOnboardingLocalReviewRequest)
        {
            return false;
        }

        ResetQuickStartUiState();
        OnboardingFlowStep = Innvt.Framework.Avalonia.Controls.InnvtOnboardingStep.Welcome;
        return SetOnboardingStepOwned(original, 0) && SetOnboardingStateOwned(original, OnboardingState.Active) &&
            SetOnboardingNavigationOwned(original, ref isOnboardingOpen, true, nameof(IsOnboardingOpen)) && RestoreWelcomeOpacityOwned(original);
    }

    private bool GetStartedCore(OnboardingOperation original)
    {
        if (HasActiveOnboardingLocalReviewRequest || !OwnsOnboardingSource(original)) return false;
        var step = OnboardingSteps[original.StepIndex].Id;
        RecordOnboardingProgress(original, () => completedOnboardingStepIds.Add(step));
        NotifyOnboardingProgressChanged();
        return OwnsOnboardingSource(original) &&
            SetOnboardingStepOwned(original, Math.Min(1, OnboardingSteps.Length - 1));
    }

    private bool PreviousOnboardingCore(OnboardingOperation original)
    {
        if (HasActiveOnboardingLocalReviewRequest || original.StepIndex <= 0)
        {
            return false;
        }

        var targetStep = original.StepIndex - 1;
        return SetOnboardingStepOwned(original, targetStep) &&
            (targetStep != 0 || RestoreWelcomeOpacityOwned(original));
    }

    private bool AddMailAccountCore(OnboardingOperation original)
    {
        if (HasActiveOnboardingLocalReviewRequest)
        {
            return false;
        }

        if (!IsFirstRunOnboardingActive)
        {
            ShowSettingsSection(SettingsSectionAccounts);
            original.HeadlineRevision = Interlocked.Read(ref forwardStatusAssignmentVersion);
            return PublishOnboardingHeadline(original, "Connect mail");
        }

        ResetQuickStartUiState();
        OnboardingFlowStep = Innvt.Framework.Avalonia.Controls.InnvtOnboardingStep.ProductQuickStart;
        return PublishOnboardingHeadline(original, "Add account");
    }

    private bool AddMailAccountWithFeedback(string? feedback = null) =>
        RunSynchronousOnboardingAction(AddMailAccountCore, feedback);

    private bool SelectOnboardingProviderOwned(OnboardingOperation original,
        ProviderProfile provider, ProviderSetupChoiceViewModel? choice, string statusName, bool preserveProvider = false)
    {
        if (!OwnsOnboardingSource(original)) return false;
        original.RequiresSetupPresentation = true;
        original.SelectingProvider = true;
        try
        {
            if (!Onboarding.TrySelectProviderOwned(provider, choice, () => OwnsOnboardingSource(original),
                    (input, presentation) =>
                    {
                        // These are exact writes minted by the original
                        // setter, recorded BEFORE its callback boundary.
                        original.InputRevision = input;
                        original.SetupPresentationRevision = presentation;
                    }, preserveProvider)) return false;
        }
        finally { original.SelectingProvider = false; }
        return OwnsOnboardingSource(original) && ReferenceEquals(Onboarding.SelectedProvider, provider) &&
            PublishOnboardingHeadline(original, $"{statusName} setup selected");
    }

    private bool SetAccountSetupRecoveryField<T>(ref T field, T value, string name, Func<bool>? owns = null) =>
        TrySetMailRefreshField(ref field, value, name, ref accountSetupRecoveryRevision,
            () => Interlocked.Read(ref accountSetupRecoveryRevision), owns ?? (static () => true));

    private bool PublishOnboardingRecoveryField<T>(OnboardingOperation? original, ref T field, T value, string name)
    {
        if (original is null) return SetAccountSetupRecoveryField(ref field, value, name);
        if (!OwnsOnboardingPresentation(original)) return false;
        var next = checked(original.RecoveryRevision + 1);
        var accepted = SetAccountSetupRecoveryField(ref field, value, name,
            () => OwnsOnboardingPresentation(original, recoveryAttempt: next));
        original.RecoveryRevision = next;
        return accepted && OwnsOnboardingPresentation(original);
    }

    private bool PublishOnboardingStatus(OnboardingOperation? original, string value)
    {
        if (original is null) return TrySetAccountSetupStatusOwned(value, static () => true);
        if (!OwnsOnboardingPresentation(original)) return false;
        var next = checked(original.StatusRevision + 1);
        var accepted = TrySetAccountSetupStatusOwned(value,
            () => OwnsOnboardingPresentation(original, statusAttempt: next));
        original.StatusRevision = next;
        return accepted && OwnsOnboardingPresentation(original);
    }

    private bool PublishOnboardingHeadline(OnboardingOperation? original, string value)
    {
        if (original is null) return SetStatusText(value);
        if (!OwnsOnboardingPresentation(original)) return false;
        var next = unchecked(original.HeadlineRevision + 1);
        var accepted = SetStatusText(value, assignment => assignment == next &&
            OwnsOnboardingPresentation(original, headlineAttempt: next));
        original.HeadlineRevision = next;
        return accepted && OwnsOnboardingPresentation(original);
    }

    private bool ClearOnboardingRecovery(OnboardingOperation? original) =>
        PublishOnboardingRecoveryField(original, ref isAccountSetupRecoveryVisible, false, nameof(IsAccountSetupRecoveryVisible)) &&
        PublishOnboardingRecoveryField(original, ref accountSetupRecoveryTitle, string.Empty, nameof(AccountSetupRecoveryTitle)) &&
        PublishOnboardingRecoveryField(original, ref accountSetupRecoveryDetail, string.Empty, nameof(AccountSetupRecoveryDetail)) &&
        PublishOnboardingRecoveryField(original, ref accountSetupRecoveryRetryLabel, "Try again", nameof(AccountSetupRecoveryRetryLabel)) &&
        PublishOnboardingRecoveryField(original, ref canRetryAccountSetup, false, nameof(CanRetryAccountSetup)) &&
        PublishOnboardingRecoveryField(original, ref canReviewAccountSetup, false, nameof(CanReviewAccountSetup)) &&
        SetOnboardingRecoveryRetry(original, false);

    private bool SetOnboardingRecoveryRetry(OnboardingOperation? original, bool value)
    {
        if (original is not null && !OwnsOnboardingPresentation(original)) return false;
        retryAccountSetupDiagnostics = value;
        return true;
    }

    private bool ShowOnboardingRecovery(OnboardingOperation original, string? message, string providerName,
        string providerId, bool nativeOAuth) => OwnsOnboardingPresentation(original) &&
        PublishAccountSetupRecovery(AccountSetupRecoveryPresenter.Present(message, providerName, nativeOAuth),
            providerId, false, original);

    private bool PublishAccountSetupRecovery(AccountSetupRecoveryPresentation presentation,
        string providerId, bool retryDiagnostics, OnboardingOperation? original = null)
    {
        if (!SetOnboardingRecoveryRetry(original, retryDiagnostics)) return false;
        if (!PublishOnboardingRecoveryField(original, ref accountSetupRecoveryTitle, presentation.Title, nameof(AccountSetupRecoveryTitle)) ||
            !PublishOnboardingRecoveryField(original, ref accountSetupRecoveryDetail, presentation.Detail, nameof(AccountSetupRecoveryDetail)) ||
            !PublishOnboardingRecoveryField(original, ref accountSetupRecoveryRetryLabel, retryDiagnostics ? "Run setup checks again" : presentation.RetryLabel, nameof(AccountSetupRecoveryRetryLabel)) ||
            !PublishOnboardingRecoveryField(original, ref canRetryAccountSetup, presentation.CanRetry, nameof(CanRetryAccountSetup)) ||
            !PublishOnboardingRecoveryField(original, ref canReviewAccountSetup, presentation.CanReviewSetup, nameof(CanReviewAccountSetup)) ||
            !PublishOnboardingRecoveryField(original, ref isAccountSetupRecoveryVisible, true, nameof(IsAccountSetupRecoveryVisible)) ||
            !PublishOnboardingStatus(original, presentation.Title) || !PublishOnboardingHeadline(original, presentation.StatusText)) return false;
        if (original is null)
        {
            AddAudit("TAPAL", "Account setup needs attention", $"{providerId}: {presentation.AuditCode}");
            return true;
        }
        return AddAuditOwned("TAPAL", "Account setup needs attention", $"{providerId}: {presentation.AuditCode}",
            () => OwnsOnboardingPresentation(original));
    }

    private async Task StartOnboardingNavigationAsync(OnboardingNavigationAction action,
        Action<OnboardingOperation>? onCompleted = null, string? initialFeedback = null,
        Action<Exception>? retainInitialFeedbackFailure = null)
    {
        if (HasActiveOnboardingLocalReviewRequest || Volatile.Read(ref onboardingOperationsClosed) || !NativeManagedBridgeLifetime.IsOpen ||
            Volatile.Read(ref backgroundOwnedWorkClosed) || Volatile.Read(ref startupShutdownRequested) || disposed) return;
        if (statusPresentationActor is not null &&
            (statusPresentationActor.IsHeadless || !statusPresentationActor.IsCurrentActor)) return;
        // A newer equal or temporarily refused navigation intent still
        // supersedes an older completion before any callback-capable work.
        Interlocked.Increment(ref onboardingNavigationRevision);
        if (!CanCaptureOnboardingOperation()) return;
        var original = CaptureOnboardingOperation();
        var start = onboardingCompletionProducers.TryStartLatest(flight =>
        {
            original.Flight = flight;
            // The original complete task was registered before this native
            // headline callback. Record only its own admitted feedback; a
            // later save refusal cannot adopt some independently newer text.
            return RunBackgroundOwnedTaskBodyAsync(() =>
            {
                if (initialFeedback is not null)
                {
                    try
                    {
                        if (!PublishOnboardingHeadline(original, initialFeedback)) return Task.CompletedTask;
                    }
                    catch (Exception error)
                    {
                        retainInitialFeedbackFailure?.Invoke(error);
                        throw;
                    }
                }
                return InvokeBackgroundOwnedUiTaskAsync(() => RunOnboardingNavigationAsync(original, action, onCompleted));
            });
        });
        if (start.Producer is not null) await start.Producer;
    }

    private void RecordOnboardingProgress(OnboardingOperation original, Action mutation)
    {
        mutation(); // HashSet storage has no publisher callback.
        original.CompletedSteps = completedOnboardingStepIds.ToArray();
        original.SkippedSteps = skippedOnboardingStepIds.ToArray();
    }

    private async Task RunOnboardingNavigationAsync(OnboardingOperation original, OnboardingNavigationAction action,
        Action<OnboardingOperation>? onCompleted)
    {
        if (!OwnsOnboardingSource(original)) return;
        var complete = false;
        onboardingNavigationTransitionDepth++;
        try
        {
            var step = OnboardingSteps[original.StepIndex].Id;
            RecordOnboardingProgress(original, () =>
            {
                if (action == OnboardingNavigationAction.SkipAll)
                    for (var index = original.StepIndex; index < OnboardingSteps.Length; index++)
                        skippedOnboardingStepIds.Add(OnboardingSteps[index].Id);
                else if (action == OnboardingNavigationAction.SkipStep ||
                    string.Equals(step, "account", StringComparison.OrdinalIgnoreCase) && !original.HadRealAccounts)
                {
                    completedOnboardingStepIds.Remove(step); skippedOnboardingStepIds.Add(step);
                }
                else { skippedOnboardingStepIds.Remove(step); completedOnboardingStepIds.Add(step); }
            });
            if (!OwnsOnboardingSource(original)) return;
            NotifyOnboardingProgressChanged();
            if (!OwnsOnboardingSource(original)) return;
            complete = action == OnboardingNavigationAction.SkipAll || original.StepIndex == OnboardingSteps.Length - 1;
            if (!complete)
            {
                if (!SetOnboardingStepOwned(original, original.StepIndex + 1)) return;
            }
        }
        finally { onboardingNavigationTransitionDepth--; }
        if (complete && (!OwnsOnboardingSource(original) || !await CompleteOnboardingCoreAsync(original))) return;
        if (OwnsOnboardingSource(original)) onCompleted?.Invoke(original);
    }

    private string onboardingSaveFeedback = string.Empty;

    public string OnboardingSaveFeedback => onboardingSaveFeedback;

    public bool HasOnboardingSaveFeedback => !string.IsNullOrEmpty(onboardingSaveFeedback);

    private void SetOnboardingSaveFeedback(string value)
    {
        if (string.Equals(onboardingSaveFeedback, value, StringComparison.Ordinal))
        {
            return;
        }

        onboardingSaveFeedback = value;
        OnPropertyChanged(nameof(OnboardingSaveFeedback));
        OnPropertyChanged(nameof(HasOnboardingSaveFeedback));
    }

    private async Task<bool> CompleteOnboardingCoreAsync(OnboardingOperation original)
    {
        if (!OwnsOnboardingSource(original)) return false;
        SetOnboardingSaveFeedback(string.Empty);
        var state = new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed",
            original.CompletedSteps.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            original.SkippedSteps.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            DateTimeOffset.UtcNow, original.PrivacyChoices);
        try
        {
            // Once invoked the original privacy-admitted document save remains
            // awaited even if a new choice or shutdown closes presentation.
            // Pass expectedPrivacyRevision only when privacy tracking has actually
            // started (PrivacyRevision > 0); otherwise an unversioned save preserves
            // the pre-tracking contract without failing ValidateSaveRevision.
            var originalPrivacy = CaptureFullPrivacySave(state, original.PrivacyRevision);
            if (original.PrivacyRevision > 0)
            {
                await onboardingStateStore.SaveAsync(state, original.PrivacyRevision, CancellationToken.None);
            }
            else
            {
                await onboardingStateStore.SaveAsync(state, CancellationToken.None);
            }
            ConfirmFullPrivacySave(originalPrivacy);
            CompleteWave33OnboardingGate();
            ResetQuickStartUiState();
            if (!OwnsOnboardingSource(original) ||
                !PublishFullPrivacySave(originalPrivacy, () => OwnsOnboardingSource(original))) return false;
            if (!SetOnboardingStateOwned(original, OnboardingState.Completed) ||
                !SetOnboardingNavigationOwned(original, ref isOnboardingOpen, false,
                    nameof(IsOnboardingOpen))) return false;
            if (!OwnsOnboardingSource(original)) return false;
            NotifyOnboardingProgressChanged();
            return OwnsOnboardingSource(original) && AddAuditOwned("User", "Onboarding completed", "Mail workspace",
                () => OwnsOnboardingSource(original));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            original.FirstFailure ??= error;
            SetOnboardingSaveFeedback(error is InvalidDataException
                ? "Your existing onboarding-state.json file could not be read cleanly and was left unchanged. Check or archive it, then retry."
                : "Onboarding save could not be confirmed. Review and retry.");
            try { _ = PublishOnboardingHeadline(original, "Onboarding save could not be confirmed. Review and retry."); }
            catch (Exception reporting) { original.FirstFailure ??= reporting; }
            return false;
        }
    }

    private async Task CreateAccountCoreAsync(OnboardingOperation original, AccountSetupRequest input,
        string providerName, bool nativeOAuth, string incomingPort, string outgoingPort, string aliasList)
    {
        var imapPort = 0; var smtpPort = 0;
        if (!OwnsOnboardingPresentation(original)) return;
        if (!nativeOAuth && (!int.TryParse(incomingPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out imapPort) ||
            !int.TryParse(outgoingPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out smtpPort)))
        {
            _ = ShowOnboardingRecovery(original, "Invalid port configuration.", providerName, input.ProviderProfileId, nativeOAuth);
            return;
        }
        // Construct the entire original request before recovery/busy/status callbacks.
        var manual = input with { Imap = input.Imap with { Port = imapPort }, Smtp = input.Smtp with { Port = smtpPort } };
        AccountProvisioningRequest? oauth = null;
        try
        {
            if (nativeOAuth)
            {
                var discovery = ProviderProfileResolver.SupportedProviders.Single(provider =>
                    string.Equals(provider.Id, input.ProviderProfileId, StringComparison.OrdinalIgnoreCase));
                oauth = new(input.DisplayName, input.EmailAddress, discovery, input.CredentialUserName, Secret: string.Empty,
                    SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
                    {
                        HeaderBatchSize = Math.Clamp(input.MaxMessagesPerFolder, 25, 1000),
                        BodyDownloadLimitPerFolder = input.DownloadBodies ? 250 : 0, DownloadBodies = input.DownloadBodies
                    });
            }
            if (!ClearOnboardingRecovery(original)) return;
            var busy = checked(original.BusyRevision + 1);
            original.BusyClaimRevision = busy;
            if (!TrySetMailRefreshField(ref isAccountSetupBusy, true, nameof(IsAccountSetupBusy),
                    ref accountSetupBusyRevision, () => Interlocked.Read(ref accountSetupBusyRevision),
                    () => OwnsOnboardingPresentation(original, busyAttempt: busy))) return;
            original.BusyRevision = busy;
            if (!PublishOnboardingStatus(original, nativeOAuth ? $"Opening {providerName} secure sign-in..." :
                    "Connecting to provider and syncing mailbox...") ||
                !PublishOnboardingHeadline(original, nativeOAuth ? "Waiting for secure sign-in..." : "Connecting account...")) return;
            bool succeeded; string message; int imported;
            if (oauth is not null)
            {
                var owner = original.NonSecretOriginalAction!;
                owner.SubmittedRequest = new("NativeProvision", null, null, oauth.DisplayName, oauth.EmailAddress,
                    oauth.Discovery.Id, oauth.CredentialUserName, null, null, null, null, null,
                    oauth.SyncPolicy.HeaderBatchSize, oauth.SyncPolicy.DownloadBodies);
                PreflightCurrentAccountSetupAction(owner); owner.LowerEntered = true;
                var actual = accountSetupService.ProvisionObservedAsync(oauth, CancellationToken.None, owner.Lease);
                owner.RetainLower(actual); original.ProvisioningResult = await actual; owner.ObserveLower(original.ProvisioningResult);
                succeeded = original.ProvisioningResult.Succeeded; message = original.ProvisioningResult.Message;
                imported = original.ProvisioningResult.InitialSync?.MessagesImported ?? 0;
            }
            else
            {
                var owner = original.NonSecretOriginalAction!;
                owner.SubmittedRequest = new("ManualConnect", null, null, manual.DisplayName, manual.EmailAddress,
                    manual.ProviderProfileId, manual.CredentialUserName, manual.Imap, manual.Smtp, manual.AuthenticationKind,
                    null, null, manual.MaxMessagesPerFolder, manual.DownloadBodies);
                PreflightCurrentAccountSetupAction(owner); owner.LowerEntered = true;
                var actual = accountSetupService.ConnectObservedAsync(manual, CancellationToken.None, owner.Lease);
                owner.RetainLower(actual); original.SetupResult = await actual; owner.ObserveLower(original.SetupResult);
                succeeded = original.SetupResult.Succeeded; message = original.SetupResult.Message;
                imported = original.SetupResult.SyncSummary?.MessagesImported ?? 0;
            }
            // The actual A result is retained above. A stale UI never rolls it
            // back, relabels it as B, or invokes the provider a second time.
            if (!OwnsOnboardingPresentation(original)) return;
            if (!succeeded)
            {
                _ = ShowOnboardingRecovery(original, message, providerName, input.ProviderProfileId, nativeOAuth);
                return;
            }
            if (!ClearOnboardingRecovery(original) || !PublishOnboardingStatus(original, message) ||
                !PublishOnboardingHeadline(original, "Account connected")) return;
            RecordOnboardingProgress(original, () => completedOnboardingStepIds.Add("account"));
            if (!await CompleteOnboardingCoreAsync(original) || !OwnsOnboardingPresentation(original)) return;
            if (IsComposerEditable && Composer.EditRevision == original.ComposerRevision)
            {
                var nextEdit = checked(original.ComposerRevision + 1);
                if (!Composer.TrySetFromOwned(input.EmailAddress.Trim(), () => OwnsOnboardingPresentation(original) &&
                        (Composer.EditRevision == original.ComposerRevision || Composer.EditRevision == nextEdit))) return;
                original.ComposerRevision = nextEdit;
            }
            if (!OwnsOnboardingPresentation(original)) return;
            // Normalize only the captured alias input, at the original success
            // stage. A malformed alias cannot prevent the original provider
            // validation/connection or masquerade as a newer edited value.
            var aliasText = string.Join(", ", new[] { input.EmailAddress.Trim() }
                .Concat(SplitAddresses(aliasList)).Distinct(StringComparer.OrdinalIgnoreCase));
            if (!ClientSettings.TryPublishAliases(aliasText, original.IdentityEditRevision,
                    () => OwnsOnboardingPresentation(original), revision => original.IdentityEditRevision = revision)) return;
            if (!AddAuditOwned("User", "Account connected", $"{providerName}: {imported} per-folder message-summary acknowledgements; overlaps possible",
                    () => OwnsOnboardingPresentation(original))) return;
            // Reload owns the deliberate account replacement itself. We retain
            // the original source intent while it is in flight and accept only
            // its actual verified page callback for later notifications.
            if (!OwnsOnboardingPresentation(original)) return;
            original.ReloadingAccount = true;
            MailRefreshPublicationWitness? followup = null;
            bool loaded;
            try
            {
                loaded = await ReloadAccountsAsync(original.Flight!.Token,
                    mayPublishHeadline: () => OwnsOnboardingPresentation(original),
                    refreshContinuation: () => OwnsOnboardingSource(original, requireActor: false),
                    onVerifiedPublication: publication =>
                    {
                        if (!OwnsOnboardingSource(original) || !OwnsMailContentPagePublicationReceipt(publication)) return;
                        // Adopt only this reload's original verified account
                        // receipt, never a latest account read after awaiting.
                        original.Account = publication.ReaderAdmission.Account;
                        original.AccountIntent = publication.ReaderAdmission.AccountSelectionIntentRevision;
                        original.ReloadingAccount = false;
                        followup = CaptureMailRefreshPublicationWitness(original.Flight, original.Flight.Token,
                            requiresReleasedContent: true, loadingStatus: publication.LoadingStatus, publication: publication)
                            with { CallerContinuity = () => OwnsOnboardingSource(original) };
                    });
            }
            finally { original.ReloadingAccount = false; }
            if (!loaded || followup is null || !OwnsMailRefreshPublicationWitness(followup)) return;
            await ReconcileNativeMailReminderScheduleAsync(original.Flight.Token,
                () => OwnsMailRefreshPublicationWitness(followup));
            if (!OwnsMailRefreshPublicationWitness(followup)) return;
            await CheckPriorityPersonNotificationsAsync(true, original.Flight.Token, followup);
            if (!OwnsMailRefreshPublicationWitness(followup)) return;
            await CheckSecurityAttentionNotificationsAsync(true, original.Flight.Token, followup);
            if (!OwnsMailRefreshPublicationWitness(followup)) return;
            await CheckDailyBriefNotificationAsync(true, original.Flight.Token, followup);
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            original.NonSecretOriginalAction?.Failed(error);
            try
            {
                _ = ShowOnboardingRecovery(original, error is OperationCanceledException ?
                    "Secure sign-in was cancelled." : "Unexpected account setup failure.", providerName, input.ProviderProfileId, nativeOAuth);
            }
            catch (Exception reporting) { original.FirstFailure ??= reporting; original.NonSecretOriginalAction?.Failed(reporting); }
            // Preserve the original graceful account setup failure policy.
        }
        finally
        {
            // Release only this exact busy claim, including after form edits;
            // neither newer busy intent nor closed presentation is borrowed.
            var busy = original.BusyClaimRevision;
            try
            {
                if (busy != 0 && Interlocked.Read(ref accountSetupBusyRevision) == busy)
                    _ = TrySetMailRefreshField(ref isAccountSetupBusy, false, nameof(IsAccountSetupBusy),
                    ref accountSetupBusyRevision, () => Interlocked.Read(ref accountSetupBusyRevision),
                    () => !Volatile.Read(ref onboardingOperationsClosed) && NativeManagedBridgeLifetime.IsOpen &&
                        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref startupShutdownRequested) && !disposed &&
                        ReferenceEquals(statusPresentationActor, original.Actor) &&
                        (original.Actor is null || original.Actor.IsCurrentActor) &&
                        (Interlocked.Read(ref accountSetupBusyRevision) == busy ||
                            Interlocked.Read(ref accountSetupBusyRevision) == checked(busy + 1)));
            }
            catch (Exception reporting)
            {
                original.NonSecretOriginalAction?.Failed(reporting);
                if (original.FirstFailure is null) throw;
                original.FirstFailure ??= reporting;
            }
        }
    }

}
