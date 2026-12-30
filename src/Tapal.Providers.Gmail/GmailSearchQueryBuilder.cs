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
        if (query.VipContactsOnly)
            throw new NotSupportedException("Gmail server search cannot apply local VIP contact markers. No provider sync was started.");
        _ = MailSearchImportancePolicy.Resolve(query.Importance);
        if (query.Importance != MailSearchImportance.Any)
            throw new NotSupportedException("Gmail server search cannot apply the local MIME Importance observation. No provider sync was started.");
        if (query.DraftsOnly)
            throw new NotSupportedException(
                "Gmail server search cannot apply the locally recognized Drafts-folder filter. No provider sync was started.");
        _ = MailSearchQuery.ResolveReadState(query.UnreadOnly, query.ReadOnly);
        if (query.ReadOnly)
            throw new NotSupportedException(
                "Gmail server search cannot apply the local Read-only filter. No provider sync was started.");
        if (query.ExpectedAccountIncarnationId is not null)
            throw new NotSupportedException(
                "Gmail server search cannot verify a saved local account incarnation. No provider sync was started.");
        if (!string.IsNullOrWhiteSpace(query.Subject))
            throw new NotSupportedException(
                "Gmail server search cannot apply the local literal subject filter. No provider sync was started.");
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
