// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Text;
using SQLitePCL;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public sealed partial class ProfileRecoveryRootCapture
    {
        // Source-only prerequisite. The existing canonical Rules and logical
        // readers share this exact transaction. Actual coordinator/export/UI
        // routing and producer/feed composition remain required; this private
        // receiver is no public history or continuity issuer.
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunCanonicalHistoricalProfileAsync(
            HistoricalSqlReadBudget budget,
            Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> actualRetainedPageConsumer,
            Func<RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> actualRetainedConsumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(budget); ArgumentNullException.ThrowIfNull(actualRetainedPageConsumer);
            ArgumentNullException.ThrowIfNull(actualRetainedConsumer);
            if (budget.MaximumLiveStatements <= 0 || budget.MaximumOwnedArrays < 4 || budget.MaximumWorkingBytes < 0)
                throw RecoveryHeld();
            var actual = historical ?? throw RecoveryHeld();
            read.RequireCurrentOwnership(participant, store);
            actual.Registry.ReserveHistoricalSourceOwnership(8192, 128);
            return RunHistoricalAsync((context, cancellation) => context.RunActualCanonicalProfileAsync(
                budget, actualRetainedPageConsumer, actualRetainedConsumer, cancellation), token);
        }

        private sealed partial class HistoricalSourceContext
        {
            internal Task RunActualCanonicalProfileAsync(HistoricalSqlReadBudget budget,
                Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> actualRetainedPageConsumer,
                Func<RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> actualRetainedConsumer,
                CancellationToken token) => RunActualSqlAsync(budget, async (reader, cancelled) =>
                {
                    var owner = nativeSource ?? throw RecoveryHeld();
                    var known = await owner.ReadCanonicalProfileAsync(reader, actualRetainedPageConsumer, cancelled).ConfigureAwait(false);
                    var consumer = actualRetainedConsumer(known.Rules, known.Logical, cancelled) ?? throw RecoveryHeld();
                    await consumer.ConfigureAwait(false); // Native/result graph stays retained until settlement.
                }, token);

            private sealed partial class HistoricalNativeSource
            {
                private HistoricalRulesQuery? canonicalQuery;
                internal async Task<(RuleOriginalSourceSqlSnapshot Rules, ProfileLogicalSqlSection Logical)>
                    ReadCanonicalProfileAsync(HistoricalSqlRead reader,
                    Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> actualRetainedPageConsumer,
                    CancellationToken token)
                {
                    RequireActualContext();
                    if (!ReferenceEquals(actualReader, reader) || canonicalQuery is not null || !produced)
                        throw RecoveryHeld();
                    // Codec's initial arrays, physical loan, transport/result,
                    // fixed async/cached-close controls before their factories.
                    context.owner.Registry.ReserveHistoricalSourceOwnership(262144, 16384);
                    canonicalQuery = new HistoricalRulesQuery(this);
                    canonicalQuery.Prepare();
                    canonicalQuery.PrepareLogical(actualRetainedPageConsumer);
                    canonicalQuery.ConfigureReadConnection(token); // Real connection controls before first prepare.
                    await canonicalQuery.BeginReadAsync(token).ConfigureAwait(false);
                    // Genuine observed encoding before the existing raw Rules
                    // byte guards and strict decoder; no manifest/header guess.
                    await context.owner.Root.store.ReadProfileSqlEncodingAsync(
                        canonicalQuery.Logical, token).ConfigureAwait(false);
                    await ReadOriginalSourceSqlSnapshotCoreAsync(canonicalQuery,
                        candidate => canonicalQuery.Known = candidate, token, commitRead: false).ConfigureAwait(false);
                    await context.owner.Root.store.ReadProfileLogicalSqlAsync(
                        canonicalQuery.Logical, token).ConfigureAwait(false); // Sole actual read commit.
                    if (!canonicalQuery.Logical.ReadCommitKnown) throw RecoveryHeld();
                    return (canonicalQuery.Known ?? throw RecoveryHeld(), canonicalQuery.KnownLogical);
                }

                private sealed class HistoricalRulesQuery(HistoricalNativeSource actual) : ProfileSqlQuery,
                    IAsyncDisposable
                {
                    private readonly HistoricalNativeSource actualOwner = actual;
                    private ProfilePhysicalResourceLoan? physical;
                    private RuleOriginalSourceSqlCodecOwnership? codec;
                    private bool begun, committed, logicalWorkingAdmitted, rulesModelsAdmitted;
                    private HistoricalLogicalRead? logical;
                    private Task? close;
                    internal RuleOriginalSourceSqlSnapshot? Known;
                    internal ProfileSqlBorrowedRead Logical => logical ?? throw RecoveryHeld();
                    internal ProfileLogicalSqlSection KnownLogical => Logical.Known;
                    internal override ProfilePhysicalResourceLoan Physical => physical ?? throw RecoveryHeld();
                    internal override RuleOriginalSourceSqlCodecOwnership Codec => codec ?? throw RecoveryHeld();
                    internal void Prepare()
                    {
                        RequireCurrent();
                        physical = new ProfilePhysicalResourceLoan(actualOwner.ObserveRetirement);
                        codec = new RuleOriginalSourceSqlCodecOwnership(actualOwner.ObserveBody,
                            actualOwner.ObserveRetirement, actualOwner.ObserveRetirement);
                        physical.Retain(codec.CaptureTemporaryRetirement);
                    }
                    internal void PrepareLogical(Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumer)
                    {
                        RequireCurrent(); if (logical is not null) throw RecoveryHeld();
                        // Serial <=1MiB lexical tokens/backings/hash/text scratch,
                        // <=1024 schema names and <=128x256 table/column/section
                        // model and validation controls. This is an owned peak,
                        // not a process/GC/library-private heap certificate.
                        ReserveOwned(checked(128L * 1024 * 1024 + 256L *
                            ProfileLogicalSqlLimits.MaximumTables * ProfileLogicalSqlLimits.MaximumColumns),
                            checked(4 * 1024 * 1024 + 16 *
                            ProfileLogicalSqlLimits.MaximumTables * ProfileLogicalSqlLimits.MaximumColumns));
                        logical = new HistoricalLogicalRead(this, actualOwner.context.owner.Root.store, consumer);
                    }
                    private sealed class HistoricalLogicalRead(HistoricalRulesQuery query,
                        SqliteLocalMailStore store,
                        Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumer)
                        : ProfileSqlBorrowedRead(store, query, consumer)
                    {
                        internal override void RequireCurrent()
                        {
                            query.RequireCurrent();
                            if (!ReferenceEquals(query.logical, this)) throw RecoveryHeld();
                        }
                        protected override void RecordActual(Exception error) => query.RecordBody(error);
                    }
                    internal override int SourceTextUnitBytes => Logical.TextEncoding switch
                    {
                        ProfileLogicalSqlTextEncoding.Utf8 => 1,
                        ProfileLogicalSqlTextEncoding.Utf16LittleEndian or ProfileLogicalSqlTextEncoding.Utf16BigEndian => 2,
                        _ => throw RecoveryHeld()
                    };
                    internal override int SourceWireTextUpperMultiplier => SourceTextUnitBytes;
                    internal override string DecodeSourceText(ReadOnlySpan<byte> bytes, int maximumUtf8Bytes)
                    {
                        Encoding decoder = Logical.TextEncoding switch
                        {
                            ProfileLogicalSqlTextEncoding.Utf8 => new UTF8Encoding(false, true),
                            ProfileLogicalSqlTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
                            ProfileLogicalSqlTextEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true),
                            _ => throw RecoveryHeld()
                        };
                        var text = decoder.GetString(bytes);
                        if (Encoding.UTF8.GetByteCount(text) > maximumUtf8Bytes) throw new SourceSqlMalformedException(
                            "Historical Rules text exceeds its canonical UTF8 field.");
                        return text;
                    }
                    internal override void ReserveLogicalWorking(IReadOnlyList<ProfileLogicalSqlTableObservation> observations)
                    {
                        RequireCurrent(); if (logicalWorkingAdmitted) throw RecoveryHeld();
                        long maximumBytes = 0, maximumReferences = 0;
                        foreach (var observed in observations)
                        {
                            if (observed.Table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly) continue;
                            var rows = Math.Min(observed.ObservedRowCount, ProfileLogicalSqlLimits.MaximumRowsPerPage);
                            var cells = checked(rows * observed.Table.Columns.Count);
                            var encoded = Math.Min(ProfileLogicalSqlLimits.MaximumPageBytes, checked(
                                ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(observed.Table) + observed.ObservedRawBytes +
                                rows * (9L * observed.Table.Columns.Count + (observed.Table.HasSourceRowId ? 8 : 0))));
                            // Pending page + next row + captured page + encoded frame
                            // + previous last row + serial input/capture scratch;
                            // cell DTO/wrapper/list/array/key comparison controls.
                            maximumBytes = Math.Max(maximumBytes, checked(6L * encoded + 512L * cells + 1024 * 1024));
                            maximumReferences = Math.Max(maximumReferences, checked(16L * cells + 8192));
                        }
                        ReserveOwned(maximumBytes, checked((int)maximumReferences));
                        logicalWorkingAdmitted = true; // Only after real admission, for one serial working peak.
                    }
                    internal override void RequireCurrent()
                    {
                        actualOwner.RequireActualContext();
                        if (!ReferenceEquals(actualOwner.canonicalQuery, this) || close is not null || !actualOwner.produced)
                            throw RecoveryHeld();
                    }
                    internal override void RecordBody(Exception failure) => actualOwner.ObserveBody(failure);
                    internal override void ReserveOwned(long bytes, int references)
                    {
                        RequireCurrent();
                        actualOwner.context.owner.Registry.ReserveHistoricalSourceOwnership(bytes, references);
                    }
                    internal override void ReserveRulesModels(int rows, long bytes, long groups, long actions)
                    {
                        if (rows < 0 || rows > RuleOriginalExecutionCodec.MaximumSourceSqlRows || bytes < 0 ||
                            bytes > RuleOriginalExecutionCodec.MaximumSourceSqlBytes || groups < 0 || actions < 0)
                            throw RecoveryHeld();
                        // Two canonical captures per strict row, raw/closed/snapshot
                        // copies, byte-backed JSON/writer scratch, immutable text,
                        // list/array/model/control overlaps. The actual scalar totals
                        // are bounded data from the same read transaction, not authority.
                        ReserveOwned(checked(8L * 1024 * 1024 + 64L * bytes + 8192L * rows +
                            512L * groups + 512L * actions), checked((int)(4L * bytes + 128L * rows +
                            32L * groups + 32L * actions)));
                        rulesModelsAdmitted = true;
                    }
                    internal override ProfileSqlQueryCommand CreateCommand(string sql)
                    {
                        RequireCurrent();
                        ReserveOwned(checked(2048L + 2L * sql.Length), 64);
                        var command = new NativeCommand(this, sql);
                        Physical.Retain(command.PhysicalOwner); return command; // Before the first prepare/native receiver.
                    }
                    internal void ConfigureReadConnection(CancellationToken token)
                    {
                        RequireCurrent(); if (begun || committed) throw RecoveryHeld();
                        // The largest closed projection is typeof/value/raw/length for
                        // each compiled column plus one rowid. SQL fragments are
                        // trusted generated literals/identifiers, never user SQL.
                        var columns = ProfileSqlTables.Max(table => table.Columns.Length);
                        if (columns is < 1 or > ProfileLogicalSqlLimits.MaximumColumns) throw RecoveryHeld();
                        var outputs = Math.Max(21, checked(4 * columns + 1));
                        // Main value/raw/sort payload stays unchanged. The added
                        // length integer joins the existing three sort-key controls.
                        // This controls a construct, not aggregate SQLite/process
                        // memory, and larger/unexpected records refuse before copy.
                        var record = checked(3 * ProfileLogicalSqlLimits.MaximumPageBytes +
                            64 * (7 * columns + 1) + 4096);
                        // Compiled schema CREATE/view text can contain additional
                        // compound terms. A trusted-literal occurrence upper bound
                        // preserves them; it is not a parser or schema authority.
                        var compound = 3;
                        foreach (var migration in SqliteSchema.Migrations)
                        {
                            var count = 1; var at = 0;
                            while ((at = migration.Sql.IndexOf("union", at, StringComparison.OrdinalIgnoreCase)) >= 0)
                            { count = checked(count + 1); at += 5; }
                            compound = Math.Max(compound, count);
                        }
                        // Fixed callback/delegate/provider-extra/registration and
                        // diagnostics controls before their Core/native factories.
                        ReserveOwned(8192, 128);
                        Run(db =>
                        {
                            Limit(raw.SQLITE_LIMIT_SQL_LENGTH, 1024 * 1024);
                            Limit(raw.SQLITE_LIMIT_LENGTH, record);
                            Limit(raw.SQLITE_LIMIT_COLUMN, outputs);
                            Limit(raw.SQLITE_LIMIT_EXPR_DEPTH, checked(columns + 64));
                            Limit(raw.SQLITE_LIMIT_COMPOUND_SELECT, compound);
                            Limit(raw.SQLITE_LIMIT_VARIABLE_NUMBER, 2);
                            Limit(raw.SQLITE_LIMIT_FUNCTION_ARG, checked(columns + 1));
                            Limit(raw.SQLITE_LIMIT_VDBE_OP, 1024 * 1024);
                            Limit(raw.SQLITE_LIMIT_ATTACHED, 0);
                            Limit(raw.SQLITE_LIMIT_WORKER_THREADS, 0);
                            (actualOwner.actualSdk ?? throw RecoveryHeld()).ConfigureActualReadConnection(db, token);
                            return 0;
                            void Limit(int category, int desired)
                            {
                                _ = raw.sqlite3_limit(db, category, desired);
                                var observed = raw.sqlite3_limit(db, category, -1);
                                if (observed < 0 || observed > desired || desired > 0 && observed == 0)
                                    throw RecoveryHeld(); // No silent unsupported/unlimited construct.
                            }
                        });
                    }
                    internal async Task BeginReadAsync(CancellationToken token)
                    {
                        RequireCurrent(); if (begun || committed) throw RecoveryHeld();
                        await ExecuteControlAsync("BEGIN DEFERRED;", token).ConfigureAwait(false);
                        begun = true;
                    }
                    internal override async Task CommitReadAsync(CancellationToken token)
                    {
                        RequireCurrent(); if (!begun || committed) throw RecoveryHeld();
                        await ExecuteControlAsync("COMMIT;", token, () => committed = true).ConfigureAwait(false);
                    }
                    internal override Task CommitLogicalReadAsync(ProfileSqlBorrowedRead actualRead,
                        ProfileLogicalSqlSection actualCandidate, CancellationToken token)
                    {
                        RequireCurrent();
                        if (!begun || committed || !ReferenceEquals(logical, actualRead) ||
                            !ReferenceEquals(actualRead.Query, this)) throw RecoveryHeld();
                        // Extra closed async-frame fields/control references are
                        // admitted before that factory; no capture/delegate is
                        // manufactured before this reservation.
                        ReserveOwned(512, 8);
                        return ExecuteControlAsync("COMMIT;", token,
                            logicalRead: actualRead, logicalCandidate: actualCandidate);
                    }
                    private async Task ExecuteControlAsync(string sql, CancellationToken token, Action? commit = null,
                        ProfileSqlBorrowedRead? logicalRead = null, ProfileLogicalSqlSection? logicalCandidate = null)
                    {
                        var command = CreateCommand(sql); Exception? first = null;
                        ProfileSqlQueryReader? reader = null;
                        try
                        {
                            reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                            if (await reader.ReadAsync(token).ConfigureAwait(false)) throw RecoveryHeld();
                            commit?.Invoke(); // Exact ordinary read ACK before fallible helper retirement.
                            if (logicalRead is not null)
                            {
                                committed = true;
                                logicalRead.Known = logicalCandidate!; logicalRead.ReadCommitKnown = true;
                            }
                        }
                        catch (Exception failure) { first = failure; RecordBody(failure); }
                        if (reader is not null) try { await reader.DisposeAsync().ConfigureAwait(false); }
                            catch (Exception failure) { first ??= failure; actualOwner.ObserveRetirement(failure); }
                        try { await command.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception failure) { first ??= failure; actualOwner.ObserveRetirement(failure); }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    }
                    private T Run<T>(Func<sqlite3, T> action)
                    { RequireCurrent(); return actualOwner.RunActual(actualOwner.actualReader ?? throw RecoveryHeld(), action); }
                    public ValueTask DisposeAsync()
                    {
                        if (close is not null) return new(close);
                        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        close = completion.Task; // Cache before any real child close/callback.
                        _ = CloseAsync(completion); return new(close);
                    }
                    private async Task CloseAsync(TaskCompletionSource completion)
                    {
                        try
                        {
                            if (physical is { } loan) await loan.DisposeAsync().ConfigureAwait(false);
                            if (codec is { } retained) await retained.DisposeAsync().ConfigureAwait(false);
                            // B retains every alias/result/credit, including native owner.
                            codec = null; physical = null; Known = null; logical = null; completion.TrySetResult();
                        }
                        catch (Exception failure)
                        { actualOwner.ObserveRetirement(failure); completion.TrySetException(failure); }
                    }

                    private sealed class QueryChild(Func<ValueTask> actualClose) : IAsyncDisposable
                    { public ValueTask DisposeAsync() => actualClose(); }
                    private sealed class NativeCommand : ProfileSqlQueryCommand
                    {
                        private readonly HistoricalRulesQuery source;
                        private readonly string sql;
                        internal readonly IAsyncDisposable PhysicalOwner;
                        internal NativeCommand(HistoricalRulesQuery actual, string fixedSql)
                        {
                            source = actual; owner = actual; sql = fixedSql;
                            PhysicalOwner = new QueryChild(CloseActualAsync);
                        }
                        private readonly HistoricalRulesQuery owner;
                        private readonly (string Name, object? Value)[] parameters = new (string, object?)[2];
                        private int parameterCount;
                        private sqlite3_stmt? statement;
                        private NativeReader? reader;
                        private bool prepared, closing;
                        private Exception? retirement;
                        private Task? close;
                        internal override void AddParameter(string name, object? value)
                        {
                            source.RequireCurrent();
                            if (prepared || closing || parameterCount == parameters.Length ||
                                value is not (int or string) || parameters.Take(parameterCount).Any(p => p.Name == name))
                                throw RecoveryHeld();
                            parameters[parameterCount++] = (name, value);
                        }
                        internal override Task<ProfileSqlQueryReader> ExecuteReaderAsync(CancellationToken token)
                        {
                            source.RequireCurrent(); token.ThrowIfCancellationRequested();
                            if (prepared || closing || reader is not null) throw RecoveryHeld();
                            source.ReserveOwned(2048, 64);
                            reader = new NativeReader(this); source.Physical.Retain(reader.PhysicalOwner);
                            // The command/result receiver is held before prepare. Core's
                            // actual member owns every out receiver even on failed return.
                            source.Run(db =>
                            {
                                var code = raw.sqlite3_prepare_v2(db, sql, out statement);
                                if (code != raw.SQLITE_OK || statement is null || raw.sqlite3_stmt_readonly(statement) == 0)
                                    throw new InvalidDataException("Historical source query could not be prepared read-only.");
                                if (raw.sqlite3_bind_parameter_count(statement) != parameterCount) throw RecoveryHeld();
                                for (var i = 0; i < parameterCount; ++i)
                                {
                                    var parameter = parameters[i];
                                    var index = raw.sqlite3_bind_parameter_index(statement, parameter.Name);
                                    if (index <= 0) throw RecoveryHeld();
                                    code = parameter.Value is int number ? raw.sqlite3_bind_int(statement, index, number)
                                        : raw.sqlite3_bind_text(statement, index, (string)parameter.Value!);
                                    if (code != raw.SQLITE_OK) throw new InvalidDataException("Historical query parameter was not accepted.");
                                }
                                prepared = true; return 0;
                            });
                            return Task.FromResult<ProfileSqlQueryReader>(reader);
                        }
                        private T Run<T>(NativeReader exact, Func<sqlite3_stmt, T> action)
                        {
                            if (!prepared || closing || !ReferenceEquals(reader, exact) || statement is null)
                                throw RecoveryHeld();
                            return source.Run(_ => action(statement));
                        }
                        public override ValueTask DisposeAsync() => new(source.Physical.RetireAsync(PhysicalOwner));
                        private ValueTask CloseActualAsync()
                        {
                            if (close is not null) return new(close);
                            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            close = completion.Task; closing = true;
                            _ = CloseActualCoreAsync(completion); return new(close);
                        }
                        private async Task CloseActualCoreAsync(TaskCompletionSource completion)
                        {
                            try
                            {
                                if (reader is { } actualReader)
                                    await source.Physical.RetireAsync(actualReader.PhysicalOwner).ConfigureAwait(false);
                                if (statement is { } retained)
                                    (source.actualOwner.actualSdk ?? throw RecoveryHeld()).RetireActualStatement(retained);
                                // The signed borrower verified actual destruction and
                                // storage consumption before any alias/parameter sever.
                                statement = null; reader = null; Array.Clear(parameters); completion.TrySetResult();
                            }
                            catch (Exception failure)
                            { retirement ??= failure; source.actualOwner.ObserveRetirement(failure); completion.TrySetException(retirement); }
                        }
                        private sealed class NativeReader : ProfileSqlQueryReader
                        {
                            private readonly NativeCommand command;
                            internal readonly IAsyncDisposable PhysicalOwner;
                            internal NativeReader(NativeCommand actual)
                            { command = actual; PhysicalOwner = new QueryChild(CloseActualAsync); }
                            private bool row, done, closed;
                            internal override Task<bool> ReadAsync(CancellationToken token)
                            {
                                token.ThrowIfCancellationRequested(); if (closed) throw RecoveryHeld();
                                if (done) return Task.FromResult(false);
                                var result = command.Run(this, statement => raw.sqlite3_step(statement));
                                if (result == raw.SQLITE_ROW) row = true;
                                else if (result == raw.SQLITE_DONE) { row = false; done = true; }
                                else
                                {
                                    if (result == raw.SQLITE_INTERRUPT) token.ThrowIfCancellationRequested();
                                    throw new InvalidDataException("Historical source query did not complete its actual step.");
                                }
                                return Task.FromResult(row);
                            }
                            private T Read<T>(int column, Func<sqlite3_stmt, T> action)
                            {
                                if (!row || closed) throw RecoveryHeld();
                                return command.Run(this, statement =>
                                {
                                    if (column < 0 || column >= raw.sqlite3_column_count(statement)) throw RecoveryHeld();
                                    return action(statement);
                                });
                            }
                            internal override bool IsDBNull(int column) => Read(column,
                                statement => raw.sqlite3_column_type(statement, column) == raw.SQLITE_NULL);
                            internal override long GetInt64(int column) => Read(column, statement =>
                            {
                                if (raw.sqlite3_column_type(statement, column) != raw.SQLITE_INTEGER) throw RecoveryHeld();
                                return raw.sqlite3_column_int64(statement, column);
                            });
                            internal override int GetInt32(int column) => checked((int)GetInt64(column));
                            internal override double GetDouble(int column) => Read(column, statement =>
                            {
                                if (raw.sqlite3_column_type(statement, column) != raw.SQLITE_FLOAT) throw RecoveryHeld();
                                return raw.sqlite3_column_double(statement, column);
                            });
                            internal override string GetString(int column) => Read(column, statement =>
                            {
                                if (raw.sqlite3_column_type(statement, column) != raw.SQLITE_TEXT) throw RecoveryHeld();
                                // Force UTF8 first; TEXT-to-BLOB then preserves those
                                // exact bytes, including embedded NULs. A NUL-scanned
                                // utf8z string must never admit only a schema-name prefix.
                                _ = raw.sqlite3_column_text(statement, column);
                                var length = raw.sqlite3_column_bytes(statement, column);
                                var text = raw.sqlite3_column_blob(statement, column);
                                if (length <= 0 || text.Length != length || length > 1024 * 1024) throw new IOException(
                                    "Historical source text has no complete UTF8 column value.");
                                // Logical metadata's fixed serial scalar/string peak
                                // is already held; do not accumulate credits per row.
                                if (command.owner.logical is null)
                                    command.owner.ReserveOwned(checked(256L + 4L * length), 16);
                                // Same permissive provider scalar semantics as ADO;
                                // canonical raw row BLOB text retains its separate
                                // strict decoder. No native view escapes this frame.
                                return Encoding.UTF8.GetString(text);
                            });
                            internal override byte[] GetByteArray(int column) => Read(column, statement =>
                            {
                                if (raw.sqlite3_column_type(statement, column) != raw.SQLITE_BLOB) throw RecoveryHeld();
                                var bytes = raw.sqlite3_column_blob(statement, column);
                                if (!command.owner.rulesModelsAdmitted)
                                    command.owner.ReserveOwned(checked(256L + bytes.Length), 16);
                                return bytes.ToArray(); // Copy while the exact actual native/SDK frame is live.
                            });
                            public override ValueTask DisposeAsync() =>
                                new(command.owner.Physical.RetireAsync(PhysicalOwner));
                            private ValueTask CloseActualAsync()
                            { closed = true; row = false; return ValueTask.CompletedTask; }
                        }
                    }
                }
            }
        }
    }
}
