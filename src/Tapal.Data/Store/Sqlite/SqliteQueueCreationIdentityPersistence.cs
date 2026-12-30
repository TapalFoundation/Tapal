using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const string QueueCreationIdentityColumnsSql = """
        creation_incarnation_id, creation_provider_kind, creation_primary_address,
        creation_principal_issuer, creation_principal_subject, creation_principal_tenant_id,
        creation_imap_writer_generation, creation_imap_authority_digest
        """;

    private const string QueueCreationIdentityValuesSql = """
        $creationIncarnationId, $creationProviderKind, $creationPrimaryAddress,
        $creationPrincipalIssuer, $creationPrincipalSubject, $creationPrincipalTenantId,
        $creationImapWriterGeneration, $creationImapAuthorityDigest
        """;

    // Fixed column names and caps are assembled once. A malformed raw/imported
    // value is replaced with SQL NULL before a managed reader can materialize it.
    // The final state distinguishes a true historical all-NULL witness (0) from
    // a bounded candidate (1) and a malformed/oversized witness (2).
    private static string QueueCreationIdentityProjectionSql => QueueCreationProjection.Sql + ", rules_origin_format," + SubscriptionActionQueueProjection.Sql;

    private static class QueueCreationProjection
    {
        internal static readonly string Sql = Build();

        private static string Build()
        {
            (string Name, int Minimum, int Maximum, int MaximumBytes)[] columns =
            [
                ("creation_incarnation_id", 32, 32, 32),
                ("creation_provider_kind", 1, 64, 64),
                ("creation_primary_address", 1, 4096, 16384),
                ("creation_principal_issuer", 1, 512, 2048),
                ("creation_principal_subject", 1, 255, 1024),
                ("creation_principal_tenant_id", 36, 36, 36),
                ("creation_imap_writer_generation", 32, 32, 32),
                ("creation_imap_authority_digest", 64, 64, 64)
            ];
            static string Bounded((string Name, int Minimum, int Maximum, int MaximumBytes) column) =>
                $"typeof({column.Name})='text' AND length({column.Name}) BETWEEN {column.Minimum} AND {column.Maximum} " +
                $"AND length(CAST({column.Name} AS BLOB))<={column.MaximumBytes}";
            var values = columns.Select(column =>
                $"CASE WHEN {Bounded(column)} THEN {column.Name} ELSE NULL END AS {column.Name}");
            var allNull = string.Join(" AND ", columns.Select(column => $"{column.Name} IS NULL"));
            var allBounded = string.Join(" AND ", columns.Select(column =>
                $"({column.Name} IS NULL OR ({Bounded(column)}))"));
            // Column 26 follows the nine-column creation identity projection.
            // An invalid stored interval is retained as -1, never converted to
            // the historical NULL/default path. Held-send presentation rejects it.
            return string.Join(",\n", values.Append(
                $"CASE WHEN {allNull} THEN 0 WHEN {allBounded} THEN 1 ELSE 2 END AS creation_identity_projection_state")
                .Append("CASE WHEN undo_window_seconds IS NULL THEN NULL " +
                    "WHEN typeof(undo_window_seconds)='integer' AND undo_window_seconds IN (5,10,20,30) " +
                    "THEN undo_window_seconds ELSE -1 END AS undo_window_seconds"));
        }
    }

    // IS compares NULL with NULL. Historical all-NULL rows can still be
    // observed as exact, but a newly witnessed request cannot match one.
    private const string QueueCreationIdentityExactMatchSql = """
        creation_incarnation_id IS $creationIncarnationId COLLATE BINARY
        AND creation_provider_kind IS $creationProviderKind COLLATE BINARY
        AND creation_primary_address IS $creationPrimaryAddress COLLATE BINARY
        AND creation_principal_issuer IS $creationPrincipalIssuer COLLATE BINARY
        AND creation_principal_subject IS $creationPrincipalSubject COLLATE BINARY
        AND creation_principal_tenant_id IS $creationPrincipalTenantId COLLATE BINARY
        AND creation_imap_writer_generation IS $creationImapWriterGeneration COLLATE BINARY
        AND creation_imap_authority_digest IS $creationImapAuthorityDigest COLLATE BINARY
        """;

    // The selected provider must issue the typed claim. The store can check
    // its shape and current SQL lifetime, but cannot authenticate a token here.
    private static async Task<QueueCreationIdentity> RequireQueueCreationIdentityForInsertAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        var identity = operation.CreationIdentity ??
            throw new InvalidOperationException("A verified queue creation identity is required.");
        RequireQueueCreationIdentityShape(identity, operation.AccountId);
        var matches = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM accounts AS account
            WHERE account.id = $accountId COLLATE BINARY
              AND typeof(account.is_enabled) = 'integer' AND account.is_enabled = 1
              AND account.account_incarnation_id = $creationIncarnationId COLLATE BINARY
              AND account.provider_kind = $creationProviderKind COLLATE BINARY
              AND account.primary_address = $creationPrimaryAddress COLLATE BINARY
              AND NOT EXISTS(SELECT 1 FROM account_removal_intents AS removal
                  WHERE removal.account_id = account.id COLLATE BINARY)
              AND NOT EXISTS(SELECT 1 FROM restored_account_reservations AS restored
                  WHERE restored.account_id = account.id COLLATE BINARY);
            """, cancellationToken, transaction,
            ("$accountId", operation.AccountId),
            ("$creationIncarnationId", identity.AccountIncarnationId),
            ("$creationProviderKind", identity.ProviderKind.ToString()),
            ("$creationPrimaryAddress", identity.PrimaryAddress));
        if (matches != 1)
            throw new InvalidOperationException("The queue creation identity is no longer the current account lifetime.");
        return identity;
    }

    internal static void RequireQueueCreationIdentityShape(QueueCreationIdentity identity, string accountId)
    {
        if (identity.AccountId != accountId || !ValidQueueIdentityText(accountId) ||
            !CanonicalGuid(identity.AccountIncarnationId, "N") ||
            !ValidQueueIdentityText(identity.PrimaryAddress))
            throw new InvalidOperationException("The queue creation identity is incomplete or malformed.");

        var providerValid = identity.ProviderKind switch
        {
            MailProviderKind.Gmail =>
                identity.PrincipalIssuer == "https://accounts.google.com" &&
                identity.PrincipalSubject is { Length: >= 1 and <= 255 } subject &&
                subject.All(static character => character is >= '!' and <= '~') &&
                identity.PrincipalTenantId is null &&
                identity.ImapWriterGeneration is null && identity.ImapAuthorityDigest is null,
            MailProviderKind.MicrosoftGraph =>
                CanonicalGuid(identity.PrincipalTenantId, "D") &&
                CanonicalGuid(identity.PrincipalSubject, "D") &&
                identity.PrincipalIssuer ==
                    "https://login.microsoftonline.com/" + identity.PrincipalTenantId + "/v2.0" &&
                identity.ImapWriterGeneration is null && identity.ImapAuthorityDigest is null,
            MailProviderKind.ImapSmtp =>
                identity.PrincipalIssuer is null && identity.PrincipalSubject is null &&
                identity.PrincipalTenantId is null &&
                CanonicalGuid(identity.ImapWriterGeneration, "N") &&
                LowerHex(identity.ImapAuthorityDigest, 64),
            _ => false
        };
        if (!providerValid)
            throw new InvalidOperationException("The queue creation identity is incomplete or malformed.");
    }

    private static bool ValidQueueIdentityText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumQueueReferenceCharacters &&
        value.IndexOf('\0') < 0 && Encoding.UTF8.GetByteCount(value) <= 16384;

    private static bool CanonicalGuid(string? value, string format) =>
        value is not null && Guid.TryParseExact(value, format, out var parsed) &&
        parsed != Guid.Empty && value == parsed.ToString(format);

    private static bool LowerHex(string? value, int length) =>
        value is not null && value.Length == length &&
        value.Any(static character => character != '0') &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void AddQueueCreationIdentityParameters(
        SqliteCommand command, QueueCreationIdentity? identity)
    {
        AddParameter(command, "$creationIncarnationId", identity?.AccountIncarnationId);
        AddParameter(command, "$creationProviderKind", identity is null ? null : identity.ProviderKind.ToString());
        AddParameter(command, "$creationPrimaryAddress", identity?.PrimaryAddress);
        AddParameter(command, "$creationPrincipalIssuer", identity?.PrincipalIssuer);
        AddParameter(command, "$creationPrincipalSubject", identity?.PrincipalSubject);
        AddParameter(command, "$creationPrincipalTenantId", identity?.PrincipalTenantId);
        AddParameter(command, "$creationImapWriterGeneration", identity?.ImapWriterGeneration);
        AddParameter(command, "$creationImapAuthorityDigest", identity?.ImapAuthorityDigest);
    }

    private static QueueCreationIdentity? ReadQueueCreationIdentity(
        SqliteDataReader reader, string accountId)
    {
        const int first = 17;
        // The projection checks type and size before these eight values cross
        // into managed strings. State 0 is a historical absent witness; state 2
        // is retained for review but must never be represented as trusted data.
        if (reader.GetInt32(first + 8) != 1 ||
            reader.IsDBNull(first) || reader.IsDBNull(first + 1) || reader.IsDBNull(first + 2))
            return null;

        var providerName = reader.GetString(first + 1);
        if (!Enum.TryParse<MailProviderKind>(providerName, out var providerKind) ||
            providerKind.ToString() != providerName)
            return null;
        string? Optional(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        var identity = new QueueCreationIdentity(
            accountId, reader.GetString(first), providerKind, reader.GetString(first + 2),
            Optional(first + 3), Optional(first + 4), Optional(first + 5),
            Optional(first + 6), Optional(first + 7));
        try { RequireQueueCreationIdentityShape(identity, accountId); }
        catch (InvalidOperationException) { return null; }
        return identity;
    }
}
