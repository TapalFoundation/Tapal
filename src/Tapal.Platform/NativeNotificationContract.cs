using System.Text;

namespace Tapal.Platform;

public static class NativeNotificationContract
{
    public const string RoutePrefix = "tapal.route.";
    public const int MaximumIdentifierLength = 128;
    public const int MaximumScheduledRecordLength = 16_384;
    private const byte LegacyScheduledRecordVersion = 1;
    private const byte AttemptScheduledRecordVersion = 2;
    private const byte SoundScheduledRecordVersion = 3;

    public static bool IsSafeScheduleAttemptId(string? attemptId) =>
        attemptId is { Length: 32 } && attemptId.All(character =>
            char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    public static bool IsSafeScheduledIdentifier(string? identifier) =>
        IsSafeIdentifier(identifier);

    public static string CreateIdentifier(NotificationRequest request, string fallbackPrefix)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackPrefix);

        var actionId = request.ActionId?.Trim();
        return IsSafeIdentifier(actionId)
            ? actionId!
            : $"{fallbackPrefix}{Guid.NewGuid():N}";
    }

    public static string EncodeTarget(NotificationActivationTarget target) =>
        $"{RoutePrefix}{(int)target}";

    public static bool TryDecodeTarget(string? value, out NotificationActivationTarget target)
    {
        target = NotificationActivationTarget.None;
        if (string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith(RoutePrefix, StringComparison.Ordinal) ||
            !int.TryParse(value.AsSpan(RoutePrefix.Length), out var raw) ||
            !Enum.IsDefined(typeof(NotificationActivationTarget), raw))
        {
            return false;
        }

        target = (NotificationActivationTarget)raw;
        return target != NotificationActivationTarget.None;
    }

    public static string EncodeScheduledRecord(ScheduledNotificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateNotification(request.Notification);
        if (request.AttemptId is not null &&
            (!IsSafeScheduleAttemptId(request.AttemptId) ||
             !IsSafeScheduledIdentifier(request.Notification.ActionId)))
            throw new ArgumentException(
                "A caller-issued attempt requires a safe, exact notification identifier.", nameof(request));

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(SoundScheduledRecordVersion);
            writer.Write(request.DeliverAtUtc.ToUniversalTime().ToUnixTimeMilliseconds());
            writer.Write((int)request.Notification.ActivationTarget);
            writer.Write(request.Notification.Title);
            writer.Write(request.Notification.Body);
            writer.Write(request.Notification.ActionId is not null);
            if (request.Notification.ActionId is not null)
            {
                writer.Write(request.Notification.ActionId);
            }
            writer.Write(request.AttemptId is not null);
            if (request.AttemptId is not null)
            {
                writer.Write(request.AttemptId);
            }
            var sound = request.Notification.Sound ?? NotificationSoundSelection.System;
            writer.Write((byte)sound.Mode);
            writer.Write(sound.AssetName is not null);
            if (sound.AssetName is not null)
            {
                writer.Write(sound.AssetName);
            }
        }

        if (stream.Length > MaximumScheduledRecordLength)
        {
            throw new ArgumentException("The scheduled notification record is too large.", nameof(request));
        }

        return Convert.ToBase64String(stream.ToArray());
    }

    public static bool TryDecodeScheduledRecord(
        string? encoded,
        out ScheduledNotificationRequest? request)
    {
        request = null;
        var maximumEncodedLength = ((MaximumScheduledRecordLength + 2) / 3) * 4;
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > maximumEncodedLength)
        {
            return false;
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return false;
        }

        if (payload.Length == 0 || payload.Length > MaximumScheduledRecordLength)
        {
            return false;
        }

        try
        {
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            var version = reader.ReadByte();
            if (version is not (LegacyScheduledRecordVersion or AttemptScheduledRecordVersion or
                SoundScheduledRecordVersion))
            {
                return false;
            }

            var deliverAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64());
            var rawTarget = reader.ReadInt32();
            if (!Enum.IsDefined(typeof(NotificationActivationTarget), rawTarget))
            {
                return false;
            }

            var title = reader.ReadString();
            var body = reader.ReadString();
            var actionId = reader.ReadBoolean() ? reader.ReadString() : null;
            var attemptId = version switch
            {
                AttemptScheduledRecordVersion => reader.ReadString(),
                SoundScheduledRecordVersion => reader.ReadBoolean() ? reader.ReadString() : null,
                _ => null
            };
            var sound = version == SoundScheduledRecordVersion
                ? new NotificationSoundSelection(
                    (NotificationSoundMode)reader.ReadByte(),
                    reader.ReadBoolean() ? reader.ReadString() : null)
                : NotificationSoundSelection.System;
            if (!sound.IsValid || attemptId is not null && !IsSafeScheduleAttemptId(attemptId))
            {
                return false;
            }
            if (stream.Position != stream.Length)
            {
                return false;
            }

            var notification = new NotificationRequest(
                title,
                body,
                actionId,
                (NotificationActivationTarget)rawTarget,
                sound);
            ValidateNotification(notification);
            if (attemptId is not null && !IsSafeScheduledIdentifier(notification.ActionId))
            {
                return false;
            }
            request = new ScheduledNotificationRequest(notification, deliverAtUtc, attemptId);
            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or EndOfStreamException or FormatException or IOException)
        {
            return false;
        }
    }

    private static void ValidateNotification(NotificationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Title) ||
            request.Title.Length > 256 ||
            string.IsNullOrWhiteSpace(request.Body) ||
            request.Body.Length > 2048 ||
            (request.ActionId is not null && !IsSafeIdentifier(request.ActionId)) ||
            !Enum.IsDefined(request.ActivationTarget) ||
            !(request.Sound ?? NotificationSoundSelection.System).IsValid)
        {
            throw new ArgumentException("A valid bounded notification is required.", nameof(request));
        }
    }

    private static bool IsSafeIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaximumIdentifierLength &&
        value.All(character =>
            char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '_' or '-');
}
