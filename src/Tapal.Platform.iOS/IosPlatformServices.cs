using CoreGraphics;
using Innvt.Framework.Platform.iOS.Presentation;
using Foundation;
using Tapal.Platform;
using UIKit;
using UserNotifications;

namespace Tapal.Platform.iOS;

public sealed partial class IosPlatformServices : MobilePlatformServicesBase, IAsyncDisposable, IProfileSoundAssetSourcePlatform
{
    // Pure memory only; selected composition binds and retains this same actual source.
    public NotificationSoundAssets.ProfileSoundSource ProfileSoundSource { get; } =
        NotificationSoundAssets.CreateProfileSoundSourceWithSelectionFactory(CreateOwnedSoundPicker);

    private const string ImmediateIdentifierPrefix = "tapal.immediate.";
    private const string ScheduleGenerationKey = "tapal.schedule.generation";
    private readonly UNUserNotificationCenter notificationCenter;
    private readonly IosNotificationCenterDelegate notificationDelegate;
    private readonly object documentHandoffLock = new();
    private UIDocumentInteractionController? documentController;
    private IosDocumentInteractionDelegate? documentDelegate;

    public IosPlatformServices()
        : base(
            CreatePaths(),
            new IosKeychainSecretStore(),
            true,
            UIScreen.MainScreen.TraitCollection.UserInterfaceStyle == UIUserInterfaceStyle.Dark,
            new IosSystemPresentationPreferencesSource())
    {
        try
        {
            LocalFileHandoffStaging.PruneExistingCopies(Paths.CacheDirectory);
            notificationCenter = UNUserNotificationCenter.Current;
            notificationDelegate = new IosNotificationCenterDelegate(PublishNotificationActivation);
            notificationCenter.Delegate = notificationDelegate;
        }
        catch (Exception original)
        {
            // The native preference source and secret Store were already owned by the base.
            try { base.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
            throw;
        }
    }

    public void RefreshAccessibilityPreferences()
    {
        RefreshSystemPresentationPreferences();
        PublishDarkThemePreference(
            UIScreen.MainScreen.TraitCollection.UserInterfaceStyle == UIUserInterfaceStyle.Dark);
    }

    public override async Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = await notificationCenter.GetNotificationSettingsAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return MapAuthorizationStatus(settings.AuthorizationStatus);
    }

