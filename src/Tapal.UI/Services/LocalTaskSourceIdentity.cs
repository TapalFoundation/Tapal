using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

/// <summary>
/// Keeps persisted mail-source claims exact across local task edits and replay.
/// These strings are data, never a receipt or permission to navigate. A later
/// source-return owner must verify the live account and message incarnations.
/// </summary>
internal static class LocalTaskSourceIdentity
{
    internal readonly record struct Incarnations(
        string? AccountIncarnationId, string? MessageLocalIncarnationToken);

    private const int MaximumSourceIdLength = 1_000;
    private const int MaximumIncarnationLength = 128;

    // A saved task can be offered for Return only when the original local
    // account and message lifetimes were persisted together. Legacy ID-only
    // links remain unknown; this method never fills stamps from today's rows.
    internal static bool TryGetPersistedClaim(LocalTaskItem? task,
        out MailSourceLifetimeClaim? claim)
    {
        claim = null;
        if (task is null ||
            !HasExactSourceIds(task.SourceAccountId, task.SourceMessageId) ||
            !IsExactIncarnation(task.SourceAccountIncarnationId) ||
            !IsExactIncarnation(task.SourceMessageLocalIncarnationToken))
            return false;
        claim = new MailSourceLifetimeClaim(task.SourceAccountId!,
            task.SourceAccountIncarnationId!, task.SourceMessageId!,
            task.SourceMessageLocalIncarnationToken!);
        return true;
    }

    internal static void ValidateDraft(LocalTaskDraft draft)
    {
        if (draft.SourceAccountIncarnationId is null &&
            draft.SourceMessageLocalIncarnationToken is null) return;
        if (!HasExactSourceIds(draft.SourceAccountId, draft.SourceMessageId) ||
            !IsExactIncarnation(draft.SourceAccountIncarnationId) ||
            !IsExactIncarnation(draft.SourceMessageLocalIncarnationToken))
            throw new ArgumentException(
                "A task mail source requires complete exact source IDs and both bounded incarnation claims.",
                nameof(draft));
    }

    internal static Incarnations ResolveForSave(
        LocalTaskDraft draft, LocalTaskItem? existing)
    {
        ValidateDraft(draft);
        if (draft.SourceAccountIncarnationId is not null)
            return new(draft.SourceAccountIncarnationId,
                draft.SourceMessageLocalIncarnationToken);

        // Older callers do not know these fields. A title/notes/status edit
        // keeps a known stamp only while both normalized source IDs remain
        // exactly the same. Detaching or changing either ID retires it.
        if (existing is not null &&
            HasExactSourceIds(existing.SourceAccountId, existing.SourceMessageId) &&
            IsExactIncarnation(existing.SourceAccountIncarnationId) &&
            IsExactIncarnation(existing.SourceMessageLocalIncarnationToken) &&
            string.Equals(existing.SourceAccountId,
                NormalizeLegacyId(draft.SourceAccountId), StringComparison.Ordinal) &&
            string.Equals(existing.SourceMessageId,
                NormalizeLegacyId(draft.SourceMessageId), StringComparison.Ordinal))
            return new(existing.SourceAccountIncarnationId,
                existing.SourceMessageLocalIncarnationToken);
        return default;
    }

    internal static bool MatchesCreateDraft(LocalTaskItem task, LocalTaskDraft draft) =>
        string.Equals(task.SourceAccountIncarnationId,
            draft.SourceAccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(task.SourceMessageLocalIncarnationToken,
            draft.SourceMessageLocalIncarnationToken, StringComparison.Ordinal);

    private static bool HasExactSourceIds(string? accountId, string? messageId) =>
        IsExactId(accountId) && IsExactId(messageId);

    private static bool IsExactId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumSourceIdLength &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal) &&
        !value.Any(char.IsControl);

    private static bool IsExactIncarnation(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumIncarnationLength &&
        !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character));

    private static string? NormalizeLegacyId(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null :
            trimmed[..Math.Min(trimmed.Length, MaximumSourceIdLength)];
    }
}
