using System.Reflection;
using System.Runtime.InteropServices;

namespace Tapal.Platform;

internal static class MacOSUserNotificationBridge
{
    private const string LibraryName = "libTapalNotifications.dylib";
    private static readonly NativeActivationCallback ActivationCallback = OnNativeActivation;
    private static readonly Lazy<bool> IsInitialized = new(TryInitialize);
    private static readonly Lazy<bool> HasSoundEntries = new(TryFindSoundEntries);

    public static bool IsAvailable => IsInitialized.Value;

    public static bool IsSoundSelectionAvailable => IsAvailable && HasSoundEntries.Value;

    public static event Action<NotificationActivationTarget>? Activated;

    public static Task<NotificationAuthorizationStatus> GetAuthorizationStatusAsync(
        CancellationToken cancellationToken) =>
        RunAsync(
            () => MapAuthorizationStatus(GetAuthorizationStatusNative()),
            NotificationAuthorizationStatus.Unavailable,
            cancellationToken);

    public static Task<NotificationAuthorizationStatus> RequestAuthorizationAsync(
        CancellationToken cancellationToken) =>
        RunAsync(
            () =>
            {
                var requestResult = RequestAuthorizationNative();
                return requestResult < 0
                    ? NotificationAuthorizationStatus.Unavailable
                    : MapAuthorizationStatus(GetAuthorizationStatusNative());
            },
            NotificationAuthorizationStatus.Unavailable,
            cancellationToken);

