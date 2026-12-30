using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Design;
using Tapal.App.Localization;
using Tapal.App.Services;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.Platform;

namespace Tapal.App.Views;

/// <summary>
/// Pre-service selector only. A view announcement grants no profile/Rules
/// authority. All UI producers are registered before callbacks and joined on
/// close; their backend separately retains actual SQL/native/file producers.
/// </summary>
public sealed class ExplicitProfileStartupView : UserControl
{
    private static readonly Uri BrandBirdUri = new("avares://Tapal.App/Assets/tapal-bird.png");
    private readonly IExplicitProfileStartupSession session;
    private readonly Action<ServiceProvider> publishProvider;
    private readonly Button existing = new() { Content = "Open my existing workspace", MinHeight = 44 };
    private readonly Button create = new() { Content = "Create a separate profile", MinHeight = 44 };
    private readonly Button select = new() { Content = "Prepare selected profile", MinHeight = 44 };
    private readonly Button openPrepared = new() { Content = "Open prepared profile", MinHeight = 44, IsEnabled = false };
    private readonly ComboBox choices = new() { MinWidth = 220, MinHeight = 44 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ThemeVariantScope themeScope = new();
    private readonly Grid rootBackdrop = new();
    private readonly GlassSurface cardSurface = new();
    private readonly Border statusPill = new();
    private readonly object gate = new();
    private readonly OperationAdmission profilePresentationAdmission = new(1);
    private readonly TapalShellLocalizationState startupLocalization =
        TapalLocalizationResources.Create(null, AppearancePreferenceReadState.Pending);
    private ProfilePresentationAttempt? presentationAttempt;
    private bool presentationAdmissionHeld;
    private Exception? firstPresentationOwnershipFailure;
    private bool themeSubscriptionActive;
    private bool darkThemeActive;

    private sealed class ProfilePresentationAttempt
    {
        internal readonly TaskCompletionSource<bool> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OperationAdmission.Reservation? Reservation;
        internal Task? ActualTask;
    }
    private Exception? firstPresentationFailure;
    private ExplicitProfileStartupPreparation? prepared;
    private long revision;
    private bool closing;
    private bool busy;
    private bool preparedAnnounced;

    internal bool IsDarkThemeActive => darkThemeActive;
    internal GlassSurface CardSurface => cardSurface;
    internal Grid RootBackdrop => rootBackdrop;
    internal ThemeVariantScope ThemeScope => themeScope;
    internal Border StatusPill => statusPill;
    internal Button ExistingWorkspaceButton => existing;
    internal Button CreateProfileButton => create;
    internal Button SelectProfileButton => select;
    internal Button OpenPreparedButton => openPrepared;
    internal ComboBox ProfileChoicesBox => choices;
    internal TextBlock StatusTextBlock => status;

    public ExplicitProfileStartupView(IExplicitProfileStartupSession actualSession, Action<ServiceProvider> actualProviderPublisher)
    {
        session = actualSession ?? throw new ArgumentNullException(nameof(actualSession));
        publishProvider = actualProviderPublisher ?? throw new ArgumentNullException(nameof(actualProviderPublisher));
        AutomationProperties.SetName(choices, "Previously created profiles");
        AutomationProperties.SetName(status, "Profile startup status");
        create.IsEnabled = session.CanCreateNew;
        status.Text = session.CreationAvailabilityDetail;
        choices.SelectionChanged += (_, _) => { preparedAnnounced = false; prepared = null; openPrepared.IsEnabled = false; };
        existing.Click += (_, _) => Start(OpenExistingAsync);
        create.Click += (_, _) => Start(CreateAsync);
        select.Click += (_, _) => Start(SelectAsync);
        openPrepared.Click += (_, _) => Start(OpenPreparedAsync);

        existing.Classes.Add("ProfileStartupPrimaryButton");
        existing.HorizontalAlignment = HorizontalAlignment.Stretch;
        create.Classes.Add("ProfileStartupSecondaryButton");
        create.HorizontalAlignment = HorizontalAlignment.Stretch;
        choices.Classes.Add("ProfileStartupComboBox");
        choices.HorizontalAlignment = HorizontalAlignment.Stretch;
        select.Classes.Add("ProfileStartupSecondaryButton");
        select.HorizontalAlignment = HorizontalAlignment.Stretch;
        openPrepared.Classes.Add("ProfileStartupPrimaryButton");
        openPrepared.HorizontalAlignment = HorizontalAlignment.Stretch;
        status.Classes.Add("ProfileStartupStatusText");

        rootBackdrop.Classes.Add("AppRoot");
        rootBackdrop.Classes.Add("ProfileStartupBackdrop");
        if (session.PhysicalPlatformOwner?.PrefersReducedMotion == true)
        {
            rootBackdrop.Classes.Add("ReducedMotion");
        }

        cardSurface.Classes.Add("ProfileStartupCard");
        cardSurface.MaxWidth = 540;
        cardSurface.MinWidth = 360;
        cardSurface.BlurRadius = DesignMetrics.GlassBlurRadius;
        cardSurface.HorizontalAlignment = HorizontalAlignment.Center;
        cardSurface.VerticalAlignment = VerticalAlignment.Center;

        statusPill.Classes.Add("ProfileStartupStatusPill");
        statusPill.Child = status;

        var brandMark = new Border();
        brandMark.Classes.Add("ProfileStartupBrandMark");
        if (TryLoadBrandMarkImage() is { } birdImage)
        {
            brandMark.Child = birdImage;
        }

        var badgeText = new TextBlock { Text = "Workspace Profiles" };
        badgeText.Classes.Add("ProfileStartupBadgeText");
        var badge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        badge.Classes.Add("ProfileStartupBadge");

        var eyebrow = new TextBlock { Text = "TAPAL", VerticalAlignment = VerticalAlignment.Center };
        eyebrow.Classes.Add("ProfileStartupBrandEyebrow");

        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,12,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center
        };
        headerRow.Children.Add(brandMark);
        Grid.SetColumn(eyebrow, 2);
        headerRow.Children.Add(eyebrow);
        Grid.SetColumn(badge, 3);
        headerRow.Children.Add(badge);

        var title = new TextBlock
        {
            Text = "Open your Tapal workspace",
            TextWrapping = TextWrapping.Wrap
        };
        title.Classes.Add("ProfileStartupTitle");

        var subtitle = new TextBlock
        {
            Text = "Your current workspace remains available. Creating a separate profile keeps its mailbox and history in place.",
            TextWrapping = TextWrapping.Wrap
        };
        subtitle.Classes.Add("ProfileStartupSubtitle");

        var divider = new Border { Margin = new Thickness(0, 4) };
        divider.Classes.Add("ProfileStartupDivider");

        var sectionLabel = new TextBlock
        {
            Text = "Previously created profiles",
            TextWrapping = TextWrapping.Wrap
        };
        sectionLabel.Classes.Add("ProfileStartupSectionLabel");

        var secondaryActionsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,10,*")
        };
        secondaryActionsGrid.Children.Add(select);
        Grid.SetColumn(openPrepared, 2);
        secondaryActionsGrid.Children.Add(openPrepared);

