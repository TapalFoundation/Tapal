// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Innvt.Framework.Avalonia.Presentation;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

public partial class MainWindow
{
    private MainWindowViewModel? systemPreferencesViewModel;
    private long systemPreferencesViewRevision;
    private bool systemPreferencesViewAttached;
    private SystemPreferencesRegistration? systemPreferencesRegistration;
    private SystemPreferencesRegistration? heldSystemPreferencesRegistration;
    private TopLevel? systemPreferencesPresentationTopLevel;
    private Window? lastPublishedChromeWindow;
    private global::Avalonia.Styling.ThemeVariant? lastPublishedThemeVariant;
    private bool? lastPublishedChromeIsSolid;
    private long systemPreferencesPaintRevision;
    private Exception? systemPreferencesPresentationFailure;

    private void AttachSystemPresentationPreferencesHost()
    {
        systemPreferencesViewAttached = true;
        RefreshSystemPresentationPreferencesHost();
    }

    private void RefreshSystemPresentationPreferencesHost()
    {
        var revision = ++systemPreferencesViewRevision;
        var current = isAttached && systemPreferencesViewAttached ? DataContext as MainWindowViewModel : null;
        if (!ReferenceEquals(systemPreferencesViewModel, current))
        {
            var old = systemPreferencesViewModel;
            var oldRegistration = systemPreferencesRegistration;
            systemPreferencesViewModel = null;
            systemPreferencesRegistration = null;
            var cleanup = new PresentationCleanup();
            RevokeSystemPresentationMotion(cleanup, revision);
            if (oldRegistration is not null) ClearSystemPreferencesRegistration(oldRegistration, cleanup);
            cleanup.Attempt(() => old?.SetSystemPresentationPreferencesHostState(false, false));
            cleanup.ThrowIfFailed();
            if (revision != systemPreferencesViewRevision ||
                (current is not null && (!isAttached || !systemPreferencesViewAttached ||
                    !ReferenceEquals(DataContext, current)))) return;
            if (heldSystemPreferencesRegistration is not null || systemPreferencesPresentationFailure is not null)
                return; // Retain closed custody; ordinary refresh does not retry failed removers.
            systemPreferencesViewModel = current;
            if (current is not null)
            {
                var registration = new SystemPreferencesRegistration(current);
                registration.Handler = (_, _) => PublishSystemPresentationState(registration);
                systemPreferencesRegistration = registration; // Retain before the external event accessor.
                try
                {
                    registration.Subscriptions.Begin();
                    if (!registration.Subscriptions.TryAdd(
                        () => current.SystemPresentationStateChanged += registration.Handler,
                        () => current.SystemPresentationStateChanged -= registration.Handler) ||
                        !IsCurrentSystemPreferencesRegistration(registration)) return;
                }
                catch (Exception error)
                {
                    if (ReferenceEquals(systemPreferencesRegistration, registration))
                    {
                        systemPreferencesRegistration = null;
                        systemPreferencesViewModel = null;
                    }
                    var failed = new PresentationCleanup(error);
                    ClearSystemPreferencesRegistration(registration, failed);
                    failed.ThrowIfFailed();
                }
            }
        }
        if (revision != systemPreferencesViewRevision || !ReferenceEquals(DataContext, current)) return;
        current?.SetSystemPresentationPreferencesHostState(isAttached && systemPreferencesViewAttached,
            IsEffectivelyVisible && (undoSendHostWindow?.IsActive ?? true));
        if (revision == systemPreferencesViewRevision && systemPreferencesRegistration is { } activeRegistration &&
            IsCurrentSystemPreferencesRegistration(activeRegistration) && TopLevel.GetTopLevel(this) is not null)
        {
            PublishSystemPresentationState(activeRegistration);
        }
    }

    private void ClearSystemPreferencesRegistration(SystemPreferencesRegistration registration,
        PresentationCleanup cleanup)
    {
        registration.Subscriptions.Clear(cleanup);
        if (registration.Subscriptions.IsCleanupHeld) heldSystemPreferencesRegistration = registration;
    }

    private bool IsCurrentSystemPreferencesRegistration(SystemPreferencesRegistration registration) =>
        ReferenceEquals(systemPreferencesRegistration, registration) &&
        ReferenceEquals(systemPreferencesViewModel, registration.ViewModel) &&
        ReferenceEquals(DataContext, registration.ViewModel) && isAttached && systemPreferencesViewAttached;

