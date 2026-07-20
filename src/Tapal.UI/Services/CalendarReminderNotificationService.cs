using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record CalendarReminderNotificationDelivery(
    string Key,
    DateTimeOffset DeliveredAtUtc);

public sealed record CalendarReminderNotificationDocument(
    int SchemaVersion,
    IReadOnlyList<CalendarReminderNotificationDelivery> Deliveries);

public sealed class CalendarReminderNotificationService
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore privateStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CalendarReminderNotificationService(IPlatformServices platformServices)
    {
        var path = Path.Combine(platformServices.Paths.ConfigDirectory, "calendar-reminder-notifications.json");
        privateStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.calendar-reminder-notifications.key.v1",
            "tapal.calendar-reminder-notifications.v1");
    }

    public async Task<IReadOnlySet<string>> ListDeliveredKeysAsync(CancellationToken cancellationToken)
    {
        var deliveries = await ListDeliveriesAsync(cancellationToken);
        return deliveries
            .Select(delivery => delivery.Key)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.Ordinal);
    }

    public async Task MarkDeliveredAsync(
        IEnumerable<string> keys,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var existing = (await ListDeliveriesAsync(cancellationToken))
                .GroupBy(delivery => delivery.Key, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(delivery => delivery.DeliveredAtUtc).First())
                .ToDictionary(delivery => delivery.Key, StringComparer.Ordinal);

            foreach (var key in keys.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal))
            {
                existing[key] = new CalendarReminderNotificationDelivery(key, now);
            }

            await WriteAsync(
                existing.Values
                    .OrderByDescending(delivery => delivery.DeliveredAtUtc)
                    .Take(2_000)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<IReadOnlyList<CalendarReminderNotificationDelivery>> ListDeliveriesAsync(
        CancellationToken cancellationToken)
    {
        var document = await privateStore.LoadAsync<CalendarReminderNotificationDocument>(
            AppJsonSerializer.TypeInfo<CalendarReminderNotificationDocument>(JsonOptions),
            IsValidDocument,
            cancellationToken);
        return document?.Deliveries ?? [];
    }

    private async Task WriteAsync(
        IReadOnlyList<CalendarReminderNotificationDelivery> deliveries,
        CancellationToken cancellationToken)
    {
        var document = new CalendarReminderNotificationDocument(CurrentSchemaVersion, deliveries);
        await privateStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<CalendarReminderNotificationDocument>(JsonOptions),
            cancellationToken);
    }

    private static bool IsValidDocument(CalendarReminderNotificationDocument document) =>
        document.SchemaVersion == CurrentSchemaVersion &&
        document.Deliveries is not null &&
        document.Deliveries.Count <= 2_000 &&
        document.Deliveries.All(delivery => !string.IsNullOrWhiteSpace(delivery.Key));
}