    public override async Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await notificationCenter.RequestAuthorizationAsync(
            UNAuthorizationOptions.Alert |
            UNAuthorizationOptions.Badge |
            UNAuthorizationOptions.Sound);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Item1 || result.Item2 is not null)
        {
            return await GetNotificationAuthorizationStatusAsync(cancellationToken);
        }

        return NotificationAuthorizationStatus.Authorized;
    }

    public override async Task<NotificationDeliveryResult> ShowNotificationAsync(
        NotificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        if (!CanDeliver(authorization))
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                AuthorizationDetail(authorization));
        }

        var addAdmitted = false;
        try
        {
            if (!await IsSoundReadyForNativeEffectAsync(request, cancellationToken))
                return NotificationDeliveryResult.NotDelivered(
                    authorization, "The selected notification sound is unavailable on this device.");
            using var content = CreateContent(request);
            using var nativeRequest = UNNotificationRequest.FromIdentifier(
                NativeNotificationContract.CreateIdentifier(request, ImmediateIdentifierPrefix),
                content,
                trigger: null);
            cancellationToken.ThrowIfCancellationRequested();
            addAdmitted = true;
            await notificationCenter.AddNotificationRequestAsync(nativeRequest);
            return NotificationDeliveryResult.Delivered(authorization);
        }
        catch (OperationCanceledException) when (!addAdmitted)
        {
            throw;
        }
        catch when (addAdmitted)
        {
            return NotificationDeliveryResult.Indeterminate(
                authorization,
                "iOS may have accepted the notification request; its delivery status is uncertain.");
        }
        catch
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "iOS could not add the notification request.");
        }
    }

    public override async Task<NotificationDeliveryResult> ScheduleNotificationAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        if (!CanDeliver(authorization))
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                AuthorizationDetail(authorization));
        }

        if (request.AttemptId is not null &&
            (!NativeNotificationContract.IsSafeScheduleAttemptId(request.AttemptId) ||
             !NativeNotificationContract.IsSafeScheduledIdentifier(request.Notification.ActionId)))
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "The scheduled notification attempt or identifier is invalid.");
        }

        var interval = Math.Max(1d, (request.DeliverAtUtc - DateTimeOffset.UtcNow).TotalSeconds);
        var generation = request.AttemptId ?? Guid.NewGuid().ToString("N");
        var addAdmitted = false;
        try
        {
            if (!await IsSoundReadyForNativeEffectAsync(request.Notification, cancellationToken))
                return NotificationDeliveryResult.NotDelivered(
                    authorization, "The selected notification sound is unavailable on this device.");
            using var content = CreateContent(request.Notification);
            using var nativeGeneration = new NSString(generation);
            using var nativeGenerationKey = new NSString(ScheduleGenerationKey);
            using var userInfo = NSDictionary.FromObjectAndKey(
                nativeGeneration, nativeGenerationKey);
            content.UserInfo = userInfo;
            using var trigger = UNTimeIntervalNotificationTrigger.CreateTrigger(interval, repeats: false);
            using var nativeRequest = UNNotificationRequest.FromIdentifier(
                NativeNotificationContract.CreateIdentifier(request.Notification, "tapal.scheduled."),
                content,
                trigger);
            cancellationToken.ThrowIfCancellationRequested();
            addAdmitted = true;
            await notificationCenter.AddNotificationRequestAsync(nativeRequest);
            return NotificationDeliveryResult.Scheduled(authorization, generation);
        }
        catch (OperationCanceledException) when (!addAdmitted)
        {
            throw;
        }
        catch when (addAdmitted)
        {
            return NotificationDeliveryResult.Indeterminate(
                authorization,
                "iOS may have accepted this reminder; Tapal must check native ownership before retrying.",
                generation);
        }
        catch
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "iOS could not schedule the notification request.");
        }
    }

    public override async Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(
        string identifier,
        string? generation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var pending = await notificationCenter.GetPendingNotificationRequestsAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (pending.Any(request =>
                    string.Equals(request.Identifier, identifier, StringComparison.Ordinal) &&
                    HasScheduleGeneration(request.Content, generation)))
                return new NotificationScheduleStatus(
                    NotificationScheduleOutcome.Accepted, identifier, generation);

            var delivered = await notificationCenter.GetDeliveredNotificationsAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (delivered.Any(notification =>
                    string.Equals(notification.Request.Identifier, identifier, StringComparison.Ordinal) &&
                    HasScheduleGeneration(notification.Request.Content, generation)))
                return new NotificationScheduleStatus(
                    NotificationScheduleOutcome.Completed, identifier, generation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A failed native query cannot establish rejection or completion.
        }

        return new NotificationScheduleStatus(
            NotificationScheduleOutcome.Indeterminate, identifier, generation);
    }

    public override async Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
        string identifierPrefix,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifierPrefix);
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        var removeAdmitted = false;
        try
        {
            var pending = await notificationCenter.GetPendingNotificationRequestsAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var identifiers = pending
                .Select(request => request.Identifier)
                .Where(identifier => identifier.StartsWith(identifierPrefix, StringComparison.Ordinal))
                .ToArray();
            if (identifiers.Length > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                removeAdmitted = true;
                notificationCenter.RemovePendingNotificationRequests(identifiers);
            }

            return NotificationDeliveryResult.Delivered(authorization);
        }
        catch (OperationCanceledException) when (!removeAdmitted)
        {
            throw;
        }
        catch when (removeAdmitted)
        {
            return NotificationDeliveryResult.Indeterminate(
                authorization,
                "iOS may have accepted the reminder cancellation; Tapal must reconcile native ownership.");
        }
        catch
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "iOS could not cancel the scheduled notification requests.");
        }
    }

    public override async Task<NotificationDeliveryResult> SetBadgeCountAsync(
        int count,
        CancellationToken cancellationToken)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        if (authorization is NotificationAuthorizationStatus.Denied or
            NotificationAuthorizationStatus.Unavailable)
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                AuthorizationDetail(authorization));
        }

        try
        {
            if (OperatingSystem.IsIOSVersionAtLeast(16))
            {
                await notificationCenter.SetBadgeCountAsync(count);
            }
            else
            {
                UIApplication.SharedApplication.ApplicationIconBadgeNumber = count;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return NotificationDeliveryResult.Delivered(authorization);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "iOS could not update the application badge.");
        }
    }

    public override async Task<ExternalUriLaunchResult> OpenExternalUriAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uri.IsAbsoluteUri ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return ExternalUriLaunchResult.NotOpened(
                "Only absolute HTTP and HTTPS addresses can open externally.");
        }

        using var nativeUri = NSUrl.FromString(uri.AbsoluteUri);
        if (nativeUri is null)
        {
            return ExternalUriLaunchResult.NotOpened("iOS rejected the external web address.");
        }

        var opened = await UIApplication.SharedApplication.OpenUrlAsync(
            nativeUri,
            new UIApplicationOpenUrlOptions());
        return opened
            ? ExternalUriLaunchResult.Opened()
            : ExternalUriLaunchResult.NotOpened("iOS did not accept the external web address.");
    }

    public override async Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LocalFileHandoffStage stage;
        try
        {
            stage = await LocalFileHandoffStaging.StageAsync(
                path, Paths.CacheDirectory, cancellationToken);
            var inspection = LocalFileHandoffPolicy.Inspect(stage.FullPath);
            if (!inspection.Succeeded)
            {
                stage.Discard();
                return LocalFileLaunchResult.NotOpened(inspection.Error!);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SourceAdmissionException exception) when (exception.Reason == SourceAdmissionFailureReason.TooLarge)
        {
            return LocalFileLaunchResult.NotOpened(
                "This file exceeds Tapal's 64 MiB external-open limit. Save it locally instead.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return LocalFileLaunchResult.NotOpened("iOS could not prepare the inspected file.");
        }

        var completion = new TaskCompletionSource<LocalFileLaunchResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    stage.Discard();
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                try
                {
                    var result = PresentStagedDocument(stage.FullPath);
                    if (!result.Succeeded)
                        stage.Discard();
                    completion.TrySetResult(result);
                }
                catch
                {
                    stage.Discard();
                    completion.TrySetResult(LocalFileLaunchResult.NotOpened(
                        "iOS could not present the inspected file."));
                }
            });
        }
        catch
        {
            stage.Discard();
            return LocalFileLaunchResult.NotOpened("iOS could not present the inspected file.");
        }

        // The main-thread callback owns the staged copy until it decides whether
        // native presentation was accepted; do not abandon it on a waiting-token race.
        return await completion.Task;
    }

    private LocalFileLaunchResult PresentStagedDocument(string fullPath)
    {
        var presenter = ResolveActivePresenter();
        if (presenter?.View is null)
        {
            return LocalFileLaunchResult.NotOpened(
                "iOS did not provide an active window for the inspected file.");
        }

        using var fileUrl = NSUrl.FromFilename(fullPath);
        var controller = UIDocumentInteractionController.FromUrl(fileUrl);
        if (controller is null)
        {
            return LocalFileLaunchResult.NotOpened(
                "iOS did not recognize the inspected file.");
        }

        ReleaseDocumentHandoff();
        var interactionDelegate = new IosDocumentInteractionDelegate(
            presenter,
            () => UIApplication.SharedApplication.BeginInvokeOnMainThread(
                () => ReleaseDocumentHandoff(controller)));
        controller.Delegate = interactionDelegate;
        lock (documentHandoffLock)
        {
            documentController = controller;
            documentDelegate = interactionDelegate;
        }

        if (controller.PresentPreview(animated: true))
        {
            return LocalFileLaunchResult.Opened();
        }

        var bounds = presenter.View.Bounds;
        var anchor = new CGRect(bounds.GetMidX(), bounds.GetMidY(), 1, 1);
        if (controller.PresentOptionsMenu(anchor, presenter.View, animated: true))
        {
            return LocalFileLaunchResult.Opened();
        }

        ReleaseDocumentHandoff(controller);
        return LocalFileLaunchResult.NotOpened(
            "iOS did not find an application that can open the inspected file.");
    }

    private static UIViewController? ResolveActivePresenter()
    {
        var application = UIApplication.SharedApplication;
        var scene = application.ConnectedScenes
            .OfType<UIWindowScene>()
            .OrderByDescending(candidate =>
                candidate.ActivationState == UISceneActivationState.ForegroundActive)
            .FirstOrDefault();
        var window = scene?.Windows.FirstOrDefault(candidate => candidate.IsKeyWindow) ??
                     scene?.Windows.FirstOrDefault(candidate => !candidate.Hidden);
        var current = window?.RootViewController;
        while (current is not null)
        {
            if (current.PresentedViewController is { } presented)
            {
                current = presented;
                continue;
            }

            if (current is UINavigationController navigation &&
                navigation.VisibleViewController is { } visible)
            {
                current = visible;
                continue;
            }

            if (current is UITabBarController tabs &&
                tabs.SelectedViewController is { } selected)
            {
                current = selected;
                continue;
            }

            return current;
        }

        return null;
    }

    private void ReleaseDocumentHandoff(UIDocumentInteractionController? expected = null)
    {
        UIDocumentInteractionController? controller;
        IosDocumentInteractionDelegate? interactionDelegate;
        lock (documentHandoffLock)
        {
            if (expected is not null && !ReferenceEquals(documentController, expected))
            {
                return;
            }

            controller = documentController;
            interactionDelegate = documentDelegate;
            documentController = null;
            documentDelegate = null;
        }

        if (controller is not null)
        {
            controller.WeakDelegate = null;
            controller.Dispose();
        }

        interactionDelegate?.Dispose();
    }

    private static bool HasScheduleGeneration(UNNotificationContent content, string? generation) =>
        generation is not null &&
        string.Equals(
            content.UserInfo?[ScheduleGenerationKey]?.ToString(),
            generation,
            StringComparison.Ordinal);

    public override async Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(
        CancellationToken cancellationToken)
    {
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        return new NotificationSoundStatus(
            NotificationSoundControl.AppSelected,
            authorization is NotificationAuthorizationStatus.Authorized or
                NotificationAuthorizationStatus.Provisional or NotificationAuthorizationStatus.Ephemeral
                ? "iOS accepts a Tapal sound choice, but device Focus, provisional delivery, or system sound settings can silence it."
                : "Tapal can save a sound choice; iOS notification permission is needed to hear a sample.",
            CanPreview: CanDeliver(authorization),
            CanImport: true);
    }

    public override Task<NotificationSoundImportResult> ImportNotificationSoundAsync(
        Stream source,
        CancellationToken cancellationToken) =>
        ProfileSoundSource.TryImportConfiguredAsync(source, cancellationToken) ??
        NotificationSoundAssets.ImportWaveAsync(source, AppleLibraryDirectory(), cancellationToken);

    private static string AppleLibraryDirectory() =>
        NotificationSoundAssets.GetAppleLibraryDirectory();

    private static async Task<bool> IsSoundReadyForNativeEffectAsync(
        NotificationRequest request, CancellationToken cancellationToken)
    {
        var sound = request.Sound ?? NotificationSoundSelection.System;
        if (!sound.IsValid) return false;
        if (sound.Mode != NotificationSoundMode.Imported) return true;
        // A fresh hash/owner check belongs to the native effect, but a binding
        // or UI callback must not synchronously read several MiB of audio.
        return await Task.Run(() => NotificationSoundAssets.IsAdmittedImportedSound(
            sound.AssetName!, AppleLibraryDirectory()), cancellationToken);
    }

    private static UNMutableNotificationContent CreateContent(NotificationRequest request)
    {
        var sound = request.Sound ?? NotificationSoundSelection.System;
        if (!sound.IsValid)
            throw new InvalidDataException("The notification sound selection is invalid.");
        UNNotificationSound? nativeSound = sound.Mode switch
        {
            NotificationSoundMode.System => UNNotificationSound.Default,
            NotificationSoundMode.Silent => null,
            NotificationSoundMode.TapalSoft when File.Exists(
                Path.Combine(NSBundle.MainBundle.BundlePath, "tapal-soft.wav")) =>
                UNNotificationSound.GetSound("tapal-soft.wav"),
            NotificationSoundMode.Imported when sound.AssetName is not null =>
                UNNotificationSound.GetSound(sound.AssetName),
            _ => throw new InvalidDataException("The selected notification sound is unavailable on this device.")
        };
        return new UNMutableNotificationContent
        {
            Title = request.Title,
            Body = request.Body,
            Sound = nativeSound,
            ThreadIdentifier = NativeNotificationContract.EncodeTarget(request.ActivationTarget)
        };
    }

    private static NotificationAuthorizationStatus MapAuthorizationStatus(UNAuthorizationStatus status) =>
        status switch
        {
            UNAuthorizationStatus.NotDetermined => NotificationAuthorizationStatus.NotDetermined,
            UNAuthorizationStatus.Denied => NotificationAuthorizationStatus.Denied,
            UNAuthorizationStatus.Authorized => NotificationAuthorizationStatus.Authorized,
            UNAuthorizationStatus.Provisional => NotificationAuthorizationStatus.Provisional,
            UNAuthorizationStatus.Ephemeral => NotificationAuthorizationStatus.Ephemeral,
            _ => NotificationAuthorizationStatus.Unavailable
        };

    private static bool CanDeliver(NotificationAuthorizationStatus status) =>
        status is NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral;

    private static string AuthorizationDetail(NotificationAuthorizationStatus status) =>
        status switch
        {
            NotificationAuthorizationStatus.NotDetermined =>
                "Notification permission has not been requested.",
            NotificationAuthorizationStatus.Denied =>
                "Notifications are disabled for Tapal in iOS Settings.",
            _ => "Native iOS notifications are unavailable."
        };

    private static AppDataPaths CreatePaths()
    {
        var applicationSupport = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var cache = Environment.GetFolderPath(Environment.SpecialFolder.InternetCache);
        if (string.IsNullOrWhiteSpace(applicationSupport) || string.IsNullOrWhiteSpace(cache))
        {
            throw new InvalidOperationException("iOS did not provide Tapal's sandbox storage directories.");
        }

        var root = Path.Combine(applicationSupport, "Tapal");
        var paths = new AppDataPaths(
            ConfigDirectory: Path.Combine(root, "config"),
            DataDirectory: Path.Combine(root, "data"),
            CacheDirectory: Path.Combine(cache, "Tapal"),
            LogsDirectory: Path.Combine(root, "logs"));
        Directory.CreateDirectory(paths.ConfigDirectory);
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.LogsDirectory);
        return paths;
    }

    private sealed class IosNotificationCenterDelegate(Action<NotificationActivationTarget> activate)
        : UNUserNotificationCenterDelegate
    {
        public override void WillPresentNotification(
            UNUserNotificationCenter center,
            UNNotification notification,
            Action<UNNotificationPresentationOptions> completionHandler) =>
            completionHandler(
                UNNotificationPresentationOptions.Banner |
                UNNotificationPresentationOptions.List |
                UNNotificationPresentationOptions.Sound |
                UNNotificationPresentationOptions.Badge);

        public override void DidReceiveNotificationResponse(
            UNUserNotificationCenter center,
            UNNotificationResponse response,
            Action completionHandler)
        {
            try
            {
                if (NativeNotificationContract.TryDecodeTarget(
                        response.Notification.Request.Content.ThreadIdentifier,
                        out var target))
                {
                    activate(target);
                }
            }
            finally
            {
                completionHandler();
            }
        }
    }

    private sealed class IosDocumentInteractionDelegate(
        UIViewController presenter,
        Action dismissed)
        : UIDocumentInteractionControllerDelegate
    {
        public override UIViewController ViewControllerForPreview(
            UIDocumentInteractionController controller) =>
            presenter;

        public override void DidEndPreview(UIDocumentInteractionController controller) =>
            dismissed();

        public override void DidDismissOptionsMenu(UIDocumentInteractionController controller) =>
            dismissed();

        public override void DidDismissOpenInMenu(UIDocumentInteractionController controller) =>
            dismissed();
    }
}
