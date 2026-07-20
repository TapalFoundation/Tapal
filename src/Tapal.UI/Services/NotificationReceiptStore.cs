using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum NotificationReceiptStatus
{
    Scheduled,
    Delivered,
    Suppressed,
    PermissionRequired,
    DeliveryFailed
}

public enum NotificationReceiptReasonCode
{
    ExplicitRequest,
    Critical,
    AccountPolicy,
    SenderPolicy,
    SavedPolicy,
    CategoryDisabled,
    FocusMode,
    QuietHours,
    PermissionNotDetermined,
    PermissionDenied,
    PlatformUnavailable,
    NativeScheduled,
    CapacityLimit,
    NativeRejected
}

public sealed record NotificationReceiptDraft(
    string EventKey,
    NotificationPolicyCategory Category,
    NotificationReceiptStatus Status,
    NotificationReceiptReasonCode ReasonCode,
    string PrivacyMode,
    string Route,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool IsUserInitiated,
    DateTimeOffset OccurredAtUtc);

public sealed record NotificationReceipt(
    string Id,
    string EventFingerprint,
    NotificationPolicyCategory Category,
    NotificationReceiptStatus Status,
    NotificationReceiptReasonCode ReasonCode,
    string Reason,
    string PrivacyMode,
    string Route,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool IsUserInitiated,
    DateTimeOffset OccurredAtUtc);

public sealed record NotificationReceiptDocument(
    int SchemaVersion,
    IReadOnlyList<NotificationReceipt> Receipts);

public sealed class NotificationReceiptStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxReceipts = 2_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public NotificationReceiptStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "notification-receipts.json");
    }

    public async Task<bool> RecordAsync(
        NotificationReceiptDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.EventKey);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var receipt = CreateReceipt(draft);
            var receipts = (await ListRecentCoreAsync(cancellationToken))
                .Where(existing => !string.Equals(existing.Id, receipt.Id, StringComparison.Ordinal))
                .Append(receipt)
                .OrderByDescending(existing => existing.OccurredAtUtc)
                .Take(MaxReceipts)
                .ToArray();
            return await TryWriteAsync(receipts, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<NotificationReceipt>> ListRecentAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var receipts = await ListRecentCoreAsync(cancellationToken);
        return receipts
            .OrderByDescending(receipt => receipt.OccurredAtUtc)
            .Take(Math.Clamp(limit, 1, MaxReceipts))
            .ToArray();
    }

    public static NotificationReceiptReasonCode FromPolicyReason(
        NotificationPolicyReasonCode reasonCode) =>
        reasonCode switch
        {
            NotificationPolicyReasonCode.ExplicitRequest => NotificationReceiptReasonCode.ExplicitRequest,
            NotificationPolicyReasonCode.Critical => NotificationReceiptReasonCode.Critical,
            NotificationPolicyReasonCode.AccountPolicy => NotificationReceiptReasonCode.AccountPolicy,
            NotificationPolicyReasonCode.CategoryDisabled => NotificationReceiptReasonCode.CategoryDisabled,
            NotificationPolicyReasonCode.FocusMode => NotificationReceiptReasonCode.FocusMode,
            NotificationPolicyReasonCode.QuietHours => NotificationReceiptReasonCode.QuietHours,
            _ => NotificationReceiptReasonCode.SavedPolicy
        };

    private async Task<IReadOnlyList<NotificationReceipt>> ListRecentCoreAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            var document = AppJsonSerializer.Deserialize<NotificationReceiptDocument>(text, JsonOptions);
            return document?.SchemaVersion == CurrentSchemaVersion
                ? document.Receipts
                : [];
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return [];
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<NotificationReceipt> receipts,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new NotificationReceiptDocument(CurrentSchemaVersion, receipts);
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
                cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static NotificationReceipt CreateReceipt(NotificationReceiptDraft draft)
    {
        var eventFingerprint = Fingerprint(draft.EventKey);
        var privacyMode = NotificationPreferenceService.NormalizePrivacyMode(draft.PrivacyMode);
        var route = NormalizeRoute(draft.Route);
        var id = Fingerprint(
            $"{eventFingerprint}|{draft.Category}|{draft.Status}|{draft.ReasonCode}|{privacyMode}|{route}|{draft.AuthorizationStatus}|{draft.IsUserInitiated}");
        return new NotificationReceipt(
            id,
            eventFingerprint,
            draft.Category,
            draft.Status,
            draft.ReasonCode,
            DescribeReason(draft.ReasonCode),
            privacyMode,
            route,
            draft.AuthorizationStatus,
            draft.IsUserInitiated,
            draft.OccurredAtUtc.ToUniversalTime());
    }

    private static string DescribeReason(NotificationReceiptReasonCode reasonCode) =>
        reasonCode switch
        {
            NotificationReceiptReasonCode.ExplicitRequest => "The user explicitly requested this notification.",
            NotificationReceiptReasonCode.Critical => "A critical integrity event remained eligible.",
            NotificationReceiptReasonCode.AccountPolicy => "The account notification mode held this notification.",
            NotificationReceiptReasonCode.SenderPolicy => "The saved sender interruption kept this new-mail alert in Tapal.",
            NotificationReceiptReasonCode.SavedPolicy => "The saved notification policy allowed delivery.",
            NotificationReceiptReasonCode.CategoryDisabled => "The notification category is disabled.",
            NotificationReceiptReasonCode.FocusMode => "The saved Focus mode held this notification.",
            NotificationReceiptReasonCode.QuietHours => "Quiet hours held this notification.",
            NotificationReceiptReasonCode.PermissionNotDetermined => "macOS notification permission has not been requested.",
            NotificationReceiptReasonCode.PermissionDenied => "macOS notification permission is denied.",
            NotificationReceiptReasonCode.PlatformUnavailable => "Native notification delivery is unavailable.",
            NotificationReceiptReasonCode.NativeScheduled => "macOS accepted this future notification schedule.",
            NotificationReceiptReasonCode.CapacityLimit => "The bounded native schedule kept this reminder in Tapal.",
            _ => "macOS did not accept the notification request."
        };

    private static string NormalizeRoute(string route)
    {
        var normalized = route.Trim().ToLowerInvariant();
        return normalized switch
        {
            "calendar" => "calendar",
            "mail" => "mail",
            "tasks" => "tasks",
            "accounts" => "accounts",
            "outbox" => "outbox",
            "clean" => "clean",
            "settings" => "settings",
            _ => "app"
        };
    }

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
