using Tapal.Core.Contracts;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public static class ImapSearchQueryBuilder
{
    public static RemoteMessageSearchQuery? FromMailSearchQuery(MailSearchQuery query)
    {
        var text = string.IsNullOrWhiteSpace(query.Query) ? null : query.Query.Trim();
        var from = string.IsNullOrWhiteSpace(query.From) ? null : query.From.Trim();
        var to = string.IsNullOrWhiteSpace(query.To) ? null : query.To.Trim();

        if (text is null &&
            from is null &&
            to is null &&
            query.After is null &&
            query.Before is null &&
            !query.UnreadOnly &&
            !query.FlaggedOnly &&
            !query.HasAttachments)
        {
            return null;
        }

        return new RemoteMessageSearchQuery(
            Text: text,
            From: from,
            To: to,
            After: query.After,
            Before: query.Before,
            UnreadOnly: query.UnreadOnly,
            FlaggedOnly: query.FlaggedOnly,
            HasAttachments: query.HasAttachments);
    }
}
