using System.Globalization;
using Tapal.Core.Contracts;

namespace Tapal.Providers.Graph;

public static class GraphSearchQueryBuilder
{
    public static GraphMessageQuery? FromMailSearchQuery(MailSearchQuery query)
    {
        var filters = new List<string>();

        AddExactAddressFilter(filters, "from/emailAddress/address", query.From);
        AddExactRecipientFilter(filters, "toRecipients", query.To);

        if (query.After is not null)
        {
            filters.Add($"receivedDateTime ge {FormatInstant(query.After.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))}");
        }

        if (query.Before is not null)
        {
            filters.Add($"receivedDateTime lt {FormatInstant(query.Before.Value.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))}");
        }

        if (query.UnreadOnly)
        {
            filters.Add("isRead eq false");
        }

        if (query.FlaggedOnly)
        {
            filters.Add("flag/flagStatus eq 'flagged'");
        }

        if (query.HasAttachments)
        {
            filters.Add("hasAttachments eq true");
        }

        return filters.Count == 0
            ? null
            : new GraphMessageQuery(string.Join(" and ", filters), Search: null);
    }

    private static void AddExactAddressFilter(ICollection<string> filters, string propertyPath, string value)
    {
        if (!LooksLikeExactEmailAddress(value))
        {
            return;
        }

        filters.Add($"{propertyPath} eq '{EscapeODataString(value.Trim())}'");
    }

    private static void AddExactRecipientFilter(ICollection<string> filters, string collectionName, string value)
    {
        if (!LooksLikeExactEmailAddress(value))
        {
            return;
        }

        filters.Add($"{collectionName}/any(recipient:recipient/emailAddress/address eq '{EscapeODataString(value.Trim())}')");
    }

    private static bool LooksLikeExactEmailAddress(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Contains('@', StringComparison.Ordinal) &&
        value.All(character => !char.IsWhiteSpace(character));

    private static string EscapeODataString(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static string FormatInstant(DateTime value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
