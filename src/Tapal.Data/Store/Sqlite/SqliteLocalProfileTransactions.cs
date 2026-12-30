// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private async Task<T> RunLocalProfileTransactionAsync<T>(bool write,
        Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<T>> body, CancellationToken token,
        Action<SqliteConnection>? configureConnection,
        Func<T, IReadOnlyList<Exception>, Exception?> acknowledgedCleanup,
        Func<Exception, Exception> commitUncertain, string unavailableIdentityMessage,
        SqliteConnection? retainedConnection = null, ProfileOwnedDatabaseLease? retainedLifecycle = null,
        Action<T>? retainCommitted = null, OriginalMailAssetRestoreTransaction? mailOutcomePort = null,
        ImapHistoryTransactionObservation? historicalHeaders = null,
        OriginalReadRetirementObservation? originalReadRetirement = null)
    {
        // The one original profile transaction/physical owner, shared by local product stores.
        ProfileOwnedDatabaseLease? lease = null; IProfileMutationExecution? execution = null;
        ProfileSqlResourceRetirement<ProfileOwnedDatabaseLease>? leaseRetirement = null;
        SqliteConnection? connection = null; SqliteTransaction? transaction = null;
        T result = default!; Exception? first = null; var committed = false; var commitAttempted = false;
        // Five opt-in references are prepaid before SQL factories: one body
        // or rollback/terminal error, then four original retirement owners.
        var cleanupFailures = mailOutcomePort is null ? new List<Exception>(4) :
            new List<Exception>(Tapal.Core.Mail.MailAssetRestoreOutcomeCodec.TransactionFailureCapacity);
        try
        {
            token.ThrowIfCancellationRequested();
            if (retainedConnection is null)
            {
                lease = await AcquireOperationLeaseAsync(token).ConfigureAwait(false);
                originalReadRetirement?.Bind(lease);
                // Retain the incoming parent physical loan before entering this lease's
                // own lifecycle execution. The original helper owns both retirement paths.
                leaseRetirement = RetainProfileSqlResource(lease);
                execution = leaseRetirement.EnterLifecycleExecution();
                await InitializeCoreAsync(token).ConfigureAwait(false);
                connection = await OpenConnectionAsync(token).ConfigureAwait(false);
            }
            else
            {
                // The dedicated restore target already owns this exact lifecycle
                // and connection before its native fence. Do not reacquire or
                // retire those borrowed prerequisites through an opposite order.
                if (retainedLifecycle is null || retainedConnection.State != System.Data.ConnectionState.Open)
                    throw new InvalidOperationException(unavailableIdentityMessage);
                execution = retainedLifecycle.EnterExecution();
                connection = retainedConnection;
            }
            configureConnection?.Invoke(connection);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: !write));
            if (mailOutcomePort is not null) mailOutcomePort.BindActual(this, connection, transaction);
            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, token).ConfigureAwait(false)
                ?? throw new InvalidDataException(unavailableIdentityMessage);
            if (mailOutcomePort is not null) await mailOutcomePort.BeginAsync(identity.Epoch, token).ConfigureAwait(false);
            result = await body(connection, transaction, identity.Epoch, token).ConfigureAwait(false);
            if (mailOutcomePort is not null) await mailOutcomePort.PreparePrecommitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            commitAttempted = true;
            if (historicalHeaders is not null) historicalHeaders.CommitAttempted = true;
            await transaction.CommitAsync(token).ConfigureAwait(false);
            committed = true; // Known result remains retained before any physical cleanup.
            if (historicalHeaders is not null)
            { historicalHeaders.CommitReturned = true; if (result is ImapHistoryWriteResult history) historicalHeaders.CommittedResult = history; }
            if (mailOutcomePort is not null) mailOutcomePort.ObserveCommitReturned();
            retainCommitted?.Invoke(result); // Internal callback-free target retention only.
            if (mailOutcomePort is not null) await mailOutcomePort.PublishTerminalAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error);
            if (historicalHeaders is not null) historicalHeaders.OriginalFailure ??= error;
            // This opt-in body failed after the real commit returned. Its
            // original error belongs in the acknowledged outward chain too.
            if (mailOutcomePort is not null && committed) cleanupFailures.Add(error);
            lease?.RecordBodyFailure(error); leaseRetirement?.RecordBodyFailure(error);
            if (mailOutcomePort is not null && transaction is not null && mailOutcomePort.WasBoundTo(transaction) && !commitAttempted && !committed)
            {
                var rolledBack = false;
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    mailOutcomePort.ObserveRollbackReturned(); rolledBack = true;
                }
                catch (Exception rollbackFailure)
                { mailOutcomePort.ObserveRollbackUnconfirmed(); cleanupFailures.Add(rollbackFailure); ProfileMutationDomain.RecordCurrentBodyFailure(rollbackFailure); }
                if (rolledBack) try { await mailOutcomePort.PublishTerminalAsync().ConfigureAwait(false); }
                    catch (Exception terminalFailure) { cleanupFailures.Add(terminalFailure); ProfileMutationDomain.RecordCurrentBodyFailure(terminalFailure); }
            }
        }
        finally
        {
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; cleanupFailures.Add(error); historicalHeaders?.RecordRetirement(0, error); }
            if (connection is not null && retainedConnection is null) try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; cleanupFailures.Add(error); historicalHeaders?.RecordRetirement(1, error); }
            if (execution is not null) try { execution.Dispose(); } catch (Exception error) { first ??= error; cleanupFailures.Add(error); historicalHeaders?.RecordRetirement(2, error); }
            if (lease is not null) try
            {
                if (leaseRetirement is not null) await leaseRetirement.DisposeAsync().ConfigureAwait(false);
                else await RetireProfileSqlResourceAsync(lease).ConfigureAwait(false);
            }
            catch (Exception error) { first ??= error; cleanupFailures.Add(error); historicalHeaders?.RecordRetirement(3, error); }
            // Internal receiver observes this exact returned lease, including
            // nested retirement failures suppressed to preserve bodyA. It
            // cannot accept an external Task/bool or modify known outcomes.
            if(originalReadRetirement is not null)
                try{await originalReadRetirement.JoinActualProducerAsync().ConfigureAwait(false);}
                catch(Exception producerFailure)
                {first??=producerFailure;cleanupFailures.Add(producerFailure);lease?.RecordRetirementFailure(producerFailure);}
            if(originalReadRetirement is not null)
                try{originalReadRetirement.Observe(lease,cleanupFailures.Count==0);}
                catch(Exception observationFailure)
                {
                    first??=observationFailure;cleanupFailures.Add(observationFailure);
                    lease?.RecordRetirementFailure(observationFailure);
                }
        }
        if (first is not null)
        {
            if (committed && write && acknowledgedCleanup(result, cleanupFailures) is { } acknowledgedFailure)
                throw acknowledgedFailure;
            if (write && commitAttempted && !committed) throw commitUncertain(first);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        // A committed write is returned even if cancellation arrives during cleanup; never offer blind replay.
        if (!write) token.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task WriteLocalProfileRowAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, string wrongRowMessage, CancellationToken token, params (string Name, object? Value)[] values)
    {
        SqliteCommand? command = null; Exception? first = null;
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var value in values) AddParameter(command, value.Name, value.Value);
            if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                throw new InvalidDataException(wrongRowMessage);
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static string LocalProfileStoredText(SqliteDataReader reader, int start, int maximumBytes, bool allowEmpty = false, string? errorMessage = null)
    {
        // Observe type/encoded bytes before materializing any stored text, including corrupt databases.
        if (reader.GetString(start + 1) != "text" || reader.GetInt64(start + 2) < (allowEmpty ? 0 : 1) ||
            reader.GetInt64(start + 2) > maximumBytes) throw new InvalidDataException(errorMessage ?? "A stored local profile field is invalid or too large.");
        return reader.GetString(start);
    }

    private static string? LocalProfileStoredOptionalText(SqliteDataReader reader, int start, int maximumBytes) =>
        reader.GetString(start + 1) == "null" ? null : LocalProfileStoredText(reader, start, maximumBytes);

    // Exact codec extracted from the original logical snapshot's bounded byte
    // reader. Its real caller still owns byte admission, buffer and retirement.
    // Null preserves the old one-pass decoder/default allocation behavior.
    private static string DecodeLocalProfileStoredText(ReadOnlySpan<byte> bytes,
        ProfileLogicalSqlTextEncoding encoding, int? maximumCharacters = null)
    {
        Encoding decoder = encoding switch
        { ProfileLogicalSqlTextEncoding.Utf8 => new UTF8Encoding(false, true),
          ProfileLogicalSqlTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
          ProfileLogicalSqlTextEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true), _ => throw new ProfileSqlSchemaException() };
        if (maximumCharacters is { } maximum && decoder.GetCharCount(bytes) > maximum)
            throw new ProfileSqlCapacityException();
        return decoder.GetString(bytes);
    }

    private static Task<List<T>> ReadLocalProfileRowsAsync<T>(SqliteConnection connection,
        SqliteTransaction transaction, string sql, Func<SqliteDataReader, T> project,
        int maximumRows, CancellationToken token, params (string Name, object? Value)[] values) =>
        ReadLocalProfileRowsAsync(connection, transaction, sql, project, maximumRows, token, values,
            afterStep: null, callbackFirst: null);

    // The original Peer bounded reader, now reused by another product read on
    // this SAME store. Null hooks preserve all original peer stepping/error/cap
    // behavior. These private hooks never call UI/provider/independent engines.
    private static async Task<List<T>> ReadLocalProfileRowsAsync<T>(SqliteConnection connection,
        SqliteTransaction transaction, string sql, Func<SqliteDataReader,T> project,
        int maximumRows, CancellationToken token, (string Name, object? Value)[] values,
        Action? afterStep = null, Func<Exception?>? callbackFirst = null,
        string capacityMessage = "The original peer history read exceeded its admitted window.")
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null; var rows = new List<T>();
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var value in values) AddParameter(command, value.Name, value.Value);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token).ConfigureAwait(false));
            afterStep?.Invoke();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                afterStep?.Invoke();
                if (rows.Count >= maximumRows) throw new InvalidDataException(capacityMessage);
                rows.Add(project(reader));
            }
            afterStep?.Invoke();
        }
        catch (Exception error) { first = callbackFirst?.Invoke() ?? error; ProfileMutationDomain.RecordCurrentBodyFailure(first); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return rows;
    }

}
