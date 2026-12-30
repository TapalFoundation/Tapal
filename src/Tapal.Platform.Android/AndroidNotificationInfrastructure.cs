using System.Buffers.Binary;
using System.Security.Cryptography;
using Android.App;
using Android.Content;
using Android.OS;
using Tapal.Platform;

namespace Tapal.Platform.Android;

internal static partial class AndroidNotificationInfrastructure
{
    internal const string ChannelId = "tapal_reminders";
    internal const string OpenAction = "com.tapal.app.action.OPEN_NOTIFICATION";
    internal const string PublishAction = "com.tapal.app.action.PUBLISH_NOTIFICATION";
    internal const string TargetExtra = "tapal.notification.target";
    private const string IdentifierExtra = "tapal.notification.identifier";
    private const string GenerationExtra = "tapal.notification.generation";
    private const string PreferencesName = "tapal-native-notifications";
    private const string ScheduledIdentifiersKey = "scheduled-identifiers";
    private const string ScheduledSecretPrefix = "native-notification-schedule:";
    private const string PostNotificationsPermission = "android.permission.POST_NOTIFICATIONS";

    internal static void EnsureChannel(Context context)
    {
        var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (manager?.GetNotificationChannel(ChannelId) is not null)
        {
            return;
        }

        using var channel = new NotificationChannel(
            ChannelId,
            "Tapal reminders",
            NotificationImportance.Default)
        {
            Description = "Mail, task, account, safety, and cleanup reminders from Tapal.",
            LockscreenVisibility = NotificationVisibility.Private
        };
        channel.SetShowBadge(true);
        manager?.CreateNotificationChannel(channel);
    }

    internal static bool Publish(Context context, NotificationRequest request) =>
        Publish(context, request, out _);

    internal static bool Publish(
        Context context,
        NotificationRequest request,
        out bool nativePublishAdmitted)
    {
        nativePublishAdmitted = false;
        // A restored record must not turn Silent or Apple-only audio into an
        // audible alert on Android's user-owned channel.
        var sound = request.Sound ?? NotificationSoundSelection.System;
        if (!sound.IsValid || sound.Mode != NotificationSoundMode.System)
            return false;
        if (!CanPostNotifications(context))
        {
            return false;
        }

        var identifier = NativeNotificationContract.CreateIdentifier(request, "tapal.immediate.");
        using var builder = new Notification.Builder(context, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_notification)
            .SetContentTitle(request.Title)
            .SetContentText(request.Body)
            .SetStyle(new Notification.BigTextStyle().BigText(request.Body))
            .SetAutoCancel(true)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(true)
            .SetVisibility(NotificationVisibility.Private)
            .SetCategory(Notification.CategoryReminder)
            .SetContentIntent(CreateOpenPendingIntent(context, identifier, request.ActivationTarget));
        var notification = builder.Build();
        var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (manager is null)
        {
            return false;
        }

        var requestCode = RequestCode(identifier);
        nativePublishAdmitted = true;
        manager.Notify(requestCode, notification);
        return true;
    }

    internal static PendingIntent? CreateScheduledPendingIntent(
        Context context,
        string identifier,
        string generation,
        PendingIntentFlags flags)
    {
        using var intent = new Intent(context, typeof(AndroidNotificationPublisher));
        intent.SetAction(PublishAction);
        intent.SetData(global::Android.Net.Uri.Parse(
            $"tapal-notification://scheduled/{Uri.EscapeDataString(identifier)}/{generation}"));
        intent.PutExtra(IdentifierExtra, identifier);
        intent.PutExtra(GenerationExtra, generation);
        return PendingIntent.GetBroadcast(context, RequestCode(identifier + ":" + generation), intent, flags);
    }