        cardSurface.Child = new StackPanel
        {
            Spacing = 18,
            Children =
            {
                new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        headerRow,
                        title,
                        subtitle
                    }
                },
                new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        existing,
                        create
                    }
                },
                divider,
                new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        sectionLabel,
                        choices,
                        secondaryActionsGrid,
                        statusPill
                    }
                }
            }
        };

        rootBackdrop.Children.Add(new ScrollViewer
        {
            Padding = new Thickness(24, 48, 24, 32),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = cardSurface
        });

        themeScope.Child = rootBackdrop;
        Content = themeScope;

        ApplyThemeVariant(session.PhysicalPlatformOwner?.PrefersDarkTheme == true);
        AttachedToVisualTree += OnViewAttachedToVisualTree;
        DetachedFromVisualTree += OnViewDetachedFromVisualTree;
    }

    private static Image? TryLoadBrandMarkImage(double size = 28)
    {
        try
        {
            if (!AssetLoader.Exists(BrandBirdUri))
            {
                return null;
            }

            using var stream = AssetLoader.Open(BrandBirdUri);
            var bitmap = new Bitmap(stream);
            return new Image
            {
                Source = bitmap,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        catch
        {
            return null;
        }
    }

    internal static Control CreateSilentLaunchBackdrop(bool prefersDarkTheme)
    {
        var backdrop = new Grid();
        backdrop.Classes.Add("AppRoot");
        backdrop.Classes.Add("ProfileStartupBackdrop");
        if (prefersDarkTheme)
        {
            backdrop.Classes.Add("DarkTheme");
        }

        var mark = new Border
        {
            Width = 72,
            Height = 72,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        mark.Classes.Add("ProfileStartupBrandMark");
        if (TryLoadBrandMarkImage(46) is { } birdImage)
        {
            mark.Child = birdImage;
        }
        backdrop.Children.Add(mark);

        return new ThemeVariantScope
        {
            RequestedThemeVariant = prefersDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light,
            Child = backdrop
        };
    }

    public void OpenDefaultWorkspaceSilently(Action? onFailureFallback = null) =>
        Start(async current =>
        {
            try
            {
                await OpenExistingAsync(current);
            }
            catch
            {
                onFailureFallback?.Invoke();
                throw;
            }
        });

    private void OnViewAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        var platform = session.PhysicalPlatformOwner;
        if (platform is null)
        {
            return;
        }

        lock (gate)
        {
            if (closing || themeSubscriptionActive)
            {
                return;
            }

            themeSubscriptionActive = true;
        }

        platform.DarkThemePreferenceChanged += OnPlatformDarkThemePreferenceChanged;
        ApplyThemeVariant(platform.PrefersDarkTheme);
    }

    private void OnViewDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachDarkThemeSubscription();
    }

    private void DetachDarkThemeSubscription()
    {
        bool wasSubscribed;
        lock (gate)
        {
            wasSubscribed = themeSubscriptionActive;
            themeSubscriptionActive = false;
        }

        if (wasSubscribed && session.PhysicalPlatformOwner is { } platform)
        {
            platform.DarkThemePreferenceChanged -= OnPlatformDarkThemePreferenceChanged;
        }
    }

    private void OnPlatformDarkThemePreferenceChanged(object? sender, DarkThemePreferenceChangedEventArgs args)
    {
        lock (gate)
        {
            if (closing)
            {
                return;
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyThemeIfOpen(args.PrefersDarkTheme);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyThemeIfOpen(args.PrefersDarkTheme), DispatcherPriority.Normal);
        }
    }

    private void ApplyThemeIfOpen(bool prefersDarkTheme)
    {
        lock (gate)
        {
            if (closing)
            {
                return;
            }
        }

        ApplyThemeVariant(prefersDarkTheme);
    }

    private void ApplyThemeVariant(bool prefersDarkTheme)
    {
        darkThemeActive = prefersDarkTheme;
        themeScope.RequestedThemeVariant = prefersDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        rootBackdrop.Classes.Set("DarkTheme", prefersDarkTheme);
    }
    public void LoadExistingChoices() => Start(LoadChoicesAsync);
    public void OpenInitialPreparation(ExplicitProfileStartupPreparation actualPreparation)
    {
        ArgumentNullException.ThrowIfNull(actualPreparation);
        // Command-line selection is explicit user intent. The same admitted
        // view/session handoff owns every producer and close as interactive use.
        Start(async current =>
        {
            if (!Owns(current) || !ReferenceEquals(session.InitialPreparation, actualPreparation)) return;
            PresentPreparation(current, actualPreparation);
            await OpenPreparedAsync(current);
        });
    }

    private void Start(Func<long, Task> producer)
    {
        if (!Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("Profile startup requires the UI thread.");
        ProfilePresentationAttempt? attempt = null;
        long current;
        bool reportHeld = false;
        lock (gate)
        {
            if (closing || busy || !session.IsOpen) return;
            current = revision;
            var candidate = new ProfilePresentationAttempt();
            if (!profilePresentationAdmission.TryReserve(out var reservation))
            {
                reportHeld = !presentationAdmissionHeld;
                presentationAdmissionHeld = true;
            }
            else
            {
                candidate.Reservation = reservation;
                presentationAttempt = attempt = candidate;
                presentationAdmissionHeld = false;
                current = ++revision;
                busy = true;
            }
        }
        if (attempt is null)
        {
            if (reportHeld && Owns(current))
                try { status.Text = startupLocalization["profile.startup.admission.held"].Text; }
                catch (Exception error) { lock (gate) firstPresentationFailure ??= error; }
            return;
        }

        // Retain the reservation/result before the original async producer. Its
        // first Yield preserves the UI context and every control/cleanup child.
        try
        {
            var actual = CompleteAsync(current, producer, attempt.Result);
            lock (gate) attempt.ActualTask = actual;
            try { attempt.Reservation!.Bind(actual); }
            catch (Exception error) { lock (gate) firstPresentationOwnershipFailure ??= error; }
        }
        catch (Exception error)
        {
            // No returned Task is not proof that an async scheduler queued nothing.
            // Keep the reservation and attempt held; never bind a surrogate Task.
            lock (gate)
            {
                firstPresentationOwnershipFailure ??= error;
                presentationAdmissionHeld = true;
            }
            if (attempt.ActualTask is null)
            {
                attempt.Result.TrySetException(error);
                _ = attempt.Result.Task.Exception;
            }
            if (Owns(current))
                try { status.Text = startupLocalization["profile.startup.admission.held"].Text; }
                catch (Exception reporting) { lock (gate) firstPresentationFailure ??= reporting; }
        }
    }
    private async Task CompleteAsync(long current, Func<long, Task> producer, TaskCompletionSource<bool> completion)
    {
        Exception? first = null;
        try
        {
            // Capture the actual bridge under Start's gate before any control
            // event can reenter shutdown and snapshot admitted work.
            await Task.Yield();
            if (!SetBusyOwned(current, true)) return;
            await producer(current);
        }
        catch (Exception error)
        {
            first = error; lock (gate) firstPresentationFailure ??= error;
            preparedAnnounced = false;
            if (Owns(current))
                try { status.Text = "The workspace could not be opened. Your current workspace and profile data were preserved."; }
                catch (Exception announcementFailure) { first ??= announcementFailure; lock (gate) firstPresentationFailure ??= announcementFailure; }
        }
        finally
        {
            try { if (Owns(current)) SetBusyOwned(current, false); }
            catch (Exception error) { first ??= error; lock (gate) firstPresentationFailure ??= error; preparedAnnounced = false; }
            lock (gate)
            {
                busy = false;
                if (first is null) completion.TrySetResult(true); else { completion.TrySetException(first); _ = completion.Task.Exception; }
            }
        }
    }
    private bool Owns(long current)
    { lock (gate) return !closing && revision == current && session.IsOpen; }
    private bool SetBusyOwned(long current, bool value)
    {
        if (!Owns(current)) return false; existing.IsEnabled = !value;
        if (!Owns(current)) return false; create.IsEnabled = !value && session.CanCreateNew;
        if (!Owns(current)) return false; choices.IsEnabled = !value;
        if (!Owns(current)) return false; select.IsEnabled = !value;
        if (!Owns(current)) return false; openPrepared.IsEnabled = !value && preparedAnnounced;
        return Owns(current);
    }
    private async Task LoadChoicesAsync(long current)
    {
        var observed = await session.ListExistingAsync(CancellationToken.None);
        if (!Owns(current)) return; choices.ItemsSource = observed.Choices;
        if (!Owns(current)) return; status.Text = observed.Detail;
    }
    private async Task CreateAsync(long current)
    {
        if (!Owns(current) || !session.CanCreateNew) return;
        var result = await session.CreateDistinctAsync(CancellationToken.None);
        PresentPreparation(current, result);
    }
    private async Task SelectAsync(long current)
    {
        if (!Owns(current) || choices.SelectedItem is not ExplicitProfileStartupChoice selection) return;
        var result = await session.SelectExistingAsync(selection.ProfileId, CancellationToken.None);
        PresentPreparation(current, result);
    }
    private void PresentPreparation(long current, ExplicitProfileStartupPreparation result)
    {
        preparedAnnounced = false;
        if (!Owns(current)) return; prepared = result;
        if (!Owns(current)) return; status.Text = result.Detail;
        if (!Owns(current) || result.Disposition != ExplicitProfileStartupDisposition.PreparedRouting) return;
        // Admission becomes usable only after final announcement returns under
        // the same revision. Any failed/superseded callback remains held.
        bool completed = false;
        try
        {
            openPrepared.IsEnabled = true;
            completed = Owns(current);
        }
        finally { preparedAnnounced = completed; }
    }
    private async Task OpenExistingAsync(long current)
    {
        if (!Owns(current)) return;
        var provider = await session.CreateProviderAsync(null, CancellationToken.None);
        // The session already owns/retains the exact provider and platform
        // transfer; the App publisher must capture it before Main callbacks.
        publishProvider(provider);
    }
    private async Task OpenPreparedAsync(long current)
    {
        if (!Owns(current) || !preparedAnnounced || prepared is not { } exact) return;
        preparedAnnounced = false;
        var provider = await session.CreateProviderAsync(exact, CancellationToken.None);
        publishProvider(provider);
    }
    public void PreventNewAdmissions()
    {
        lock (gate) { closing = true; revision++; preparedAnnounced = false; }
        DetachDarkThemeSubscription();
        _ = profilePresentationAdmission.CloseAdmission();
        session.PreventNewAdmissions();
    }
    public async Task JoinPresentationAsync()
    {
        ProfilePresentationAttempt? attempt;
        bool closed;
        lock (gate) { attempt = presentationAttempt; closed = closing; }
        Exception? first = null;
        if (closed) await profilePresentationAdmission.CloseAdmission().ConfigureAwait(false);
        if (attempt is not null)
        {
            try { await attempt.Result.Task.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            Task? actual;
            lock (gate) actual = attempt.ActualTask;
            if (actual is not null)
                try { await actual.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        lock (gate) first ??= firstPresentationFailure ?? firstPresentationOwnershipFailure;
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