    private void RevokeSystemPresentationMotion(PresentationCleanup cleanup, long revision)
    {
        systemPreferencesPaintRevision++;
        lastPublishedChromeWindow = null;
        lastPublishedThemeVariant = null;
        lastPublishedChromeIsSolid = null;
        var topLevel = systemPreferencesPresentationTopLevel;
        // The positive class is never restored on release. All other host classes remain untouched.
        cleanup.Attempt(() =>
        {
            if (revision == systemPreferencesViewRevision)
                topLevel?.Classes.Set("innvt-motion-enabled", false);
        });
        cleanup.Attempt(() =>
        {
            if (revision == systemPreferencesViewRevision) topLevel?.Classes.Set("reduce-motion", true);
        });
        cleanup.Attempt(() =>
        {
            if (revision == systemPreferencesViewRevision) Classes.Set("reduce-motion", true);
        });
    }

    private void SetResourceIfChanged(string alias, object value)
    {
        if (Resources.TryGetValue(alias, out var existing) && Equals(existing, value))
            return;
        Resources[alias] = value;
    }

    private void PublishSystemPresentationState(SystemPreferencesRegistration registration)
    {
        if (!IsCurrentSystemPreferencesRegistration(registration)) return;
        var paintRevision = ++systemPreferencesPaintRevision;
        var topLevel = TopLevel.GetTopLevel(this);
        bool Current() => IsCurrentSystemPreferencesRegistration(registration) &&
            paintRevision == systemPreferencesPaintRevision && ReferenceEquals(TopLevel.GetTopLevel(this), topLevel);
        var cleanup = new PresentationCleanup();
        var oldTopLevel = systemPreferencesPresentationTopLevel;
        if (oldTopLevel is not null && !ReferenceEquals(oldTopLevel, topLevel))
        {
            cleanup.Attempt(() =>
            {
                if (Current() && oldTopLevel.Classes.Contains("innvt-motion-enabled"))
                    oldTopLevel.Classes.Set("innvt-motion-enabled", false);
            });
            if (!Current()) { cleanup.ThrowIfFailed(); return; }
        }
        systemPreferencesPresentationTopLevel = topLevel;
        var viewModel = registration.ViewModel;
        var highContrast = viewModel.IsHighContrastEnabled;
        var dark = viewModel.IsDarkSurfaceTheme;
        // Brush instances map to Constitution v2 Liquid Glass + Tapal Rust/Coral tokens cleanly without a second theme provider.
        string Key(string light, string darkKey, string contrastKey) =>
            highContrast ? "TapalBrush" + contrastKey : dark ? darkKey : light;
        (string Alias, string Source)[] brushes =
        [
            ("InnvtCanvasBrush", Key("TapalBrushLiquidLightCanvas", "TapalBrushLiquidDarkCanvas", "HighContrastCanvas")),
            ("InnvtSurfaceBrush", Key("TapalBrushLiquidLightSurface", "TapalBrushLiquidDarkSurface", "HighContrastSurface")),
            ("InnvtRaisedSurfaceBrush", Key("TapalBrushLiquidLightSurface", "TapalBrushLiquidDarkRaised", "HighContrastSurface")),
            ("InnvtFieldBrush", Key("TapalBrushLiquidLightSurface", "TapalBrushLiquidDarkSubtle", "HighContrastSurface")),
            ("InnvtFieldBorderBrush", Key("TapalBrushLiquidLightFieldBorder", "TapalBrushLiquidDarkFieldBorder", "HighContrastBorder")),
            ("InnvtBorderBrush", Key("TapalBrushLiquidLightHairline", "TapalBrushLiquidDarkHairline", "HighContrastBorder")),
            ("InnvtTextBrush", Key("TapalBrushLiquidLightText", "TapalBrushLiquidDarkText", "HighContrastText")),
            ("InnvtSecondaryTextBrush", Key("TapalBrushLiquidLightSecondary", "TapalBrushLiquidDarkSecondary", "HighContrastMuted")),
            ("InnvtMutedTextBrush", Key("TapalBrushLiquidLightMuted", "TapalBrushLiquidDarkMuted", "HighContrastMuted")),
            ("InnvtHoverBrush", Key("TapalBrushLiquidRustSubtle", "TapalBrushLiquidCoralSubtle", "HighContrastSelected")),
            ("InnvtFocusBrush", Key("TapalBrushLiquidCoral", "TapalBrushLiquidBlush", "HighContrastFocus")),
            ("InnvtAccentBrush", Key("TapalBrushLiquidRust", "TapalBrushLiquidCoral", "HighContrastFocus")),
            ("InnvtAccentSoftBrush", Key("TapalBrushLiquidRustSubtle", "TapalBrushLiquidCoralSubtle", "HighContrastSelected")),
            ("InnvtAccentBorderBrush", Key("TapalBrushLiquidRustBorder", "TapalBrushLiquidCoralBorder", "HighContrastBorder")),
            ("InnvtOnAccentBrush", "TapalBrushLiquidOnAccent"),
            ("TapalBrushLiquidTextSecondary", Key("TapalBrushLiquidLightSecondary", "TapalBrushLiquidDarkSecondary", "HighContrastText")),
            ("TapalBrushLiquidAccent", Key("TapalBrushLiquidRust", "TapalBrushLiquidCoral", "HighContrastFocus")),
            ("InnvtDisabledBrush", Key("TapalBrushDisabledText", "TapalBrushDarkMuted", "HighContrastMuted")),
            ("InnvtErrorBrush", Key("TapalBrushDanger", "TapalBrushDarkStateDanger", "HighContrastText")),
            ("InnvtSolidGlassBrush", Key("TapalBrushLiquidLightSurface", "TapalBrushLiquidDarkRaised", "HighContrastSurface")),
            ("InnvtGlassBrush", viewModel.IsCanonicalSolidSurfaceRequired
                ? "InnvtSolidGlassBrush" : Key("TapalBrushLiquidLightGlass", "TapalBrushLiquidDarkGlass", "HighContrastSurface"))
        ];
        foreach (var (alias, source) in brushes)
            cleanup.Attempt(() =>
            {
                if (!Current()) return;
                if (!this.TryFindResource(source, out var value) || value is not IBrush)
                    throw new InvalidOperationException($"Missing product brush {source}.");
                if (Current()) SetResourceIfChanged(alias, value);
            });
        if (topLevel is Window hostWindow)
        {
            cleanup.Attempt(() =>
            {
                if (!Current()) return;
                var targetTheme = highContrast
                    ? global::Avalonia.Styling.ThemeVariant.Light
                    : dark ? global::Avalonia.Styling.ThemeVariant.Dark : global::Avalonia.Styling.ThemeVariant.Light;
                var targetIsSolid = viewModel.IsCanonicalSolidSurfaceRequired;
                if (!ReferenceEquals(lastPublishedChromeWindow, hostWindow) ||
                    lastPublishedThemeVariant != targetTheme ||
                    !Equals(hostWindow.RequestedThemeVariant, targetTheme))
                {
                    hostWindow.RequestedThemeVariant = targetTheme;
                    lastPublishedThemeVariant = targetTheme;
                }
                if (!ReferenceEquals(lastPublishedChromeWindow, hostWindow))
                {
                    global::Innvt.Framework.Avalonia.Presentation.InnvtWindowChrome.SetEnableUnifiedChrome(
                        hostWindow,
                        true);
                }
                if (!ReferenceEquals(lastPublishedChromeWindow, hostWindow) ||
                    lastPublishedChromeIsSolid != targetIsSolid)
                {
                    global::Innvt.Framework.Avalonia.Presentation.InnvtWindowChrome.ApplyForMaterial(
                        hostWindow,
                        isSolid: targetIsSolid);
                    lastPublishedChromeIsSolid = targetIsSolid;
                }
                lastPublishedChromeWindow = hostWindow;
            });
        }
        else
        {
            lastPublishedChromeWindow = null;
            lastPublishedThemeVariant = null;
            lastPublishedChromeIsSolid = null;
        }
        // Preserve actual scalar types. Width does not replace MinWidth; the existing44/34 class minima stay.
        (string Alias, string Source)[] numbers =
        [
            ("InnvtFontCaption", "TapalTypeCaption"), ("InnvtFontBody", "TapalTypeBody"),
            ("InnvtFontSection", "TapalTypeTitle"), ("InnvtFontHeading", "TapalTypeHero"),
            ("InnvtFontDisplay", "TapalTypeDisplay"), ("InnvtGapSmall", "TapalSpaceSm"),
            ("InnvtGapMedium", "TapalSpaceLg"), ("InnvtGapLarge", "TapalSpaceXl"),
            ("InnvtMinTouchSize", "TapalControlHeightDefault")
        ];
        foreach (var (alias, source) in numbers)
            cleanup.Attempt(() =>
            {
                if (!Current()) return;
                if (!this.TryFindResource(source, out var value) || value is not double number ||
                    !double.IsFinite(number) || number <= 0)
                    throw new InvalidOperationException($"Missing positive product metric {source}.");
                if (Current()) SetResourceIfChanged(alias, number);
            });
        cleanup.Attempt(() => { if (Current()) SetResourceIfChanged("InnvtCornerSmall", new CornerRadius(6)); });
        cleanup.Attempt(() => { if (Current()) SetResourceIfChanged("InnvtCornerMedium", new CornerRadius(ProductNumber("TapalRadiusMedium"))); });
        cleanup.Attempt(() => { if (Current()) SetResourceIfChanged("InnvtCornerLarge", new CornerRadius(ProductNumber("TapalRadiusLarge"))); });
        cleanup.Attempt(() => { if (Current()) SetResourceIfChanged("InnvtPaddingSmall", new Thickness(ProductNumber("TapalSpaceSm"))); });
        cleanup.Attempt(() => { if (Current()) SetResourceIfChanged("InnvtPaddingMedium", new Thickness(ProductNumber("TapalSpaceLg"))); });
        cleanup.Attempt(() => { if (Current()) SetResourceIfChanged("InnvtPaddingLarge", new Thickness(ProductNumber("TapalSpaceXl"))); });
        cleanup.Attempt(() =>
        {
            if (Current() && Classes.Contains("high-contrast") != highContrast)
                Classes.Set("high-contrast", highContrast);
        });
        cleanup.Attempt(() =>
        {
            if (Current() && topLevel is not null && topLevel.Classes.Contains("high-contrast") != highContrast)
                topLevel.Classes.Set("high-contrast", highContrast);
        });
        var motion = cleanup.FailureCount == 0 && systemPreferencesPresentationFailure is null &&
            Current() && topLevel is not null && viewModel.IsCanonicalMotionAllowed;
        cleanup.Attempt(() =>
        {
            if (Current() && Classes.Contains("reduce-motion") != !motion)
                Classes.Set("reduce-motion", !motion);
        });
        cleanup.Attempt(() =>
        {
            if (Current() && topLevel is not null && topLevel.Classes.Contains("reduce-motion") != !motion)
                topLevel.Classes.Set("reduce-motion", !motion);
        });
        if (cleanup.FailureCount == 0)
            cleanup.Attempt(() =>
            {
                if (Current() && topLevel is not null && topLevel.Classes.Contains("innvt-motion-enabled") != motion)
                    topLevel.Classes.Set("innvt-motion-enabled", motion);
            });
        try { cleanup.ThrowIfFailed(); }
        catch (Exception error)
        {
            var failed = new PresentationCleanup(error);
            if (Current())
            {
                systemPreferencesPresentationFailure ??= error;
                RevokeSystemPresentationMotion(failed, systemPreferencesViewRevision);
            }
            failed.ThrowIfFailed();
        }
    }

