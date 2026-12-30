using Tapal.Core.Domain;

namespace Tapal.App.Services;

internal static class LocalTaskCreationIdentity
{
    public static string? Normalize(LocalTaskDraft draft)
    {
        if (draft.CreationOperationId is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(draft.CreationOperationId) ||
            !string.IsNullOrWhiteSpace(draft.Id) ||
            !Guid.TryParse(draft.CreationOperationId, out var operationId) ||
            operationId == Guid.Empty)
        {
            throw new ArgumentException(
                "A creation operation ID must be a nonempty GUID and can only be used for a new task.",
                nameof(draft));
        }

        return operationId.ToString("N");
    }

    public static string TaskId(string normalizedOperationId) =>
        $"task-{normalizedOperationId}";

    public static bool Matches(LocalTaskItem task, string normalizedOperationId) =>
        string.Equals(task.Id, TaskId(normalizedOperationId), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(task.CreationOperationId, normalizedOperationId, StringComparison.Ordinal);

    public static bool MatchesDraft(LocalTaskItem task, LocalTaskDraft draft) =>
        string.Equals(task.Title, draft.Title.Trim(), StringComparison.Ordinal) &&
        string.Equals(task.Notes, (draft.Notes ?? string.Empty).Trim(), StringComparison.Ordinal) &&
        task.Status == draft.Status &&
        task.Priority == LocalTaskPriorityPolicy.Resolve(draft.Priority) &&
        LocalTaskListPolicy.MatchesCreation(task, draft) &&
        task.DueAtUtc == draft.DueAtUtc?.ToUniversalTime() &&
        task.ReminderAtUtc == draft.ReminderAtUtc?.ToUniversalTime() &&
        string.Equals(task.SourceMessageId, NormalizeSource(draft.SourceMessageId), StringComparison.Ordinal) &&
        string.Equals(task.SourceAccountId, NormalizeSource(draft.SourceAccountId), StringComparison.Ordinal) &&
        string.Equals(task.SourceMessageSubject, NormalizeSource(draft.SourceMessageSubject), StringComparison.Ordinal) &&
        string.Equals(task.SourceSender, NormalizeSource(draft.SourceSender), StringComparison.Ordinal) &&
        LocalTaskSourceIdentity.MatchesCreateDraft(task, draft);

    private static string? NormalizeSource(string? source)
    {
        var trimmed = source?.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            ? null
            : trimmed[..Math.Min(trimmed.Length, 1_000)];
    }
}

public sealed class LocalTaskCreateReplayConflictException : IOException
{
    public LocalTaskCreateReplayConflictException(string taskId, string creationOperationId)
        : base("An earlier save created this task with different details. Open the saved task and apply the current edits there; creating again would duplicate it.")
    {
        TaskId = taskId;
        CreationOperationId = creationOperationId;
    }

    public string TaskId { get; }
    public string CreationOperationId { get; }
}

/// <summary>
/// A keyed task creation was attempted and its durable outcome needs attention.
/// Retrying with the same creation operation ID cannot create a second live task
/// while its committed task remains. Deleting that task removes this protection.
/// </summary>
public sealed class LocalTaskCreateOutcomeException : IOException
{
    public LocalTaskCreateOutcomeException(
        string taskId,
        string creationOperationId,
        bool committed,
        Exception innerException)
        : base(committed
            ? "The task was saved, but local storage could not finish its recovery or permission work. Retry the same save after checking storage."
            : "The task save outcome is uncertain. Retry the same save after checking storage; its creation ID prevents a duplicate.",
            innerException)
    {
        TaskId = taskId;
        CreationOperationId = creationOperationId;
        Committed = committed;
    }

    public string TaskId { get; }
    public string CreationOperationId { get; }
    public bool Committed { get; }
}
