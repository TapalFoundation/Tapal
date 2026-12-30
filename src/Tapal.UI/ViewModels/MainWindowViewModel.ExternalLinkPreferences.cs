// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ExternalLinkPreferenceDocument externalLinkPreferences = ExternalLinkPreferenceService.Defaults();

    [ObservableProperty]
    private bool isExternalLinkPreferenceHeld;

    [ObservableProperty]
    private string externalLinkPreferenceStatus =
        "External links use the operating-system default browser and stay in the reviewed message after opening. Stored locally on this device only.";

    public ExternalLinkBrowserChoice ExternalLinkBrowserChoice => externalLinkPreferences.BrowserChoice;

    public ExternalLinkPostActionNavigation ExternalLinkPostActionNavigation => externalLinkPreferences.PostActionNavigation;

    public bool IsExternalBrowserSystemDefault =>
        externalLinkPreferences.BrowserChoice == ExternalLinkBrowserChoice.SystemDefault;

    public bool IsExternalBrowserPlatformPrimary =>
        externalLinkPreferences.BrowserChoice == ExternalLinkBrowserChoice.SafariOrPlatformPrimary;

    public bool IsExternalBrowserChrome =>
        externalLinkPreferences.BrowserChoice == ExternalLinkBrowserChoice.ChromeOrChromium;

    public bool IsExternalBrowserFirefox =>
        externalLinkPreferences.BrowserChoice == ExternalLinkBrowserChoice.Firefox;

    public bool IsExternalPostActionStayInMessage =>
        externalLinkPreferences.PostActionNavigation == ExternalLinkPostActionNavigation.StayInMessage;

    public bool IsExternalPostActionReturnToList =>
        externalLinkPreferences.PostActionNavigation == ExternalLinkPostActionNavigation.ReturnToList;

    public bool IsExternalPostActionArchiveAndReturn =>
        externalLinkPreferences.PostActionNavigation == ExternalLinkPostActionNavigation.ArchiveAndReturn;

    public ExternalLinkBrowserDispatchPlan CurrentExternalLinkDispatchPlan =>
        externalLinkPreferenceService.ResolveDispatchPlan(externalLinkPreferences);

    public string ExternalLinkBrowserDisclosure => CurrentExternalLinkDispatchPlan.Disclosure;

    internal Task LoadExternalLinkPreferencesAsync(CancellationToken cancellationToken) =>
        LoadExternalLinkPreferencesCoreAsync(cancellationToken);

    private async Task LoadExternalLinkPreferencesCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (loaded, held) = await externalLinkPreferenceService.LoadWithStatusAsync(cancellationToken);
            if (disposed) return;
            externalLinkPreferences = loaded;
            IsExternalLinkPreferenceHeld = held;
            RefreshExternalLinkPreferencePresentation(
                held
                    ? "Saved external-link preferences could not be verified; defaults are shown without overwriting the local file."
                    : BuildExternalLinkStatusText(loaded));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"External link preference load held: {error.GetType().Name}");
            if (!disposed)
            {
                IsExternalLinkPreferenceHeld = true;
                RefreshExternalLinkPreferencePresentation(
                    "External-link preferences could not be loaded; defaults are shown on this device.");
            }
        }
    }

    internal Task SetExternalLinkPreferencesAsync(
        ExternalLinkBrowserChoice browserChoice,
        ExternalLinkPostActionNavigation postActionNavigation,
        CancellationToken cancellationToken = default) =>
        ApplyExternalLinkPreferencesCoreAsync(
            new ExternalLinkPreferenceDocument(
                ExternalLinkPreferenceService.CurrentSchemaVersion,
                browserChoice,
                postActionNavigation),
            cancellationToken);

    [RelayCommand]
    private Task ChooseSystemDefaultExternalBrowserAsync() =>
        SetExternalLinkPreferencesAsync(ExternalLinkBrowserChoice.SystemDefault, externalLinkPreferences.PostActionNavigation);

    [RelayCommand]
    private Task ChoosePlatformPrimaryExternalBrowserAsync() =>
        SetExternalLinkPreferencesAsync(ExternalLinkBrowserChoice.SafariOrPlatformPrimary, externalLinkPreferences.PostActionNavigation);

    [RelayCommand]
    private Task ChooseChromeExternalBrowserAsync() =>
        SetExternalLinkPreferencesAsync(ExternalLinkBrowserChoice.ChromeOrChromium, externalLinkPreferences.PostActionNavigation);

    [RelayCommand]
    private Task ChooseFirefoxExternalBrowserAsync() =>
        SetExternalLinkPreferencesAsync(ExternalLinkBrowserChoice.Firefox, externalLinkPreferences.PostActionNavigation);

    [RelayCommand]
    private Task ChooseStayInMessageAfterLinkAsync() =>
        SetExternalLinkPreferencesAsync(externalLinkPreferences.BrowserChoice, ExternalLinkPostActionNavigation.StayInMessage);

    [RelayCommand]
    private Task ChooseReturnToListAfterLinkAsync() =>
        SetExternalLinkPreferencesAsync(externalLinkPreferences.BrowserChoice, ExternalLinkPostActionNavigation.ReturnToList);

    [RelayCommand]
    private Task ChooseArchiveAndReturnAfterLinkAsync() =>
        SetExternalLinkPreferencesAsync(externalLinkPreferences.BrowserChoice, ExternalLinkPostActionNavigation.ArchiveAndReturn);

    [RelayCommand]
    private async Task ResetExternalLinkPreferencesAsync()
    {
        try
        {
            var reset = await externalLinkPreferenceService.ResetAsync(CancellationToken.None);
            if (disposed) return;
            externalLinkPreferences = reset;
            IsExternalLinkPreferenceHeld = false;
            RefreshExternalLinkPreferencePresentation(BuildExternalLinkStatusText(reset));
            StatusText = "External link preferences reset on this device";
            AddAudit("User", "External link preferences reset", "Device-local external link choices restored");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"External link preference reset held: {error.GetType().Name}");
            if (!disposed)
            {
                IsExternalLinkPreferenceHeld = true;
                ExternalLinkPreferenceStatus = "External-link preferences could not be reset cleanly. Existing file was left unchanged.";
            }
        }
    }

    private async Task ApplyExternalLinkPreferencesCoreAsync(
        ExternalLinkPreferenceDocument candidate,
        CancellationToken cancellationToken)
    {
        try
        {
            var saved = await externalLinkPreferenceService.ApplyAsync(candidate, cancellationToken);
            if (disposed) return;
            externalLinkPreferences = saved;
            IsExternalLinkPreferenceHeld = false;
            var plan = externalLinkPreferenceService.ResolveDispatchPlan(saved);
            RefreshExternalLinkPreferencePresentation(BuildExternalLinkStatusText(saved));
            StatusText = plan.FellBackToSystemDefault
                ? "Browser choice saved with system-default fallback on this platform"
                : "External link preference saved on this device";
            AddAudit("User", "External link preference saved", "Device-local setting; never synced");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"External link preference save held: {error.GetType().Name}");
            if (!disposed)
            {
                IsExternalLinkPreferenceHeld = true;
                ExternalLinkPreferenceStatus = "Could not save device-local external-link preference. Review Privacy settings before retrying.";
            }
        }
    }

    private string BuildExternalLinkStatusText(ExternalLinkPreferenceDocument document)
    {
        var plan = externalLinkPreferenceService.ResolveDispatchPlan(document);
        var post = ExternalLinkPreferenceService.FormatPostActionNavigation(document.PostActionNavigation);
        return $"{plan.Disclosure} After opening: {post}. Device-local only (never synced).";
    }

    private void RefreshExternalLinkPreferencePresentation(string status)
    {
        ExternalLinkPreferenceStatus = status;
        OnPropertyChanged(nameof(ExternalLinkBrowserChoice));
        OnPropertyChanged(nameof(ExternalLinkPostActionNavigation));
        OnPropertyChanged(nameof(IsExternalBrowserSystemDefault));
        OnPropertyChanged(nameof(IsExternalBrowserPlatformPrimary));
        OnPropertyChanged(nameof(IsExternalBrowserChrome));
        OnPropertyChanged(nameof(IsExternalBrowserFirefox));
        OnPropertyChanged(nameof(IsExternalPostActionStayInMessage));
        OnPropertyChanged(nameof(IsExternalPostActionReturnToList));
        OnPropertyChanged(nameof(IsExternalPostActionArchiveAndReturn));
        OnPropertyChanged(nameof(CurrentExternalLinkDispatchPlan));
        OnPropertyChanged(nameof(ExternalLinkBrowserDisclosure));
    }

    private async Task ApplyExternalLinkPostActionAfterOpenAsync(BrowserLinkOpenAdmission admission)
    {
        var postAction = externalLinkPreferences.PostActionNavigation;
        if (postAction == ExternalLinkPostActionNavigation.StayInMessage || disposed) return;
        var expectedMessageId = admission.ReaderAdmission.RowMessageId;
        if (string.IsNullOrWhiteSpace(expectedMessageId)) return;

        if (postAction == ExternalLinkPostActionNavigation.ArchiveAndReturn)
        {
            Task? archiveTask = null;
            var started = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed || !OwnsBrowserLinkOpenAdmission(admission) ||
                    !string.Equals(SelectedMessage?.Id, expectedMessageId, StringComparison.Ordinal))
                    return false;
                archiveTask = ArchiveAsync();
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            if (started && archiveTask is not null)
            {
                await archiveTask.ConfigureAwait(false);
            }
        }

        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (disposed || !string.Equals(SelectedMessage?.Id, expectedMessageId, StringComparison.Ordinal))
                return false;
            if (postAction == ExternalLinkPostActionNavigation.ReturnToList &&
                !OwnsBrowserLinkOpenAdmission(admission))
                return false;
            SelectedMessage = null;
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }
}
