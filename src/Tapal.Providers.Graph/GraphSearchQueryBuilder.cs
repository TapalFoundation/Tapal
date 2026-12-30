using System.Globalization;
using Tapal.Core.Contracts;

namespace Tapal.Providers.Graph;

public static class GraphSearchQueryBuilder
{
    public static GraphMessageQuery? FromMailSearchQuery(MailSearchQuery query) =>
        FromMailSearchQuery(query, accountId: null);

    public static GraphMessageQuery? FromMailSearchQuery(MailSearchQuery query, string? accountId)
    {
        ArgumentNullException.ThrowIfNull(query);
        // The builder has no account identity unless the sync service supplies
        // its bound account. A selected account must be admitted before any
        // provider request or local account/folder publication can start.
        if (query.AccountIds is null || query.AccountIds.Any(string.IsNullOrWhiteSpace))
            throw new NotSupportedException(
                "Microsoft Graph server search requires valid account scope. No provider sync was started.");
        if (query.AccountIds.Count > 0 &&
            (string.IsNullOrWhiteSpace(accountId) ||
             !query.AccountIds.Any(requested => string.Equals(requested, accountId, StringComparison.Ordinal))))
            throw new NotSupportedException(
                "Microsoft Graph server search does not include this account. No provider sync was started.");

        // Local folder, label, source-kind, cleanup and exact-message scopes
        // cannot be represented by this Graph query. Date-time instants are
        // distinct from the date-only UTC bounds translated below.
        if (query.FolderId is not null || query.LabelId is not null || query.FolderKind is not null ||
            query.CleanupCandidateOnly || query.IncludedMessageIds is not null ||
            query.AfterInstant is not null || query.BeforeInstantExclusive is not null)
            throw new NotSupportedException(
                "Microsoft Graph server search cannot apply the requested mailbox scope. No provider sync was started.");

        // This route cannot translate free-text terms into an exact Graph
        // search contract. Fail before SyncCoreAsync writes unfiltered results.
        if (!string.IsNullOrWhiteSpace(query.Query))
            throw new NotSupportedException(
                "Microsoft Graph server search cannot apply free-text terms. No provider sync was started.");

        // The shared From/To contract is substring matching, and To also
        // includes Cc. Exact Graph address predicates would omit valid matches.
        // Hold the generic scope before SyncCoreAsync can cause side effects.
        if (!string.IsNullOrWhiteSpace(query.From) || !string.IsNullOrWhiteSpace(query.To))
            throw new NotSupportedException(
                "Microsoft Graph server search cannot apply sender or recipient text filters. No provider sync was started.");

        if (query.VipContactsOnly)
            throw new NotSupportedException("Microsoft Graph server search cannot apply local VIP contact markers. No provider sync was started.");
        _ = MailSearchImportancePolicy.Resolve(query.Importance);
        if (query.Importance != MailSearchImportance.Any)
            throw new NotSupportedException("Microsoft Graph server search cannot apply the local MIME Importance observation. No provider sync was started.");
        if (query.DraftsOnly)
            throw new NotSupportedException(
                "Microsoft Graph server search cannot apply the locally recognized Drafts-folder filter. No provider sync was started.");
        _ = MailSearchQuery.ResolveReadState(query.UnreadOnly, query.ReadOnly);
        if (query.ReadOnly)
            throw new NotSupportedException(
                "Microsoft Graph server search cannot apply the local Read-only filter. No provider sync was started.");
        if (query.ExpectedAccountIncarnationId is not null)
            throw new NotSupportedException(
                "Microsoft Graph server search cannot verify a saved local account incarnation. No provider sync was started.");
        if (!string.IsNullOrWhiteSpace(query.Subject))
            throw new NotSupportedException(
                "Microsoft Graph server search cannot apply the local literal subject filter. No provider sync was started.");

        var filters = new List<string>();

        if (query.After is not null)
        {
            filters.Add($"receivedDateTime ge {FormatInstant(query.After.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))}");
        }

        // DateOnly.MaxValue is an inclusive upper bound over every representable
        // date; AddDays(1) would overflow before any provider request starts.
        if (query.Before is { } before && before != DateOnly.MaxValue)
        {
            filters.Add($"receivedDateTime lt {FormatInstant(before.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))}");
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

    private static string FormatInstant(DateTime value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
