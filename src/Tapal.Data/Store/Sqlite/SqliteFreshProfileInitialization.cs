using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Only the private actual distinct-profile claim can call this new path.
    // Normal InitializeCore/rebuild semantics and their callers are unchanged.
    internal Task<ProfileOwnedDatabaseLease> AcquireFreshProfileLifecycleAsync(FreshProfilePhysicalClaim claim)
    {
        RequireFreshClaim(claim);
        return AcquireOperationLeaseAsync(CancellationToken.None);
    }
    internal async Task<SqliteConnection> InitializeClaimedFreshProfileAsync(FreshProfilePhysicalClaim claim)
    {
        RequireFreshClaim(claim);
        SqliteConnection? connection = null; SqliteTransaction? transaction = null;
        Exception? first = null; var gateHeld = false;
        try
        {
            await initializationGate.WaitAsync().ConfigureAwait(false); gateHeld = true;
            if (initialized || new FileInfo(options.DatabasePath).Length != 0 ||
                File.Exists(options.DatabasePath + "-wal") || File.Exists(options.DatabasePath + "-shm") ||
                File.Exists(options.DatabasePath + "-journal")) throw RuleFreshProfileCreator.Held();
            // A separate positive path uses the complete existing migration
            // constants, but never asks generic initialize/recovery to establish
            // freshness. Commands/transactions are explicitly retained so an
            // earlier producer error survives every physical retirement.
            SqliteRuntime.Initialize();
            var sqlKey = await ReadEncryptionKeyAsync(CancellationToken.None).ConfigureAwait(false);
            RequireFreshClaim(claim);
            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = options.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()));
            // ReadWrite refuses disappearance instead of manufacturing another DB.
            await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await FreshNonQueryAsync(connection, $"PRAGMA key = '{EscapePragmaString(sqlKey)}';").ConfigureAwait(false);
            if (await FreshScalarAsync(connection, "PRAGMA cipher_version;").ConfigureAwait(false) is not string cipher ||
                string.IsNullOrWhiteSpace(cipher))
                throw new InvalidOperationException("Encrypted fresh profile requires SQLCipher support.");
            if (await FreshScalarAsync(connection, "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE substr(name, 1, 7) != 'sqlite_');").ConfigureAwait(false)
                is not long empty || empty != 0) throw RuleFreshProfileCreator.Held();
            await FreshNonQueryAsync(connection, "PRAGMA foreign_keys = ON;").ConfigureAwait(false);
            await FreshNonQueryAsync(connection, "PRAGMA busy_timeout = 5000;").ConfigureAwait(false);
            // Existing mailbox/blob encryption is separate from Rules native
            // key/anchor authority. Its unique profile key name cannot issue the
            // opaque creator receipt; no Rules generic GetOrCreate route exists.
            await blobStore.InitializeEncryptionAsync(CancellationToken.None).ConfigureAwait(false);
            await FreshNonQueryAsync(connection, "PRAGMA journal_mode = WAL;").ConfigureAwait(false);
            await FreshNonQueryAsync(connection, "PRAGMA synchronous = NORMAL;").ConfigureAwait(false);
            await FreshNonQueryAsync(connection, "CREATE TABLE schema_migrations (id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);").ConfigureAwait(false);
            foreach (var (id, sql) in SqliteSchema.Migrations)
            {
                transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction());
                try
                {
                    var legacyAlterTable = id == SqliteSchema.GenericBlobWriterBindingsMigrationId;
                    if (legacyAlterTable)
                        await FreshNonQueryAsync(connection, "PRAGMA legacy_alter_table = ON;", transaction).ConfigureAwait(false);
                    Exception? migrationFailure = null;
                    try
                    {
                        await FreshNonQueryAsync(connection, sql, transaction).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        migrationFailure = error;
                        throw;
                    }
                    finally
                    {
                        if (legacyAlterTable)
                        {
                            try { await FreshNonQueryAsync(connection, "PRAGMA legacy_alter_table = OFF;", transaction).ConfigureAwait(false); }
                            catch (Exception) when (migrationFailure is not null) { }
                        }
                    }
                    await FreshNonQueryAsync(connection, "INSERT INTO schema_migrations (id, applied_at_utc) VALUES ($id, $appliedAt);", transaction,
                        ("$id", id), ("$appliedAt", FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); first ??= error; }
                finally
                {
                    var retiring = transaction; transaction = null;
                    try { RetireProfileSqlResourceSynchronously(retiring); } catch (Exception error) { first ??= error; }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            RequireFreshClaim(claim); RestrictLocalStorePermissions(); initialized = true;
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); first ??= error; }
        finally
        {
            if (transaction is not null) try { RetireProfileSqlResourceSynchronously(transaction); } catch (Exception error) { first ??= error; }
            if (gateHeld) try { initializationGate.Release(); } catch (Exception error) { first ??= error; }
            if (first is not null && connection is not null)
            { var retiring = connection; connection = null; try { await RetireProfileSqlResourceAsync(retiring).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return connection!;
    }
    private void RequireFreshClaim(FreshProfilePhysicalClaim actual)
    {
        if (!actual.IsCurrentlyOwned || options != actual.Options || !options.EncryptAtRest)
            throw RuleFreshProfileCreator.Held();
    }

    internal async Task<RuleFreshProfileJournalObservation> ReadClaimedFreshProfileJournalAsync(SqliteConnection connection)
    {
        SqliteTransaction? transaction = null; SqliteCommand? accounts = null;
        RuleFreshProfileJournalObservation? result = null; Exception? first = null;
        try
        {
            if (!initialized || connection.State != System.Data.ConnectionState.Open) throw RuleFreshProfileCreator.Held();
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            // Reuse the actual canonical identity/count core, not a second SQL
            // journal decoder. Snapshot facts alone never issue a creator.
            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, CancellationToken.None).ConfigureAwait(false);
            var count = await ReadBoundedOriginalJournalRowCountAsync(connection, transaction, CancellationToken.None).ConfigureAwait(false);
            accounts = CreateCommand(connection, "SELECT EXISTS(SELECT 1 FROM accounts LIMIT 1);", transaction);
            var accountPresence = await accounts.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            if (identity is null || count is null || accountPresence is not long present || present is < 0 or > 1)
                throw RuleFreshProfileCreator.Held();
            result = new(identity.Value.Epoch, identity.Value.Head, count.Value, present == 0);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (accounts is not null) try { await RetireProfileSqlResourceAsync(accounts).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (transaction is not null) try { RetireProfileSqlResourceSynchronously(transaction); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }
    internal void RetireFreshProfileInitializationSecrets() => derivedKeyCache.Clear();

    private static async Task FreshNonQueryAsync(SqliteConnection connection, string sql,
        SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand? command = null; Exception? first = null;
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var parameter in parameters) AddParameter(command, parameter.Name, parameter.Value);
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static async Task<object?> FreshScalarAsync(SqliteConnection connection, string sql)
    {
        SqliteCommand? command = null; object? result = null; Exception? first = null;
        try { command = CreateCommand(connection, sql); result = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }
}
