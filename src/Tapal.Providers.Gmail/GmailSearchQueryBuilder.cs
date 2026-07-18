using System.Globalization;
using Tapal.Core.Contracts;

namespace Tapal.Providers.Gmail;

public static class GmailSearchQueryBuilder
{
    public static string? FromMailSearchQuery(MailSearchQuery query) =>
        Merge(null, BuildParts(query));

    public static string? Merge(string? existingQuery, string? translatedQuery)
    {
        if (string.IsNullOrWhiteSpace(existingQuery))
        {
            return string.IsNullOrWhiteSpace(translatedQuery) ? null : translatedQuery.Trim();
        }

        if (string.IsNullOrWhiteSpace(translatedQuery))
        {
            return existingQuery.Trim();
        }

        return $"{existingQuery.Trim()} {translatedQuery.Trim()}";
    }

    private static string? BuildParts(MailSearchQuery query)
    {
        var parts = new List<string>();
        foreach (var token in query.Query.Split(
                     [' ', '\t', '\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            parts.Add(FormatValue(token));
        }

        AddOperator(parts, "from", query.From);
        AddOperator(parts, "to", query.To);

        if (query.After is not null)
        {
            parts.Add($"after:{FormatDate(query.After.Value)}");
        }

        if (query.Before is not null)
        {
            parts.Add($"before:{FormatDate(query.Before.Value.AddDays(1))}");
        }

        if (query.UnreadOnly)
        {
            parts.Add("is:unread");
        }

        if (query.FlaggedOnly)
        {
            parts.Add("is:starred");
        }

        if (query.HasAttachments)
        {
            parts.Add("has:attachment");
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private static void AddOperator(ICollection<string> parts, string name, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        parts.Add($"{name}:{FormatValue(value)}");
    }

    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);

    private static string FormatValue(string value)
    {
        var trimmed = value.Trim();
        return IsBareValue(trimmed) ? trimmed : Quote(trimmed);
    }

    private static bool IsBareValue(string value) =>
        value.Length > 0 &&
        value.All(character =>
            char.IsLetterOrDigit(character) ||
            character is '.' or '_' or '-' or '+' or '@');

    private static string Quote(string value) =>
        $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
}
