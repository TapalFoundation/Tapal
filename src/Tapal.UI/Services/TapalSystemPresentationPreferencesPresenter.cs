// SPDX-License-Identifier: Apache-2.0
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Presentation;
using Tapal.Platform;

namespace Tapal.App.Services;

// The platform retains source ownership. All cache/publication/source lifetime behavior is canonical.
internal sealed class TapalSystemPresentationPreferencesPresenter :
    SystemPresentationPreferencesPresenter<SystemPresentationPreferencesSnapshot>
{
    private readonly IPlatformServices platform;
    private readonly IPlatformPresentationPreferences preferences;
    private Action<bool?>? requestRefresh;
    private readonly PresentationSubscriptions hostSubscriptions = new();

    internal TapalSystemPresentationPreferencesPresenter(IPlatformServices platform,
        IPlatformPresentationPreferences preferences, ISystemPresentationPreferencesSource source)
        : base(source, default, ownsSource: false)
    { this.platform = platform; this.preferences = preferences; }

    protected override bool DeduplicateUnchangedSourceNotifications => true;

    internal void Start(Action<bool?> requestRefresh)
    {
        this.requestRefresh = requestRefresh;
        SetActive(false); // Cache activity only: Initialize has not yet admitted native refresh.
        try
        {
            hostSubscriptions.Begin();
            if (!hostSubscriptions.TryAdd(
                () => preferences.PresentationPreferencesRefreshRequested += OnRefreshRequested,
                () => preferences.PresentationPreferencesRefreshRequested -= OnRefreshRequested)) return;
            if (!hostSubscriptions.TryAdd(() => platform.SystemSuspending += OnSuspending,
                () => platform.SystemSuspending -= OnSuspending)) return;
            if (!hostSubscriptions.TryAdd(() => platform.SystemResumed += OnResumed,
                () => platform.SystemResumed -= OnResumed)) return;
            Initialize();
        }
        catch (Exception error) { FailInitialization(error); }
    }

    protected override SystemPresentationPreferencesSnapshot ProjectPresentation(
        SystemPresentationPreferencesSnapshot system, bool onUi) => system;

    private void OnRefreshRequested(object? sender, EventArgs args) => requestRefresh?.Invoke(null);
    private void OnSuspending(object? sender, EventArgs args) => requestRefresh?.Invoke(false);
    private void OnResumed(object? sender, SystemResumedEventArgs args) => requestRefresh?.Invoke(true);

    protected override void ReleaseNativeSubscriptions()
    {
        requestRefresh = null;
        var cleanup = new PresentationCleanup();
        hostSubscriptions.Clear(cleanup);
        cleanup.ThrowIfFailed();
    }
}
