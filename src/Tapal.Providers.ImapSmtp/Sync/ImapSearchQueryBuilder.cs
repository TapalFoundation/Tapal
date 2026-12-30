using Tapal.Core.Contracts;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public static class ImapSearchQueryBuilder
{
    public static RemoteMessageSearchQuery? FromMailSearchQuery(MailSearchQuery query)
    {
        if (query.VipContactsOnly)
            throw new NotSupportedException("IMAP server search cannot apply local VIP contact markers. No provider sync was started.");
        _ = MailSearchImportancePolicy.Resolve(query.Importance);
        if (query.Importance != MailSearchImportance.Any)
            throw new NotSupportedException("IMAP server search cannot apply the local MIME Importance observation. No provider sync was started.");
        if (query.DraftsOnly)
            throw new NotSupportedException(
                "IMAP server search cannot apply the locally recognized Drafts-folder filter. No provider sync was started.");
        _ = MailSearchQuery.ResolveReadState(query.UnreadOnly, query.ReadOnly);
        if (query.ReadOnly)
            throw new NotSupportedException(
                "IMAP server search cannot apply the local Read-only filter. No provider sync was started.");
        if (query.ExpectedAccountIncarnationId is not null)
            throw new NotSupportedException(
                "IMAP server search cannot verify a saved local account incarnation. No provider sync was started.");
        if (!string.IsNullOrWhiteSpace(query.Subject))
            throw new NotSupportedException(
                "IMAP server search cannot apply the local literal subject filter. No provider sync was started.");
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
