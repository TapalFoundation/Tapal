using Android.App;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Diagnostics;
using Innvt.Framework.Platform.Android.Presentation;
using Android.Content;
using Android.Content.Res;
using Android.OS;
using Android.Provider;
using Android.Webkit;
using AndroidX.Core.Content;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed class AndroidPlatformServices : MobilePlatformServicesBase, IAsyncDisposable
{
    internal const int NotificationPermissionRequestCode = 4127;
    private static readonly TimeSpan FileHandoffRetention = TimeSpan.FromHours(24);
    private const string PermissionPreferencesName = "tapal-notification-permission";
    private const string PermissionRequestedKey = "requested";
    private const string PostNotificationsPermission = "android.permission.POST_NOTIFICATIONS";
    private readonly Context applicationContext;
    private readonly object activityLock = new();
    private readonly object permissionLock = new();
    private Activity? currentActivity;
    private TaskCompletionSource<NotificationAuthorizationStatus>? pendingPermissionRequest;
    // One constructor restore and at most one current resume/permission recovery.
    // Core alone counts capacity and settles their original whole Tasks.
    private readonly object notificationRestoreGate = new();
    private readonly OperationAdmission notificationRestoreAdmission = new(2);
    private static readonly AsyncLocal<NotificationRestoreFlight?> currentNotificationRestore = new();
    private NotificationRestoreFlight? constructorRestore;
    private NotificationRestoreFlight? recoveryRestore;
    private Task? notificationRestoreClose;
    private Exception? firstNotificationRestoreSetupFailure;
    private bool notificationRestorationClosing;

    private sealed class NotificationRestoreFlight(
        AndroidPlatformServices owner, Context context, bool constructor)
    {
        internal readonly AndroidPlatformServices Owner = owner;
        internal readonly Context Context = context; // borrowed exact application context
        internal readonly bool Constructor = constructor;
        // Publication/start only; this Task never substitutes for Actual settlement.
        internal readonly TaskCompletionSource<bool> Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OperationAdmission.Reservation? Reservation;
        internal Task? Actual;
        internal bool Live;
        internal bool FailedBeforeTask;
        internal bool SetupUncertain;
    }

    public AndroidPlatformServices(Context context)
        : base(
            CreatePaths(context),
            new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context),
            true,
            DetectDarkTheme(context),
            new AndroidSystemPresentationPreferencesSource(context))
    {
        NotificationRestoreFlight? restore = null;
        try
        {
            applicationContext = context.ApplicationContext ?? context;
            LocalFileHandoffStaging.PruneExistingCopies(Paths.CacheDirectory);
            DeleteExpiredFileHandoffs();
            restore = new(this, applicationContext, constructor: true);
            lock (notificationRestoreGate)
            {
                if (!notificationRestoreAdmission.TryReserve(out var reservation))
                    throw new InvalidOperationException("Android notification restoration did not start because its owner is closed or full.");
                restore.Reservation = reservation;
                constructorRestore = restore;
                restore.Live = true;
            }
            var previous = currentNotificationRestore.Value;
            currentNotificationRestore.Value = restore;
            try { AndroidNotificationInfrastructure.EnsureChannel(applicationContext); }
            finally
            {
                lock (notificationRestoreGate) restore.Live = false;
                currentNotificationRestore.Value = previous;
            }
            StartNotificationRestore(restore);
        }
        catch (Exception original)
        {
            if (restore?.Actual is not null)
            {
                // A returned whole Task already owns native work. Retain this
                // host and the exact context rather than throwing it away.
                applicationContext = restore.Context;
                lock (notificationRestoreGate)
                {
                    restore.SetupUncertain = true;
                    firstNotificationRestoreSetupFailure ??= original;
                }
                restore.Start.TrySetResult(true);
                return;
            }
            if (restore?.Reservation is not null) AbandonNotificationRestoreBeforeTask(restore);
            try { base.Dispose(); }
            catch (Exception cleanup) { throw new System.AggregateException(original, cleanup); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
            throw;
        }
    }

    public void AttachActivity(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        lock (activityLock)
        {
            currentActivity = activity;
        }

        RefreshAccessibilityPreferences();
    }

    public void DetachActivity(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        var detached = false;
        lock (activityLock)
        {
            if (ReferenceEquals(currentActivity, activity))
            {
                currentActivity = null;
                detached = true;
            }
        }

        if (detached)
        {
            CompletePendingPermissionRequest(NotificationAuthorizationStatus.NotDetermined);
        }
    }

    public void RefreshAccessibilityPreferences()
    {
        var context = CurrentActivity ?? applicationContext;
        RefreshSystemPresentationPreferences();
        PublishDarkThemePreference(DetectDarkTheme(context));
    }

    public void RecoverDueScheduledNotificationsAfterResume()
    {
        NotificationRestoreFlight? flight = new(this, applicationContext, constructor: false);
        lock (notificationRestoreGate)
        {
            if (notificationRestorationClosing ||
                (recoveryRestore is { } prior && !CanRetireRecoveryFlight(prior)) ||
                !notificationRestoreAdmission.TryReserve(out var reservation))
            {
                flight = null;
            }
            else
            {
                flight.Reservation = reservation;
                recoveryRestore = flight;
            }
        }
        if (flight is null)
        {
            // No registry/alarm/secret work was started or acknowledged. Real
            // resume/permission/process triggers retry retained durable owners.
            AppStartupTrace.Write("Android notification recovery deferred: current work or closed admission; no new recovery started.");
            return;
        }
        StartNotificationRestore(flight);
    }

    private static bool CanRetireRecoveryFlight(NotificationRestoreFlight flight) =>
        !flight.SetupUncertain && (flight.Actual is { IsCompleted: true } || flight.FailedBeforeTask);

    private void StartNotificationRestore(NotificationRestoreFlight flight)
    {
        Task actual;
        try { actual = Task.Run(() => RunNotificationRestoreAsync(flight)); }
        catch
        {
            // This producer invocation returned no Task, so only this path may
            // abandon. Its original synchronous error remains the caller's.
            AbandonNotificationRestoreBeforeTask(flight);
            throw;
        }
        lock (notificationRestoreGate)
        {
            flight.Actual = actual;
            try { flight.Reservation!.Bind(actual); }
            catch (Exception setup)
            {
                // Keep the original returned Task/reservation even on uncertain
                // registration; neither constructor nor close may orphan it.
                flight.SetupUncertain = true;
                firstNotificationRestoreSetupFailure ??= setup;
            }
        }
        flight.Start.TrySetResult(true); // outside lock, after actual publication/binding
    }

    private void AbandonNotificationRestoreBeforeTask(NotificationRestoreFlight flight)
    {
        lock (notificationRestoreGate)
        {
            if (!flight.FailedBeforeTask)
            {
                flight.FailedBeforeTask = true;
                try { flight.Reservation!.AbandonBeforeTask(); }
                catch (Exception setup)
                {
                    flight.SetupUncertain = true;
                    firstNotificationRestoreSetupFailure ??= setup;
                }
            }
        }
        flight.Start.TrySetResult(false); // also releases a close waiting for publication
    }

    private async Task RunNotificationRestoreAsync(NotificationRestoreFlight flight)
    {
        if (!await flight.Start.Task.ConfigureAwait(false)) return;
        var previous = currentNotificationRestore.Value;
        currentNotificationRestore.Value = flight;
        lock (notificationRestoreGate) flight.Live = true;
        try
        {
            try
            {
                if (flight.Constructor)
                    await AndroidNotificationInfrastructure.RestoreScheduledNotificationsAsync(
                        flight.Context, CancellationToken.None).ConfigureAwait(false);
                else
                    await AndroidNotificationInfrastructure.RecoverDueScheduledNotificationsAsync(
                        flight.Context, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // Keep committed owners for the next genuine resume/app-start/
                // boot/package restore. A caught failure is no delivery proof.
                AppStartupTrace.WriteException("Android notification restoration deferred: ", error);
            }
        }
        finally
        {
            lock (notificationRestoreGate) flight.Live = false;
            currentNotificationRestore.Value = previous;
        }
    }

    private void RequireNotCurrentNotificationRestoreLocked()
    {
        if (currentNotificationRestore.Value is { Live: true } current &&
            ReferenceEquals(current.Owner, this) &&
            (ReferenceEquals(current, constructorRestore) || ReferenceEquals(current, recoveryRestore)))
            throw new InvalidOperationException("A notification restoration producer cannot close or join its own service.");
    }

    /// <summary>Joins admitted notification work before original physical platform cleanup.</summary>
    public ValueTask DisposeAsync() => new(GetNotificationRestoreClose());

    /// <summary>Requests the same close without blocking Android's main thread.</summary>
    /// <remarks>An incomplete return is not physical quiescence. Supported production
    /// release awaits DisposeAsync; arbitrary raw synchronous DI release is not certified.</remarks>
    public override void Dispose()
    {
        var actual = GetNotificationRestoreClose();
        if (actual.IsCompleted) actual.GetAwaiter().GetResult();
    }

    private Task GetNotificationRestoreClose()
    {
        TaskCompletionSource<bool>? start = null;
        Task actual;
        lock (notificationRestoreGate)
        {
            // Even a repeated cached close must reject this exact live same-
            // service prelude/producer before closing/cancellation/other state.
            RequireNotCurrentNotificationRestoreLocked();
            if (notificationRestoreClose is null)
            {
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                notificationRestorationClosing = true;
                var closedDrain = notificationRestoreAdmission.CloseAdmission();
                notificationRestoreClose = CloseNotificationRestoresAsync(
                    start.Task, closedDrain, constructorRestore, recoveryRestore);
            }
            actual = notificationRestoreClose;
        }
        if (start is not null)
        {
            try
            {
                _ = actual.ContinueWith(static completed =>
                {
                    if (!completed.IsFaulted) return;
                    _ = completed.Exception;
                    AppStartupTrace.Write("Android notification restoration close fault; platform release unconfirmed.");
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception setup)
            {
                lock (notificationRestoreGate) firstNotificationRestoreSetupFailure ??= setup;
            }
            finally { start.TrySetResult(true); } // actual close is retained before cleanup callbacks
        }
        return actual;
    }

    private async Task CloseNotificationRestoresAsync(Task start, Task closedDrain,
        NotificationRestoreFlight? constructor, NotificationRestoreFlight? recovery)
    {
        await start.ConfigureAwait(false);
        Exception? first;
        lock (notificationRestoreGate) first = firstNotificationRestoreSetupFailure;
        foreach (var flight in new[] { constructor, recovery })
        {
            if (flight is null) continue;
            await flight.Start.Task.ConfigureAwait(false);
            Task? actual;
            lock (notificationRestoreGate)
            {
                actual = flight.Actual;
                first ??= firstNotificationRestoreSetupFailure;
            }
            if (actual is not null)
                try { await actual.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            RecoverNotificationRestoreAtQuiescence(flight);
        }
        // No result/flag/refusal/observer is a settlement substitute. Unknown
        // registration holds this one canonical drain and physical dependencies.
        await closedDrain.ConfigureAwait(false);
        lock (notificationRestoreGate)
        {
            if (constructor is not null) constructor.SetupUncertain = false;
            if (recovery is not null) recovery.SetupUncertain = false;
            first ??= firstNotificationRestoreSetupFailure;
        }
        try { base.Dispose(); }
        catch (Exception error) { first ??= error; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void RecoverNotificationRestoreAtQuiescence(NotificationRestoreFlight flight)
    {
        lock (notificationRestoreGate)
        {
            if (!flight.SetupUncertain) return;
            try
            {
                if (flight.Actual is { } actual)
                {
                    if (!actual.IsCompleted) return;
                    flight.Reservation!.Bind(actual); // same actual Task, never a new producer
                }
                else if (flight.FailedBeforeTask) flight.Reservation!.AbandonBeforeTask();
                else return; // Unknown publication remains held by Core.
                flight.SetupUncertain = false;
            }
            catch (Exception setup)
            {
                firstNotificationRestoreSetupFailure ??= setup;
                // A refusal string is not proof of an already-settled slot.
                // Only the closed Core drain above supplies that witness.
            }
        }
    }

    public override Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            applicationContext.CheckSelfPermission(PostNotificationsPermission) !=
            global::Android.Content.PM.Permission.Granted)
        {
            var requested = applicationContext
                .GetSharedPreferences(PermissionPreferencesName, FileCreationMode.Private)
                ?.GetBoolean(PermissionRequestedKey, false) == true;
            return Task.FromResult(
                requested
                    ? NotificationAuthorizationStatus.Denied
                    : NotificationAuthorizationStatus.NotDetermined);
        }

        return Task.FromResult(
            AndroidNotificationInfrastructure.CanPostNotifications(applicationContext)
                ? NotificationAuthorizationStatus.Authorized
                : NotificationAuthorizationStatus.Denied);
    }

    public override async Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(
        CancellationToken cancellationToken)
    {
        var current = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        if (current == NotificationAuthorizationStatus.Authorized ||
            Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu ||
            applicationContext.CheckSelfPermission(PostNotificationsPermission) ==
            global::Android.Content.PM.Permission.Granted)
        {
            // A disabled app or channel cannot be restored by a runtime permission prompt.
            return current;
        }

        Task<NotificationAuthorizationStatus> result;
        var shouldRequest = false;
        lock (permissionLock)
        {
            if (pendingPermissionRequest is null)
            {
                pendingPermissionRequest = new TaskCompletionSource<NotificationAuthorizationStatus>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                shouldRequest = true;
            }

            result = pendingPermissionRequest.Task;
        }

        if (shouldRequest)
        {
            var activity = CurrentActivity;
            if (activity is null)
            {
                CompletePendingPermissionRequest(NotificationAuthorizationStatus.NotDetermined);
                return NotificationAuthorizationStatus.NotDetermined;
            }

            activity.RunOnUiThread(() =>
                activity.RequestPermissions(
                    [PostNotificationsPermission],
                    NotificationPermissionRequestCode));
        }

        return await result.WaitAsync(cancellationToken);
    }

    public void HandleNotificationPermissionResult(
        int requestCode,
        global::Android.Content.PM.Permission[] grantResults)
    {
        if (requestCode != NotificationPermissionRequestCode)
        {
            return;
        }

        var permissionGranted = grantResults.Length > 0 &&
                                grantResults[0] == global::Android.Content.PM.Permission.Granted;
        var activity = CurrentActivity;
        var permissionPreviouslyRequested = applicationContext
            .GetSharedPreferences(PermissionPreferencesName, FileCreationMode.Private)
            ?.GetBoolean(PermissionRequestedKey, false) == true;
        var shouldExplainDenial = activity?.ShouldShowRequestPermissionRationale(
            PostNotificationsPermission) == true;
        var userMadeDecision = permissionGranted ||
                               permissionPreviouslyRequested ||
                               shouldExplainDenial;
        var status = !userMadeDecision
            ? NotificationAuthorizationStatus.NotDetermined
            : permissionGranted &&
              AndroidNotificationInfrastructure.CanPostNotifications(applicationContext)
                ? NotificationAuthorizationStatus.Authorized
                : NotificationAuthorizationStatus.Denied;
        if (userMadeDecision)
        {
            using var editor = applicationContext
                .GetSharedPreferences(PermissionPreferencesName, FileCreationMode.Private)
                ?.Edit();
            editor?.PutBoolean(PermissionRequestedKey, true);
            editor?.Apply();
        }

        CompletePendingPermissionRequest(status);
        if (status == NotificationAuthorizationStatus.Authorized)
        {
            RecoverDueScheduledNotificationsAfterResume();
        }
    }

    public override async Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(
        CancellationToken cancellationToken)
    {
        var permission = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        using var manager = applicationContext.GetSystemService(Context.NotificationService) as NotificationManager;
        using var channel = manager?.GetNotificationChannel(AndroidNotificationInfrastructure.ChannelId);
        var state = channel is null
            ? "The Tapal notification channel is unavailable."
            : channel.Importance == NotificationImportance.None
                ? "The Tapal notification channel is disabled in Android Settings."
                : channel.Sound is null
                    ? "The Tapal notification channel is silent in Android Settings."
                    : "The Tapal notification channel has a sound selected in Android Settings.";
        var permissionDetail = permission == NotificationAuthorizationStatus.Authorized
            ? string.Empty
            : " App notification permission is not currently available.";
        return new NotificationSoundStatus(
            NotificationSoundControl.SystemManaged,
            state + " Android owns this channel's sound; Tapal cannot replace it for one account or by Reset." +
            permissionDetail,
            CanPreview: permission == NotificationAuthorizationStatus.Authorized &&
                channel is { Importance: not NotificationImportance.None },
            CanOpenSystemSettings: true);
    }

    public override Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var activity = CurrentActivity;
        if (activity is null)
            return Task.FromResult(false);
        try
        {
            using var intent = new Intent("android.settings.CHANNEL_NOTIFICATION_SETTINGS");
            intent.PutExtra("android.provider.extra.APP_PACKAGE", applicationContext.PackageName);
            intent.PutExtra("android.provider.extra.CHANNEL_ID", AndroidNotificationInfrastructure.ChannelId);
            activity.StartActivity(intent);
            return Task.FromResult(true);
        }
        catch (Exception exception) when (
            exception is ActivityNotFoundException or Java.Lang.SecurityException or
                InvalidOperationException)
        {
            return Task.FromResult(false);
        }
    }

    public override async Task<NotificationDeliveryResult> ShowNotificationAsync(
        NotificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        if (authorization != NotificationAuthorizationStatus.Authorized)
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                AuthorizationDetail(authorization));
        }
        if ((request.Sound ?? NotificationSoundSelection.System).Mode != NotificationSoundMode.System ||
            !(request.Sound ?? NotificationSoundSelection.System).IsValid)
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "Android owns this notification channel's sound; review its system settings.");

        var nativePublishAdmitted = false;
        try
        {
            return AndroidNotificationInfrastructure.Publish(
                    applicationContext, request, out nativePublishAdmitted)
                ? NotificationDeliveryResult.Delivered(authorization)
                : NotificationDeliveryResult.NotDelivered(
                    authorization,
                    "Android could not publish the notification.");
        }
        catch when (nativePublishAdmitted)
        {
            return NotificationDeliveryResult.Indeterminate(
                authorization,
                "Android may have accepted the notification request; its delivery status is uncertain.");
        }
        catch
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "Android could not publish the notification.");
        }
    }

    public override async Task<NotificationDeliveryResult> ScheduleNotificationAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        if (authorization != NotificationAuthorizationStatus.Authorized)
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                AuthorizationDetail(authorization));
        }

        if ((request.Notification.Sound ?? NotificationSoundSelection.System).Mode !=
                NotificationSoundMode.System ||
            !(request.Notification.Sound ?? NotificationSoundSelection.System).IsValid)
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "Android owns this notification channel's sound; review its system settings.");

        if (request.AttemptId is not null &&
            (!NativeNotificationContract.IsSafeScheduleAttemptId(request.AttemptId) ||
             !NativeNotificationContract.IsSafeScheduledIdentifier(request.Notification.ActionId)))
        {
            return NotificationDeliveryResult.NotDelivered(
                authorization,
                "The scheduled notification attempt or identifier is invalid.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identifier = NativeNotificationContract.CreateIdentifier(
                request.Notification,
                "tapal.scheduled.");
            var persistedRequest = request with
            {
                Notification = request.Notification with { ActionId = identifier }
            };
            return await AndroidNotificationInfrastructure.ScheduleManagedAsync(
                applicationContext,
                identifier,
                persistedRequest,
                authorization,
                cancellationToken);
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return NotificationDeliveryResult.Indeterminate(
                authorization,
                "Android could not confirm reminder scheduling.",
                request.AttemptId);
        }
    }

    public override async Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
        string identifierPrefix,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifierPrefix);
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        try
        {
            return await AndroidNotificationInfrastructure.CancelManagedAsync(
                applicationContext,
                identifierPrefix,
                authorization,
                cancellationToken);
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return NotificationDeliveryResult.Indeterminate(
                authorization,
                "Android could not confirm reminder cancellation.");
        }
    }

    public override Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(
        string identifier,
        string? generation,
        CancellationToken cancellationToken) =>
        AndroidNotificationInfrastructure.ProbeManagedAsync(
            applicationContext, identifier, generation, cancellationToken);

    public override async Task<NotificationDeliveryResult> SetBadgeCountAsync(
        int count,
        CancellationToken cancellationToken)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        return NotificationDeliveryResult.NotDelivered(
            authorization,
            "Android launcher badges follow active notifications; this launcher does not expose an exact badge-count API.");
    }

    public override Task<ExternalUriLaunchResult> OpenExternalUriAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uri.IsAbsoluteUri ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(ExternalUriLaunchResult.NotOpened(
                "Only absolute HTTP and HTTPS addresses can open externally."));
        }

        try
        {
            var activity = CurrentActivity;
            if (activity is null)
            {
                return Task.FromResult(ExternalUriLaunchResult.NotOpened(
                    "Tapal is not currently attached to an Android window."));
            }

            using var nativeUri = global::Android.Net.Uri.Parse(uri.AbsoluteUri);
            using var intent = new Intent(Intent.ActionView, nativeUri);
            activity.StartActivity(intent);
            return Task.FromResult(ExternalUriLaunchResult.Opened());
        }
        catch (ActivityNotFoundException)
        {
            return Task.FromResult(ExternalUriLaunchResult.NotOpened(
                "Android could not find an application for the external web address."));
        }
    }

    public override async Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LocalFileHandoffStage? stage = null;
        try
        {
            var activity = CurrentActivity;
            if (activity is null)
            {
                return LocalFileLaunchResult.NotOpened(
                    "Tapal is not currently attached to an Android window.");
            }

            DeleteExpiredFileHandoffs();
            stage = await LocalFileHandoffStaging.StageAsync(
                path, Paths.CacheDirectory, cancellationToken);
            var inspection = LocalFileHandoffPolicy.Inspect(stage.FullPath);
            if (!inspection.Succeeded)
            {
                stage.Discard();
                return LocalFileLaunchResult.NotOpened(inspection.Error!);
            }
            cancellationToken.ThrowIfCancellationRequested();
            using var nativeFile = new Java.IO.File(inspection.FullPath!);
            using var contentUri = FileProvider.GetUriForFile(
                applicationContext,
                TapalFileProvider.Authority,
                nativeFile);
            var mimeType = MimeTypeMap.Singleton?.GetMimeTypeFromExtension(
                               Path.GetExtension(stage.FullPath).TrimStart('.').ToLowerInvariant()) ??
                           "application/octet-stream";
            using var viewIntent = new Intent(Intent.ActionView);
            viewIntent.SetDataAndType(contentUri, mimeType);
            viewIntent.AddFlags(ActivityFlags.GrantReadUriPermission);
            viewIntent.ClipData = ClipData.NewRawUri(Path.GetFileName(stage.FullPath), contentUri);
            using var chooser = Intent.CreateChooser(viewIntent, "Open attachment");
            activity.StartActivity(chooser);
            return LocalFileLaunchResult.Opened();
        }
        catch (System.OperationCanceledException)
        {
            stage?.Discard();
            throw;
        }
        catch (SourceAdmissionException exception) when (exception.Reason == SourceAdmissionFailureReason.TooLarge)
        {
            stage?.Discard();
            return LocalFileLaunchResult.NotOpened(
                "This file exceeds Tapal's 64 MiB external-open limit. Save it locally instead.");
        }
        catch (Exception exception) when (
            exception is ActivityNotFoundException or IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException or
                Java.Lang.IllegalArgumentException)
        {
            stage?.Discard();
            return LocalFileLaunchResult.NotOpened(
                "Android could not open the inspected file.");
        }
    }

    private void DeleteExpiredFileHandoffs()
    {
        var root = Path.Combine(Paths.CacheDirectory, "handoff");
        if (!Directory.Exists(root))
        {
            return;
        }

        try
        {
            var cutoff = DateTime.UtcNow - FileHandoffRetention;
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                try
                {
                    // Legacy copies used one GUID-named directory with one file.
                    // Never recursively erase other cache content or the v2 namespace.
                    if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) ||
                        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                        Directory.GetLastWriteTimeUtc(directory) >= cutoff)
                        continue;
                    var entries = Directory.EnumerateFileSystemEntries(directory).Take(2).ToArray();
                    if (entries.Length != 1 ||
                        (File.GetAttributes(entries[0]) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        continue;
                    File.Delete(entries[0]);
                    Directory.Delete(directory);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Cache cleanup is best effort and must not block an explicit open action.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
    }

    private Activity? CurrentActivity
    {
        get
        {
            lock (activityLock)
            {
                return currentActivity;
            }
        }
    }

    private void CompletePendingPermissionRequest(NotificationAuthorizationStatus status)
    {
        TaskCompletionSource<NotificationAuthorizationStatus>? completion;
        lock (permissionLock)
        {
            completion = pendingPermissionRequest;
            pendingPermissionRequest = null;
        }

        completion?.TrySetResult(status);
    }

    private static AppDataPaths CreatePaths(Context context)
    {
        var privateRoot = context.NoBackupFilesDir?.AbsolutePath ?? context.FilesDir?.AbsolutePath;
        var cacheRoot = context.CacheDir?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(privateRoot) || string.IsNullOrWhiteSpace(cacheRoot))
        {
            throw new InvalidOperationException("Android did not provide Tapal's sandbox storage directories.");
        }

        var root = Path.Combine(privateRoot, "Tapal");
        var paths = new AppDataPaths(
            ConfigDirectory: Path.Combine(root, "config"),
            DataDirectory: Path.Combine(root, "data"),
            CacheDirectory: Path.Combine(cacheRoot, "Tapal"),
            LogsDirectory: Path.Combine(root, "logs"));
        Directory.CreateDirectory(paths.ConfigDirectory);
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.LogsDirectory);
        return paths;
    }

    private static bool DetectDarkTheme(Context context)
    {
        var mode = context.Resources?.Configuration?.UiMode & UiMode.NightMask;
        return mode == UiMode.NightYes;
    }

    private static string AuthorizationDetail(NotificationAuthorizationStatus status) =>
        status == NotificationAuthorizationStatus.NotDetermined
            ? "Notification permission has not been requested."
            : "Notifications are disabled for Tapal in Android Settings.";
}
