using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static readonly UTF8Encoding ContactScanUtf8 = new(false, true);
    private static readonly string[] ContactScanColumns =
    [
        "id", "display_name", "email_json", "organization", "notes", "is_favorite",
        "external_uid", "photo_uri", "source_account_id", "provider_witness_id",
        "provider_witness_account_id", "provider_witness_incarnation_id",
        "provider_witness_issuer", "provider_witness_subject", "provider_witness_resource_id",
        "(SELECT claim_instance_id FROM graph_contact_link_claims claim WHERE claim.contact_id=contacts.id COLLATE BINARY)"
    ];

    // This complete original scan is separate from ordinary ListContactsAsync paging.
    public async Task<ContactScanResult> ReadCompleteContactScanAsync(
        ContactScanLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        ContactScanResult result;
        {
            var lease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        result = await ReadCompleteContactScanCoreAsync(
                            connection, transaction, limits, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    // Borrow only the original caller's connection and snapshot. The public scan
    // and the VIP search callers retain their own lease/transaction/commit/close.
    private static async Task<ContactScanResult> ReadCompleteContactScanCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        ContactScanLimits limits, CancellationToken cancellationToken)
    {
        ContactScanResult result;
        long examined = 0;
        try
        {
            // This first table read establishes the snapshot used by both
            // the admission count and all subsequent projected rows.
            var count = await ScalarAsync<long>(connection,
                $"SELECT COUNT(*) FROM contacts WHERE {VisibleLegacySampleContactPredicateSql};",
                cancellationToken, transaction);
            if (count < 0) throw InvalidContactScan("invalid count");
            if (count > limits.MaximumRows) throw LargeContactScan("row limit");

            // ORDER BY can retain source text before the projected CASE
            // expressions reject large fields. Bound all native column
            // bytes in this same snapshot before the ordered row query.
            var nativeBytes = await ScalarAsync<long>(connection,
                $"SELECT COALESCE(SUM({BuildContactScanNativeByteExpression()}), 0) FROM contacts " +
                $"WHERE {VisibleLegacySampleContactPredicateSql};",
                cancellationToken, transaction);
            if (nativeBytes < 0) throw InvalidContactScan("invalid native byte count");
            if (nativeBytes > limits.MaximumUtf8Bytes)
                throw LargeContactScan("native byte limit");

            var encoding = await ReadContactScanEncodingAsync(connection, transaction, cancellationToken);
            var budget = new ContactScanBudget(limits);
            var rows = new List<Contact>((int)count);
            {
                var command = CreateCommand(connection,
                    $"SELECT {BuildContactScanProjection()} FROM contacts " +
                    $"WHERE {VisibleLegacySampleContactPredicateSql} ORDER BY display_name COLLATE NOCASE, id;",
                    transaction);
                await using var profilePhysical4 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$fieldCap", limits.MaximumFieldUtf8Bytes);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical5 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            examined++;
                            if (examined > count || examined > limits.MaximumRows)
                                throw LargeContactScan("row limit");
                            rows.Add(ReadCompleteContactRow(reader, encoding, budget, cancellationToken));
                        }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            if (examined != count) throw InvalidContactScan("count and rows differ");
            result = new(ContactScanStatus.Complete,
                Array.AsReadOnly(rows.ToArray()), examined, null);
        }
        catch (ContactScanAdmissionFailure failure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result = new(failure.Status, null, examined, failure.Message);
        }
        return result;
    }

    private static async Task<Encoding> ReadContactScanEncodingAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        var command = CreateCommand(connection, "PRAGMA encoding;", transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            var name = await command.ExecuteScalarAsync(token);
            return name switch
            {
                "UTF-8" => ContactScanUtf8,
                "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true),
                _ => throw InvalidContactScan("unknown database encoding")
            };

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string BuildContactScanProjection()
    {
        var projected = new List<string>(ContactScanColumns.Length * 3);
        for (var index = 0; index < ContactScanColumns.Length; index++)
        {
            var column = ContactScanColumns[index];
            if (index == 5)
                projected.Add($"CASE WHEN typeof({column}) = 'integer' THEN {column} ELSE NULL END");
            else
                projected.Add($"CASE WHEN typeof({column}) = 'text' AND length(CAST({column} AS BLOB)) <= $fieldCap THEN CAST({column} AS BLOB) ELSE NULL END");
            projected.Add($"typeof({column})");
            projected.Add($"COALESCE(length(CAST({column} AS BLOB)), 0)");
        }
        return string.Join(", ", projected);
    }

    private static string BuildContactScanNativeByteExpression() =>
        string.Join(" + ", ContactScanColumns.Select((column, index) => index == 5
            ? "1"
            : $"COALESCE(length(CAST({column} AS BLOB)), 0)"));

    private static Contact ReadCompleteContactRow(SqliteDataReader reader, Encoding encoding,
        ContactScanBudget budget, CancellationToken token)
    {
        var rowBytes = 0L;
        string? Text(int column, bool required = false)
        {
            token.ThrowIfCancellationRequested();
            var offset = column * 3;
            var type = reader.GetString(offset + 1);
            if (type == "null")
            {
                if (required || !reader.IsDBNull(offset)) throw InvalidContactScan("missing required contact field");
                return null;
            }
            if (type != "text") throw InvalidContactScan("non-text contact field");
            var nativeLength = reader.GetInt64(offset + 2);
            if (nativeLength < 0) throw InvalidContactScan("invalid field length");
            if (nativeLength > budget.Limits.MaximumFieldUtf8Bytes)
                throw LargeContactScan("field limit");
            if (reader.IsDBNull(offset)) throw InvalidContactScan("missing projected contact field");
            var bytes = reader.GetFieldValue<byte[]>(offset);
            try
            {
                if (bytes.LongLength != nativeLength) throw InvalidContactScan("field length changed");
                var value = encoding.GetString(bytes);
                var utf8Length = ContactScanUtf8.GetByteCount(value);
                if (utf8Length > budget.Limits.MaximumFieldUtf8Bytes ||
                    utf8Length > budget.Limits.MaximumRowUtf8Bytes - rowBytes)
                    throw LargeContactScan("field or row limit");
                budget.Add(utf8Length);
                rowBytes += utf8Length;
                return value;
            }
            catch (DecoderFallbackException) { token.ThrowIfCancellationRequested(); throw InvalidContactScan("invalid contact text encoding"); }
            catch (EncoderFallbackException) { token.ThrowIfCancellationRequested(); throw InvalidContactScan("invalid contact text encoding"); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        var id = Text(0, required: true)!;
        var name = Text(1, required: true)!;
        var emailJson = Text(2, required: true)!;
        var organization = Text(3);
        var notes = Text(4);
        var favoriteType = reader.GetString(5 * 3 + 1);
        if (favoriteType != "integer" || reader.IsDBNull(5 * 3))
            throw InvalidContactScan("invalid favorite flag");
        var favoriteValue = reader.GetInt64(5 * 3);
        if (favoriteValue is not (0 or 1)) throw InvalidContactScan("invalid favorite flag");
        budget.Add(1);
        rowBytes++;
        if (rowBytes > budget.Limits.MaximumRowUtf8Bytes) throw LargeContactScan("row limit");
        var externalUid = Text(6);
        var photoUri = Text(7);
        var sourceAccountId = Text(8);
        var witnessFields = new string?[6];
        for (var index = 0; index < witnessFields.Length; index++)
            witnessFields[index] = Text(9 + index);
        if (string.IsNullOrWhiteSpace(id)) throw InvalidContactScan("invalid contact id");
        var emails = ReadContactScanEmails(emailJson, token);
        var contact = new Contact(id, name, Array.AsReadOnly(emails), organization, notes,
            favoriteValue != 0, externalUid, photoUri, sourceAccountId);
        var graphInstance = Text(15);
        if (graphInstance is not null && sourceAccountId is not null)
            contact = contact with { GraphClaimInstance = new(id, sourceAccountId, graphInstance) };
        if (witnessFields.All(field => field is null)) return contact;
        if (witnessFields.Any(field => field is null))
            throw InvalidContactScan("partial provider witness");
        var witness = new ContactProviderPrincipalWitness(witnessFields[0]!, witnessFields[1]!,
            witnessFields[2]!, witnessFields[3]!, witnessFields[4]!, witnessFields[5]!);
        if (!witness.IsValidFor(contact)) throw InvalidContactScan("invalid provider witness");
        return contact with { ProviderPrincipalWitness = witness };
    }

    private static string[] ReadContactScanEmails(string json, CancellationToken token)
    {
        byte[] bytes;
        try { bytes = ContactScanUtf8.GetBytes(json); }
        catch (EncoderFallbackException) { throw InvalidContactScan("invalid email JSON encoding"); }
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                throw InvalidContactScan("email JSON is not an array");
            var emails = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                token.ThrowIfCancellationRequested();
                if (reader.TokenType != JsonTokenType.String)
                    throw InvalidContactScan("email JSON contains a non-string");
                if (emails.Count >= 512) throw LargeContactScan("email collection limit");
                var email = reader.GetString();
                if (email is null || ContactScanUtf8.GetByteCount(email) > 4096)
                    throw LargeContactScan("email field limit");
                emails.Add(email);
            }
            if (reader.TokenType != JsonTokenType.EndArray || reader.Read())
                throw InvalidContactScan("malformed email JSON");
            return emails.ToArray();
        }
        catch (JsonException) { token.ThrowIfCancellationRequested(); throw InvalidContactScan("malformed email JSON"); }
        catch (EncoderFallbackException) { token.ThrowIfCancellationRequested(); throw InvalidContactScan("invalid email JSON text"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed class ContactScanBudget(ContactScanLimits limits)
    {
        internal ContactScanLimits Limits { get; } = limits;
        private long bytes;
        internal void Add(long amount)
        {
            if (amount < 0 || amount > Limits.MaximumUtf8Bytes - bytes)
                throw LargeContactScan("total byte limit");
            bytes += amount;
        }
    }

    private sealed class ContactScanAdmissionFailure(ContactScanStatus status, string reason) : Exception(reason)
    {
        internal ContactScanStatus Status { get; } = status;
    }
    private static ContactScanAdmissionFailure InvalidContactScan(string reason) =>
        new(ContactScanStatus.InvalidSource, reason);
    private static ContactScanAdmissionFailure LargeContactScan(string reason) =>
        new(ContactScanStatus.HeldTooLarge, reason);
}
