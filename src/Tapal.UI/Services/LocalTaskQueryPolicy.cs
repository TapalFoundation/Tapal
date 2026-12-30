// SPDX-License-Identifier: Apache-2.0
// Copyright Tapal contributors
using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// One app-owned query plan for both stores. Each clause retains its managed
// predicate and SQL representation together; neither adapter chooses policy.
// This pure plan owns no task storage, actor, page, reminder or source lifetime.
internal sealed class LocalTaskQueryPolicy
{
    private readonly IReadOnlyList<(Func<LocalTaskItem, bool> Matches, string Sql)> clauses;
    private readonly IReadOnlyList<(string Name, object Value)> parameters;
    private readonly bool remindersFirst;

    private LocalTaskQueryPolicy(List<(Func<LocalTaskItem, bool>, string)> clauses,
        List<(string Name, object Value)> parameters, bool remindersFirst)
    {
        this.clauses = clauses.AsReadOnly();
        this.parameters = parameters.AsReadOnly();
        this.remindersFirst = remindersFirst;
    }

    internal static LocalTaskQueryPolicy Capture(LocalTaskQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Priority is { } requested) _ = LocalTaskPriorityPolicy.Resolve(requested);
        var clauses = new List<(Func<LocalTaskItem, bool>, string)>();
        var parameters = new List<(string Name, object Value)>();
        void Add(Func<LocalTaskItem, bool> matches, string sql, string? name = null, object? value = null)
        {
            clauses.Add((matches, sql));
            if (name is not null) parameters.Add((name, value!));
        }
        if (query.ExactReference is { } supplied)
        {
            var exact = LocalTaskReferenceIdentity.Capture(supplied);
            Add(task => LocalTaskReferenceIdentity.Matches(exact, task),
                "t.id COLLATE TAPAL_TASK_ORDINAL = $exactTaskId AND " +
                "t." + LocalTaskReferenceIdentity.RowIncarnationColumn + " = $exactTaskIncarnation AND " +
                "EXISTS (SELECT 1 FROM local_task_metadata WHERE key = $exactTaskNamespaceKey " +
                "AND value COLLATE BINARY = $exactTaskNamespace)");
            parameters.Add(("$exactTaskId", exact.TaskId));
            parameters.Add(("$exactTaskIncarnation", exact.Incarnation.ToString(CultureInfo.InvariantCulture)));
            parameters.Add(("$exactTaskNamespaceKey", LocalTaskReferenceIdentity.StoreMetadataKey));
            parameters.Add(("$exactTaskNamespace", exact.TaskStoreIncarnationId));
        }
        if (!query.IncludeClosed || query.PendingRemindersOnly)
            Add(task => task.Status is LocalTaskStatus.Open or LocalTaskStatus.InProgress,
                "t.status IN ('Open', 'InProgress')");
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var search = query.SearchText.Trim();
            // Preserve contiguous .NET OrdinalIgnoreCase substring semantics,
            // including punctuation/infixes; this is not an FTS token search.
            Add(task => task.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    task.Notes.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    (task.SourceMessageSubject?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (task.SourceSender?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false),
                "(tapal_task_contains_ordinal_nocase(t.title, $search) OR " +
                "tapal_task_contains_ordinal_nocase(t.notes, $search) OR " +
                "tapal_task_contains_ordinal_nocase(t.source_message_subject, $search) OR " +
                "tapal_task_contains_ordinal_nocase(t.source_sender, $search))", "$search", search);
        }
        if (query.Status is { } status)
            Add(task => task.Status == status, "t.status = $taskStatus", "$taskStatus", status.ToString());
        if (query.Priority is { } priority)
            Add(task => task.Priority == priority, "t.priority = $priority", "$priority", priority.ToString());
        if (query.List is { } list)
        {
            if (list.ListId is { } id)
            {
                if (!LocalTaskListPolicy.IsId(id)) throw new ArgumentException("The task list filter is unsupported.");
                Add(task => LocalTaskListPolicy.MatchesQuery(task, list), "t.list_id = $taskList", "$taskList", id);
            }
            else Add(task => LocalTaskListPolicy.MatchesQuery(task, list), "t.list_id IS NULL");
        }
        if (query.DueAtOrAfterUtc is { } dueAfter)
            Add(task => task.DueAtUtc >= dueAfter, "t.due_at_utc >= $dueAtOrAfter", "$dueAtOrAfter", Instant(dueAfter));
        if (query.DueBeforeUtc is { } dueBefore)
            Add(task => task.DueAtUtc < dueBefore, "t.due_at_utc < $dueBefore", "$dueBefore", Instant(dueBefore));
        if (query.PendingRemindersOnly)
            Add(task => task.ReminderAtUtc is not null && task.ReminderNotifiedAtUtc is null,
                "t.reminder_at_utc IS NOT NULL AND t.reminder_notified_at_utc IS NULL");
        if (query.ReminderAtOrBeforeUtc is { } reminderBefore)
            Add(task => task.ReminderAtUtc <= reminderBefore, "t.reminder_at_utc <= $reminderBefore", "$reminderBefore", Instant(reminderBefore));
        if (query.ReminderAfterUtc is { } reminderAfter)
            Add(task => task.ReminderAtUtc > reminderAfter, "t.reminder_at_utc > $reminderAfter", "$reminderAfter", Instant(reminderAfter));
        if (query.NativeSchedule == LocalTaskNativeScheduleFilter.Scheduled)
            Add(task => task.NativeReminderScheduledAtUtc is not null, "t.native_scheduled_at_utc IS NOT NULL");
        else if (query.NativeSchedule == LocalTaskNativeScheduleFilter.Unscheduled)
            Add(task => task.NativeReminderScheduledAtUtc is null, "t.native_scheduled_at_utc IS NULL");
        return new(clauses, parameters, query.PendingRemindersOnly);
    }

    internal IEnumerable<LocalTaskItem> Apply(IEnumerable<LocalTaskItem> tasks)
    {
        var filtered = tasks;
        foreach (var clause in clauses) filtered = filtered.Where(clause.Matches);
        return remindersFirst
            ? filtered.OrderBy(task => task.ReminderAtUtc).ThenBy(task => task.Id, StringComparer.Ordinal)
            : filtered.OrderBy(task => task.Status is LocalTaskStatus.Completed or LocalTaskStatus.Cancelled)
                .ThenBy(task => task.DueAtUtc is null).ThenBy(task => task.DueAtUtc)
                .ThenByDescending(task => task.UpdatedAtUtc).ThenBy(task => task.Id, StringComparer.Ordinal);
    }

    internal (string From, string Where, IReadOnlyList<(string Name, object Value)> Parameters) Sql =>
        ("FROM local_tasks t", clauses.Count == 0 ? string.Empty :
            "WHERE " + string.Join(" AND ", clauses.Select(clause => clause.Sql)), parameters);
    internal string SqlOrder => remindersFirst
        ? "t.reminder_at_utc ASC, t.id COLLATE TAPAL_TASK_ORDINAL ASC"
        : "CASE WHEN t.status IN ('Completed', 'Cancelled') THEN 1 ELSE 0 END, " +
            "t.due_at_utc IS NULL, t.due_at_utc ASC, t.updated_at_utc DESC, " +
            "t.id COLLATE TAPAL_TASK_ORDINAL ASC";
    private static string Instant(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
