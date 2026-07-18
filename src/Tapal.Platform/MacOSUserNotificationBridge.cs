using System.Reflection;
using System.Runtime.InteropServices;

namespace Tapal.Platform;

internal static class MacOSUserNotificationBridge
{
    private const string LibraryName = "libTapalNotifications.dylib";
    private static readonly NativeActivationCallback ActivationCallback = OnNativeActivation;
    private static readonly Lazy<bool> IsInitialized = new(TryInitialize);

    public static bool IsAvailable => IsInitialized.Value;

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

                var identifier = string.IsNullOrWhiteSpace(request.ActionId)
                    ? $"tapal-{Guid.NewGuid():N}"
                    : request.ActionId.Trim();
                var result = DeliverNative(
                    identifier,
                    request.Title,
                    request.Body,
                    ActivationTargetToWireValue(request.ActivationTarget));
                return result == 0
                    ? NotificationDeliveryResult.Delivered(authorizationStatus)
                    : NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not accept the notification request.");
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

                var result = ScheduleNative(
                    identifier,
                    request.Notification.Title,
                    request.Notification.Body,
                    ActivationTargetToWireValue(request.Notification.ActivationTarget),
                    request.DeliverAtUtc.ToUnixTimeMilliseconds());
                return result == 0
                    ? NotificationDeliveryResult.Delivered(authorizationStatus)
                    : NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not accept the scheduled notification request.");
            },
            NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "The native macOS notification bridge is unavailable."),
            cancellationToken);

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
                return result >= 0
                    ? NotificationDeliveryResult.Delivered(authorizationStatus)
                    : NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not reconcile pending notification requests.");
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

                return SetBadgeCountNative(Math.Max(0, count)) == 0
                    ? NotificationDeliveryResult.Delivered(authorizationStatus)
                    : NotificationDeliveryResult.NotDelivered(
                        authorizationStatus,
                        "macOS did not accept the badge update.");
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

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_remove_pending_with_prefix")]
    private static extern int RemovePendingWithPrefixNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string identifierPrefix);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_set_activation_callback")]
    private static extern int SetActivationCallbackNative(NativeActivationCallback callback);

    [DllImport(LibraryName, EntryPoint = "tapal_notifications_set_badge_count")]
    private static extern int SetBadgeCountNative(long badgeCount);
}
