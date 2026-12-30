// SPDX-License-Identifier: Apache-2.0
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Core.Presentation;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalSystemPresentationPreferencesPresenter? systemPresentationPreferences;
    private long systemPreferencesGeneration;
    private bool systemPreferencesHostAttached;
    private long systemPreferencesHostGeneration;
    private int systemPreferencesTimerRefreshQueued;
    private bool systemPreferencesHostActive;
    private SystemPresentationPreferencesSnapshot observedSystemPreferences;
    private Exception? systemPreferencesCloseFailure;
    private bool systemPreferencesClosed;
    private bool systemPreferencesObservationCurrent;

    // One product host observes the current publication; native and saved authority remain here.
    internal event EventHandler? SystemPresentationStateChanged;

    public bool IsCanonicalMotionAllowed => !ResolveCanonicalPresentationEffects().ReduceMotion;
    public bool IsCanonicalSolidSurfaceRequired => ResolveCanonicalPresentationEffects().SolidSurface;

    public HighContrastResolvedPolicy ResolvedHighContrastPolicy => HighContrastPolicyEvaluator.Resolve(
        new HighContrastModeContract(
            BasePolarity: IsDarkTheme ? HighContrastBasePolarity.Dark : HighContrastBasePolarity.Light,
            HighContrastEnabled: IsHighContrastEnabled,
            SystemReducedTransparency: observedSystemPreferences.ReducedTransparency ?? true,
            SystemReducedMotion: observedSystemPreferences.ReducedMotion ?? true,
            RequestSolidSurface: !IsSystemPresentationObservationCurrent(),
            RequestReducedMotion: IsReducedMotionEnabled,
            IsWindowActive: IsSystemPresentationHostActive(),
            IsLoading: !IsSystemPresentationObservationCurrent()));

    public string HighContrastDailyBriefMetricSurfaceDecision =>
        "TapalBrushHighContrastCanvas (Human Q6 neutral canvas + 2px border; shared HighContrastPolicyEvaluator without master fork)";

    private bool IsSystemPresentationObservationCurrent()
    {
        var snapshot = systemPresentationPreferences?.Snapshot;
        return !disposed && !systemPreferencesClosed && systemPreferencesHostAttached &&
            Volatile.Read(ref systemPreferencesObservationCurrent) &&
            snapshot is { IsObservationCurrent: true } && snapshot.Preferences == observedSystemPreferences;
    }

    private bool IsSystemPresentationHostActive()
    {
        var snapshot = systemPresentationPreferences?.Snapshot;
        return !disposed && !systemPreferencesClosed && systemPreferencesHostAttached &&
            systemPreferencesHostActive && snapshot is { IsActive: true } &&
            statusPresentationActor is { IsHeadless: false } && statusPresentationActor.IsCurrentActor;
    }

    private PresentationEffectState ResolveCanonicalPresentationEffects()
    {
        // Shared currentness is descriptive admission, combined with this
        // host's original observation/lifetime. Never poll native preferences.
        var current = IsSystemPresentationObservationCurrent();
        return PresentationEffectPolicy.Resolve(new(
            IsLoading: !current,
            RequestReducedMotion: IsReducedMotionEnabled,
            RequestSolidSurface: !current,
            SystemReducedMotion: observedSystemPreferences.ReducedMotion ?? true,
            SystemReducedTransparency: observedSystemPreferences.ReducedTransparency ?? true,
            HighContrast: IsHighContrastEnabled,
            IsActive: IsSystemPresentationHostActive()));
    }

    private void NotifySystemPresentationStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Volatile.Write(ref systemPreferencesObservationCurrent, false);
            if (systemPresentationPreferences is { } current)
                QueueSystemPreferencesRefresh(current, Volatile.Read(ref systemPreferencesGeneration), null);
            return;
        }
        // Attempt the finite captured host roster before ordinary binding notification can throw.
        var cleanup = new PresentationCleanup();
        if (SystemPresentationStateChanged is { } changed)
            foreach (EventHandler callback in changed.GetInvocationList())
                cleanup.Attempt(() => callback(this, EventArgs.Empty));
        cleanup.Attempt(() => OnPropertyChanged(nameof(IsCanonicalMotionAllowed)));
        cleanup.Attempt(() => OnPropertyChanged(nameof(IsCanonicalSolidSurfaceRequired)));
        cleanup.Attempt(() => OnPropertyChanged(nameof(ResolvedHighContrastPolicy)));
        cleanup.ThrowIfFailed();
    }

    // Unknown remains nullable. Existing saved contrast policy is deliberately unchanged.
    public SystemPresentationPreferencesSnapshot ObservedSystemPresentationPreferences => observedSystemPreferences;

    private bool ResolveSystemReducedMotion() =>
        platformServices is IPlatformPresentationPreferences { PresentationPreferencesSource: { } source }
            ? source.Snapshot.ReducedMotion ?? true : platformServices.PrefersReducedMotion;

    private void InitializeSystemPresentationPreferences()
    {
        if (disposed || systemPreferencesClosed || systemPresentationPreferences is not null ||
            statusPresentationActor is not { IsHeadless: false } || !statusPresentationActor.IsCurrentActor ||
            !Dispatcher.UIThread.CheckAccess() ||
            platformServices is not IPlatformPresentationPreferences preferences ||
            preferences.PresentationPreferencesSource is not { } source) return;
        var presenter = new TapalSystemPresentationPreferencesPresenter(platformServices, preferences, source);
        systemPresentationPreferences = presenter; // Retained before subscription/native refresh callbacks.
        var generation = ++systemPreferencesGeneration;
        presenter.Changed += OnSystemPresentationPreferencesChanged;
        platformServices.ReducedMotionPreferenceChanged -= OnPlatformReducedMotionPreferenceChanged;
        presenter.Start(active => QueueSystemPreferencesRefresh(presenter, generation, active));
    }

    private void QueueSystemPreferencesRefresh(TapalSystemPresentationPreferencesPresenter presenter,
        long generation, bool? active)
    {
        var hostGeneration = Volatile.Read(ref systemPreferencesHostGeneration);
        void Apply()
        {
            if (!OwnsSystemPreferences(presenter, generation) || !systemPreferencesHostAttached ||
                hostGeneration != systemPreferencesHostGeneration) return;
            if (active is { } next) systemPreferencesHostActive = next;
            if (active is null &&
                systemPreferencesObservationCurrent &&
                systemPreferencesHostActive &&
                presenter.Snapshot is { IsObservationCurrent: true, IsActive: true } &&
                platformServices is IPlatformPresentationPreferences { PresentationPreferencesSource: { } source })
            {
                try
                {
                    source.Refresh();
                    return;
                }
                catch
                {
                    // Fall through to conservative fail-closed refresh on source failure.
                }
            }
            RefreshSystemPreferences(presenter);
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else if (active is not null) Dispatcher.UIThread.Post(Apply);
        else
        {
            // The five-second desktop poll retains at most one pending UI refresh.
            if (!OwnsSystemPreferences(presenter, generation) ||
                Interlocked.Exchange(ref systemPreferencesTimerRefreshQueued, 1) != 0) return;
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref systemPreferencesTimerRefreshQueued, 0);
                    Apply();
                });
            }
            catch
            {
                Interlocked.Exchange(ref systemPreferencesTimerRefreshQueued, 0);
                throw;
            }
        }
    }

    public void SetSystemPresentationPreferencesHostState(bool attached, bool active)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("Native preference host state requires the UI thread.");
        if (disposed || systemPreferencesClosed) return;
        systemPreferencesHostGeneration++;
        systemPreferencesHostAttached = attached;
        systemPreferencesHostActive = attached && active;
        InitializeSystemPresentationPreferences();
        if (systemPresentationPreferences is { } presenter) RefreshSystemPreferences(presenter);
    }

    private void RefreshSystemPreferences(TapalSystemPresentationPreferencesPresenter presenter)
    {
        var generation = systemPreferencesGeneration;
        var hostGeneration = systemPreferencesHostGeneration;
        if (!OwnsSystemPreferences(presenter, generation)) return;
        // IsActive is cached even before Initialize. It never establishes a fresh observation.
        systemPreferencesObservationCurrent = false;
        try
        {
            NotifySystemPresentationStateChanged();
            if (!OwnsSystemPreferences(presenter, generation) ||
                hostGeneration != systemPreferencesHostGeneration) return;
            presenter.SetActive(systemPreferencesHostAttached && systemPreferencesHostActive);
        }
        catch (Exception error)
        {
            systemPreferencesObservationCurrent = false;
            var completion = new PresentationCleanup(error);
            completion.Attempt(NotifySystemPresentationStateChanged);
            try { completion.ThrowIfFailed(); }
            catch (Exception failure) { AppStartupTrace.WriteException("Native preference refresh failed", failure); }
        }
    }

    private bool OwnsSystemPreferences(TapalSystemPresentationPreferencesPresenter presenter, long generation) =>
        !Volatile.Read(ref disposed) && !Volatile.Read(ref systemPreferencesClosed) &&
        generation == Volatile.Read(ref systemPreferencesGeneration) &&
        ReferenceEquals(Volatile.Read(ref systemPresentationPreferences), presenter);

    private void OnSystemPresentationPreferencesChanged(object? sender, EventArgs args)
    {
        if (sender is not TapalSystemPresentationPreferencesPresenter presenter ||
            !OwnsSystemPreferences(presenter, systemPreferencesGeneration)) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            // Native sources own callback threading. Do not mutate visual resources from that callback.
            Volatile.Write(ref systemPreferencesObservationCurrent, false);
            QueueSystemPreferencesRefresh(presenter, Volatile.Read(ref systemPreferencesGeneration), null);
            return;
        }
        var snapshot = presenter.Snapshot;
        var generation = systemPreferencesGeneration;
        var hostGeneration = systemPreferencesHostGeneration;
        systemPreferencesObservationCurrent = false;
        NotifySystemPresentationStateChanged();
        if (!OwnsSystemPreferences(presenter, generation) ||
            hostGeneration != systemPreferencesHostGeneration ||
            !ReferenceEquals(presenter.Snapshot, snapshot) || !snapshot.IsObservationCurrent) return;
        if (observedSystemPreferences != snapshot.Preferences)
        {
            observedSystemPreferences = snapshot.Preferences;
            OnPropertyChanged(nameof(ObservedSystemPresentationPreferences));
        }
        if (!OwnsSystemPreferences(presenter, generation) ||
            hostGeneration != systemPreferencesHostGeneration ||
            !ReferenceEquals(presenter.Snapshot, snapshot) ||
            !systemPreferencesHostAttached || !snapshot.IsActive) return;
        ApplyPlatformReducedMotionPreference(snapshot.Preferences.ReducedMotion ?? true);
        if (!OwnsSystemPreferences(presenter, generation) ||
            hostGeneration != systemPreferencesHostGeneration ||
            !ReferenceEquals(presenter.Snapshot, snapshot) ||
            !systemPreferencesHostAttached || !systemPreferencesHostActive || !snapshot.IsActive) return;
        systemPreferencesObservationCurrent = snapshot.IsObservationCurrent &&
            snapshot.Preferences.ReducedMotion is not null;
        try { NotifySystemPresentationStateChanged(); }
        catch (Exception error)
        {
            systemPreferencesObservationCurrent = false;
            var completion = new PresentationCleanup(error);
            completion.Attempt(NotifySystemPresentationStateChanged);
            completion.ThrowIfFailed();
        }
    }

    private void CloseSystemPresentationPreferences()
    {
        if (!systemPreferencesClosed)
        {
            systemPreferencesClosed = true;
            systemPreferencesHostAttached = false;
            systemPreferencesHostActive = false;
            systemPreferencesGeneration++;
            systemPreferencesHostGeneration++;
            systemPreferencesObservationCurrent = false;
            var cleanup = new PresentationCleanup();
            cleanup.Attempt(NotifySystemPresentationStateChanged);
            if (systemPresentationPreferences is { } presenter)
            {
                cleanup.Attempt(() => presenter.Changed -= OnSystemPresentationPreferencesChanged);
                cleanup.Attempt(presenter.Dispose);
            }
            SystemPresentationStateChanged = null;
            try { cleanup.ThrowIfFailed(); }
            catch (Exception error) { systemPreferencesCloseFailure = error; }
        }
        if (systemPreferencesCloseFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(systemPreferencesCloseFailure).Throw();
    }
}