    internal static bool TryReadScheduledNotification(
        Intent? intent,
        out string identifier,
        out string generation)
    {
        identifier = string.Empty;
        generation = string.Empty;
        if (intent is null || !string.Equals(intent.Action, PublishAction, StringComparison.Ordinal))
        {
            return false;
        }

        identifier = intent.GetStringExtra(IdentifierExtra)?.Trim() ?? string.Empty;
        generation = intent.GetStringExtra(GenerationExtra)?.Trim() ?? string.Empty;
        if (!IsSafeIdentifier(identifier) ||
            !IsSafeGeneration(generation) ||
            !string.Equals(
                intent.DataString,
                $"tapal-notification://scheduled/{Uri.EscapeDataString(identifier)}/{generation}",
                StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    internal static bool TryGetActivationTarget(
        Intent? intent,
        out NotificationActivationTarget target)
    {
        target = NotificationActivationTarget.None;
        if (intent is null || !string.Equals(intent.Action, OpenAction, StringComparison.Ordinal))
        {
            return false;
        }

        var rawTarget = intent.GetIntExtra(TargetExtra, (int)NotificationActivationTarget.None);
        if (!Enum.IsDefined(typeof(NotificationActivationTarget), rawTarget))
        {
            return false;
        }

        target = (NotificationActivationTarget)rawTarget;
        return target != NotificationActivationTarget.None;
    }

    internal static bool ScheduleAlarm(
        Context context,
        string identifier,
        string generation,
        ScheduledNotificationRequest request)
    {
        using var pendingIntent = CreateScheduledPendingIntent(
            context,
            identifier,
            generation,
            PendingIntentFlags.CancelCurrent | PendingIntentFlags.Immutable);
        var alarmManager = context.GetSystemService(Context.AlarmService) as AlarmManager;
        if (alarmManager is null || pendingIntent is null)
        {
            return false;
        }

        var deliverAtMilliseconds = Math.Max(
            DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds(),
            request.DeliverAtUtc.ToUnixTimeMilliseconds());
        alarmManager.SetAndAllowWhileIdle(
            AlarmType.RtcWakeup,
            deliverAtMilliseconds,
            pendingIntent);
        return true;
    }

    internal static bool CanPostNotifications(Context context)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            context.CheckSelfPermission(PostNotificationsPermission) !=
            global::Android.Content.PM.Permission.Granted)
        {
            return false;
        }

        EnsureChannel(context);
        var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
        var channel = manager?.GetNotificationChannel(ChannelId);
        return manager is not null &&
               manager.AreNotificationsEnabled() &&
               channel is not null &&
               channel.Importance != NotificationImportance.None;
    }

    private static PendingIntent CreateOpenPendingIntent(
        Context context,
        string identifier,
        NotificationActivationTarget target)
    {
        using var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(OpenAction);
        intent.SetData(global::Android.Net.Uri.Parse(
            $"tapal-notification://open/{Uri.EscapeDataString(identifier)}"));
        intent.PutExtra(TargetExtra, (int)target);
        intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(
                   context,
                   RequestCode(identifier),
                   intent,
                   PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)
               ?? throw new InvalidOperationException("Android could not create the notification action.");
    }

    private static int RequestCode(string identifier)
    {
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identifier));
        return BinaryPrimitives.ReadInt32BigEndian(digest) & int.MaxValue;
    }
}

[BroadcastReceiver(Enabled = true, Exported = false)]
public sealed class AndroidNotificationPublisher : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }
        var capturedIntent = new Intent(intent);
        var applicationContext = context.ApplicationContext ?? context;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                using (capturedIntent)
                    await AndroidNotificationInfrastructure.PublishScheduledAsync(
                        applicationContext, capturedIntent);
            }
            catch
            {
                // Android may redeliver; ownership remains in the durable registry.
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}

[BroadcastReceiver(Enabled = true, Exported = false, DirectBootAware = false)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public sealed class AndroidNotificationRestoreReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null ||
            intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced))
        {
            return;
        }

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                AndroidNotificationInfrastructure.EnsureChannel(context);
                await AndroidNotificationInfrastructure.RestoreScheduledNotificationsAsync(
                    context,
                    CancellationToken.None);
            }
            catch
            {
                // Keep committed ownership for a later application-start retry.
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
