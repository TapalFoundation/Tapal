using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed class PendingViewingPreferenceNotifications(
        MailViewingPreferences snapshot, int remaining)
    {
        public MailViewingPreferences Snapshot { get; } = snapshot;
        public int Remaining { get; set; } = remaining;
        public bool IsDraining { get; set; }
        public Func<bool>? ReentrantRecoveryOwner { get; set; }
        public bool ReentrantRecoveryAttempted { get; set; }
    }

    private static readonly string[] ViewingPreferencePropertyNames =
    [
        nameof(IsConversationGroupingEnabled), nameof(MessagePreviewLineCount),
        nameof(MarkSelectedMessageRead), nameof(ReaderHeaderMode),
        nameof(UseSmartAddresses), nameof(EmphasizeUnreadMessages),
        nameof(ShowReaderSummaryPreview)
    ];

    private MailViewingPreferences viewingPreferencesPresentation =
        MailViewingPreferenceService.Defaults();
    private PendingViewingPreferenceNotifications? pendingViewingPreferenceNotifications;
    private bool viewingPreferencesProjectionHeld;
    private long viewingPreferenceEditRevision;
    private long viewingPreferenceIntentRevision;
    private int viewingPreferenceEffectAdmissionHeld;
    private long appearancePreferenceEditRevision;
    private long selectedDensityAssignmentRevision;
    private long selectedDensityManualIntentRevision;
    private int appearancePreferenceProjectionHeld;
    private readonly FilesPageProducerCoordinator viewingPreferenceProducers = new();
    private readonly FilesPageProducerCoordinator appearancePreferenceProducers = new();
    private readonly SemaphoreSlim viewingPreferenceEffectSlot = new(1, 1);
    private ViewingPreferenceDurableReceipt? viewingPreferenceLastDurableReceipt;
    private ViewingDensityDurableReceipt? viewingDensityLastDurableReceipt;
    private AppearancePreferenceDurableReceipt? appearancePreferenceLastDurableReceipt;

    private sealed record AppearancePreferenceDurableReceipt(
        long Edit, bool Reset, bool Acknowledged, string? Uncertainty);

    private sealed record ViewingPreferenceDurableReceipt(
        long Intent, bool Reset, bool Acknowledged, string? Uncertainty);

    private sealed record ViewingDensityResetContext(
        long AppearanceRevision, string ThemeMode, bool? ReducedMotion,
        bool HighContrast, string? UiLanguageTag);

    private enum ViewingDensityEffectOutcome
    {
        Acknowledged,
        Uncertain,
        SkippedForNewerAppearanceIntent
    }

    private sealed record ViewingDensityDurableReceipt(
        long ViewingIntent, long AppearanceRevision,
        ViewingDensityEffectOutcome Outcome, string? Uncertainty);

    private bool TryStoreViewingEffectAdmissionHold(
        bool held, Func<bool> stillOwns, bool forceNotification = false)
    {
        if (!stillOwns()) return false;
        var value = held ? 1 : 0;
        var changed = Volatile.Read(ref viewingPreferenceEffectAdmissionHeld) != value;
        Volatile.Write(ref viewingPreferenceEffectAdmissionHeld, value);
        if (!changed && !forceNotification) return stillOwns();
        try
        {
            OnPropertyChanged(nameof(ViewingSettingsOverviewState));
            return stillOwns();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (stillOwns())
                Volatile.Write(ref viewingPreferenceEffectAdmissionHeld, 1);
            System.Diagnostics.Debug.WriteLine(
                $"Viewing admission notice held: {error.GetType().Name}");
            return false;
        }
    }

    public UiDensity SelectedDensity
    {
        get => selectedDensity;
        set => SetSelectedDensityManual(value);
    }

    private void SetSelectedDensityManual(UiDensity value)
    {
        var intent = Interlocked.Increment(ref selectedDensityManualIntentRevision);
        var appearanceEdit = Interlocked.Increment(ref appearancePreferenceEditRevision);
        bool Owns() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            intent == Volatile.Read(ref selectedDensityManualIntentRevision) &&
            appearanceEdit == Volatile.Read(ref appearancePreferenceEditRevision);
        if (mailContentActorHandoffUnavailable)
        {
            Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            return;
        }
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            _ = PublishSelectedDensityManualAsync(value, Owns, appearanceEdit);
            return;
        }
        if (Owns())
        {
            try
            {
                var stored = TryStoreSelectedDensity(value, Owns, persist: false);
                if (stored && initialized && Owns())
                {
                    AddAudit("User", "Appearance changed", $"{DensityLabel} density");
                    if (Owns()) _ = StartAppearanceSaveOnActor(appearanceEdit);
                }
                else if (!stored && Owns())
                    _ = TryStoreAppearanceProjectionHold(true, Owns);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Owns())
                {
                    Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
                    _ = ReportAppearancePreferenceHoldAsync(appearanceEdit,
                        "Density changed, but this view could not confirm it. Reopen Settings.",
                        error.GetType().Name);
                }
            }
        }
    }

    private async Task PublishSelectedDensityManualAsync(
        UiDensity value, Func<bool> stillOwns, long appearanceEdit)
    {
        try
        {
            var committed = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!stillOwns()) return false;
                var stored = TryStoreSelectedDensity(value, stillOwns,
                    persist: false);
                if (stored && initialized && stillOwns())
                {
                    AddAudit("User", "Appearance changed", $"{DensityLabel} density");
                    if (stillOwns()) _ = StartAppearanceSaveOnActor(appearanceEdit);
                }
                else if (!stored && stillOwns())
                    _ = TryStoreAppearanceProjectionHold(true, stillOwns);
                return stored;
            }, CancellationToken.None).ConfigureAwait(false);
            if (!committed && stillOwns())
                await ReportAppearancePreferenceHoldAsync(appearanceEdit,
                    "Density changed, but this view could not confirm it. Reopen Settings.",
                    "ProjectionHeld").ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (stillOwns())
                await ReportAppearancePreferenceHoldAsync(appearanceEdit,
                    "Density changed, but this view could not confirm it. Reopen Settings.",
                    error.GetType().Name).ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine(
                $"Density preference projection held: {error.GetType().Name}");
        }
    }

    private bool TryStoreSelectedDensity(
        UiDensity value, Func<bool> stillOwns, bool persist)
    {
        var assignment = Interlocked.Increment(ref selectedDensityAssignmentRevision);
        bool Owns() => assignment == Volatile.Read(ref selectedDensityAssignmentRevision) &&
            stillOwns();
        if (!Owns()) return false;
        if (selectedDensity == value) return true;
        OnPropertyChanging(nameof(SelectedDensity));
        if (!Owns()) return false;
        selectedDensity = value;
        try { OnSelectedDensityChanged(value, persist, Owns); }
        catch
        {
            TryNotifyCurrentAppearanceField(
                nameof(SelectedDensity), selectedDensity == value,
                DensityNotificationDebt);
            if (selectedDensity == value)
                MarkAppearanceNotificationDebt(DensityNotificationDebt);
            throw;
        }
        if (!Owns())
        {
            TryNotifyCurrentAppearanceField(
                nameof(SelectedDensity), selectedDensity == value,
                DensityNotificationDebt);
            return false;
        }
        NotifyAppearanceFieldOrMarkDebt(
            nameof(SelectedDensity), DensityNotificationDebt);
        return Owns();
    }

    public bool IsConversationGroupingEnabled
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).GroupConversations;
        set => SetManualViewingPreference(
            current => current with { GroupConversations = value });
    }

    public int MessagePreviewLineCount
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).PreviewLineCount;
        set => SetManualViewingPreference(
            current => current with { PreviewLineCount = value });
    }

    public bool MarkSelectedMessageRead
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).MarkSelectedMessageRead;
        set => SetManualViewingPreference(
            current => current with { MarkSelectedMessageRead = value });
    }

    public string ReaderHeaderMode
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).ReaderHeaderMode;
        set => SetManualViewingPreference(
            current => current with { ReaderHeaderMode = value });
    }

    public bool UseSmartAddresses
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).UseSmartAddresses;
        set => SetManualViewingPreference(
            current => current with { UseSmartAddresses = value });
    }

    public bool EmphasizeUnreadMessages
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).EmphasizeUnreadMessages;
        set => SetManualViewingPreference(
            current => current with { EmphasizeUnreadMessages = value });
    }

    public bool ShowReaderSummaryPreview
    {
        get => Volatile.Read(ref viewingPreferencesPresentation).ShowReaderSummaryPreview;
        set => SetManualViewingPreference(
            current => current with { ShowReaderSummaryPreview = value });
    }

    private void SetManualViewingPreference(
        Func<MailViewingPreferences, MailViewingPreferences> change)
    {
        // Even an equal manual write is a new intent: a queued older store
        // may not pass its pre-Changing check after this invocation.
        var edit = Interlocked.Increment(ref viewingPreferenceEditRevision);
        bool Owns() => !disposed && edit ==
            Volatile.Read(ref viewingPreferenceEditRevision);
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            _ = PublishManualViewingPreferenceEditAsync(change, Owns);
            return;
        }
        if (Owns())
        {
            var prior = Volatile.Read(ref viewingPreferencesPresentation);
            var next = change(prior);
            try
            {
                if (TryStoreViewingPreferences(next, Owns))
                    ReloadListAfterManualViewingEdit(prior, next, Owns);
                else if (Owns() &&
                    ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next))
                    MarkViewingPreferenceProjectionHeld();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Owns() &&
                    ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next))
                    MarkViewingPreferenceProjectionHeld();
                throw;
            }
        }
    }

    private async Task PublishManualViewingPreferenceEditAsync(
        Func<MailViewingPreferences, MailViewingPreferences> change,
        Func<bool> stillOwns)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!stillOwns()) return false;
                var prior = Volatile.Read(ref viewingPreferencesPresentation);
                var next = change(prior);
                bool delivered;
                try { delivered = TryStoreViewingPreferences(next, stillOwns); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (stillOwns() &&
                        ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next))
                        MarkViewingPreferenceProjectionHeld();
                    throw;
                }
                if (!delivered)
                {
                    if (stillOwns() &&
                        ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next))
                        MarkViewingPreferenceProjectionHeld();
                    return false;
                }
                ReloadListAfterManualViewingEdit(prior, next, stillOwns);
                return stillOwns();
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Viewing preference edit notification held: {error.GetType().Name}");
        }
    }

    private void ReloadListAfterManualViewingEdit(
        MailViewingPreferences prior, MailViewingPreferences next,
        Func<bool> stillOwns)
    {
        if (!initialized || !stillOwns() ||
            ListProjectionOf(prior) == ListProjectionOf(next) ||
            !ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next))
            return;
        bool OwnsReload() => !disposed && stillOwns() &&
            ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next);
        _ = LoadMessagesAsync(BeginMailLoad(OwnsReload));
    }

    private void MarkViewingPreferenceProjectionHeld()
    {
        viewingPreferencesProjectionHeld = true;
        try { OnPropertyChanged(nameof(ViewingSettingsOverviewState)); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Viewing preference hold notice retained: {error.GetType().Name}");
        }
    }

    private static int ChangedViewingPreferenceProperties(
        MailViewingPreferences prior, MailViewingPreferences next) =>
        (prior.GroupConversations != next.GroupConversations ? 1 << 0 : 0) |
        (prior.PreviewLineCount != next.PreviewLineCount ? 1 << 1 : 0) |
        (prior.MarkSelectedMessageRead != next.MarkSelectedMessageRead ? 1 << 2 : 0) |
        (!string.Equals(prior.ReaderHeaderMode, next.ReaderHeaderMode,
            StringComparison.Ordinal) ? 1 << 3 : 0) |
        (prior.UseSmartAddresses != next.UseSmartAddresses ? 1 << 4 : 0) |
        (prior.EmphasizeUnreadMessages != next.EmphasizeUnreadMessages ? 1 << 5 : 0) |
        (prior.ShowReaderSummaryPreview != next.ShowReaderSummaryPreview ? 1 << 6 : 0);

    private bool TryStoreViewingPreferences(
        MailViewingPreferences next, Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        var prior = Volatile.Read(ref viewingPreferencesPresentation);
        var changed = ChangedViewingPreferenceProperties(prior, next);
        if (changed == 0)
        {
            var priorDelivered = DrainViewingPreferenceNotifications(prior, stillOwns);
            if (priorDelivered && pendingViewingPreferenceNotifications is null &&
                viewingPreferencesProjectionHeld)
            {
                viewingPreferencesProjectionHeld = false;
                try { OnPropertyChanged(nameof(ViewingSettingsOverviewState)); }
                catch
                {
                    if (ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), prior))
                        viewingPreferencesProjectionHeld = true;
                    throw;
                }
            }
            return priorDelivered;
        }

        for (var index = 0; index < ViewingPreferencePropertyNames.Length; index++)
        {
            if ((changed & (1 << index)) == 0) continue;
            OnPropertyChanging(ViewingPreferencePropertyNames[index]);
            if (!stillOwns() ||
                !ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), prior))
                return false;
        }
        if (!stillOwns() ||
            !ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), prior))
            return false;
        if (pendingViewingPreferenceNotifications is { } oldPending &&
            ReferenceEquals(oldPending.Snapshot, prior))
            changed |= oldPending.Remaining;
        pendingViewingPreferenceNotifications =
            new PendingViewingPreferenceNotifications(next, changed);
        var listProjectionChanged = ListProjectionOf(prior) != ListProjectionOf(next);
        Volatile.Write(ref viewingPreferencesPresentation, next);
        bool OwnsStoredSnapshot() => stillOwns() &&
            ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next);
        if ((changed & 1) != 0)
            OnIsConversationGroupingEnabledChanging(next.GroupConversations);
        // A page or reader admitted under the old settings must not release
        // after the new aggregate is visible. Their accepted effects remain
        // joined by the respective producer owners.
        if (listProjectionChanged)
        {
            mailContentPageFlights?.RevokeCurrent();
            if (!OwnsStoredSnapshot()) return false;
            mailContentReaderFlights?.RevokeCurrent();
            if (!OwnsStoredSnapshot()) return false;
        }
        if ((changed & (1 << 4)) != 0 &&
            prior.UseSmartAddresses != next.UseSmartAddresses)
        {
            // The Smart Address producer sees the new immutable setting and
            // its new generation before any callback observes either value.
            Interlocked.Increment(ref smartAddressPreferenceRevision);
            mailContentSmartAddressFlights?.RevokeCurrent();
            if (!OwnsStoredSnapshot()) return false;
        }
        if (!mailContentPresentationLeaseGate.IsHeld &&
            mailContentListReceipt is { } priorList &&
            !OwnsMailContentListReceipt(priorList))
        {
            // The immutable settings store already masks the old receipt in
            // the stable ItemsSource. Tell cached ListBox, reader and action
            // observers before any setting Changed callback can inspect it.
            _ = NotifyMailContentPresentationLeaseChanged(
                mailContentPresentationLeaseGate.Generation);
            if (!OwnsStoredSnapshot())
                return false;
        }
        var delivered = DrainViewingPreferenceNotifications(next, stillOwns);
        if (delivered &&
            ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), next))
            viewingPreferencesProjectionHeld = false;
        return delivered;
    }

    private bool DrainViewingPreferenceNotifications(
        MailViewingPreferences expected, Func<bool> stillOwns)
    {
        if (!ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected))
            return false;
        var pending = pendingViewingPreferenceNotifications;
        if (pending is null || !ReferenceEquals(pending.Snapshot, expected))
            return stillOwns();
        if (pending.IsDraining)
        {
            pending.ReentrantRecoveryOwner = stillOwns;
            return false;
        }
        pending.IsDraining = true;
        try
        {
            for (var index = 0; index < ViewingPreferencePropertyNames.Length; index++)
            {
                if (!ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected) ||
                    !ReferenceEquals(pendingViewingPreferenceNotifications, pending))
                    return false;
                var bit = 1 << index;
                if ((pending.Remaining & bit) == 0) continue;
                NotifyViewingPreferenceDerivedProperties(index, expected);
                if (!ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected) ||
                    !ReferenceEquals(pendingViewingPreferenceNotifications, pending))
                    return false;
                OnPropertyChanged(ViewingPreferencePropertyNames[index]);
                if (!ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected) ||
                    !ReferenceEquals(pendingViewingPreferenceNotifications, pending))
                    return false;
                pending.Remaining &= ~bit;
            }
            if (ReferenceEquals(pendingViewingPreferenceNotifications, pending) &&
                ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected) &&
                viewingPreferencesProjectionHeld)
            {
                viewingPreferencesProjectionHeld = false;
                try { OnPropertyChanged(nameof(ViewingSettingsOverviewState)); }
                catch
                {
                    if (ReferenceEquals(pendingViewingPreferenceNotifications, pending) &&
                        ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected))
                        viewingPreferencesProjectionHeld = true;
                    throw;
                }
            }
            if (ReferenceEquals(pendingViewingPreferenceNotifications, pending))
                pendingViewingPreferenceNotifications = null;
            return stillOwns() &&
                ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected) &&
                ReferenceEquals(pendingViewingPreferenceNotifications, pending))
                viewingPreferencesProjectionHeld = true;
            var recoveryOwner = pending.ReentrantRecoveryOwner;
            pending.ReentrantRecoveryOwner = null;
            pending.IsDraining = false;
            if (!pending.ReentrantRecoveryAttempted && recoveryOwner is not null &&
                ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation), expected) &&
                ReferenceEquals(pendingViewingPreferenceNotifications, pending))
            {
                pending.ReentrantRecoveryAttempted = true;
                try
                {
                    if (recoveryOwner())
                        _ = DrainViewingPreferenceNotifications(expected, recoveryOwner);
                }
                catch (Exception retryError) when (retryError is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Viewing preference notification recovery held: {retryError.GetType().Name}");
                }
            }
            throw;
        }
        finally
        {
            pending.IsDraining = false;
        }
    }

    private void NotifyViewingPreferenceDerivedProperties(
        int propertyIndex, MailViewingPreferences snapshot)
    {
        switch (propertyIndex)
        {
            case 0: OnIsConversationGroupingEnabledChanged(snapshot.GroupConversations); break;
            case 1: OnMessagePreviewLineCountChanged(snapshot.PreviewLineCount); break;
            case 2: OnMarkSelectedMessageReadChanged(snapshot.MarkSelectedMessageRead); break;
            case 3: OnReaderHeaderModeChanged(snapshot.ReaderHeaderMode); break;
            case 4: OnUseSmartAddressesChanged(snapshot.UseSmartAddresses); break;
            case 5: OnEmphasizeUnreadMessagesChanged(snapshot.EmphasizeUnreadMessages); break;
            case 6: OnShowReaderSummaryPreviewChanged(snapshot.ShowReaderSummaryPreview); break;
        }
    }

    private Task LoadOwnedMailViewingPreferencesAsync(CancellationToken cancellationToken)
    {
        var intent = Interlocked.Increment(ref viewingPreferenceIntentRevision);
        if (mailContentActorHandoffUnavailable || disposed)
            return Task.CompletedTask;
        if (statusPresentationActor is { IsCurrentActor: false })
            return QueueViewingPreferenceLoadOnActorAsync(cancellationToken, intent);
        return StartViewingPreferenceLoadOnActor(cancellationToken, intent);
    }

    private async Task QueueViewingPreferenceLoadOnActorAsync(
        CancellationToken cancellationToken, long intent)
    {
        Task? work = null;
        _ = await JoinStartedPreferenceProducerAsync(() =>
            PublishMailContentRefreshProjectionAsync(() =>
        {
            if (disposed || mailContentActorHandoffUnavailable ||
                cancellationToken.IsCancellationRequested ||
                intent != Volatile.Read(ref viewingPreferenceIntentRevision)) return false;
            work = StartViewingPreferenceLoadOnActor(cancellationToken, intent);
            return true;
        }, cancellationToken), () => work).ConfigureAwait(false);
    }

    private Task StartViewingPreferenceLoadOnActor(
        CancellationToken cancellationToken, long intent)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new global::Tapal.App.ViewModels.StatusPresentationAffinityException();
        if (intent != Volatile.Read(ref viewingPreferenceIntentRevision))
            return Task.CompletedTask;
        var edit = Volatile.Read(ref viewingPreferenceEditRevision);
        var start = viewingPreferenceProducers.TryStartLatest(async flight =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, flight.Token);
            try
            {
                var (snapshot, recovered) = await mailViewingPreferenceService
                    .LoadWithStatusAsync(linked.Token).ConfigureAwait(false);
                if (!OwnsViewingPreferenceOperation(flight, intent, edit)) return;
                var published = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    bool Owns() => OwnsViewingPreferenceOperation(flight, intent, edit);
                    if (!Owns() || !TryStoreViewingPreferences(snapshot, Owns)) return false;
                    if (!Owns()) return false;
                    viewingPreferencesRecovered = recovered;
                    NotifyViewingSettingsSummariesChanged();
                    if (!Owns()) return false;
                    if (recovered)
                    {
                        _ = SetStatusText(
                            "Viewing settings unavailable; defaults shown until local settings are repaired or explicitly reset",
                            _ => Owns());
                        if (Owns()) AddAudit("TAPAL", "Viewing settings held", "Local state unavailable");
                    }
                    return Owns();
                }, linked.Token).ConfigureAwait(false);
                if (!published && OwnsViewingPreferenceOperation(flight, intent, edit))
                    await ReportViewingPreferenceHoldAsync(flight, intent, edit,
                        "Viewing settings were read, but this view could not confirm the display. Reopen Settings.",
                        "ProjectionHeld").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // A newer user intent or close owns the presentation.
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await ReportViewingPreferenceHoldAsync(flight, intent, edit,
                    "Viewing settings could not be verified. Reopen Settings or choose Reset.",
                    error.GetType().Name).ConfigureAwait(false);
            }
        });
        if (start.Producer is not null) return start.Producer;
        return ReportViewingPreferenceAdmissionHeldAsync(intent, edit);
    }

    private Task<bool> SaveMailViewingPreferenceChangeAsync(
        Func<MailViewingPreferences, MailViewingPreferences> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var intent = Interlocked.Increment(ref viewingPreferenceIntentRevision);
        var edit = Volatile.Read(ref viewingPreferenceEditRevision);
        if (mailContentActorHandoffUnavailable || disposed ||
            Volatile.Read(ref startupShutdownRequested))
        {
            if (intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
                edit == Volatile.Read(ref viewingPreferenceEditRevision))
                Volatile.Write(ref viewingPreferenceEffectAdmissionHeld, 1);
            return Task.FromResult(false);
        }
        if (statusPresentationActor is { IsCurrentActor: false })
            return QueueViewingPreferenceSaveOnActorAsync(change, intent, edit);
        return StartViewingPreferenceSaveOnActor(
            change(Volatile.Read(ref viewingPreferencesPresentation)), intent, edit, out _);
    }

    private async Task<bool> QueueViewingPreferenceSaveOnActorAsync(
        Func<MailViewingPreferences, MailViewingPreferences> change,
        long intent, long edit)
    {
        Task<bool>? work = null;
        Task? admittedProducer = null;
        var admitted = await JoinStartedPreferenceProducerAsync(() =>
            PublishMailContentRefreshProjectionAsync(() =>
        {
            if (disposed || mailContentActorHandoffUnavailable ||
                Volatile.Read(ref startupShutdownRequested) ||
                intent != Volatile.Read(ref viewingPreferenceIntentRevision) ||
                edit != Volatile.Read(ref viewingPreferenceEditRevision)) return false;
            work = StartViewingPreferenceSaveOnActor(
                change(Volatile.Read(ref viewingPreferencesPresentation)), intent, edit,
                out admittedProducer);
            return true;
        }, CancellationToken.None), () => work ?? admittedProducer).ConfigureAwait(false);
        if (!admitted && intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
            edit == Volatile.Read(ref viewingPreferenceEditRevision))
        {
            Volatile.Write(ref viewingPreferenceEffectAdmissionHeld, 1);
            await ReportViewingPreferenceAdmissionHeldAsync(intent, edit)
                .ConfigureAwait(false);
        }
        return admitted && work is not null &&
            await work.ConfigureAwait(false);
    }

    private Task<bool> StartViewingPreferenceSaveOnActor(
        MailViewingPreferences requested, long intent, long edit,
        out Task? admittedProducer)
    {
        admittedProducer = null;
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new global::Tapal.App.ViewModels.StatusPresentationAffinityException();
        if (intent != Volatile.Read(ref viewingPreferenceIntentRevision) ||
            edit != Volatile.Read(ref viewingPreferenceEditRevision))
            return Task.FromResult(false);
        var committed = false;
        var start = viewingPreferenceProducers.TryStartLatest(flight =>
            RunViewingPreferenceWriteAsync(flight, intent, edit, requested,
                false, CancellationToken.None, null,
                result => committed = result));
        if (start.Producer is not null)
        {
            admittedProducer = start.Producer;
            if (intent == Volatile.Read(ref viewingPreferenceIntentRevision))
                _ = TryStoreViewingEffectAdmissionHold(false,
                    () => intent == Volatile.Read(ref viewingPreferenceIntentRevision));
            return WaitViewingPreferenceProducerAsync(start.Producer, () =>
                committed && intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
                edit == Volatile.Read(ref viewingPreferenceEditRevision));
        }
        if (intent == Volatile.Read(ref viewingPreferenceIntentRevision))
            _ = TryStoreViewingEffectAdmissionHold(true,
                () => intent == Volatile.Read(ref viewingPreferenceIntentRevision));
        return ReportViewingPreferenceAdmissionForResultAsync(intent, edit);
    }

    private Task ResetOwnedMailViewingPreferencesAsync(CancellationToken cancellationToken)
    {
        var intent = Interlocked.Increment(ref viewingPreferenceIntentRevision);
        var edit = Volatile.Read(ref viewingPreferenceEditRevision);
        if (mailContentActorHandoffUnavailable || disposed ||
            Volatile.Read(ref startupShutdownRequested))
        {
            if (intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
                edit == Volatile.Read(ref viewingPreferenceEditRevision))
                Volatile.Write(ref viewingPreferenceEffectAdmissionHeld, 1);
            return Task.CompletedTask;
        }
        if (statusPresentationActor is { IsCurrentActor: false })
            return QueueViewingPreferenceResetOnActorAsync(cancellationToken, intent, edit);
        return StartViewingPreferenceResetOnActor(cancellationToken, intent, edit, out _);
    }

    private async Task QueueViewingPreferenceResetOnActorAsync(
        CancellationToken cancellationToken, long intent, long edit)
    {
        Task? work = null;
        Task? admittedProducer = null;
        var admitted = await JoinStartedPreferenceProducerAsync(() =>
            PublishMailContentRefreshProjectionAsync(() =>
        {
            if (disposed || mailContentActorHandoffUnavailable ||
                Volatile.Read(ref startupShutdownRequested) ||
                cancellationToken.IsCancellationRequested ||
                intent != Volatile.Read(ref viewingPreferenceIntentRevision) ||
                edit != Volatile.Read(ref viewingPreferenceEditRevision)) return false;
            work = StartViewingPreferenceResetOnActor(cancellationToken, intent, edit,
                out admittedProducer);
            return true;
        }, cancellationToken), () => work ?? admittedProducer).ConfigureAwait(false);
        if (!admitted && intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
            edit == Volatile.Read(ref viewingPreferenceEditRevision))
        {
            Volatile.Write(ref viewingPreferenceEffectAdmissionHeld, 1);
            await ReportViewingPreferenceAdmissionHeldAsync(intent, edit)
                .ConfigureAwait(false);
        }
    }

    private Task StartViewingPreferenceResetOnActor(
        CancellationToken cancellationToken, long intent, long edit,
        out Task? admittedProducer)
    {
        admittedProducer = null;
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new global::Tapal.App.ViewModels.StatusPresentationAffinityException();
        if (intent != Volatile.Read(ref viewingPreferenceIntentRevision) ||
            edit != Volatile.Read(ref viewingPreferenceEditRevision))
            return Task.CompletedTask;
        var appearanceRevision = Interlocked.Increment(
            ref appearancePreferenceEditRevision);
        var densityReset = new ViewingDensityResetContext(
            appearanceRevision, SelectedThemeMode.ToString(),
            hasReducedMotionOverride ? IsReducedMotionEnabled : null,
            IsHighContrastEnabled, shellLocalization.SelectedLanguageTag);
        var start = viewingPreferenceProducers.TryStartLatest(flight =>
            RunViewingPreferenceWriteAsync(flight, intent, edit,
                MailViewingPreferenceService.Defaults(), true,
                cancellationToken, densityReset, _ => { }));
        if (start.Producer is not null)
        {
            admittedProducer = start.Producer;
            if (intent == Volatile.Read(ref viewingPreferenceIntentRevision))
                _ = TryStoreViewingEffectAdmissionHold(false,
                    () => intent == Volatile.Read(ref viewingPreferenceIntentRevision));
            return start.Producer;
        }
        if (intent == Volatile.Read(ref viewingPreferenceIntentRevision))
            _ = TryStoreViewingEffectAdmissionHold(true,
                () => intent == Volatile.Read(ref viewingPreferenceIntentRevision));
        return ReportViewingPreferenceAdmissionHeldAsync(intent, edit);
    }

    // Presentation admission and an actual started producer have independent outcomes.
    // Retain/join the started task even if its enclosing actor turn holds or faults.
    private static async Task<bool> JoinStartedPreferenceProducerAsync(
        Func<Task<bool>> publication, Func<Task?> retainedProducer)
    {
        var admitted = false;
        Exception? firstError = null;
        try { admitted = await publication().ConfigureAwait(false); }
        catch (Exception error) { firstError = error; }
        try
        {
            if (retainedProducer() is { } actual)
                await actual.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (firstError is null) firstError = error;
            else
            {
                try { System.Diagnostics.Debug.WriteLine(
                    $"Preference producer settlement also failed: {error.GetType().Name}"); }
                catch { } // Diagnostics cannot replace the first actual failure.
            }
        }
        if (firstError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
        return admitted;
    }

    private async Task<bool> WaitViewingPreferenceProducerAsync(
        Task producer, Func<bool> committed)
    {
        await producer.ConfigureAwait(false);
        return committed();
    }

    private bool OwnsViewingPreferenceOperation(
        FilesPageProducerCoordinator.Flight flight, long intent, long edit) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        flight.IsCurrent &&
        intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
        edit == Volatile.Read(ref viewingPreferenceEditRevision);

    private async Task RunViewingPreferenceWriteAsync(
        FilesPageProducerCoordinator.Flight flight, long intent, long edit,
        MailViewingPreferences requested, bool reset,
        CancellationToken admissionToken,
        ViewingDensityResetContext? densityReset, Action<bool> complete)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            flight.Token, admissionToken);
        var effectSlotAcquired = false;
        MailViewingPreferences? acknowledged = null;
        Exception? uncertainty = null;
        Exception? densityUncertainty = null;
        bool densityAcknowledged = false;
        try
        {
            await viewingPreferenceEffectSlot.WaitAsync(linked.Token)
                .ConfigureAwait(false);
            effectSlotAcquired = true;
            if (!OwnsViewingPreferenceOperation(flight, intent, edit) ||
                linked.IsCancellationRequested) return;
            try
            {
                // Once the local write is admitted, cancellation cannot turn
                // an unknown after-write state into a false "not saved" claim.
                acknowledged = reset
                    ? await mailViewingPreferenceService.ResetAsync(
                        CancellationToken.None).ConfigureAwait(false)
                    : await mailViewingPreferenceService.SaveAsync(
                        requested.GroupConversations, requested.PreviewLineCount,
                        requested.MarkSelectedMessageRead, requested.ReaderHeaderMode,
                        requested.UseSmartAddresses, requested.EmphasizeUnreadMessages,
                        requested.ShowReaderSummaryPreview, CancellationToken.None)
                        .ConfigureAwait(false);
                Volatile.Write(ref viewingPreferenceLastDurableReceipt,
                    new ViewingPreferenceDurableReceipt(intent, reset, true, null));
                if (reset && densityReset is not null &&
                    densityReset.AppearanceRevision ==
                        Volatile.Read(ref appearancePreferenceEditRevision))
                {
                    try
                    {
                        await appearancePreferenceSaveLock.WaitAsync(
                            CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            if (densityReset.AppearanceRevision ==
                                Volatile.Read(ref appearancePreferenceEditRevision))
                            {
                                _ = await appearancePreferenceService.SaveAsync(
                                    densityReset.ThemeMode,
                                    AppearancePreferenceService.ComfortableDensity,
                                    densityReset.ReducedMotion,
                                    densityReset.HighContrast,
                                    densityReset.UiLanguageTag,
                                    CancellationToken.None).ConfigureAwait(false);
                                densityAcknowledged = true;
                                Volatile.Write(ref viewingDensityLastDurableReceipt,
                                    new ViewingDensityDurableReceipt(intent,
                                        densityReset.AppearanceRevision,
                                        ViewingDensityEffectOutcome.Acknowledged, null));
                            }
                            else
                                Volatile.Write(ref viewingDensityLastDurableReceipt,
                                    new ViewingDensityDurableReceipt(intent,
                                        densityReset.AppearanceRevision,
                                        ViewingDensityEffectOutcome.SkippedForNewerAppearanceIntent,
                                        null));
                        }
                        finally { appearancePreferenceSaveLock.Release(); }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        densityUncertainty = error;
                        Volatile.Write(ref viewingDensityLastDurableReceipt,
                            new ViewingDensityDurableReceipt(intent,
                                densityReset.AppearanceRevision,
                                ViewingDensityEffectOutcome.Uncertain,
                                error.GetType().Name));
                    }
                }
                else if (reset && densityReset is not null)
                    Volatile.Write(ref viewingDensityLastDurableReceipt,
                        new ViewingDensityDurableReceipt(intent,
                            densityReset.AppearanceRevision,
                            ViewingDensityEffectOutcome.SkippedForNewerAppearanceIntent,
                            null));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                uncertainty = error;
                Volatile.Write(ref viewingPreferenceLastDurableReceipt,
                    new ViewingPreferenceDurableReceipt(intent, reset, false,
                        error.GetType().Name));
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // This write never entered the service; a newer intent owns UI.
            return;
        }
        finally
        {
            if (effectSlotAcquired) viewingPreferenceEffectSlot.Release();
        }
        if (uncertainty is not null)
        {
            await ReportViewingPreferenceHoldAsync(flight, intent, edit,
                reset
                    ? "Viewing reset could not be confirmed. Reopen Settings to verify the saved state."
                    : "Viewing settings could not be confirmed. Review the saved settings or choose Reset.",
                uncertainty.GetType().Name).ConfigureAwait(false);
            return;
        }
        if (acknowledged is null ||
            !OwnsViewingPreferenceOperation(flight, intent, edit)) return;
        try
        {
            var committed = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => OwnsViewingPreferenceOperation(flight, intent, edit);
                if (!Owns() || !TryStoreViewingPreferences(acknowledged, Owns)) return false;
                if (!Owns()) return false;
                if (reset && densityAcknowledged && densityReset is not null &&
                    densityReset.AppearanceRevision ==
                        Volatile.Read(ref appearancePreferenceEditRevision))
                {
                    if (!TryStoreSelectedDensity(UiDensity.Comfortable,
                            () => Owns() && densityReset.AppearanceRevision ==
                                Volatile.Read(ref appearancePreferenceEditRevision),
                            persist: false))
                        return false;
                }
                if (!Owns()) return false;
                viewingPreferencesRecovered = false;
                NotifyViewingSettingsSummariesChanged();
                if (!Owns()) return false;
                var headline = reset
                    ? densityUncertainty is not null
                        ? "Viewing settings reset; comfortable density could not be confirmed"
                        : densityAcknowledged
                            ? "Viewing settings reset"
                            : "Viewing settings reset; a newer appearance choice was kept"
                    : $"{MessagePreviewLineLabel}; {ConversationGroupingLabel}; {ReadTimingLabel}; {ReaderHeaderModeLabel}; {SmartAddressLabel}; {UnreadEmphasisLabel}; {ReaderSummaryPreviewLabel}";
                if (!SetStatusText(headline, _ => Owns()) || !Owns()) return false;
                AddAudit("User", reset ? "Viewing reset" : "Viewing changed",
                    reset ? densityUncertainty is null
                        ? "Default viewing behavior restored where still current"
                        : "Viewing reset acknowledged; density uncertain"
                        : headline);
                if (!Owns()) return false;
                if (initialized)
                {
                    bool OwnsReload() => !disposed &&
                        intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
                        edit == Volatile.Read(ref viewingPreferenceEditRevision) &&
                        ReferenceEquals(Volatile.Read(ref viewingPreferencesPresentation),
                            acknowledged);
                    _ = LoadMessagesAsync(BeginMailLoad(OwnsReload));
                }
                return Owns();
            }, linked.Token).ConfigureAwait(false);
            complete(committed);
            if (!committed && OwnsViewingPreferenceOperation(flight, intent, edit))
                await ReportViewingPreferenceHoldAsync(flight, intent, edit,
                    "Viewing settings were saved, but this view could not confirm the updated display. Reopen Settings.",
                    "ProjectionHeld").ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await ReportViewingPreferenceHoldAsync(flight, intent, edit,
                "Viewing settings were saved, but this view could not confirm the updated display. Reopen Settings.",
                error.GetType().Name).ConfigureAwait(false);
        }
    }

    private async Task ReportViewingPreferenceHoldAsync(
        FilesPageProducerCoordinator.Flight flight, long intent, long edit,
        string headline, string errorType)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => OwnsViewingPreferenceOperation(flight, intent, edit);
                if (!Owns()) return false;
                MarkViewingPreferenceProjectionHeld();
                if (!Owns()) return false;
                if (!SetStatusText(headline, _ => Owns())) return false;
                if (Owns()) AddAudit("TAPAL", "Viewing settings held", errorType);
                return Owns();
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception reportFailure) when (reportFailure is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Viewing preference hold report failed: {reportFailure.GetType().Name}");
        }
    }

    private async Task ReportViewingPreferenceAdmissionHeldAsync(long intent, long edit)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => !disposed &&
                    intent == Volatile.Read(ref viewingPreferenceIntentRevision) &&
                    edit == Volatile.Read(ref viewingPreferenceEditRevision);
                if (!Owns() ||
                    !TryStoreViewingEffectAdmissionHold(true, Owns,
                        forceNotification: true)) return false;
                return SetStatusText(
                    "Viewing settings are busy or closing. Retry the current choice.",
                    _ => Owns());
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception reportFailure) when (reportFailure is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Viewing preference admission report held: {reportFailure.GetType().Name}");
        }
    }

    private async Task<bool> ReportViewingPreferenceAdmissionForResultAsync(
        long intent, long edit)
    {
        await ReportViewingPreferenceAdmissionHeldAsync(intent, edit)
            .ConfigureAwait(false);
        return false;
    }
}
