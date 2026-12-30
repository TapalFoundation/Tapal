using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Each caller performs its own scope and full-ticket checks first.
    // This core only decides and applies the exact in-transaction outcome; the
    // direct route retains its commit/early-return behavior, while the journal
    // route writes its typed acknowledgement before committing.
    private static async Task<(ProviderContentAbandonmentKind Kind,
        ProviderContentFetchObservation Fetch,
        ProviderContentPublicationObservation Publication, bool Changed)>
        ApplyProviderContentAbandonmentInTransactionAsync(
            SqliteConnection connection, SqliteTransaction transaction, string accountId,
            ProviderContentFetchTicket actual, ProviderContentFetchObservation fetch,
            ProviderContentPublicationObservation publication, Encoding encoding, CancellationToken ct)
    {
        var changed = false;
        ProviderContentAbandonmentKind kind;
        switch (publication.Kind)
        {
            case ProviderContentPublicationKind.Committed:
                kind = ProviderContentAbandonmentKind.AlreadyCommitted;
                break;
            case ProviderContentPublicationKind.Held:
                // Preserve its original reason/time. A current ticket can still
                // block preflight, so explicitly revoke it without rewriting history.
                if (fetch.Kind == ProviderContentFetchObservationKind.Current)
                    changed = await CancelAbandonedProviderTicketAsync(connection, transaction, actual, ct);
                kind = ProviderContentAbandonmentKind.AlreadyHeld;
                break;
            case ProviderContentPublicationKind.Planned:
                if (fetch.Kind != ProviderContentFetchObservationKind.Cancelled)
                    changed = await CancelAbandonedProviderTicketAsync(connection, transaction, actual, ct);
                await FinishProviderContentPublicationAsync(connection, transaction, actual.Token,
                    ProviderContentPublicationHoldCode.Cancelled, ct);
                kind = ProviderContentAbandonmentKind.PublicationCancelled;
                break;
            case ProviderContentPublicationKind.Unknown:
                if (fetch.Kind == ProviderContentFetchObservationKind.Current)
                {
                    changed = await CancelAbandonedProviderTicketAsync(connection, transaction, actual, ct);
                    kind = ProviderContentAbandonmentKind.FetchCancelled;
                }
                else kind = ProviderContentAbandonmentKind.AlreadyInactive;
                break;
            default:
                throw InvalidProviderPublication();
        }

        if (changed || kind == ProviderContentAbandonmentKind.PublicationCancelled)
        {
            fetch = await ReadProviderFetchTicketAsync(connection, transaction, actual.Token, encoding, ct);
            publication = await ReadProviderContentPublicationInTransactionAsync(
                connection, transaction, accountId, actual.Token, ct);
            if (fetch.Kind != ProviderContentFetchObservationKind.Cancelled || fetch.Ticket is not { } reread ||
                reread != actual || !reread.CreatedAtUtc.EqualsExact(actual.CreatedAtUtc))
                throw InvalidProviderFetchTicket();
            if (kind == ProviderContentAbandonmentKind.PublicationCancelled &&
                (publication.Kind != ProviderContentPublicationKind.Held ||
                 publication.Publication?.HoldCode != ProviderContentPublicationHoldCode.Cancelled))
                throw InvalidProviderPublication();
        }
        return (kind, fetch, publication, changed);
    }
}
