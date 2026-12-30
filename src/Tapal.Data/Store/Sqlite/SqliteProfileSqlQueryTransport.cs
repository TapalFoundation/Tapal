// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Data;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Closed private transport only. SQL text, catalog/schema validation and
    // Rules row interpretation remain in their existing canonical helpers.
    // A transport does not issue a Store, read, historical or effect capability.
    private abstract class ProfileSqlQuery
    {
        internal abstract ProfilePhysicalResourceLoan? Physical { get; }
        internal abstract RuleOriginalSourceSqlCodecOwnership Codec { get; }
        internal abstract void RequireCurrent();
        internal abstract void RecordBody(Exception failure);
        internal abstract void ReserveOwned(long bytes, int references);
        internal virtual void ReserveRulesModels(int rows, long bytes, long groups, long actions) { }
        internal virtual void ReserveLogicalWorking(IReadOnlyList<ProfileLogicalSqlTableObservation> observations) { }
        internal virtual int SourceTextUnitBytes => 1;
        internal virtual int SourceWireTextUpperMultiplier => 1;
        internal virtual string DecodeSourceText(ReadOnlySpan<byte> bytes, int maximumUtf8Bytes)
        {
            var value = new UTF8Encoding(false, true).GetString(bytes);
            if (Encoding.UTF8.GetByteCount(value) > maximumUtf8Bytes) throw new SourceSqlMalformedException(
                "Source SQL text exceeds its canonical UTF8 field.");
            return value;
        }
        internal abstract ProfileSqlQueryCommand CreateCommand(string sql);
        internal abstract Task CommitReadAsync(CancellationToken token);
        internal virtual async Task CommitLogicalReadAsync(ProfileSqlBorrowedRead actualRead,
            ProfileLogicalSqlSection actualCandidate, CancellationToken token)
        {
            if (!ReferenceEquals(actualRead.Query, this)) throw ProfileSqlOwnership();
            await CommitReadAsync(token).ConfigureAwait(false);
            actualRead.Known = actualCandidate; actualRead.ReadCommitKnown = true;
        }
    }
    private abstract class ProfileSqlQueryCommand : IAsyncDisposable
    {
        internal abstract void AddParameter(string name, object? value);
        internal abstract Task<ProfileSqlQueryReader> ExecuteReaderAsync(CancellationToken token);
        public abstract ValueTask DisposeAsync();
    }
    private abstract class ProfileSqlQueryReader : IAsyncDisposable
    {
        internal abstract Task<bool> ReadAsync(CancellationToken token);
        internal abstract bool IsDBNull(int column);
        internal abstract int GetInt32(int column);
        internal abstract long GetInt64(int column);
        internal abstract double GetDouble(int column);
        internal abstract string GetString(int column);
        internal abstract byte[] GetByteArray(int column);
        public abstract ValueTask DisposeAsync();
    }

    // Used both by the genuine current source read and the already-owned
    // selected forward-migration writer. The writer's outer mutation/transaction
    // fences remain unchanged; it never receives the historical implementation.
    private sealed class MicrosoftProfileSqlQuery(SqliteConnection connection,
        SqliteTransaction transaction) : ProfileSqlQuery
    {
        internal override ProfilePhysicalResourceLoan? Physical =>
            GetActualProfileSqlPhysicalLoan(typeof(SourceSqlCatalogBuffer));
        internal override RuleOriginalSourceSqlCodecOwnership Codec => GetActualSourceSqlCodecOwnership();
        internal override void RequireCurrent()
        {
            if (connection.State != ConnectionState.Open ||
                !ReferenceEquals(transaction.Connection, connection)) throw SourceSnapshotHeld();
        }
        internal override void RecordBody(Exception failure) => RecordCurrentSourceSqlBodyFailure(failure);
        internal override void ReserveOwned(long bytes, int references) { }
        internal override ProfileSqlQueryCommand CreateCommand(string sql)
        { RequireCurrent(); return new MicrosoftCommand(this, SqliteLocalMailStore.CreateCommand(connection, sql, transaction)); }
        internal override Task CommitReadAsync(CancellationToken token)
        { RequireCurrent(); return transaction.CommitAsync(token); }

        private sealed class MicrosoftCommand(MicrosoftProfileSqlQuery source,
            SqliteCommand actual) : ProfileSqlQueryCommand
        {
            private SqliteCommand? command = actual;
            private Task? close;
            internal override void AddParameter(string name, object? value)
            { source.RequireCurrent(); SqliteLocalMailStore.AddParameter(command ?? throw SourceSnapshotHeld(), name, value); }
            internal override async Task<ProfileSqlQueryReader> ExecuteReaderAsync(CancellationToken token)
            {
                source.RequireCurrent(); var retained = command ?? throw SourceSnapshotHeld();
                var reader = await AcquireProfileSqlPhysicalResourceAsync(
                    async () => await retained.ExecuteReaderAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
                return new MicrosoftReader(source, reader);
            }
            public override ValueTask DisposeAsync()
            { close ??= CloseAsync(); return new(close); }
            private async Task CloseAsync()
            {
                if (command is { } retained) await RetireProfileSqlResourceAsync(retained).ConfigureAwait(false);
                command = null; // Only after the exact underlying physical close.
            }
        }
        private sealed class MicrosoftReader(MicrosoftProfileSqlQuery source,
            SqliteDataReader actual) : ProfileSqlQueryReader
        {
            private SqliteDataReader? reader = actual;
            private Task? close;
            private SqliteDataReader Require()
            { source.RequireCurrent(); return reader ?? throw SourceSnapshotHeld(); }
            internal override Task<bool> ReadAsync(CancellationToken token) => Require().ReadAsync(token);
            internal override bool IsDBNull(int column) => Require().IsDBNull(column);
            internal override int GetInt32(int column) => Require().GetInt32(column);
            internal override long GetInt64(int column) => Require().GetInt64(column);
            internal override double GetDouble(int column) => Require().GetDouble(column);
            internal override string GetString(int column) => Require().GetString(column);
            internal override byte[] GetByteArray(int column)
            {
                var current = Require();
                // Non-NULL runtime type before the direct value factory. This
                // path must never ask computed columns for stream origin metadata.
                if (current.IsDBNull(column) || current.GetFieldType(column) != typeof(byte[]))
                    throw new SourceSqlMalformedException("Source SQL byte values require a non-null native BLOB.");
                return current.GetFieldValue<byte[]>(column);
            }
            public override ValueTask DisposeAsync()
            { close ??= CloseAsync(); return new(close); }
            private async Task CloseAsync()
            {
                if (reader is { } retained) await RetireProfileSqlResourceAsync(retained).ConfigureAwait(false);
                reader = null;
            }
        }
    }
}
