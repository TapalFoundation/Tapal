using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum MailReminderKind
{
    Snooze,
    FollowUp
}

public sealed record MailReminder(
    string Id,
    string MessageId,
    string AccountId,
    string Subject,
    string Sender,
    MailReminderKind Kind,
    DateTimeOffset DueAtUtc,
    DateTimeOffset CreatedAtUtc,
    bool IsCompleted,
    string Note,
    DateTimeOffset? NotifiedAtUtc = null,
    DateTimeOffset? NativeScheduledAtUtc = null,
    DateTimeOffset? NativeScheduledForUtc = null);

public sealed record MailReminderDocument(
    int SchemaVersion,
    IReadOnlyList<MailReminder> Reminders);

public sealed class MailReminderService
{
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public MailReminderService(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "mail-reminders.json"),
            "tapal.mail-reminders.key.v1",
            "Tapal.MailReminders.v1");
    }

    public async Task<IReadOnlyList<MailReminder>> ListOpenAsync(CancellationToken cancellationToken)
    {
        var reminders = await ListAllAsync(cancellationToken);
        return reminders
            .Where(reminder => !reminder.IsCompleted)
            .OrderBy(reminder => reminder.DueAtUtc)
            .ToArray();
    }

    public async Task<MailReminder?> FindOpenForMessageAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        var reminders = await ListOpenAsync(cancellationToken);
        return reminders.FirstOrDefault(reminder =>
            string.Equals(reminder.MessageId, messageId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<MailReminder> SaveAsync(
        string messageId,
        string accountId,
        string subject,
        string sender,
        MailReminderKind kind,
        DateTimeOffset dueAtUtc,
        string note,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var id = $"{kind.ToString().ToLowerInvariant()}-{messageId}";
            var reminder = new MailReminder(
                id,
                messageId,
                accountId,
                subject,
                sender,
                kind,
                dueAtUtc.ToUniversalTime(),
                DateTimeOffset.UtcNow,
                IsCompleted: false,
                note.Trim(),
                NotifiedAtUtc: null,
                NativeScheduledAtUtc: null,
                NativeScheduledForUtc: null);
            var reminders = (await ListAllAsync(cancellationToken))
                .Where(existing => !string.Equals(existing.Id, id, StringComparison.OrdinalIgnoreCase))
                .Append(reminder)
                .OrderBy(existing => existing.IsCompleted)
                .ThenBy(existing => existing.DueAtUtc)
                .ToArray();

            await WriteAsync(reminders, cancellationToken);
            return reminder;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task CompleteAsync(string reminderId, CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var reminders = (await ListAllAsync(cancellationToken))
                .Select(reminder => string.Equals(reminder.Id, reminderId, StringComparison.OrdinalIgnoreCase)
                    ? reminder with
                    {
                        IsCompleted = true,
                        NativeScheduledAtUtc = null,
                        NativeScheduledForUtc = null
                    }
                    : reminder)
                .ToArray();
            await WriteAsync(reminders, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task MarkNotifiedAsync(
        IReadOnlyCollection<string> reminderIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var ids = reminderIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0)
        {
            return;
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var reminders = (await ListAllAsync(cancellationToken))
                .Select(reminder => ids.Contains(reminder.Id) && !reminder.IsCompleted
                    ? reminder with
                    {
                        NotifiedAtUtc = notifiedAtUtc.ToUniversalTime(),
                        NativeScheduledAtUtc = null,
                        NativeScheduledForUtc = null
                    }
                    : reminder)
                .ToArray();
            await WriteAsync(reminders, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task ReplaceNativeScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByReminderId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedReminderIds,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            retainedReminderIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalized = scheduledForByReminderId
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.ToUniversalTime(),
                    StringComparer.OrdinalIgnoreCase);
            var reminders = (await ListAllAsync(cancellationToken))
                .Select(reminder =>
                {
                    if (reminder.IsCompleted || reminder.NotifiedAtUtc is not null)
                    {
                        return reminder with
                        {
                            NativeScheduledAtUtc = null,
                            NativeScheduledForUtc = null
                        };
                    }

                    if (normalized.TryGetValue(reminder.Id, out var scheduledForUtc))
                    {
                        return reminder with
                        {
                            NativeScheduledAtUtc = acceptedAtUtc.ToUniversalTime(),
                            NativeScheduledForUtc = scheduledForUtc
                        };
                    }

                    return retainedReminderIds.Contains(reminder.Id)
                        ? reminder
                        : reminder with
                        {
                            NativeScheduledAtUtc = null,
                            NativeScheduledForUtc = null
                        };
                })
                .ToArray();
            await WriteAsync(reminders, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<IReadOnlyList<MailReminder>> ListAllAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<MailReminderDocument>(
            AppJsonSerializer.TypeInfo<MailReminderDocument>(JsonOptions),
            value =>
                value.SchemaVersion is 1 or CurrentSchemaVersion &&
                value.Reminders is not null,
            cancellationToken);
        if (document is null)
        {
            return [];
        }

        if (document.SchemaVersion == CurrentSchemaVersion)
        {
            return document.Reminders;
        }

        var migrated = document.Reminders
            .Select(reminder => reminder with
            {
                NativeScheduledAtUtc = null,
                NativeScheduledForUtc = null
            })
            .ToArray();
        await WriteAsync(migrated, cancellationToken);
        return migrated;
    }

    private async Task WriteAsync(
        IReadOnlyList<MailReminder> reminders,
        CancellationToken cancellationToken)
    {
        var document = new MailReminderDocument(CurrentSchemaVersion, reminders);
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<MailReminderDocument>(JsonOptions),
            cancellationToken);
    }
}
