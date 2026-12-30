using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IRestoredAccountReservationStore
{
    public async Task<RestoredAccountReservationResult> ReserveRestoredAccountAsync(
        ProviderAccountWriterLease owner, RestoredAccountReservationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ValidateRestoredReservationRequest(request);
        // The supplied generation is correlation data, not proof that a JSON
        // configuration is still held/current. Future release must verify that
        // independently under this same canonical account writer.
        using var operation = owner.RetainOperation(AccountWriter, request.Account.Id);
        return await ReserveRestoredAccountCoreAsync(request, cancellationToken);
    }

    public async Task<RestoredAccountReservationObservation?> ObserveRestoredAccountReservationAsync(
        string accountId, CancellationToken cancellationToken)
    {
        RequireRestoredReservationText(accountId);
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primary = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(cancellationToken);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(cancellationToken);
            connection = await OpenConnectionAsync(cancellationToken);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var observation = await ReadRestoredReservationAsync(connection, transaction, accountId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return observation;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { leaseExecution?.Dispose(); leaseExecution = null; await DisposeRestoredReservationAsync(transaction, connection, lease, primary, acknowledged: false); }
    }

    private async Task<RestoredAccountReservationResult> ReserveRestoredAccountCoreAsync(
        RestoredAccountReservationRequest request, CancellationToken ct)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primary = null;
        bool acknowledged = false;
        try
        {
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            var prior = await ReadRestoredReservationAsync(connection, transaction, request.Account.Id, ct);
            if (prior is not null)
            {
                if (prior.Receipt.Request != request)
                    return new(RestoredAccountReservationOutcome.Conflict);
                return new(prior.AccountMatches && !prior.HasLocalOrHistoricalData
                    ? RestoredAccountReservationOutcome.Existing : RestoredAccountReservationOutcome.NotEligible, prior);
            }
            if (await RestoredReservationScalarAsync(connection, transaction,
                    "SELECT EXISTS(SELECT 1 FROM restored_account_reservations WHERE operation_id IS $operation);",
                    ct, ("$operation", request.OperationId)) != 0)
                return new(RestoredAccountReservationOutcome.Conflict);
            if (await HasRestoredReservationDataAsync(connection, transaction, request.Account.Id, ct))
                return new(RestoredAccountReservationOutcome.NotEligible);

            var exists = await RestoredReservationScalarAsync(connection, transaction,
                "SELECT EXISTS(SELECT 1 FROM accounts WHERE id IS $account);", ct, ("$account", request.Account.Id)) != 0;
            if (exists)
            {
                if (!await RestoredReservationAccountMatchesAsync(connection, transaction, request.Account, ct))
                    return new(RestoredAccountReservationOutcome.NotEligible);
            }
            else
            {
                // A retained IMAP destination case can outlive its SQL account
                // in historical/partial data. Do not reserve that exact ID for
                // a new account lifetime, even when other data was removed.
                if (await RestoredReservationScalarAsync(connection, transaction, """
                        SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents
                            WHERE account_id IS $account);
                        """, ct, ("$account", request.Account.Id)) != 0)
                    return new(RestoredAccountReservationOutcome.NotEligible);
                // No UPSERT: never rewrite a populated, enabled or differing
                // account. Its automatic initial POP lifecycle anchor is retained.
                await RestoredReservationExecuteAsync(connection, transaction, """
                    INSERT INTO accounts(id,display_name,primary_address,provider_kind,is_enabled)
                    VALUES($account,$name,$address,$provider,0);
                    """, ct, ("$account", request.Account.Id), ("$name", request.Account.DisplayName),
                    ("$address", request.Account.PrimaryAddress), ("$provider", request.Account.ProviderKind.ToString()));
            }

            var receipt = new RestoredAccountReservationReceipt(request, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            await RestoredReservationExecuteAsync(connection, transaction, """
                INSERT INTO restored_account_reservations(account_id,operation_id,request_version,writer_generation,
                    display_name,primary_address,provider_kind,reservation_token,reserved_at_utc)
                VALUES($account,$operation,1,$generation,$name,$address,$provider,$token,$reserved);
                """, ct, ("$account", request.Account.Id), ("$operation", request.OperationId),
                ("$generation", request.WriterGeneration), ("$name", request.Account.DisplayName),
                ("$address", request.Account.PrimaryAddress), ("$provider", request.Account.ProviderKind.ToString()),
                ("$token", receipt.ReservationToken), ("$reserved", FormatInstant(receipt.ReservedAt)));
            var observed = await ReadRestoredReservationAsync(connection, transaction, request.Account.Id, ct);
            if (observed is null || observed.Receipt != receipt || !observed.AccountMatches || observed.HasLocalOrHistoricalData)
                throw InvalidRestoredReservation();
            var result = new RestoredAccountReservationResult(RestoredAccountReservationOutcome.Reserved, observed);
            await transaction.CommitAsync(ct);
            acknowledged = true;
            return result;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { leaseExecution?.Dispose(); leaseExecution = null; await DisposeRestoredReservationAsync(transaction, connection, lease, primary, acknowledged); }
    }

    private static async Task<RestoredAccountReservationObservation?> ReadRestoredReservationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, CancellationToken ct)
    {
        RestoredAccountReservationReceipt receipt;
        {
            var command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
            await using var profilePhysical1 = RetainProfileSqlResource(command);
            try
            {
                command.Transaction = transaction;
                // Account-scoped, at most two rows; duplicate account/token/operation
                // identities in an unsupported schema fail closed instead of choosing.
            command.CommandText = """
                SELECT operation_id,writer_generation,display_name,primary_address,provider_kind,
                    reservation_token,reserved_at_utc,request_version
                FROM restored_account_reservations WHERE account_id IS $account LIMIT 2;
                """;
                command.Parameters.AddWithValue("$account", accountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical2 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(ct)) return null;
                    if (reader.GetInt64(7) != 1 || !Enum.TryParse<MailProviderKind>(reader.GetString(4), out var provider) ||
                        provider.ToString() != reader.GetString(4)) throw InvalidRestoredReservation();
                    var request = new RestoredAccountReservationRequest(reader.GetString(0), reader.GetString(1),
                        new(accountId, reader.GetString(2), reader.GetString(3), provider, IsEnabled: false));
                    ValidateRestoredReservationRequest(request);
                    var token = reader.GetString(5);
                    RequireRestoredReservationToken(token);
                    var reservedText = reader.GetString(6);
                    if (!DateTimeOffset.TryParseExact(reservedText, "O", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var reserved) || FormatInstant(reserved) != reservedText)
                        throw InvalidRestoredReservation();
                    receipt = new(request, token, reserved);
                    if (await reader.ReadAsync(ct)) throw InvalidRestoredReservation();

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (await RestoredReservationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM restored_account_reservations
                WHERE operation_id IS $operation OR reservation_token IS $token;
                """, ct, ("$operation", receipt.Request.OperationId), ("$token", receipt.ReservationToken)) != 1)
            throw InvalidRestoredReservation();
        return new(receipt,
            await RestoredReservationAccountMatchesAsync(connection, transaction, receipt.Request.Account, ct),
            await HasRestoredReservationDataAsync(connection, transaction, accountId, ct));
    }

    private static async Task<bool> RestoredReservationAccountMatchesAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailAccount account, CancellationToken ct) =>
        await RestoredReservationScalarAsync(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM accounts WHERE id IS $account AND display_name IS $name
                AND primary_address IS $address AND provider_kind IS $provider
                AND typeof(is_enabled)='integer' AND is_enabled=0)
                AND EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id IS $account
                    AND lifecycle_version=1 AND is_live=1 AND latest_scope_token IS NULL);
            """, ct, ("$account", account.Id), ("$name", account.DisplayName),
            ("$address", account.PrimaryAddress), ("$provider", account.ProviderKind.ToString())) != 0;

    private static async Task<bool> HasRestoredReservationDataAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, CancellationToken ct) =>
        await RestoredReservationScalarAsync(connection, transaction,
            "SELECT (" + SqliteSchema.RestoredAccountHasDataPredicate123Sql + ");", ct, ("$accountId", accountId)) != 0;

    private static async Task<long> RestoredReservationScalarAsync(SqliteConnection connection,
        SqliteTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        var command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
        await using var profilePhysical3 = RetainProfileSqlResource(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RestoredReservationExecuteAsync(SqliteConnection connection,
        SqliteTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        var command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            if (await command.ExecuteNonQueryAsync(ct) != 1) throw InvalidRestoredReservation();

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void ValidateRestoredReservationRequest(RestoredAccountReservationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Account);
        RequireRestoredReservationText(request.OperationId);
        RequireRestoredReservationText(request.Account.Id);
        RequireRestoredReservationText(request.Account.DisplayName);
        RequireRestoredReservationText(request.Account.PrimaryAddress);
        RequireRestoredReservationToken(request.WriterGeneration);
        if (request.Account.IsEnabled || request.Account.ProviderKind is not (MailProviderKind.ImapSmtp or
                MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph or MailProviderKind.Pop3))
            throw new ArgumentException("An exact disabled remote account is required.", nameof(request));
    }

    private static void RequireRestoredReservationText(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Contains('\0'))
            throw new ArgumentException("A bounded exact restored-account value is required.");
        if (new UTF8Encoding(false, true).GetByteCount(value) > 16384)
            throw new ArgumentException("A bounded exact restored-account value is required.");
    }

    private static void RequireRestoredReservationToken(string value)
    {
        if (!Guid.TryParseExact(value, "N", out var token) || token == Guid.Empty || token.ToString("N") != value)
            throw new ArgumentException("A nonzero canonical restored-account generation is required.");
    }

    private static InvalidDataException InvalidRestoredReservation() => new("The retained restored-account reservation is inconsistent.");

    private static async Task DisposeRestoredReservationAsync(SqliteTransaction? transaction, SqliteConnection? connection,
        ProfileOwnedDatabaseLease? lease, Exception? primary, bool acknowledged)
    {
        Exception? cleanup = null;
        if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction); } catch (Exception error) { cleanup ??= error; }
        if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanup ??= error; }
        if (lease is not null) try { await lease.DisposeAsync(); } catch (Exception error) { cleanup ??= error; }
        // A thrown commit is uncertain; retry the exact operation to observe its
        // retained outcome. Cleanup must not mask the primary failure or erase an
        // acknowledged reservation. It does not undo a committed account fence.
        if (primary is null && !acknowledged && cleanup is not null) ExceptionDispatchInfo.Capture(cleanup).Throw();
    }
}
