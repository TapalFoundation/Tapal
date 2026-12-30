using System.Globalization;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// One pure closed policy for both original source eligibility and the actual
// borrowed row. No imported lifetime, creation intent or native state survives.
public static class TaskRestoreProjection
{
    public const long FixedReceiverBytes = 256 * 1024 + 2 * 1024 * 1024;
    public const int RestoreOpenDescriptors = 24;
    public static long OutcomeStagingCharge(long rows)
    {
        if (rows < 0 || rows > TaskRestoreOutcomeCodec.MaximumRows)
            throw new InvalidDataException("The configured Task outcome count is invalid.");
        _ = ReceiverCharge(rows);
        static long Cipher(long plain) => checked(plain + 20 * ((plain + 65535) / 65536) + 41);
        return checked(2 * (2 * Cipher(TaskRestoreOutcomeCodec.HeaderMaximumBytes) +
            Cipher(TaskRestoreOutcomeCodec.MaximumPlaintext(SupportedRestoreTaskOutcomeRole.Precommit, rows))));
    }
    public static long ObserverCharge(long rows, int manifestItems)
    {
        if (manifestItems is < 1 or > ProfileTransferEnvelopeLimits.MaximumItems) throw new InvalidDataException("The Main observation count is invalid.");
        return checked(ReceiverCharge(rows) + 4096L * manifestItems + SupportedRestoreStorageFormat.RequiredMainObservationBytes);
    }
    // Funds each task or list record, including copied UTF16 content, target
    // DTO/maps/IDs, original task bindings plus priority/membership, catalogue
    // lookup entries, bounded physical readback text and outcome receipts.
    public const long MaximumReceiverBytesPerTask = 64 * 1024 + 128 * 1024;
    private static readonly string[] Columns =
    [
        "id", "title", "notes", "status", "created_at_utc", "updated_at_utc",
        "due_at_utc", "reminder_at_utc", "completed_at_utc", "source_message_id",
        "source_account_id", "source_message_subject", "source_sender",
        "writeback_review_state", "writeback_provider_account_id",
        "reminder_notified_at_utc", "native_scheduled_at_utc", "native_scheduled_for_utc",
        "reminder_version", "creation_operation_id", "source_account_incarnation_id",
        "source_message_local_incarnation_token", LocalTaskReferenceIdentity.RowIncarnationColumn
    ];
    public static bool HasOrdinaryTaskColumns(IEnumerable<string> names)
    {
        uint mask = 0;
        foreach (var name in names)
        {
            var index = Array.IndexOf(Columns, name);
            if (index < 0) index = name switch
            { "priority" => Columns.Length, "list_id" => Columns.Length + 1, _ => -1 };
            if (index < 0 || (mask & (1u << index)) != 0) return false;
            mask |= 1u << index;
        }
        var original = (1u << Columns.Length) - 1u;
        var priority = 1u << Columns.Length; var list = 1u << (Columns.Length + 1);
        return (mask & original) == original && ((mask & list) == 0 || (mask & priority) != 0);
    }
    public static long ReceiverCharge(long taskRows, long listRows = 0) => taskRows < 0 || listRows < 0 ?
        throw new InvalidDataException("The Task receiver count is invalid.") :
        checked(FixedReceiverBytes + checked(taskRows + listRows) * MaximumReceiverBytesPerTask);
    private static ProfileTransferDocumentValue Field(ProfileTransferTaskSqlRow row, string name)
    {
        foreach (var field in row.Content.Fields) if (field.Name == name) return field.Value;
        throw new InvalidDataException("The original Task field is unavailable.");
    }
    private static bool Text(ProfileTransferDocumentValue value, int maximum, bool nonempty = false) =>
        value.Kind == ProfileTransferDocumentValueKind.Text && value.Text is { } text &&
        text.Length <= maximum && !text.Contains('\0') && (!nonempty || !string.IsNullOrWhiteSpace(text));
    private static bool Null(ProfileTransferDocumentValue value) => value.Kind == ProfileTransferDocumentValueKind.Null;
    private static bool Omitted(ProfileTransferDocumentValue value, string category) => value.Kind == ProfileTransferDocumentValueKind.Excluded &&
        value.Text == category && value.Relationship is null && value.HistoricalKind is null &&
        value.Items.Count == 0 && value.Fields.Count == 0 &&
        value.ExcludedPresence is ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present;
    private static bool Instant(ProfileTransferDocumentValue value, bool nullable, out DateTimeOffset? instant)
    {
        instant = null;
        if (nullable && Null(value)) return true;
        if (!Text(value, 40) || !DateTimeOffset.TryParseExact(value.Text, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var parsed) || parsed.Offset != TimeSpan.Zero ||
            parsed.ToString("O", CultureInfo.InvariantCulture) != value.Text) return false;
        instant = parsed; return true;
    }
    public static bool IsOrdinaryLocalRow(ProfileTransferTaskSqlRow row)
    {
        if (row.Table != "local_tasks" || row.Content.Kind != ProfileTransferDocumentValueKind.Object ||
            row.Content.Fields.Count is < 23 or > 25) return false;
        var priorityCount = 0; var listCount = 0;
        foreach (var field in row.Content.Fields)
            if (field.Name == "priority")
            {
                priorityCount++;
                if (!Text(field.Value, 6) || !LocalTaskPriorityPolicy.TryParse(field.Value.Text, out _)) return false;
            }
        foreach (var field in row.Content.Fields)
            if (field.Name == "list_id")
            {
                listCount++;
                if (!Null(field.Value) && (!Text(field.Value, 42) || !LocalTaskListPolicy.IsId(field.Value.Text))) return false;
            }
        if (priorityCount > 1 || listCount > 1 || listCount != 0 && priorityCount != 1 ||
            row.Content.Fields.Count != Columns.Length + priorityCount + listCount) return false;
        foreach (var column in Columns)
        {
            var found = 0;
            foreach (var field in row.Content.Fields) if (field.Name == column) found++;
            if (found != 1) return false;
        }
        if (!Text(Field(row, "id"), 1000, true) || !Text(Field(row, "title"), 500, true) ||
            !Text(Field(row, "notes"), 8000) || !Text(Field(row, "status"), 20) ||
            Field(row, "status").Text is not ("Open" or "InProgress" or "Completed" or "Cancelled") ||
            !Text(Field(row, "writeback_review_state"), 20) || Field(row, "writeback_review_state").Text != "LocalOnly" ||
            !Instant(Field(row, "created_at_utc"), false, out _) ||
            !Instant(Field(row, "updated_at_utc"), false, out _) ||
            !Instant(Field(row, "due_at_utc"), true, out _) ||
            !Instant(Field(row, "completed_at_utc"), true, out var completed) ||
            (Field(row, "status").Text == "Completed") != completed.HasValue) return false;
        foreach (var name in Columns)
        {
            if (name is "id" or "title" or "notes" or "status" or "created_at_utc" or "updated_at_utc" or
                "due_at_utc" or "completed_at_utc" or "writeback_review_state") continue;
            var value = Field(row, name);
            if (name == LocalTaskReferenceIdentity.RowIncarnationColumn)
            { if (!Null(value) && !Omitted(value, LocalTaskReferenceIdentity.PortableBindingCategory)) return false; }
            else if (name == "reminder_version")
            { if (!Null(value)) return false; }
            else if (name is "source_account_incarnation_id" or "source_message_local_incarnation_token")
            { if (!Null(value)) return false; }
            else if (name == "creation_operation_id")
            {
                if (Null(value)) continue;
                if (value.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference ||
                    value.HistoricalKind != ProfileTransferDocumentRelationKind.TaskCreationEpisode || value.Text is not { } alias ||
                    !alias.StartsWith("archive-history/TaskCreationEpisode/", StringComparison.Ordinal) ||
                    !long.TryParse(alias.AsSpan("archive-history/TaskCreationEpisode/".Length), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var ordinal) || ordinal <= 0 ||
                    alias != "archive-history/TaskCreationEpisode/" + ordinal.ToString(CultureInfo.InvariantCulture)) return false;
            }
            else if (!Null(value)) return false;
        }
        return true;
    }
    public static string CopyOriginalId(ProfileTransferTaskSqlRow row)
    {
        if (!IsOrdinaryLocalRow(row)) throw new InvalidDataException("The original Task row is unsupported.");
        return new string(Field(row, "id").Text!.AsSpan());
    }
    public static LocalTaskItem CreateFreshContent(ProfileTransferTaskSqlRow row, string targetId, Func<string, string>? resolveList = null)
    {
        if (!IsOrdinaryLocalRow(row)) throw new InvalidDataException("The original Task row is unsupported.");
        Instant(Field(row, "created_at_utc"), false, out var created);
        Instant(Field(row, "updated_at_utc"), false, out var updated);
        Instant(Field(row, "due_at_utc"), true, out var due);
        Instant(Field(row, "completed_at_utc"), true, out var completed);
        var status = Field(row, "status").Text switch
        { "Open" => LocalTaskStatus.Open, "InProgress" => LocalTaskStatus.InProgress,
            "Completed" => LocalTaskStatus.Completed, "Cancelled" => LocalTaskStatus.Cancelled,
            _ => throw new InvalidDataException("The original Task status is unsupported.") };
        return new(targetId, new string(Field(row, "title").Text!.AsSpan()),
            new string(Field(row, "notes").Text!.AsSpan()), status, created!.Value, updated!.Value,
            DueAtUtc: due, CompletedAtUtc: completed)
        {
            Priority = row.Content.Fields.FirstOrDefault(field => field.Name == "priority") is { } priority
                ? LocalTaskPriorityPolicy.ParseStorage(priority.Value.Text!) : LocalTaskPriority.None,
            ListId = row.Content.Fields.FirstOrDefault(field => field.Name == "list_id")?.Value.Text is { } listId
                ? resolveList?.Invoke(listId) ?? throw new InvalidDataException("The original task list mapping is unavailable.") : null
        };
    }
    public static bool IsOrdinaryListRow(ProfileTransferTaskSqlRow row)
    {
        if (row.Table != "local_task_lists" || row.Content.Kind != ProfileTransferDocumentValueKind.Object ||
            row.Content.Fields.Count != LocalTaskListPolicy.StorageColumns.Count) return false;
        foreach (var name in LocalTaskListPolicy.StorageColumns)
            if (row.Content.Fields.Count(field => field.Name == name) != 1) return false;
        return Text(Field(row, "id"), 42) && LocalTaskListPolicy.IsId(Field(row, "id").Text) &&
            LocalTaskListPolicy.IsName(Field(row, "name").Text) && Field(row, "name").Kind == ProfileTransferDocumentValueKind.Text &&
            Instant(Field(row, "created_at_utc"), false, out _) &&
            Instant(Field(row, "updated_at_utc"), false, out _) &&
            Omitted(Field(row, "revision"), LocalTaskReferenceIdentity.PortableBindingCategory);
    }
    public static LocalTaskList CreateFreshListContent(ProfileTransferTaskSqlRow row, string id, string store)
    {
        if (!IsOrdinaryListRow(row) || !LocalTaskListPolicy.IsId(id) || !LocalTaskReferenceIdentity.IsNamespace(store))
            throw new InvalidDataException("The original task list is unsupported.");
        Instant(Field(row, "created_at_utc"), false, out var created);
        Instant(Field(row, "updated_at_utc"), false, out var updated);
        return new(id, new string(Field(row, "name").Text!.AsSpan()), created!.Value, updated!.Value, 1)
            { StoreIncarnationId = store };
    }
    public static string CopyOriginalListId(ProfileTransferTaskSqlRow row)
    {
        if (!IsOrdinaryListRow(row)) throw new InvalidDataException("The original task list is unsupported.");
        return new string(Field(row, "id").Text!.AsSpan());
    }

}
