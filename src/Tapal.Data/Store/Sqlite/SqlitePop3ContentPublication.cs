using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record ProviderContentDatePolicy(bool Adopt, string? DateUtc, int HasKnownDate);

    // The same deterministic values are bound into prospective archive SQL and
    // the final UPDATE. A false Adopt preserves both original SQL values exactly.
    private static ProviderContentDatePolicy GetProviderContentDatePolicy(
        ProviderContentFetchTicket ticket, ProviderContentSqlProjection projection) =>
        ticket.Route == ProviderContentFetchRoute.Pop3 && projection.Complete
            ? new(true, FormatInstant(projection.HeaderDate ?? DateTimeOffset.UnixEpoch), projection.HeaderDate.HasValue ? 1 : 0)
            : new(false, null, 0);

    private static async Task<ProviderContentPublicationHoldCode?> InspectPop3RawIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchTicket ticket,
        string rawSha256, long rawLength, CancellationToken ct)
    {
        if (ticket.Route != ProviderContentFetchRoute.Pop3) return null;
        if (!IsPop3RawHash(rawSha256) || rawLength is < 0 or > 64 * 1024 * 1024)
            return ProviderContentPublicationHoldCode.PlanMismatch;
        // This helper can be reused at either transaction boundary, but issues
        // no ticket and never authorizes already-fetched bytes with a new token.
        var admission = await InspectPop3TargetForFetchAsync(connection, transaction,
            new(ticket.AccountId, ticket.MessageId, ticket.FolderId, ticket.Route, ticket.ProviderMessageId, ticket.ImapLocation), ct);
        if (admission != ProviderContentFetchAdmissionKind.Ready)
            return ProviderContentPublicationHoldCode.ScopeMismatch;
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        var target = await ReadPop3UidlTargetAsync(connection, transaction, ticket.AccountId, ticket.MessageId, encoding, ct);
        if (target is null) return ProviderContentPublicationHoldCode.TargetMissing;
        // The strict reader validates any retained first tuple against its exact
        // Committed journal/raw plan, and rejects missing evidence with history.
        return target.FirstPublicationToken is not null &&
            (target.FirstRawSha256 != rawSha256 || target.FirstRawLength != rawLength)
            ? ProviderContentPublicationHoldCode.PlanMismatch : null;
    }

    private static async Task VerifyPop3FirstRawIdentityAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProviderContentFetchTicket ticket, string rawSha256, long rawLength, CancellationToken ct)
    {
        if (ticket.Route != ProviderContentFetchRoute.Pop3) return;
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        var target = await ReadPop3UidlTargetAsync(connection, transaction, ticket.AccountId, ticket.MessageId, encoding, ct);
        if (target is null || !target.IsMessageCurrent || target.Uidl != ticket.ProviderMessageId ||
            target.FirstPublicationToken is null || target.FirstRawSha256 != rawSha256 || target.FirstRawLength != rawLength)
            throw InvalidPop3Target();
        // Schema40 alone latches the first tuple during Planned -> Committed.
        // It may retain an earlier valid first token for same-original reprojection.
        // Aggregate writes intentionally stale this attempt; no current-ticket
        // check or ticket renewal belongs after those writes.
    }
}