    private double ProductNumber(string key) => this.TryFindResource(key, out var value) &&
        value is double number && double.IsFinite(number) && number > 0 ? number :
        throw new InvalidOperationException($"Missing positive product metric {key}.");

    private void DetachSystemPresentationPreferencesHost()
    {
        systemPreferencesViewAttached = false;
        lastPublishedChromeWindow = null;
        lastPublishedThemeVariant = null;
        lastPublishedChromeIsSolid = null;
        var revision = ++systemPreferencesViewRevision;
        var old = systemPreferencesViewModel;
        var registration = systemPreferencesRegistration;
        systemPreferencesViewModel = null;
        systemPreferencesRegistration = null;
        var cleanup = new PresentationCleanup();
        RevokeSystemPresentationMotion(cleanup, revision);
        if (registration is not null) ClearSystemPreferencesRegistration(registration, cleanup);
        cleanup.Attempt(() => old?.SetSystemPresentationPreferencesHostState(false, false));
        cleanup.ThrowIfFailed();
    }

    private void OnSystemPreferencesHostActivated(object? sender, EventArgs args)
    {
        if (isAttached && ReferenceEquals(sender, undoSendHostWindow))
            RefreshSystemPresentationPreferencesHost();
    }

    private sealed class SystemPreferencesRegistration(MainWindowViewModel viewModel)
    {
        internal MainWindowViewModel ViewModel { get; } = viewModel;
        internal EventHandler Handler { get; set; } = null!;
        internal PresentationSubscriptions Subscriptions { get; } = new();
    }
}
