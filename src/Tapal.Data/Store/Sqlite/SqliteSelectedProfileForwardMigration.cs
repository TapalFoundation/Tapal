using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static InvalidDataException SelectedMigrationHeld() =>
        new("Selected-profile forward migration is held; existing history and keys were preserved.");

    private readonly object selectedInitializationFlightGate = new();
    private SelectedInitializationFlight? selectedInitializationFlight;
    private sealed class SelectedInitializationFlight(CancellationToken cancellationToken)
    {
        internal CancellationToken CancellationToken { get; } = cancellationToken;
        internal TaskCompletionSource<bool> Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Producer;
        internal Exception? SetupFailure;
    }

    private Task InitializeSelectedExistingAsync(CancellationToken cancellationToken)
    {
        lock (selectedInitializationFlightGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selectedInitializationClosing) throw SelectedMigrationHeld();
            // Concurrent explicit callers join the same real flight through its
            // physical retirement AND final readiness publication. A replacement
            // cannot be admitted while the former producer is still unsettled.
            if (selectedInitializationFlight?.Producer is { IsCompleted: false } actual) return actual;
            var flight = new SelectedInitializationFlight(cancellationToken);
            try
            {
                var producer = RunSelectedExistingInitializationAsync(flight);
                flight.Producer = producer;
                selectedInitializationFlight = flight;
                initializedBacking = false;
                flight.Start.TrySetResult(true); // Physical launch follows retained actual identity.
                return producer;
            }
            catch (Exception error)
            { ProfileMutationDomain.RecordCurrentBodyFailure(error);
                flight.SetupFailure = error;
                if (flight.Producer is not null) selectedInitializationFlight = flight;
                initializedBacking = false;
                flight.Start.TrySetResult(false);
                // If an actual task was created, every public caller still joins
                // it. No post-creation admission failure detaches its cleanup.
                if (flight.Producer is { } retained) return retained;
                throw;
            }
        }
    }

    private async Task RunSelectedExistingInitializationAsync(SelectedInitializationFlight flight)
    {
        if (!await flight.Start.Task.ConfigureAwait(false))
            ExceptionDispatchInfo.Capture(flight.SetupFailure ?? SelectedMigrationHeld()).Throw();
        var cancellationToken = flight.CancellationToken;
        Tapal.Core.Contracts.IProfileMutationExecution? lifecycleExecution = null; ProfileOwnedDatabaseLease? lifecycle = null; SqliteConnection? connection = null;
        RetainedRuleOriginalContinuityJournalReader? reader = null;
        RuleOriginalHistoryReviewLease? review = null;
        RuleSelectedProfileForwardMigrationResult? known = null;
        Exception? first = null; var ownsGate = false; var admitted = false;
        try
        {
            lifecycle = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
            lifecycleExecution = lifecycle.EnterExecution();
            await initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false); ownsGate = true;
            // Every explicit selected initialization re-observes the full target
            // as well as predecessor prefixes. Failed prior DDL/retirement is
            // never bypassed through a cached initialized/catalog fast path.
            {
                RequireSelectedProfileFiles(); startupRecoveryObservation = null;
                connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                // Both mailbox and blob encryption use existing-only selected
                // keys. Neither initialization path creates/reset keys here.
                await blobStore.InitializeEncryptionAsync(cancellationToken).ConfigureAwait(false);
                await ExecuteSelectedMigrationCommandAsync(connection, null, "PRAGMA foreign_keys = ON;", cancellationToken).ConfigureAwait(false);
                await ExecuteSelectedMigrationCommandAsync(connection, null, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);
                var before = await ReadSelectedMigrationSnapshotAsync(connection, cancellationToken).ConfigureAwait(false);
                RuleOriginalHistoryListing? local = null;
                await ReadLocalOriginalHistoryAsync(connection, value => local = value, cancellationToken).ConfigureAwait(false);
                RequireSelectedSnapshotHistory(before, local!);
                var issuer = Volatile.Read(ref boundRuleOriginalContinuityIssuer) as IRuleOriginalHistoryReviewIssuer;
                if (issuer is null || issuer.Binding != options.RequiredExistingProfile) throw SelectedMigrationHeld();
                reader = new(connection);
                var context = new RuleOriginalHistoryReviewContext(before.Epoch, before.Head, before.Count, reader);
                review = await issuer.AcquireHistoryReviewAsync(context, cancellationToken).ConfigureAwait(false);
                if (review is null || !ReferenceEquals(review.Issuer, issuer) || !ReferenceEquals(review.Context, context) ||
                    !issuer.OwnsReviewLease(review)) throw SelectedMigrationHeld();
                var prior = await review.ReadKnownHistoryAsync(cancellationToken).ConfigureAwait(false);
                RequireSelectedSnapshotHistory(before, prior);
                if (!prior.ContinuityVerified) throw SelectedMigrationHeld();
                // Re-read before DDL as well: every actual known reason and full
                // canonical original must agree, with no native/file write.
                prior = await review.ReadFreshUnchangedHistoryAsync(prior, context, cancellationToken).ConfigureAwait(false);
                if (!issuer.OwnsReviewLease(review)) throw SelectedMigrationHeld();
                foreach (var original in prior.Originals)
                    if (original.ProfileFingerprint != issuer.Binding.ProfileFingerprint ||
                        original.RosterFormatVersion is not (1 or 2 or 3 or 4 or 5) ||
                        original.RosterFormatVersion==4 && before.Prefix is not (119 or 120 or 121 or 122 or 123) || original.RosterFormatVersion >
                            RuleOriginalExecutionCodec.SourceSqlMaximumRosterFormatForSelectedCatalog(before.Prefix))
                        throw SelectedMigrationHeld();
                var suffix = SqliteSchema.Migrations.Skip(before.Prefix).Select(row => row.Id).ToArray();
                var candidate = new RuleSelectedProfileForwardMigrationResult(issuer.Binding, before.Prefix,
                    SqliteSchema.Migrations.Count, Array.AsReadOnly(suffix),
                    suffix.Length == 0 ? RuleSelectedProfileSqlMigrationObservation.CompleteTargetCatalogObserved
                        : RuleSelectedProfileSqlMigrationObservation.SuffixCommitAcknowledged, before.Head, before.Count);
                if (suffix.Length == 0) known = candidate;
                else
                {
                    // The retained reader refuses new reads and joins all actual
                    // reads before this one same-connection writer transaction.
                    IDisposable? phase = null; SqliteTransaction? transaction = null; Exception? writerFailure = null;
                    try
                    {
                        phase = await reader.EnterWriterPhaseAsync(cancellationToken).ConfigureAwait(false);
                        transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                        var current = await ReadSelectedMigrationSnapshotCoreAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                        if (current != before || !issuer.OwnsReviewLease(review)) throw SelectedMigrationHeld();
                        foreach (var (id, sql) in SqliteSchema.Migrations.Skip(before.Prefix))
                        {
                            if(id==SqliteSchema.FutureRuleExecutionMigrationId)
                            {
                                var predecessor=await ReadExactSelectedCatalogAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                                if(predecessor!=118)throw SelectedMigrationHeld();
                                await RequireExactSelectedOriginalSchemaAsync(connection,transaction,118,cancellationToken).ConfigureAwait(false);
                                await RequireFuture119MigrationDependenciesAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                            }
                            if(id==SqliteSchema.MailSubscriptionCurrentActionsMigrationId)
                            {
                                var predecessor=await ReadExactSelectedCatalogAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                                if(predecessor!=121)throw SelectedMigrationHeld();
                                await RequireExactSelectedOriginalSchemaAsync(connection,transaction,121,cancellationToken).ConfigureAwait(false);
                                await RequireSubscriptionCurrentActions122MigrationDependenciesAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                            }
                            if(id==SqliteSchema.StopRetentionAndVcardOriginMigrationId)
                            {
                                var predecessor=await ReadExactSelectedCatalogAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                                if(predecessor!=122)throw SelectedMigrationHeld();
                                await RequireExactSelectedOriginalSchemaAsync(connection,transaction,122,cancellationToken).ConfigureAwait(false);
                                await RequireStopRetentionAndVcardOrigin123MigrationDependenciesAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                            }
                            if(id==SqliteSchema.MailCleaningCohortsMigrationId)
                            {
                                var predecessor=await ReadExactSelectedCatalogAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                                if(predecessor!=120)throw SelectedMigrationHeld();
                                await RequireExactSelectedOriginalSchemaAsync(connection,transaction,120,cancellationToken).ConfigureAwait(false);
                                await RequireFuture119MigrationDependenciesAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                            }
                            if(id==SqliteSchema.MimeCleaningProtectionEvidenceMigrationId)
                            {
                                var predecessor=await ReadExactSelectedCatalogAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                                if(predecessor!=119)throw SelectedMigrationHeld();
                                await RequireExactSelectedOriginalSchemaAsync(connection,transaction,119,cancellationToken).ConfigureAwait(false);
                                await RequireMimeCleaning120MigrationDependenciesAsync(connection,transaction,cancellationToken).ConfigureAwait(false);
                            }
                            var legacyAlterTable = id == SqliteSchema.GenericBlobWriterBindingsMigrationId;
                            if (legacyAlterTable)
                                await ExecuteSelectedMigrationCommandAsync(connection, transaction, "PRAGMA legacy_alter_table = ON;", cancellationToken).ConfigureAwait(false);
                            Exception? migrationFailure = null;
                            try
                            {
                                await ExecuteSelectedMigrationCommandAsync(connection, transaction, sql, cancellationToken).ConfigureAwait(false);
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
                                    try
                                    {
                                        await ExecuteSelectedMigrationCommandAsync(
                                            connection,
                                            transaction,
                                            "PRAGMA legacy_alter_table = OFF;",
                                            migrationFailure is null ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
                                    }
                                    catch (Exception) when (migrationFailure is not null)
                                    {
                                    }
                                }
                            }
                            await ExecuteSelectedMigrationCommandAsync(connection, transaction,
                                "INSERT INTO schema_migrations(id,applied_at_utc) VALUES($id,$at);", cancellationToken,
                                ("$id", id), ("$at", FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
                        }
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                        known = candidate; // FIRST operation after actual Commit, before any disposal.
                    }
                    catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); writerFailure = reader.FirstFailure ?? error; }
                    finally
                    {
                        if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); } catch (Exception error) { writerFailure ??= error; }
                        if (phase is not null) try { phase.Dispose(); } catch (Exception error) { writerFailure ??= error; }
                    }
                    if (writerFailure is not null) ExceptionDispatchInfo.Capture(writerFailure).Throw();
                }
                // The existing reader phase owns this same-connection derived writer.
                IDisposable? filesIndexPhase = null; Exception? filesIndexFailure = null;
                try
                {
                    filesIndexPhase = await reader.EnterWriterPhaseAsync(cancellationToken).ConfigureAwait(false);
                    await EstablishFilesSearchIndexStartupBaselineAsync(connection, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) { filesIndexFailure = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
                finally { if (filesIndexPhase is not null) try { filesIndexPhase.Dispose(); } catch (Exception error) { filesIndexFailure ??= error; } }
                if (filesIndexFailure is not null) ExceptionDispatchInfo.Capture(filesIndexFailure).Throw();
                // Zero-suffix retry is deliberately not a fast success path.
                // Actual target schema, identity/head/count including Ready0,
                // and every original are read again under the same owners.
                var after = await ReadSelectedMigrationSnapshotAsync(connection, cancellationToken).ConfigureAwait(false);
                if (after.Prefix != SqliteSchema.Migrations.Count || after.Epoch != before.Epoch ||
                    after.Head != before.Head || after.Count != before.Count) throw SelectedMigrationHeld();
                var post = new RuleOriginalHistoryReviewContext(after.Epoch, after.Head, after.Count, reader);
                var fresh = await review.ReadFreshUnchangedHistoryAsync(prior, post, cancellationToken).ConfigureAwait(false);
                RequireSelectedSnapshotHistory(after, fresh);
                if (!fresh.ContinuityVerified || !issuer.OwnsReviewLease(review)) throw SelectedMigrationHeld();
                known = known! with { FreshUnchangedHistoryVerifiedAtRead = true };
                admitted = true;
            }
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); first = reader?.FirstFailure ?? error; }
        finally
        {
            reader?.CloseAdmission(); first ??= reader?.FirstFailure;
            // Join actual admitted read/native/file work before the borrowed
            // connection, init gate and actual physical lifecycle can retire.
            if (review is not null) try { await review.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (reader is not null) try { await reader.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (ownsGate) try { initializationGate.Release(); } catch (Exception error) { first ??= error; }
            if (lifecycle is not null) try { lifecycleExecution?.Dispose(); lifecycleExecution = null; await lifecycle.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        // No observer/provider is called here. This exact flight cannot be
        // replaced while its real task is unsettled, including after physical
        // retirement. Account for any retained admission fault before readiness.
        lock (selectedInitializationFlightGate)
        {
            first ??= flight.SetupFailure;
            if (!ReferenceEquals(selectedInitializationFlight, flight)) first ??= SelectedMigrationHeld();
            if (first is null && admitted) initializedBacking = true;
            // The selected getter also requires this producer's successful
            // completion. No borrowed core sees readiness in the interval
            // between this assignment and actual Task completion.
        }
        if (first is not null)
        {
            if (known is not null) throw new RuleSelectedProfileForwardMigrationKnownException(known, first);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private sealed record SelectedMigrationSnapshot(int Prefix, string Epoch, long Head, int Count);
    private static void RequireSelectedSnapshotHistory(SelectedMigrationSnapshot snapshot, RuleOriginalHistoryListing listing)
    {
        if (!listing.CompleteLocalListing || listing.DatabaseEpoch != snapshot.Epoch ||
            listing.ObservedJournalHeadRevision != snapshot.Head || listing.Originals.Count != snapshot.Count)
            throw SelectedMigrationHeld();
    }

    private async Task<SelectedMigrationSnapshot> ReadSelectedMigrationSnapshotAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        SqliteTransaction? transaction = null; SelectedMigrationSnapshot? actual = null; Exception? first = null;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            actual = await ReadSelectedMigrationSnapshotCoreAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return actual!;
    }

    private async Task<SelectedMigrationSnapshot> ReadSelectedMigrationSnapshotCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var prefix = await ReadExactSelectedCatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await RequireExactSelectedOriginalSchemaAsync(connection, transaction, prefix, cancellationToken).ConfigureAwait(false);
        var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var count = await ReadBoundedOriginalJournalRowCountAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (identity is null || identity.Value.Epoch != options.RequiredExistingProfile!.DatabaseEpoch || count is null)
            throw SelectedMigrationHeld();
        return new(prefix, identity.Value.Epoch, identity.Value.Head, count.Value);
    }

    private static async Task ExecuteSelectedMigrationCommandAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string sql, CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        SqliteCommand? command = null; Exception? first = null;
        try
        {
            command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand()); command.Transaction = transaction; command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
