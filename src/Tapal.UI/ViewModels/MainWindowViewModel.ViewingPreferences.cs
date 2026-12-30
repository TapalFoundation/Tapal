using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task LoadAppearancePreferencesAsync(CancellationToken cancellationToken)
    {
        var edit = Volatile.Read(ref appearancePreferenceEditRevision);
        var loaded = await appearancePreferenceService.LoadWithStatusAsync(cancellationToken);
        var preferences = loaded.Preferences;
        if (statusPresentationActor is null)
        {
            if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
                _ = ApplyAppearancePreferences(preferences,
                    () => edit == Volatile.Read(ref appearancePreferenceEditRevision), loaded.State);
            return;
        }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            bool Owns() => !disposed &&
                edit == Volatile.Read(ref appearancePreferenceEditRevision);
            return Owns() && ApplyAppearancePreferences(preferences, Owns, loaded.State);
        }, cancellationToken);
    }

    private async Task LoadShellLayoutPreferencesAsync(CancellationToken cancellationToken)
    {
        var input = shellLayoutCurrentInput;
        var captureHeld = shellLayoutInputCaptureHeld;
        var (preferences, recovered) =
            await shellLayoutPreferenceService.LoadWithStatusAsync(cancellationToken);
        bool Current() => !disposed && !Volatile.Read(ref startupShutdownRequested) && !backgroundOwnedWorkClosed &&
            input is null && !captureHeld && !shellLayoutInputCaptureHeld &&
            ReferenceEquals(input, shellLayoutCurrentInput);
        if (!Current()) return;
        if (statusPresentationActor is null)
        {
            shellLayoutPreferencesRecovered = recovered;
            if (!TryApplyShellLayoutPreferences(preferences, Current, preserveEqualStores: true)) return;
            if (recovered && Current())
            {
                SetStatusText("Saved workspace layout unavailable; defaults shown until repaired or explicitly reset", _ => Current());
                if (Current()) AddAudit("TAPAL", "Workspace layout held", "Local state unavailable");
            }
            return;
        }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!Current()) return false;
            shellLayoutPreferencesRecovered = recovered;
            if (!TryApplyShellLayoutPreferences(preferences, Current, preserveEqualStores: true)) return false;
            if (recovered && Current())
            {
                SetStatusText("Saved workspace layout unavailable; defaults shown until repaired or explicitly reset", _ => Current());
                if (Current()) AddAudit("TAPAL", "Workspace layout held", "Local state unavailable");
            }
            return Current();
        }, cancellationToken);
    }

    private sealed class ShellLayoutWriteHeldException() : InvalidOperationException(
        "Workspace layout has an unfinished writer; this edit remains unsaved.") { }
    private readonly Innvt.Framework.Core.Lifetime.OperationAdmission shellLayoutWriteAdmission = new(1);

    public Task PersistShellLayoutPreferencesAsync(CancellationToken cancellationToken)
    {
        var input = GetShellLayoutSaveInput();
        return AdmitShellLayoutWriteAsync(original => PersistShellLayoutPreferencesCoreAsync(input, original, cancellationToken), input);
    }

    private Task AdmitShellLayoutWriteAsync(Func<ShellLayoutWriteAttempt, Task> producer,
        ShellLayoutInputFrame? input = null, bool reviewOnly = false)
    {
        Innvt.Framework.Core.Lifetime.OperationAdmission.Reservation reservation;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new ShellLayoutWriteAttempt(input);
        lock (backgroundOwnedWorkGate)
        {
            // Intentional Busy refusal: no queue, replacement writer or newer
            // input substitution. Existing requested input remains here.
            if (disposed || backgroundOwnedWorkClosed || HasUnsettledShellLayoutWrite() ||
                !shellLayoutWriteAdmission.TryReserve(out reservation!))
                return Task.FromException(new ShellLayoutWriteHeldException());
            shellLayoutLastWrite = original;
            if (input is not null && !reviewOnly) input.Save = original;
        }
        var actual = RunShellLayoutWriteAsync(start.Task, producer, original);
        original.Full = actual; // SAME actual full Task before Bind/release/callbacks.
        try { reservation.Bind(actual); original.BindingSucceeded = true; }
        catch (Exception error) { original.FirstFailure ??= error; throw; }
        start.TrySetResult();
        return actual;
    }

    private async Task RunShellLayoutWriteAsync(Task start,
        Func<ShellLayoutWriteAttempt, Task> producer, ShellLayoutWriteAttempt original)
    {
        await start.ConfigureAwait(false);
        try
        {
            await InvokeBackgroundOwnedUiTaskAsync(async () =>
            {
                Exception? first = null;
                try { await producer(original); }
                catch (Exception error) { original.FirstFailure ??= error; first = error; throw; }
                finally
                {
                    // Final availability belongs to this SAME actual producer
                    // and invocation marker, after its real lower/body result.
                    var current = shellLayoutCurrentInput;
                    try { NotifyShellLayoutInput(() => OwnsShellLayoutInput(current) && ReferenceEquals(original, shellLayoutLastWrite)); }
                    catch (Exception later)
                    {
                        original.ReportingFailure ??= later;
                        shellLayoutPublicationDebt ??= current ?? original.Input;
                        if (first is null) throw;
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= error;
            throw;
        }
        finally { original.FullReturned = true; }
    }

    // The same adapter observes the actual writer. Busy still refuses instead
    // of queuing a new save, while the requested newer frame remains retained.
    private void RequestShellLayoutPreferenceSave(ShellLayoutInputFrame input)
    {
        if (!OwnsShellLayoutInput(input) || !input.PublicationComplete || input.Requested != CaptureShellLayoutInput()) return;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        var actual = AdmitShellLayoutWriteAsync(original => PersistShellLayoutPreferencesCoreAsync(
            input, original, CancellationToken.None), input);
        if (actual.IsFaulted && OwnsShellLayoutInput(input))
        {
            SetStatusText("Workspace layout edit remains unsaved", _ => OwnsShellLayoutInput(input));
            if (OwnsShellLayoutInput(input)) AddAudit("TAPAL", "Workspace layout save held", "An earlier writer still owns the saved layout");
        }
        _ = ObserveShellLayoutSaveRequestAsync(actual);
    }

    private static async Task ObserveShellLayoutSaveRequestAsync(Task actual)
    {
        try { await actual.ConfigureAwait(false); }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine($"Workspace layout writer held: {error.GetType().Name}"); }
    }

    private async Task PersistShellLayoutPreferencesCoreAsync(ShellLayoutInputFrame input,
        ShellLayoutWriteAttempt original, CancellationToken cancellationToken)
    {
        try
        {
            original.InvocationAttempted = true;
            var lower = shellLayoutPreferenceService.SaveRetainedAsync(input.Snapshot, cancellationToken, original.Observation);
            original.Lower = lower;
            original.Returned = await lower;
            if (OwnsShellLayoutInput(input) && shellLayoutPreferencesRecovered)
            {
                shellLayoutPreferencesRecovered = false;
                OnPropertyChanged(nameof(ShellLayoutSettingsStatus));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            original.FirstFailure ??= error;
            try
            {
                if (OwnsShellLayoutInput(input)) SetStatusText("Workspace layout could not be saved", _ => OwnsShellLayoutInput(input));
                if (OwnsShellLayoutInput(input)) AddAudit("TAPAL", "Workspace layout save failed", error.GetType().Name);
            }
            catch (Exception later)
            {
                original.ReportingFailure ??= later;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                throw;
            }
        }
    }

    private void QueueShellLayoutPreferenceSave(string action, ShellLayoutInputFrame input)
    {
        if (!OwnsShellLayoutInput(input)) return;
        AddAudit("User", "Workspace layout changed", action);
        if (OwnsShellLayoutInput(input)) RequestShellLayoutPreferenceSave(input);
    }

    private bool ApplyAppearancePreferences(
        AppearancePreferences preferences, Func<bool> stillOwns,
        AppearancePreferenceReadState readState = AppearancePreferenceReadState.Current)
    {
        var theme = ToThemeMode(preferences.ThemeMode);
        var density = ToUiDensity(preferences.Density);
        var reduced = preferences.ReducedMotionOverride ??
            ResolveSystemReducedMotion();
        var priorApplying = applyingAppearancePreferences;
        applyingAppearancePreferences = true;
        try
        {
            if (!stillOwns() || !TryStoreUiLanguageTag(preferences.UiLanguageTag,
                    readState, stillOwns, persist: false))
                return false;
            if (!stillOwns() ||
                !TryStoreThemeMode(theme, stillOwns, persist: false))
                return false;
            if (!TryStoreSelectedDensity(density, stillOwns, persist: false))
                return false;
            if (!TryStoreReducedMotion(reduced,
                    preferences.ReducedMotionOverride.HasValue,
                    stillOwns, persist: false))
                return false;
            if (!TryStoreHighContrast(preferences.HighContrastEnabled,
                    stillOwns, persist: false))
                return false;
        }
        finally
        {
            applyingAppearancePreferences = priorApplying;
        }

        if (!stillOwns()) return false;
        NotifySettingsOverviewChanged();
        if (!stillOwns()) return false;
        NotifyViewingSettingsSummariesChanged();
        return stillOwns();
    }

    private void QueueAppearancePreferenceSave(bool userDensityIntent = false) =>
        QueueOwnedAppearancePreferenceSave(userDensityIntent);

    private Task ResetAppearancePreferencesAsync(CancellationToken cancellationToken) =>
        ResetOwnedAppearancePreferencesAsync(cancellationToken);

    private static ThemeMode ToThemeMode(string mode) =>
        AppearancePreferenceService.NormalizeThemeMode(mode) switch
        {
            AppearancePreferenceService.LightThemeMode => ThemeMode.Light,
            AppearancePreferenceService.DarkThemeMode => ThemeMode.Dark,
            _ => ThemeMode.System
        };

    private static UiDensity ToUiDensity(string density) =>
        AppearancePreferenceService.NormalizeDensity(density) switch
        {
            AppearancePreferenceService.CompactDensity => UiDensity.Compact,
            AppearancePreferenceService.HighDensity => UiDensity.HighDensity,
            _ => UiDensity.Comfortable
        };

    private async Task LoadMailViewingPreferencesAsync(CancellationToken cancellationToken)
    {
        await LoadOwnedMailViewingPreferencesAsync(cancellationToken);
    }

    private async Task SaveConversationGroupingPreferenceAsync(bool groupConversations)
    {
        await SaveMailViewingPreferenceChangeAsync(
            current => current with { GroupConversations = groupConversations });
    }

    private async Task SaveMessagePreviewLineCountAsync(int previewLineCount)
    {
        await SaveMailViewingPreferenceChangeAsync(
            current => current with { PreviewLineCount = previewLineCount });
    }

    private async Task SaveReadTimingPreferenceAsync(bool markSelectedMessageRead)
    {
        await SaveMailViewingPreferenceChangeAsync(
            current => current with { MarkSelectedMessageRead = markSelectedMessageRead });
    }

    private async Task SaveReaderHeaderModePreferenceAsync(string readerHeaderMode)
    {
        await SaveMailViewingPreferenceChangeAsync(
            current => current with { ReaderHeaderMode = readerHeaderMode });
    }

    private async Task SaveSmartAddressPreferenceAsync(bool useSmartAddresses)
    {
        var committed = await SaveMailViewingPreferenceChangeAsync(
            current => current with { UseSmartAddresses = useSmartAddresses });
        if (committed)
            await RefreshSelectedMessageSmartAddressDisplayAsync(CancellationToken.None);
    }

    private async Task SaveUnreadEmphasisPreferenceAsync(bool emphasizeUnreadMessages)
    {
        await SaveMailViewingPreferenceChangeAsync(
            current => current with { EmphasizeUnreadMessages = emphasizeUnreadMessages });
    }

    private async Task SaveReaderSummaryPreviewPreferenceAsync(bool showReaderSummaryPreview)
    {
        await SaveMailViewingPreferenceChangeAsync(
            current => current with { ShowReaderSummaryPreview = showReaderSummaryPreview });
    }

    private async Task ResetMailViewingPreferencesAsync(CancellationToken cancellationToken)
    {
        await ResetOwnedMailViewingPreferencesAsync(cancellationToken);
    }
    // Requested layout DATA is retained separately from the original writer.
    private readonly record struct ShellLayoutInput(
        bool AccountRail, bool ConversationList, bool Workspace, bool ContextRail, bool StatusBar,
        double AccountWidth, double ConversationWidth, double ContextWidth)
    {
        internal ShellLayoutPreferences ToPreferences() => new(
            ShellLayoutPreferenceService.CurrentSchemaVersion, AccountRail, ConversationList,
            Workspace, ContextRail, StatusBar, AccountWidth, ConversationWidth, ContextWidth);
        internal static ShellLayoutInput From(ShellLayoutPreferences p) => new(
            p.IsAccountRailVisible, p.IsConversationListVisible, p.IsContentWorkspaceVisible,
            p.IsContextRailVisible, p.IsStatusBarVisible, p.AccountRailWidth,
            p.ConversationListWidth, p.ContextRailWidth);
    }

    private sealed class ShellLayoutInputFrame(ShellLayoutInput requested, bool originalNoOp = false)
    {
        internal readonly ShellLayoutInput Requested = requested;
        internal readonly ShellLayoutPreferences Snapshot = requested.ToPreferences();
        internal readonly bool OriginalNoOp = originalNoOp;
        internal bool PublicationComplete, Discarded;
        internal Exception? FirstFailure, ReportingFailure;
        internal ShellLayoutWriteAttempt? Save;
    }

    private sealed class ShellLayoutWriteAttempt(ShellLayoutInputFrame? input)
    {
        internal ShellLayoutInputFrame? Input = input;
        internal readonly ShellLayoutPreferenceService.RetainedOperation Observation = new();
        internal Task? Full;
        internal Task? Lower;
        internal ShellLayoutPreferences? Returned;
        internal Exception? FirstFailure, ReportingFailure;
        internal bool InvocationAttempted, BindingSucceeded, FullReturned;
        internal bool ManagedRetirementKnown
        {
            get
            {
                var lower = Lower;
                return lower is { IsCompleted: true } && (!Observation.Configured
                    ? lower.IsCompletedSuccessfully : Observation.Settlement.ManagedWriterRetirementConfirmed);
            }
        }
        internal bool HasExactSaveAck => Input is { } input && Returned is { } returned &&
            Observation.BodyReturned && ReferenceEquals(Observation.BodyResult, returned) &&
            ManagedRetirementKnown && ShellLayoutInput.From(returned) == input.Requested;
    }

    private ShellLayoutInput shellLayoutReceivedInput;
    private bool shellLayoutInputCaptureHeld;
    private ShellLayoutInputFrame? shellLayoutCurrentInput;
    private ShellLayoutInputFrame? shellLayoutPublicationDebt;
    private ShellLayoutWriteAttempt? shellLayoutLastWrite;
    private bool shellLayoutReviewBusy, shellLayoutOrdinaryClosePreparing, shellLayoutOrdinaryCloseConsumed;
    private ShellLayoutInputFrame? shellLayoutOrdinaryCloseInput;
    private ShellLayoutWriteAttempt? shellLayoutOrdinaryCloseWrite;

    // Read original scalar DATA directly. No heap record/frame allocation may
    // precede Receive's retained value/debt at an actual input boundary.
    private ShellLayoutInput CaptureShellLayoutInput() => new(
        IsSidebarVisible, IsMessageListVisible, IsContentWorkspaceVisible, IsRightRailVisible,
        IsStatusBarVisible, sidebarPaneExpandedWidth, messageListPaneExpandedWidth, rightRailPaneExpandedWidth);

    private ShellLayoutInput CaptureRequestedShellLayoutInput() => shellLayoutInputCaptureHeld
        ? shellLayoutReceivedInput
        : shellLayoutCurrentInput is { PublicationComplete: false } pending
            ? pending.Requested : CaptureShellLayoutInput();

    private ShellLayoutInputFrame ReceiveShellLayoutInput(ShellLayoutInput requested, bool explicitReset = false)
    {
        lock (backgroundOwnedWorkGate)
        {
            if (shellLayoutOrdinaryCloseConsumed || backgroundOwnedWorkClosed || disposed)
                throw new ShellLayoutWriteHeldException();
            var wasCaptureHeld = shellLayoutInputCaptureHeld;
            if (!explicitReset && !wasCaptureHeld && shellLayoutCurrentInput is { PublicationComplete: true } same &&
                same.Requested == requested && requested == CaptureShellLayoutInput()) return same;
            // Value DATA and unknown-capture debt precede fallible frame allocation.
            shellLayoutReceivedInput = requested;
            shellLayoutInputCaptureHeld = true;
            var originalNoOp = !explicitReset && !wasCaptureHeld && shellLayoutCurrentInput is null && shellLayoutPublicationDebt is null &&
                requested == CaptureShellLayoutInput() && (shellLayoutLastWrite is null ||
                    shellLayoutLastWrite is { Input.Discarded: true } discarded && discarded.ManagedRetirementKnown &&
                    discarded.Observation.ReadRecovered == false);
            var frame = new ShellLayoutInputFrame(requested, originalNoOp);
            shellLayoutCurrentInput = frame;
            shellLayoutInputCaptureHeld = false;
            return frame;
        }
    }

    private bool OwnsShellLayoutInput(ShellLayoutInputFrame? input)
    {
        lock (backgroundOwnedWorkGate)
            return !disposed && !Volatile.Read(ref startupShutdownRequested) &&
                !backgroundOwnedWorkClosed &&
                statusPresentationActor is not { IsCurrentActor: false } &&
                !shellLayoutInputCaptureHeld && ReferenceEquals(input, shellLayoutCurrentInput);
    }

    private ShellLayoutInputFrame GetShellLayoutSaveInput()
    {
        lock (backgroundOwnedWorkGate)
        {
            // A later save adapter must not replace a failed pre-store receive
            // with the older backing value. Explicit new input or Discard resolves it.
            if (shellLayoutInputCaptureHeld || shellLayoutCurrentInput is { } current &&
                (!current.PublicationComplete || current.Requested != CaptureShellLayoutInput()) || shellLayoutPublicationDebt is not null)
                throw new ShellLayoutWriteHeldException();
            if (shellLayoutCurrentInput is { } same) return same;
            var captured = ReceiveShellLayoutInput(CaptureShellLayoutInput());
            captured.PublicationComplete = true; // Actual current-value public Save input, no synthetic setter receipt.
            return captured;
        }
    }

    private bool HasUnsettledShellLayoutWrite()
    {
        var write = shellLayoutLastWrite;
        return write is not null && (!write.BindingSucceeded || !write.FullReturned ||
            write.Full?.IsCompleted != true || write.InvocationAttempted && !write.ManagedRetirementKnown);
    }

    public bool HasUnfinishedShellLayoutInput
    {
        get
        {
            lock (backgroundOwnedWorkGate)
                return shellLayoutInputCaptureHeld || shellLayoutPublicationDebt is not null ||
                    shellLayoutLastWrite is { InvocationAttempted: true } original && !original.ManagedRetirementKnown ||
                    shellLayoutCurrentInput is { Discarded: false } input &&
                    (!input.PublicationComplete || !input.OriginalNoOp && input.Save?.HasExactSaveAck != true);
        }
    }

    public string ShellLayoutUnfinishedStatus => HasUnfinishedShellLayoutInput
        ? "Layout changes are unsaved or unconfirmed. Keep them in this window, or discard them before closing."
        : "No unfinished layout changes.";
    public string RetainShellLayoutInputLabel => "Keep in this window";
    public string DiscardShellLayoutInputLabel => "Discard layout changes";
    public string SaveShellLayoutInputLabel => "Save layout changes";

    private bool CanReviewShellLayoutInput => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !shellLayoutOrdinaryClosePreparing && !shellLayoutReviewBusy &&
        statusPresentationActor is not { IsCurrentActor: false };

    private void NotifyShellLayoutInput(Func<bool> current)
    {
        foreach (var name in new[] { nameof(HasUnfinishedShellLayoutInput), nameof(ShellLayoutUnfinishedStatus) })
        {
            if (!current()) return;
            OnPropertyChanged(name);
        }
        if (current()) RetainShellLayoutInputCommand.NotifyCanExecuteChanged();
        if (current()) DiscardShellLayoutInputCommand.NotifyCanExecuteChanged();
        if (current()) SaveShellLayoutInputCommand.NotifyCanExecuteChanged();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanReviewShellLayoutInput))]
    private async Task SaveShellLayoutInputAsync()
    {
        if (!CanReviewShellLayoutInput) return;
        var captured = shellLayoutCurrentInput;
        try
        {
            if (HasUnsettledShellLayoutWrite()) throw new ShellLayoutWriteHeldException();
            var input = GetShellLayoutSaveInput();
            if (!OwnsShellLayoutInput(input) || !input.PublicationComplete) throw new ShellLayoutWriteHeldException();
            await AdmitShellLayoutWriteAsync(original => PersistShellLayoutPreferencesCoreAsync(
                input, original, CancellationToken.None), input);
        }
        catch (ShellLayoutWriteHeldException)
        {
            // Refusal only, not a replacement writer or delayed automatic save.
            using var invocation = new BackgroundOwnedInvocationScope(this);
            if (OwnsShellLayoutInput(captured))
                SetStatusText("Workspace layout edit remains unsaved. Finish the earlier operation or discard after it retires.",
                    _ => OwnsShellLayoutInput(captured));
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanReviewShellLayoutInput))]
    private void RetainShellLayoutInput()
    {
        if (!CanReviewShellLayoutInput) return;
        ShellLayoutInputFrame? input;
        lock (backgroundOwnedWorkGate) input = shellLayoutCurrentInput;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        if (OwnsShellLayoutInput(input))
            SetStatusText("Layout changes stay in this window. Finish or discard them before closing.",
                _ => OwnsShellLayoutInput(input));
        NotifyShellLayoutInput(() => OwnsShellLayoutInput(input));
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanReviewShellLayoutInput))]
    private Task DiscardShellLayoutInputAsync()
    {
        if (!CanReviewShellLayoutInput) return Task.CompletedTask;
        ShellLayoutInputFrame input;
        lock (backgroundOwnedWorkGate)
        {
            if (HasUnsettledShellLayoutWrite()) return Task.CompletedTask;
            input = shellLayoutInputCaptureHeld
                ? ReceiveShellLayoutInput(shellLayoutReceivedInput)
                : shellLayoutCurrentInput ?? ReceiveShellLayoutInput(CaptureShellLayoutInput());
        }
        return AdmitShellLayoutWriteAsync(async operation =>
        {
            if (!OwnsShellLayoutInput(input)) return;
            shellLayoutReviewBusy = true;
            try
            {
                // This explicit read supplies a present baseline for Discard,
                // never a write ACK or permission to replace damaged saved bytes.
                operation.InvocationAttempted = true;
                var lower = shellLayoutPreferenceService.LoadRetainedAsync(CancellationToken.None, operation.Observation);
                operation.Lower = lower;
                var loaded = await lower;
                if (!operation.ManagedRetirementKnown || !OwnsShellLayoutInput(input) || loaded.Recovered) return;
                input.PublicationComplete = false;
                try
                {
                    if (!TryApplyShellLayoutPreferences(loaded.Preferences, () => OwnsShellLayoutInput(input),
                            preserveEqualStores: true, replayPublication: shellLayoutPublicationDebt is not null)) return;
                }
                catch (Exception error)
                {
                    input.FirstFailure ??= error;
                    shellLayoutPublicationDebt ??= input;
                    throw;
                }
                if (!OwnsShellLayoutInput(input)) return;
                lock (backgroundOwnedWorkGate)
                {
                    if (!OwnsShellLayoutInput(input)) return;
                    input.Discarded = true;
                    shellLayoutPublicationDebt = null;
                    shellLayoutCurrentInput = null;
                }
            }
            finally
            {
                shellLayoutReviewBusy = false;
            }
            // The SAME encompassing writer publishes final availability after
            // this body returns; its original invocation marker owns callbacks.
        }, input, reviewOnly: true);
    }

    internal async Task<bool> PrepareShellLayoutOrdinaryDesktopCloseAsync()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        ShellLayoutInputFrame? input;
        ShellLayoutWriteAttempt? write;
        bool refused;
        lock (backgroundOwnedWorkGate)
        {
            input = shellLayoutCurrentInput; write = shellLayoutLastWrite;
            refused = disposed || shellLayoutOrdinaryClosePreparing || shellLayoutReviewBusy || shellLayoutInputCaptureHeld;
            if (!refused)
            { shellLayoutOrdinaryClosePreparing = true; shellLayoutOrdinaryCloseConsumed = false; }
        }
        if (refused) { ReportShellLayoutOrdinaryDesktopCloseHeld(); return false; }
        var ready = false;
        Exception? first = null;
        try
        {
            if (write?.Full is { } actual)
                try { await actual; } catch { /* Original run/close retains its exact FIRST. */ }
            lock (backgroundOwnedWorkGate)
            {
                if (!OwnsShellLayoutInput(input) || !ReferenceEquals(write, shellLayoutLastWrite) ||
                    HasUnsettledShellLayoutWrite() || HasUnfinishedShellLayoutInput) return false;
                shellLayoutOrdinaryCloseInput = input; shellLayoutOrdinaryCloseWrite = write;
                ready = true; return true;
            }
        }
        catch (Exception error) { first = error; throw; }
        finally
        {
            if (!ready)
            {
                ReleaseShellLayoutOrdinaryDesktopClose();
                try { ReportShellLayoutOrdinaryDesktopCloseHeld(); }
                catch (Exception later)
                {
                    if (write is not null) write.ReportingFailure ??= later;
                    if (first is null) throw;
                }
            }
        }
    }

    internal bool TryConsumeShellLayoutOrdinaryDesktopClose()
    {
        lock (backgroundOwnedWorkGate)
        {
            if (!shellLayoutOrdinaryClosePreparing || shellLayoutOrdinaryCloseConsumed ||
                !OwnsShellLayoutInput(shellLayoutOrdinaryCloseInput) ||
                !ReferenceEquals(shellLayoutOrdinaryCloseWrite, shellLayoutLastWrite) ||
                HasUnsettledShellLayoutWrite() || HasUnfinishedShellLayoutInput) return false;
            shellLayoutOrdinaryCloseConsumed = true;
            return true;
        }
    }

    internal void ReleaseShellLayoutOrdinaryDesktopClose()
    {
        lock (backgroundOwnedWorkGate)
        {
            shellLayoutOrdinaryClosePreparing = false; shellLayoutOrdinaryCloseConsumed = false;
            shellLayoutOrdinaryCloseInput = null; shellLayoutOrdinaryCloseWrite = null;
        }
    }

    internal void ReportShellLayoutOrdinaryDesktopCloseHeld()
    {
        ShellLayoutInputFrame? input;
        bool captureHeld;
        ShellLayoutInput received;
        lock (backgroundOwnedWorkGate)
        { input = shellLayoutCurrentInput; captureHeld = shellLayoutInputCaptureHeld; received = shellLayoutReceivedInput; }
        bool Current() => !disposed && !Volatile.Read(ref startupShutdownRequested) && !backgroundOwnedWorkClosed &&
            statusPresentationActor is not { IsCurrentActor: false } && ReferenceEquals(input, shellLayoutCurrentInput) &&
            captureHeld == shellLayoutInputCaptureHeld && (!captureHeld || received == shellLayoutReceivedInput);
        if (Current())
            SetStatusText("Closing is postponed. Review the unsaved layout changes in Settings.",
                _ => Current());
    }

    private bool TryPublishRequestedShellLayout(ShellLayoutInputFrame input, FilesSurfaceProperty? originalVisibility = null,
        bool preserveEqualStores = false, ShellLayoutPane? originalPane = null, bool statusInput = false)
    {
        using var invocation = new BackgroundOwnedInvocationScope(this);
        bool Current() => OwnsShellLayoutInput(input);
        try
        {
            if (!TryApplyShellLayoutPreferences(input.Snapshot, Current, originalVisibility, preserveEqualStores,
                    originalPane, statusInput, requestedOnly: !preserveEqualStores,
                    replayPublication: preserveEqualStores && shellLayoutPublicationDebt is not null)) return false;
            if (!Current()) return false;
            input.PublicationComplete = CaptureShellLayoutInput() == input.Requested;
            NotifyShellLayoutInput(Current);
            return Current() && input.PublicationComplete;
        }
        catch (Exception error)
        {
            input.FirstFailure ??= error;
            input.PublicationComplete = false;
            shellLayoutPublicationDebt ??= input;
            // This SAME original marker publishes only the exact failed frame.
            // The scoped recovery row must become reachable even when the
            // original pre-store/derived notice failed. No ACK or retry occurs.
            try { NotifyShellLayoutInput(Current); }
            catch (Exception later) { input.ReportingFailure ??= later; }
            throw;
        }
    }

    private bool TryApplyShellLayoutPreferences(ShellLayoutPreferences preferences, Func<bool> current,
        FilesSurfaceProperty? originalVisibility = null, bool preserveEqualStores = false,
        ShellLayoutPane? originalPane = null, bool statusInput = false, bool requestedOnly = false,
        bool replayPublication = false)
    {
        var normalized = ShellLayoutPreferenceService.Normalize(preferences);
        var before = CaptureShellLayoutInput();
        if (!current()) return false;
        if (!requestedOnly || originalPane == ShellLayoutPane.Account)
        {
            if (!TryResizeShellLayoutPane(ShellLayoutPane.Account, normalized.AccountRailWidth, current)) return false;
            if (replayPublication && before.AccountWidth == sidebarPaneExpandedWidth) NotifyShellLayoutWidthProjection(ShellLayoutPane.Account, current);
        }
        if (!current()) return false;
        if (!requestedOnly || originalPane == ShellLayoutPane.Conversation)
        {
            if (!TryResizeShellLayoutPane(ShellLayoutPane.Conversation, normalized.ConversationListWidth, current)) return false;
            if (replayPublication && before.ConversationWidth == messageListPaneExpandedWidth) NotifyShellLayoutWidthProjection(ShellLayoutPane.Conversation, current);
        }
        if (!current()) return false;
        if (!requestedOnly || originalPane == ShellLayoutPane.Context)
        {
            if (!TryResizeShellLayoutPane(ShellLayoutPane.Context, normalized.ContextRailWidth, current)) return false;
            if (replayPublication && before.ContextWidth == rightRailPaneExpandedWidth) NotifyShellLayoutWidthProjection(ShellLayoutPane.Context, current);
        }
        if (!current()) return false;
        // Reuse the existing exact per-property intent/currentness and
        // notification-debt owner. No mirror root or copied generic setter.
        if ((!requestedOnly || originalVisibility == FilesSurfaceProperty.IsSidebarVisible) && (preserveEqualStores || originalVisibility == FilesSurfaceProperty.IsSidebarVisible || isSidebarVisible != normalized.IsAccountRailVisible) && !SetFilesSurfaceProperty(
                ref isSidebarVisible, normalized.IsAccountRailVisible, FilesSurfaceProperty.IsSidebarVisible,
                nameof(IsSidebarVisible), OnIsSidebarVisibleChanged, current)) return false;
        if (!current()) return false;
        if (replayPublication && before.AccountRail == isSidebarVisible) OnIsSidebarVisibleChanged(isSidebarVisible);
        if (!current()) return false;
        if ((!requestedOnly || originalVisibility == FilesSurfaceProperty.IsMessageListVisible) && (preserveEqualStores || originalVisibility == FilesSurfaceProperty.IsMessageListVisible || isMessageListVisible != normalized.IsConversationListVisible) && !SetFilesSurfaceProperty(
                ref isMessageListVisible, normalized.IsConversationListVisible, FilesSurfaceProperty.IsMessageListVisible,
                nameof(IsMessageListVisible), OnIsMessageListVisibleChanged, current)) return false;
        if (!current()) return false;
        if (replayPublication && before.ConversationList == isMessageListVisible) OnIsMessageListVisibleChanged(isMessageListVisible);
        if (!current()) return false;
        if ((!requestedOnly || originalVisibility == FilesSurfaceProperty.IsContentWorkspaceVisible) && (preserveEqualStores || originalVisibility == FilesSurfaceProperty.IsContentWorkspaceVisible || isContentWorkspaceVisible != normalized.IsContentWorkspaceVisible) && !SetFilesSurfaceProperty(
                ref isContentWorkspaceVisible, normalized.IsContentWorkspaceVisible, FilesSurfaceProperty.IsContentWorkspaceVisible,
                nameof(IsContentWorkspaceVisible), OnIsContentWorkspaceVisibleChanged, current)) return false;
        if (!current()) return false;
        if (replayPublication && before.Workspace == isContentWorkspaceVisible) OnIsContentWorkspaceVisibleChanged(isContentWorkspaceVisible);
        if (!current()) return false;
        if ((!requestedOnly || originalVisibility == FilesSurfaceProperty.IsRightRailVisible) && (preserveEqualStores || originalVisibility == FilesSurfaceProperty.IsRightRailVisible || isRightRailVisible != normalized.IsContextRailVisible) && !SetFilesSurfaceProperty(
                ref isRightRailVisible, normalized.IsContextRailVisible, FilesSurfaceProperty.IsRightRailVisible,
                nameof(IsRightRailVisible), OnIsRightRailVisibleChanged, current)) return false;
        if (!current()) return false;
        if (replayPublication && before.ContextRail == isRightRailVisible) OnIsRightRailVisibleChanged(isRightRailVisible);
        if (!current()) return false;
        if ((!requestedOnly || statusInput) && IsStatusBarVisible != normalized.IsStatusBarVisible)
        {
            OnPropertyChanging(nameof(IsStatusBarVisible));
            if (!current()) return false;
            isStatusBarVisible = normalized.IsStatusBarVisible;
            OnIsStatusBarVisibleChanged(normalized.IsStatusBarVisible);
            if (!current()) return false;
            OnPropertyChanged(nameof(IsStatusBarVisible));
        }
        else if (replayPublication)
        {
            OnIsStatusBarVisibleChanged(IsStatusBarVisible);
            if (!current()) return false;
            OnPropertyChanged(nameof(IsStatusBarVisible));
        }
        if (!current()) return false;
        OnPropertyChanged(nameof(ShellLayoutSettingsStatus));
        return current();
    }

    private async Task ResetShellLayoutPreferencesOwnedAsync(ShellLayoutWriteAttempt original)
    {
        // Reset is admitted by the same single writer before changing input.
        // A Busy refusal never replaces a newer unsaved form with Defaults.
        var input = ReceiveShellLayoutInput(ShellLayoutInput.From(ShellLayoutPreferenceService.Defaults()), explicitReset: true);
        original.Input = input; input.Save = original;
        try
        {
            original.InvocationAttempted = true;
            var actual = shellLayoutPreferenceService.ResetRetainedAsync(CancellationToken.None, original.Observation);
            original.Lower = actual;
            original.Returned = await actual;
            if (!original.ManagedRetirementKnown || !OwnsShellLayoutInput(input)) return;
            shellLayoutPreferencesRecovered = false;
            var publicationDebt = shellLayoutPublicationDebt;
            if (!TryPublishRequestedShellLayout(input, preserveEqualStores: true)) return;
            if (OwnsShellLayoutInput(input) && ReferenceEquals(publicationDebt, shellLayoutPublicationDebt)) shellLayoutPublicationDebt = null;
            if (!OwnsShellLayoutInput(input)) return;
            SetStatusText("Workspace layout reset", _ => OwnsShellLayoutInput(input));
            if (OwnsShellLayoutInput(input)) AddAudit("User", "Workspace layout reset", "Default device layout");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            original.FirstFailure ??= error;
            try
            {
                if (OwnsShellLayoutInput(input)) SetStatusText("Workspace layout not reset", _ => OwnsShellLayoutInput(input));
                if (OwnsShellLayoutInput(input)) AddAudit("TAPAL", "Workspace layout reset held", error.GetType().Name);
            }
            catch (Exception later)
            {
                original.ReportingFailure ??= later;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                throw;
            }
        }
    }

    // Opaque reference to this owner's actual non-secret requested DATA only.
    // The original view captures it before status callbacks; a later tail may
    // not silently save a newer form. This is not persistence/effect authority.
    internal object? CaptureShellLayoutInputForSave() => shellLayoutCurrentInput;
    internal bool IsCurrentShellLayoutInput(object original) =>
        original is ShellLayoutInputFrame input && OwnsShellLayoutInput(input);
    internal void RequestShellLayoutPreferenceSave(object original)
    {
        if (original is ShellLayoutInputFrame input && OwnsShellLayoutInput(input))
            RequestShellLayoutPreferenceSave(input);
    }

    internal enum ShellLayoutPane { Account, Conversation, Context }
    internal object? ReceiveRequestedShellLayoutWidth(ShellLayoutPane pane, double requestedWidth)
    {
        var input = CaptureRequestedShellLayoutInput();
        var width = pane switch
        {
            ShellLayoutPane.Account => Math.Clamp(requestedWidth, SidebarPaneMinimumWidth, SidebarPaneMaximumWidth),
            ShellLayoutPane.Conversation => Math.Clamp(requestedWidth, MessageListPaneMinimumWidth, MessageListPaneMaximumWidth),
            ShellLayoutPane.Context => Math.Clamp(requestedWidth, RightRailPaneMinimumWidth, RightRailPaneMaximumWidth),
            _ => throw new ArgumentOutOfRangeException(nameof(pane))
        };
        var previous = pane switch { ShellLayoutPane.Account => sidebarPaneExpandedWidth,
            ShellLayoutPane.Conversation => messageListPaneExpandedWidth, _ => rightRailPaneExpandedWidth };
        if (Math.Abs(previous - width) < 0.5) return CaptureShellLayoutInputForSave(); // Original actual width no-op.
        var requested = pane switch
        {
            ShellLayoutPane.Account => input with { AccountWidth = width },
            ShellLayoutPane.Conversation => input with { ConversationWidth = width },
            _ => input with { ContextWidth = width }
        };
        var frame = ReceiveShellLayoutInput(requested);
        _ = TryPublishRequestedShellLayout(frame, originalPane: pane);
        return frame;
    }

    private bool TryResizeShellLayoutPane(ShellLayoutPane pane, double requestedWidth, Func<bool>? current = null)
    {
        if (current?.Invoke() == false) return false;
        var width = pane switch
        {
            ShellLayoutPane.Account => Math.Clamp(requestedWidth, SidebarPaneMinimumWidth, SidebarPaneMaximumWidth),
            ShellLayoutPane.Conversation => Math.Clamp(requestedWidth, MessageListPaneMinimumWidth, MessageListPaneMaximumWidth),
            _ => Math.Clamp(requestedWidth, RightRailPaneMinimumWidth, RightRailPaneMaximumWidth)
        };
        var previous = pane switch { ShellLayoutPane.Account => sidebarPaneExpandedWidth,
            ShellLayoutPane.Conversation => messageListPaneExpandedWidth, _ => rightRailPaneExpandedWidth };
        if (Math.Abs(previous - width) < 0.5) return current?.Invoke() != false;
        switch (pane)
        {
            case ShellLayoutPane.Account: sidebarPaneExpandedWidth = width; break;
            case ShellLayoutPane.Conversation: messageListPaneExpandedWidth = width; break;
            default: rightRailPaneExpandedWidth = width; break;
        }
        NotifyShellLayoutWidthProjection(pane, current);
        return current?.Invoke() != false;
    }

    private void NotifyShellLayoutWidthProjection(ShellLayoutPane pane, Func<bool>? current = null)
    {
        var names = pane switch
        {
            ShellLayoutPane.Account => new[] { nameof(SidebarPaneWidth) },
            ShellLayoutPane.Conversation => new[] { nameof(MessageListPaneWidth), nameof(ResponsiveMessageListPaneWidth) },
            _ => new[] { nameof(RightRailPaneWidth), nameof(ResponsiveRightRailPaneWidth), nameof(RightRailLabelChoiceStatus),
                nameof(RightRailPreviewWidth), nameof(IsRightRailCompactMode), nameof(IsRightRailExpandedLabelMode),
                nameof(IsExpandedPeopleRailSectionVisible), nameof(IsExpandedTasksRailSectionVisible),
                nameof(IsExpandedIntelligenceRailSectionVisible), nameof(IsExpandedOperationsRailSectionVisible) }
        };
        foreach (var name in names)
        { if (current?.Invoke() == false) return; OnPropertyChanged(name); }
        if (pane == ShellLayoutPane.Context && current?.Invoke() != false) SyncRightRailDisplayItems();
    }

    public ShellViewportResolution ResolveResponsiveShellLayout(double viewportWidth) =>
        ShellViewportLayoutCalculator.Resolve(viewportWidth, CaptureShellLayoutInput().ToPreferences());
}
