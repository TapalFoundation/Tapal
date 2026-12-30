using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

public sealed record LocalTaskList(string Id, string Name, DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc, long Revision)
{
    // Unknown after declared older-copy recovery; never inferred from the ID.
    public string? StoreIncarnationId { get; init; }
}
public sealed record LocalTaskListDraft(string Name, string CreationOperationId);
public sealed record LocalTaskListAssignment(string? ListId, LocalTaskList? Expected = null);
public sealed record LocalTaskListFilter(string? ListId);
public sealed record LocalTaskListChange(IReadOnlyList<LocalTaskList> Lists,
    LocalTaskList? List, string? RemovedListId, bool Changed);
public sealed class LocalTaskListConflictException() : InvalidOperationException(
    "The task or list changed. Refresh Tasks and review the change again.") { }

// One pure content policy shared by JSON, SQLite, editor/query and portable rows.
// It owns no storage, UI publication, native operation or replay admission.
public static class LocalTaskListPolicy
{
    public const int MaximumNameLength = 500;
    public const string IdPrefix = "task-list-";
    public static IReadOnlyList<string> StorageColumns { get; } = Array.AsReadOnly(new[]
        { "id", "name", "created_at_utc", "updated_at_utc", "revision" });
    public static int StorageColumnIndex(string name)
    {
        for (var i = 0; i < StorageColumns.Count; i++) if (StorageColumns[i] == name) return i;
        return -1;
    }
    public static string StorageType(string name) => StorageColumnIndex(name) >= 0
        ? name == "revision" ? "integer" : "text" : throw new InvalidDataException("The task list column is unsupported.");
    public static bool IsId(string? value) => value is { Length: 42 } &&
        value.StartsWith(IdPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(value.AsSpan(IdPrefix.Length), "N", out var id) && id != Guid.Empty &&
        value == IdPrefix + id.ToString("N");
    public static bool IsName(string? value) => value is { Length: > 0 and <= MaximumNameLength } &&
        value == value.Trim() && !value.Contains('\0');
    public static string Name(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var name = value.Trim();
        if (!IsName(name))
            throw new ArgumentException($"Enter a list name of up to {MaximumNameLength} characters.", nameof(value));
        return name;
    }
    public static string CreationId(string operation)
    {
        if (!Guid.TryParse(operation, out var id) || id == Guid.Empty)
            throw new ArgumentException("A list creation operation must be a nonempty GUID.", nameof(operation));
        return IdPrefix + id.ToString("N");
    }
    public static void ValidateCatalogue(IReadOnlyList<LocalTaskList> lists, string? store)
    {
        ArgumentNullException.ThrowIfNull(lists);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in lists)
            if (list is null || !IsId(list.Id) || !IsName(list.Name) ||
                !ids.Add(list.Id) || !names.Add(list.Name) || list.Revision <= 0 ||
                list.CreatedAtUtc.Offset != TimeSpan.Zero || list.UpdatedAtUtc.Offset != TimeSpan.Zero ||
                list.StoreIncarnationId is { } claim &&
                    (!LocalTaskReferenceIdentity.IsNamespace(claim) || claim != store))
                throw new InvalidDataException("The saved task list catalogue is unsupported or ambiguous.");
    }
    public static LocalTaskList RequireList(IReadOnlyList<LocalTaskList> lists, string id) =>
        IsId(id) && lists.SingleOrDefault(list => list.Id == id) is { } list ? list :
            throw new LocalTaskListConflictException();
    public static void RequireExpectedTask(LocalTaskItem? expected, LocalTaskItem? current, LocalTaskDraft draft)
    {
        if (expected is not null && (!Equals(expected, current) || draft.Id != expected.Id))
            throw new LocalTaskListConflictException();
    }
    public static string? Resolve(LocalTaskListAssignment? assignment, LocalTaskItem? existing,
        IReadOnlyList<LocalTaskList> lists)
    {
        if (assignment is null) return existing?.ListId;
        if (assignment.ListId is null)
        {
            if (assignment.Expected is not null) throw new ArgumentException("No list has no expected list row.");
            return null;
        }
        var current = RequireList(lists, assignment.ListId);
        if (assignment.Expected is null || !Equals(current, assignment.Expected))
            throw new LocalTaskListConflictException();
        return current.Id;
    }
    public static void ValidateMembership(string? id, IReadOnlyList<LocalTaskList> lists)
    { if (id is not null) _ = RequireList(lists, id); }
    public static bool MatchesCreation(LocalTaskItem item, LocalTaskDraft draft) =>
        item.ListId == draft.ListAssignment?.ListId;
    public static bool MatchesQuery(LocalTaskItem item, LocalTaskListFilter? filter)
    {
        if (filter?.ListId is { } id && !IsId(id)) throw new ArgumentException("The task list filter is unsupported.");
        return filter is null || item.ListId == filter.ListId;
    }
    private static void UniqueName(IReadOnlyList<LocalTaskList> lists, string name, string? except = null)
    {
        if (lists.Any(list => list.Id != except && string.Equals(list.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("A task list already has that name.");
    }
    public static LocalTaskListChange Create(IReadOnlyList<LocalTaskList> lists,
        LocalTaskListDraft draft, string store, DateTimeOffset now)
    {
        var id = CreationId(draft.CreationOperationId); var name = Name(draft.Name);
        if (!LocalTaskReferenceIdentity.IsNamespace(store)) throw new InvalidDataException("The task store identity is unavailable.");
        if (lists.SingleOrDefault(list => list.Id == id) is { } previous)
        {
            if (previous.Name != name) throw new LocalTaskListConflictException();
            return new(lists, previous, null, false);
        }
        UniqueName(lists, name);
        var created = new LocalTaskList(id, name, now, now, 1) { StoreIncarnationId = store };
        return new(lists.Append(created).ToArray(), created, null, true);
    }
    public static LocalTaskListChange Rename(IReadOnlyList<LocalTaskList> lists,
        LocalTaskList expected, string value, DateTimeOffset now)
    {
        var current = RequireList(lists, expected.Id);
        if (!Equals(current, expected)) throw new LocalTaskListConflictException();
        var name = Name(value); UniqueName(lists, name, current.Id);
        if (name == current.Name) return new(lists, current, null, false);
        var updated = current with { Name = name, UpdatedAtUtc = now, Revision = checked(current.Revision + 1) };
        return new(lists.Select(list => list.Id == current.Id ? updated : list).ToArray(), updated, null, true);
    }
    public static LocalTaskListChange Remove(IReadOnlyList<LocalTaskList> lists, LocalTaskList expected)
    {
        var current = RequireList(lists, expected.Id);
        if (!Equals(current, expected)) throw new LocalTaskListConflictException();
        return new(lists.Where(list => list.Id != current.Id).ToArray(), null, current.Id, true);
    }
    public static IReadOnlyList<LocalTaskList> ChangeMembership(IReadOnlyList<LocalTaskList> lists,
        string? previousId, string? nextId, DateTimeOffset now)
    {
        ValidateMembership(previousId, lists); ValidateMembership(nextId, lists);
        if (previousId == nextId) return lists;
        return lists.Select(list => list.Id == previousId || list.Id == nextId
            ? list with { UpdatedAtUtc = now, Revision = checked(list.Revision + 1) } : list).ToArray();
    }
}