    public static Task<NotificationDeliveryResult> DeliverAsync(
        NotificationRequest request,
        CancellationToken cancellationToken) =>
        RunAsync(
            () =>
            {
                var authorizationStatus = MapAuthorizationStatus(GetAuthorizationStatusNative());
                if (!IsAuthorized(authorizationStatus))
                {
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        authorizationStatus == NotificationAuthorizationStatus.Denied
                            ? "macOS notification permission is denied."
                            : "macOS notification permission is required.");
                }

                var sound = request.Sound ?? NotificationSoundSelection.System;
                if (!SoundIsReady(sound))
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus, "The selected notification sound is unavailable on this device.");
                var identifier = string.IsNullOrWhiteSpace(request.ActionId)
                    ? $"tapal-{Guid.NewGuid():N}"
                    : request.ActionId.Trim();
                var result = DeliverWithSoundNative(
                    identifier,
                    request.Title,
                    request.Body,
                    ActivationTargetToWireValue(request.ActivationTarget),
                    (int)sound.Mode,
                    sound.AssetName);
                return result switch
                {
                    0 => NotificationDeliveryResult.Delivered(authorizationStatus),
                    -2 => NotificationDeliveryResult.Indeterminate(
                        authorizationStatus,
                        "macOS may have accepted the notification request; its delivery status is uncertain."),
                    _ => NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not accept the notification request.")
                };
            },
            NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "The native macOS notification bridge is unavailable."),
            cancellationToken);

    public static Task<NotificationDeliveryResult> ScheduleAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken) =>
        RunAsync(
            () =>
            {
                var authorizationStatus = MapAuthorizationStatus(GetAuthorizationStatusNative());
                if (!IsAuthorized(authorizationStatus))
                {
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        authorizationStatus == NotificationAuthorizationStatus.Denied
                            ? "macOS notification permission is denied."
                            : "macOS notification permission is required.");
                }

                var identifier = request.Notification.ActionId?.Trim();
                if (string.IsNullOrWhiteSpace(identifier) || request.DeliverAtUtc <= DateTimeOffset.UtcNow)
                {
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "A future scheduled notification with a stable identifier is required.");
                }

                var attemptId = request.AttemptId;
                if (attemptId is not null &&
                    (!NativeNotificationContract.IsSafeScheduleAttemptId(attemptId) ||
                     !NativeNotificationContract.IsSafeScheduledIdentifier(
                         request.Notification.ActionId)))
                {
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "The scheduled notification attempt or identifier is invalid.");
                }

                var sound = request.Notification.Sound ?? NotificationSoundSelection.System;
                if (!SoundIsReady(sound))
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus, "The selected notification sound is unavailable on this device.");
                var result = attemptId is null
                    ? ScheduleWithSoundNative(
                        identifier,
                        request.Notification.Title,
                        request.Notification.Body,
                        ActivationTargetToWireValue(request.Notification.ActivationTarget),
                        request.DeliverAtUtc.ToUnixTimeMilliseconds(),
                        (int)sound.Mode,
                        sound.AssetName)
                    : ScheduleWithAttemptAndSoundNative(
                        identifier,
                        attemptId,
                        request.Notification.Title,
                        request.Notification.Body,
                        ActivationTargetToWireValue(request.Notification.ActivationTarget),
                        request.DeliverAtUtc.ToUnixTimeMilliseconds(),
                        (int)sound.Mode,
                        sound.AssetName);
                return result switch
                {
                    0 when attemptId is not null =>
                        NotificationDeliveryResult.Scheduled(authorizationStatus, attemptId),
                    0 => NotificationDeliveryResult.Delivered(authorizationStatus),
                    -2 => NotificationDeliveryResult.Indeterminate(
                        authorizationStatus,
                        "macOS may have accepted the scheduled notification; its ownership is uncertain.",
                        attemptId),
                    _ => NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not accept the scheduled notification request.")
                };
            },
            NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "The native macOS notification bridge is unavailable."),
            cancellationToken);

    public static Task<NotificationScheduleStatus> ProbeScheduledAsync(
        string identifier,
        string? attemptId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var unresolved = new NotificationScheduleStatus(
            NotificationScheduleOutcome.Indeterminate, identifier, attemptId);
        if (attemptId is null || !NativeNotificationContract.IsSafeScheduleAttemptId(attemptId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(unresolved);
        }

        return RunAsync(
            () => ProbeScheduledWithAttemptNative(identifier, attemptId) switch
            {
                1 => new NotificationScheduleStatus(
                    NotificationScheduleOutcome.Accepted, identifier, attemptId),
                2 => new NotificationScheduleStatus(
                    NotificationScheduleOutcome.Completed, identifier, attemptId),
                _ => unresolved
            },
            unresolved,
            cancellationToken);
    }

    public static Task<NotificationDeliveryResult> CancelScheduledAsync(
        string identifierPrefix,
        CancellationToken cancellationToken) =>
        RunAsync(
            () =>
            {
                if (string.IsNullOrWhiteSpace(identifierPrefix))
                {
                    return NotificationDeliveryResult.NotDelivered(
                        NotificationAuthorizationStatus.Unavailable,
                        "A scheduled-notification identifier prefix is required.");
                }

                var authorizationStatus = MapAuthorizationStatus(GetAuthorizationStatusNative());
                var result = RemovePendingWithPrefixNative(identifierPrefix.Trim());
                return result switch
                {
                    >= 0 => NotificationDeliveryResult.Delivered(authorizationStatus),
                    -2 => NotificationDeliveryResult.Indeterminate(
                        authorizationStatus,
                        "macOS has not confirmed whether pending notification requests were reconciled."),
                    _ => NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not reconcile pending notification requests.")
                };
            },
            NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "The native macOS notification bridge is unavailable."),
            cancellationToken);

    public static Task<NotificationDeliveryResult> SetBadgeCountAsync(
        int count,
        CancellationToken cancellationToken) =>
        RunAsync(
            () =>
            {
                var authorizationStatus = MapAuthorizationStatus(GetAuthorizationStatusNative());
                if (!IsAuthorized(authorizationStatus))
                {
                    return NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS badge permission is not available.");
                }

                return SetBadgeCountNative(Math.Max(0, count)) switch
                {
                    0 => NotificationDeliveryResult.Delivered(authorizationStatus),
                    -2 => NotificationDeliveryResult.Indeterminate(
                        authorizationStatus,
                        "macOS has not confirmed whether the badge was updated."),
                    _ => NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not accept the badge update.")
                };
            },
            NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "The native macOS notification bridge is unavailable."),
            cancellationToken);

    private static bool TryInitialize()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return false;
        }

        try
        {
            if (!NativeLibrary.TryLoad(
                    LibraryName,
                    Assembly.GetExecutingAssembly(),
                    DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories,
                    out _))
            {
                return false;
            }

            if (InitializeNative() != 0)
            {
                return false;
            }

            return SetActivationCallbackNative(ActivationCallback) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static async Task<T> RunAsync<T>(
        Func<T> action,
        T unavailableResult,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAvailable)
        {
            return unavailableResult;
        }

        try
        {
            return await Task.Run(action, cancellationToken);
        }
        catch (DllNotFoundException)
        {
            return unavailableResult;
        }
        catch (EntryPointNotFoundException)
        {
            return unavailableResult;
        }
        catch (BadImageFormatException)
        {
            return unavailableResult;
        }
    }

    private static bool TryFindSoundEntries()
    {
        if (!NativeLibrary.TryLoad(
                LibraryName,
                Assembly.GetExecutingAssembly(),
                DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories,
                out var handle)) return false;
        try
        {
            return NativeLibrary.TryGetExport(handle, "tapal_notifications_deliver_with_sound_v1", out _) &&
                NativeLibrary.TryGetExport(handle, "tapal_notifications_schedule_with_sound_v1", out _) &&
                NativeLibrary.TryGetExport(handle, "tapal_notifications_schedule_with_attempt_and_sound_v1", out _);
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    private static bool SoundIsReady(NotificationSoundSelection sound)
    {
        if (!sound.IsValid) return false;
        if (sound.Mode != NotificationSoundMode.Imported) return true;
        // The current desktop package is unsandboxed. Its user Library/Sounds
        // is shared with other same-UID apps, so imported names are not admitted.
        return false;
    }

    private static bool IsAuthorized(NotificationAuthorizationStatus status) =>
        status is
            NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral;

    private static NotificationAuthorizationStatus MapAuthorizationStatus(int status) =>
        status switch
        {
            0 => NotificationAuthorizationStatus.NotDetermined,
            1 => NotificationAuthorizationStatus.Denied,
            2 => NotificationAuthorizationStatus.Authorized,
            3 => NotificationAuthorizationStatus.Provisional,
            4 => NotificationAuthorizationStatus.Ephemeral,
            _ => NotificationAuthorizationStatus.Unavailable
        };

    private static string ActivationTargetToWireValue(NotificationActivationTarget target) =>
        target switch
        {
            NotificationActivationTarget.Mail => "mail",
            NotificationActivationTarget.CleaningAssistant => "cleaning",
            NotificationActivationTarget.Calendar => "calendar",
            NotificationActivationTarget.Tasks => "tasks",
            NotificationActivationTarget.AccountSettings => "account-settings",
            NotificationActivationTarget.MailSafety => "mail-safety",
            NotificationActivationTarget.NotificationSettings => "notification-settings",
            NotificationActivationTarget.Support => "support",
            _ => string.Empty
        };

    private static NotificationActivationTarget ActivationTargetFromWireValue(string? value) =>
        value switch
        {
            "mail" => NotificationActivationTarget.Mail,
            "cleaning" => NotificationActivationTarget.CleaningAssistant,
            "calendar" => NotificationActivationTarget.Calendar,
            "tasks" => NotificationActivationTarget.Tasks,
            "account-settings" => NotificationActivationTarget.AccountSettings,
            "mail-safety" => NotificationActivationTarget.MailSafety,
            "notification-settings" => NotificationActivationTarget.NotificationSettings,
            "support" => NotificationActivationTarget.Support,
            _ => NotificationActivationTarget.None
        };

    private static void OnNativeActivation(IntPtr targetPointer)
    {
        try
        {
            var target = ActivationTargetFromWireValue(Marshal.PtrToStringUTF8(targetPointer));
            if (target != NotificationActivationTarget.None)
            {
                Activated?.Invoke(target);
            }
        }
        catch
        {
            // Native callbacks must never unwind across the ABI boundary.
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeActivationCallback(IntPtr target);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_initialize")]
    private static extern int InitializeNative();

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_get_authorization_status")]
    private static extern int GetAuthorizationStatusNative();

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_request_authorization")]
    private static extern int RequestAuthorizationNative();

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_deliver")]
    private static extern int DeliverNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string activationTarget);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_schedule")]
    private static extern int ScheduleNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string activationTarget,
        long deliverAtUnixMilliseconds);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_schedule_with_attempt")]
    private static extern int ScheduleWithAttemptNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string attemptId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string activationTarget,
        long deliverAtUnixMilliseconds);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_deliver_with_sound_v1")]
    private static extern int DeliverWithSoundNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string activationTarget,
        int soundMode,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? soundName);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_schedule_with_sound_v1")]
    private static extern int ScheduleWithSoundNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string activationTarget,
        long deliverAtUnixMilliseconds,
        int soundMode,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? soundName);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_schedule_with_attempt_and_sound_v1")]
    private static extern int ScheduleWithAttemptAndSoundNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string attemptId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string activationTarget,
        long deliverAtUnixMilliseconds,
        int soundMode,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? soundName);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_probe_schedule_with_attempt")]
    private static extern int ProbeScheduledWithAttemptNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifier,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string attemptId);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_remove_pending_with_prefix")]
    private static extern int RemovePendingWithPrefixNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifierPrefix);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_set_activation_callback")]
    private static extern int SetActivationCallbackNative(NativeActivationCallback callback);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_set_badge_count")]
    private static extern int SetBadgeCountNative(long badgeCount);
}
