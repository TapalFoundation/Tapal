using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IGenericBlobPublicationObserver
{
    public Task<GenericBlobPublicationObservation> ObserveGenericBlobPublicationAsync(
        string accountId, string operationId, CancellationToken cancellationToken)
    {
        if (!IsGenericObservationIdentity(accountId, 4096) || !IsGenericObservationIdentity(operationId, 4096))
            throw new ArgumentException("A bounded exact generic publication account and operation identity are required.");
        cancellationToken.ThrowIfCancellationRequested();
        return ObserveGenericBlobPublicationCoreAsync(accountId, operationId, cancellationToken);
    }

    private async Task<GenericBlobPublicationObservation> ObserveGenericBlobPublicationCoreAsync(
        string accountId, string operationId, CancellationToken ct)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primary = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var observed = await ReadGenericBlobPublicationAsync(connection, transaction, accountId, operationId, ct);
            await transaction.CommitAsync(ct);
            return observed;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { leaseExecution?.Dispose(); leaseExecution = null; await DisposeGenericObservationAsync(primary, transaction, connection, lease); }
    }

    // One bounded group in one SQLite snapshot. No live account/message lookup:
    // historical evidence must survive deletion of those parents. Nothing here
    // opens a recorded path, reads a key, or interprets a digest as ownership.
    private static async Task<GenericBlobPublicationObservation> ReadGenericBlobPublicationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, string operationId,
        CancellationToken ct)
    {
        var encoding = await GenericObservationEncodingAsync(connection, transaction, ct);
        // Numeric account/operation-scoped version/type preflight comes before
        // the protocol1 maximum and bounded metadata decoder. Fresh policy2
        // is unsupported by this legacy observer; it is not damaged protocol1.
        var numeric = await GenericObservationRowAsync(connection, transaction, "generic_blob_publications",
            [], ["request_version"], accountId, operationId, encoding, ct);
        if (numeric is not null && numeric.Number("request_version", 1, int.MaxValue) != GenericBlobPublicationCapture.RequestVersion)
            throw new NotSupportedException("The retained generic publication request version is unsupported.");
        var header = await GenericObservationRowAsync(connection, transaction, "generic_blob_publications",
            ["operation_id", "account_id", "message_id", "kind", "request_sha256", "target_witness_sha256",
                "publication_token", "spool_storage_key", "final_storage_key", "file_name", "content_type",
                "prepared_at_utc", "state", "terminal_at_utc", "hold_reason"],
            ["request_version", "maximum_plaintext_bytes"], accountId, operationId, encoding, ct);
        if (header is null)
        {
            // Do not reveal another account's retained metadata. If no header
            // exists globally, orphan plan/assertion evidence is corruption, not
            // scoped absence. The caller still cannot infer absence of files.
            var globalHeader = await GenericObservationScalarAsync(connection,
                "SELECT EXISTS(SELECT 1 FROM generic_blob_publications WHERE operation_id=$operation);",
                ct, transaction, ("$operation", operationId));
            if (globalHeader == 0 && await GenericObservationScalarAsync(connection,
                """
                SELECT EXISTS(SELECT 1 FROM generic_blob_publication_plans WHERE operation_id=$operation)
                    OR EXISTS(SELECT 1 FROM generic_blob_publication_witnesses WHERE operation_id=$operation);
                """, ct, transaction, ("$operation", operationId)) != 0)
                throw InvalidGenericObservation();
            return new(null);
        }

        // Plans and assertions are keyed only by operation_id. A damaged or
        // rebuilt schema with two cross-account headers for that ID cannot
        // yield an unambiguous scoped receipt, even when each scoped SELECT
        // individually returns one row. The inner LIMIT bounds the check.
        if (await GenericObservationScalarAsync(connection,
            "SELECT COUNT(*) FROM (SELECT 1 FROM generic_blob_publications WHERE operation_id=$operation LIMIT 2);",
            ct, transaction, ("$operation", operationId)) != 1)
            throw InvalidGenericObservation();

        string Text(string name) => header.Text(name);
        if (Text("account_id") != accountId || Text("operation_id") != operationId) throw InvalidGenericObservation();
        var version = header.Number("request_version", 1, int.MaxValue);
        if (version != GenericBlobPublicationCapture.RequestVersion)
            throw new NotSupportedException("The retained generic publication request version is unsupported.");
        var kind = GenericObservationEnum<GenericBlobPublicationKind>(Text("kind"));
        var request = new GenericBlobPublicationRequest(operationId, accountId, Text("message_id"), kind,
            Text("target_witness_sha256"), header.Number("maximum_plaintext_bytes", 0, GenericBlobPublicationCapture.MaximumStreamBytes),
            header.Optional("file_name"), header.Optional("content_type"));
        GenericBlobPublicationCapture.Captured captured;
        try { captured = GenericBlobPublicationCapture.Capture(request, ct); }
        catch (InvalidDataException) { throw InvalidGenericObservation(); }
        if (captured.Identity.RequestSha256 != Text("request_sha256")) throw InvalidGenericObservation();
        var token = Text("publication_token");
        if (!IsGenericObservationHex(token, 32)) throw InvalidGenericObservation();
        var spool = Text("spool_storage_key");
        var final = Text("final_storage_key");
        if (spool != ".staging/generic-publication-" + token + ".capture" || final !=
            (kind == GenericBlobPublicationKind.RawMime ? "raw/generic-publication-" + token + ".eml"
                : "attachments/generic-publication-" + token + "/content.blob")) throw InvalidGenericObservation();
        // A damaged/rebuilt schema must not turn a competing name binding into
        // a seemingly valid receipt merely because this operation's row parses.
        if (await GenericObservationScalarAsync(connection, """
                SELECT EXISTS(SELECT 1 FROM generic_blob_publications WHERE operation_id IS NOT $operation
                    AND (publication_token=$token OR spool_storage_key=$spool OR final_storage_key=$final));
                """, ct, transaction, ("$operation", operationId), ("$token", token),
                ("$spool", spool), ("$final", final)) != 0) throw InvalidGenericObservation();
        var prepared = GenericObservationInstant(Text("prepared_at_utc"));
        var state = GenericObservationEnum<GenericBlobPublicationState>(Text("state"));
        var terminalText = header.Optional("terminal_at_utc");
        DateTimeOffset? terminal = terminalText is null ? null : GenericObservationInstant(terminalText);
        var reasonText = header.Optional("hold_reason");
        GenericBlobPublicationHoldReason? reason = reasonText is null ? null
            : GenericObservationEnum<GenericBlobPublicationHoldReason>(reasonText);
        if ((state is GenericBlobPublicationState.Capturing or GenericBlobPublicationState.Sealed)
                ? terminal is not null || reason is not null
                : terminal is null || (state == GenericBlobPublicationState.Held ? reason is null : reason is not null))
            throw InvalidGenericObservation();

        var planRow = await GenericObservationRowAsync(connection, transaction, "generic_blob_publication_plans",
            ["operation_id", "plaintext_sha256", "attachment_id", "sealed_at_utc"], ["plaintext_length"],
            null, operationId, encoding, ct);
        GenericBlobPublicationPlan? plan = null;
        if (planRow is not null)
        {
            var attachment = planRow.Optional("attachment_id");
            if (planRow.Text("operation_id") != operationId || !IsGenericObservationHex(planRow.Text("plaintext_sha256"), 64) ||
                (kind == GenericBlobPublicationKind.RawMime ? attachment is not null
                    : !IsGenericObservationIdentity(attachment, 8192))) throw InvalidGenericObservation();
            plan = new(planRow.Number("plaintext_length", 0, request.MaximumPlaintextBytes),
                planRow.Text("plaintext_sha256"), attachment, GenericObservationInstant(planRow.Text("sealed_at_utc")));
        }
        var assertionRow = await GenericObservationRowAsync(connection, transaction, "generic_blob_publication_witnesses",
            ["operation_id", "storage_binding_sha256", "native_object_sha256", "observed_at_utc"], ["witness_version"],
            null, operationId, encoding, ct);
        GenericBlobPublicationWitnessAssertion? assertion = null;
        if (assertionRow is not null)
        {
            var witnessVersion = assertionRow.Number("witness_version", 1, int.MaxValue);
            if (witnessVersion != 1) throw new NotSupportedException("The retained generic publication assertion version is unsupported.");
            if (assertionRow.Text("operation_id") != operationId ||
                !IsGenericObservationHex(assertionRow.Text("storage_binding_sha256"), 64) ||
                !IsGenericObservationHex(assertionRow.Text("native_object_sha256"), 64)) throw InvalidGenericObservation();
            assertion = new((int)witnessVersion, assertionRow.Text("storage_binding_sha256"),
                assertionRow.Text("native_object_sha256"), GenericObservationInstant(assertionRow.Text("observed_at_utc")));
        }
        // A Capturing header with a plan is an incomplete seal transaction, not
        // an ordinary supported Capturing observation. Held may retain a sealed
        // plan/assertion; neither Held nor Sealed implies publisher settlement.
        if ((state == GenericBlobPublicationState.Capturing && (plan is not null || assertion is not null)) ||
            ((state is GenericBlobPublicationState.Sealed or GenericBlobPublicationState.Committed) && plan is null) ||
            (assertion is not null && plan is null) ||
            (state == GenericBlobPublicationState.Committed && assertion is null)) throw InvalidGenericObservation();
        ct.ThrowIfCancellationRequested();
        return new(new(captured.Identity, state, prepared, terminal, reason),
            new(request, token, spool, final, plan, assertion));
    }

    private sealed record GenericObservationRow(Dictionary<string, string?> Texts, Dictionary<string, long> Numbers)
    {
        internal string? Optional(string name) => Texts[name];
        internal string Text(string name) => Optional(name) ?? throw InvalidGenericObservation();
        internal long Number(string name, long min, long max)
        {
            var value = Numbers[name];
            return value >= min && value <= max ? value : throw InvalidGenericObservation();
        }
    }

    // Column/table names are private constant call-site arrays, never caller SQL.
    // CAST-to-BLOB occurs only after an encoded-length guard. This avoids managed
    // allocation of an unbounded or lossy-decoded TEXT value from damaged storage.
    private static async Task<GenericObservationRow?> GenericObservationRowAsync(
        SqliteConnection connection, SqliteTransaction transaction, string table, string[] texts, string[] numbers,
        string? account, string operation, Encoding encoding, CancellationToken ct)
    {
        var columns = texts.Select(c => $"CASE WHEN typeof({c})='text' AND length(CAST({c} AS BLOB))<=32768 THEN CAST({c} AS BLOB) ELSE NULL END AS {c}, typeof({c}) AS type_{c}")
            .Concat(numbers.Select(c => $"CASE WHEN typeof({c})='integer' THEN {c} ELSE NULL END AS {c}, typeof({c}) AS type_{c}"));
        SqliteCommand? command = null;
        SqliteDataReader? reader = null;
        Exception? primary = null;
        try
        {
            command = CreateCommand(connection, $"SELECT {string.Join(",", columns)} FROM {table} WHERE operation_id=$operation" +
                (account is null ? "" : " AND account_id=$account") + " LIMIT 2;", transaction);
            AddParameter(command, "$operation", operation);
            if (account is not null) AddParameter(command, "$account", account);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            if (!await reader.ReadAsync(ct)) return null;
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            var integers = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var column in texts)
            {
                ct.ThrowIfCancellationRequested();
                var type = reader.GetString(reader.GetOrdinal("type_" + column));
                if (type == "null") { values.Add(column, null); continue; }
                if (type != "text" || reader.IsDBNull(reader.GetOrdinal(column))) throw InvalidGenericObservation();
                var bytes = reader.GetFieldValue<byte[]>(reader.GetOrdinal(column));
                try
                {
                    if (bytes.Length > 32768) throw InvalidGenericObservation();
                    string value;
                    try { value = encoding.GetString(bytes); }
                    catch (DecoderFallbackException) { throw InvalidGenericObservation(); }
                    if (value.Length > (column == "attachment_id" ? 8192 : 4096)) throw InvalidGenericObservation();
                    values.Add(column, value);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            foreach (var column in numbers)
            {
                if (reader.GetString(reader.GetOrdinal("type_" + column)) != "integer") throw InvalidGenericObservation();
                integers.Add(column, reader.GetInt64(reader.GetOrdinal(column)));
            }
            if (await reader.ReadAsync(ct)) throw InvalidGenericObservation();
            ct.ThrowIfCancellationRequested();
            return new(values, integers);
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { await DisposeGenericObservationAsync(primary, reader, command); }
    }

    private static async Task<Encoding> GenericObservationEncodingAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken ct)
    {
        SqliteCommand? command = null;
        Exception? primary = null;
        try
        {
            command = CreateCommand(connection, "PRAGMA encoding;", transaction);
            return (await command.ExecuteScalarAsync(ct)) switch
            {
                "UTF-8" => new UTF8Encoding(false, true),
                "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true),
                _ => throw InvalidGenericObservation()
            };
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { await DisposeGenericObservationAsync(primary, command); }
    }

    private static async Task<long> GenericObservationScalarAsync(SqliteConnection connection,
        string sql, CancellationToken ct, SqliteTransaction transaction,
        params (string Name, object? Value)[] parameters)
    {
        SqliteCommand? command = null;
        Exception? primary = null;
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var parameter in parameters) AddParameter(command, parameter.Name, parameter.Value);
            var value = await command.ExecuteScalarAsync(ct);
            return value is long result ? result : throw InvalidGenericObservation();
        }
        catch (Exception error)
        { ProfileMutationDomain.RecordCurrentBodyFailure(error);
            if (LocalStoreFailures.TryTranslate(error, out var translated))
            {
                primary = translated;
                throw translated;
            }
            primary = error;
            throw;
        }
        finally { await DisposeGenericObservationAsync(primary, command); }
    }

    private static bool IsGenericObservationIdentity(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum) return false;
        for (var index = 0; index < value.Length; index++)
        {
            var c = value[index];
            if (char.IsControl(c) || char.IsLowSurrogate(c)) return false;
            if (char.IsHighSurrogate(c) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))) return false;
        }
        return true;
    }

    private static bool IsGenericObservationHex(string value, int length) => value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static T GenericObservationEnum<T>(string text) where T : struct, Enum =>
        Enum.TryParse<T>(text, out var value) && Enum.IsDefined(value) && value.ToString() == text
            ? value : throw InvalidGenericObservation();

    private static DateTimeOffset GenericObservationInstant(string value) =>
        value.Length <= 64 && DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) && parsed.Offset == TimeSpan.Zero &&
            parsed.ToString("O", CultureInfo.InvariantCulture) == value ? parsed : throw InvalidGenericObservation();

    private static InvalidDataException InvalidGenericObservation() =>
        new("The retained generic blob publication evidence is incomplete, inconsistent or unsupported.");

    private static async Task DisposeGenericObservationAsync(Exception? primary, params IAsyncDisposable?[] resources)
    {
        Exception? cleanup = null;
        foreach (var resource in resources)
        if (resource is not null) try { await RetireProfileSqlResourceAsync(resource); } catch (Exception error) { cleanup ??= error; }
        if (primary is null && cleanup is not null) ExceptionDispatchInfo.Capture(cleanup).Throw();
    }
}
