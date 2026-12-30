// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

[Collection("TapalIntegrationHeavySequential")]
public sealed class Wave50PureSoftwareBacklogIntegrationTests
{
    private static string CreatePrivateScratchRoot(string prefix)
    {
        var raw = Path.Combine(AppContext.BaseDirectory, ".w50-scratch", $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        if (OperatingSystem.IsMacOS())
            File.SetUnixFileMode(raw, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.GetFullPath(raw);
    }

    private static void CreatePrivateSubdir(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void SafeDelete(string path)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class EnrollingTestNativeBacking(
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer trustedFreshIssuer,
        Func<RuleContinuityNativeCallFacts, ValueTask>? onReleaseAsync = null)
        : IRuleContinuityNativeBacking
    {
        public Task<RuleContinuityNativeLease> AcquireAsync(
            RuleContinuityProfileBinding expectedBinding,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<RuleContinuityNativeLease>(
                new Lease(expectedBinding, store, trustedFreshIssuer, onReleaseAsync));
        }

        private sealed class Lease(
            RuleContinuityProfileBinding binding,
            ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
            IRuleFreshProfileCreationIssuer trustedFreshIssuer,
            Func<RuleContinuityNativeCallFacts, ValueTask>? onReleaseAsync)
            : RuleContinuityNativeLeaseOwner(binding, trustedFreshIssuer)
        {
            private int held = 1;
            protected override bool ExclusionIsHeld => Volatile.Read(ref held) != 0;

            protected override void ValidateExclusion()
            {
                if (!ExclusionIsHeld)
                    throw new InvalidOperationException("Native exclusion released.");
            }

            protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts) =>
                store.TryGetValue(item, out var existing) ? (byte[])existing.Clone() : null;

            protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
            {
                var added = store.TryAdd(item, (byte[])candidate.Clone());
                facts.WriteState = added ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
                return added;
            }

            protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
            {
                store[item] = (byte[])candidate.Clone();
                facts.WriteState = RuleContinuityNativeWriteState.Accepted;
            }

            protected override async ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
            {
                try
                {
                    if (onReleaseAsync is not null)
                        await onReleaseAsync(facts).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref held, 0);
                }
            }
        }
    }

    [Fact]
    public async Task L1386_rule_fresh_profile_enrollment_retains_lower_physical_custody_and_faulted_close_b_keeps_failure()
    {
        var root = CreatePrivateScratchRoot("tapal-w50-enroll-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            const string installationId = "11111111111111111111111111111111";

            // 1. Positive path: distinct creation lease implements IRuleFreshProfileEnrollmentPhysicalCustody, enrolls once, and blocks reuse.
            var okProfilesRoot = Path.Combine(root, "ok-profiles");
            var okSecretsRoot = Path.Combine(root, "ok-secrets");
            CreatePrivateSubdir(okProfilesRoot);
            CreatePrivateSubdir(okSecretsRoot);
            var okSecrets = new FileDevelopmentSecretStore(okSecretsRoot);

            await using (var creator = new RuleFreshProfileCreator(okProfilesRoot, installationId, okSecrets))
            {
                await using var creation = await creator.CreateDistinctAsync(ct);
                Assert.IsAssignableFrom<IRuleFreshProfileEnrollmentPhysicalCustody>(creation);

                var nativeStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
                var session = new RuleFreshProfileEnrollmentSession(creator, new EnrollingTestNativeBacking(nativeStore, creator));
                var result = await session.EnrollAsync(creation, ct);

                Assert.Equal(RuleFreshProfileEnrollmentDisposition.ReadyWrittenAndReadBack, result.Disposition);
                Assert.Null(result.HeldReason);
                Assert.True(result.ReadyWriteAndReadbackKnown);
                result.RequireCompletedRoutingFacts();
                Assert.False(creation.IsCurrentlyOwned);

                await Assert.ThrowsAsync<InvalidOperationException>(() => creation.RunEnrollmentOnceAsync(() => Task.FromResult(1), ct));
            }

            // 2. Close-B fault path: fault during native exclusion release preserves Held state while still retiring outer creator lifecycle.
            var failProfilesRoot = Path.Combine(root, "fail-profiles");
            var failSecretsRoot = Path.Combine(root, "fail-secrets");
            CreatePrivateSubdir(failProfilesRoot);
            CreatePrivateSubdir(failSecretsRoot);
            var failSecrets = new FileDevelopmentSecretStore(failSecretsRoot);

            await using var failCreator = new RuleFreshProfileCreator(failProfilesRoot, installationId, failSecrets);
            await using var failCreation = await failCreator.CreateDistinctAsync(ct);
            var failSession = new RuleFreshProfileEnrollmentSession(
                failCreator,
                new EnrollingTestNativeBacking(
                    new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>(),
                    failCreator,
                    onReleaseAsync: _ => throw new IOException("Simulated lower close-B native exclusion failure.")));

            RuleFreshProfileEnrollmentResult? failResult = null;
            var caught = await Record.ExceptionAsync(async () => failResult = await failSession.EnrollAsync(failCreation, ct));
            Assert.Null(caught);
            Assert.NotNull(failResult);
            Assert.Equal(RuleFreshProfileEnrollmentDisposition.Held, failResult.Disposition);
            var rethrown = Assert.Throws<IOException>(() => failResult.RequireCompletedRoutingFacts());
            Assert.Contains("Simulated lower close-B native exclusion failure.", rethrown.Message, StringComparison.Ordinal);
            Assert.False(failCreation.IsCurrentlyOwned);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void L3634_historical_recovery_owner_preserves_nested_nonpublic_visibility_and_budget_guards()
    {
        var captureType = typeof(SqliteLocalMailStore.ProfileRecoveryRootCapture);
        var nestedTypes = captureType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);

        var sourceContext = nestedTypes.SingleOrDefault(t => t.Name == "HistoricalSourceContext");
        Assert.NotNull(sourceContext);
        Assert.False(sourceContext.IsNestedPublic);

        var sourceNested = sourceContext.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
        var nativeSource = sourceNested.SingleOrDefault(t => t.Name == "HistoricalNativeSource");
        Assert.NotNull(nativeSource);
        Assert.False(nativeSource.IsNestedPublic);

        // Canonical query & portable capture fields remain private inside HistoricalNativeSource and expose no external mutator.
        var nativeFields = nativeSource.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Contains(nativeFields, f => f.Name == "canonicalQuery" && f.IsPrivate);
        Assert.Contains(nativeFields, f => f.Name == "portableCapture" && f.IsPrivate);

        var rulesQueryType = nativeSource.GetNestedType("HistoricalRulesQuery", BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(rulesQueryType);
        Assert.False(rulesQueryType.IsNestedPublic);

        // Verify HistoricalSqlReadBudget constructor/record exists non-publicly inside ProfileRecoveryRootCapture.
        var budgetType = nestedTypes.SingleOrDefault(t => t.Name == "HistoricalSqlReadBudget");
        Assert.NotNull(budgetType);
        Assert.False(budgetType.IsNestedPublic);
    }

    [Fact]
    public async Task L3635_pre_schema_sqlite_limits_configure_readback_and_block_attach_without_affecting_ordinary_store()
    {
        Tapal.Data.Store.Sqlite.SqliteRuntime.Initialize();
        var root = CreatePrivateScratchRoot("tapal-w50-limits-");
        try
        {
            var roDbPath = Path.Combine(root, "ro-source.db");
            await using (var setup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = roDbPath, Pooling = false }.ToString()))
            {
                await setup.OpenAsync();
                await using var cmd = setup.CreateCommand();
                cmd.CommandText = "CREATE TABLE sample(id INTEGER PRIMARY KEY, note TEXT NOT NULL); INSERT INTO sample VALUES(1, 'ok');";
                await cmd.ExecuteNonQueryAsync();
            }

            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open_v2(
                roDbPath,
                out var db,
                raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_NOMUTEX,
                null));
            Assert.NotNull(db);
            try
            {
                (int Category, int Desired)[] limits =
                [
                    (raw.SQLITE_LIMIT_SQL_LENGTH, 1024 * 1024),
                    (raw.SQLITE_LIMIT_LENGTH, 4096),
                    (raw.SQLITE_LIMIT_COLUMN, 21),
                    (raw.SQLITE_LIMIT_EXPR_DEPTH, 65),
                    (raw.SQLITE_LIMIT_COMPOUND_SELECT, 3),
                    (raw.SQLITE_LIMIT_VARIABLE_NUMBER, 2),
                    (raw.SQLITE_LIMIT_FUNCTION_ARG, 2),
                    (raw.SQLITE_LIMIT_VDBE_OP, 1024 * 1024),
                    (raw.SQLITE_LIMIT_ATTACHED, 0),
                    (raw.SQLITE_LIMIT_WORKER_THREADS, 0)
                ];

                foreach (var (category, desired) in limits)
                {
                    _ = raw.sqlite3_limit(db, category, desired);
                    var observed = raw.sqlite3_limit(db, category, -1);
                    Assert.True(observed >= 0 && observed <= desired, $"Limit {category} observed={observed} desired={desired}");
                    if (desired > 0)
                        Assert.True(observed > 0, $"Limit {category} collapsed to 0 for desired={desired}");
                }

                // Read query works under configured limits.
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_prepare_v2(db, "SELECT note FROM sample WHERE id = 1;", out var selectStmt));
                try
                {
                    Assert.Equal(raw.SQLITE_ROW, raw.sqlite3_step(selectStmt));
                    Assert.Equal("ok", raw.sqlite3_column_text(selectStmt, 0).utf8_to_string());
                }
                finally
                {
                    raw.sqlite3_finalize(selectStmt);
                }

                // ATTACH DATABASE must fail closed under SQLITE_LIMIT_ATTACHED=0 during sqlite3_step.
                var attachRc = raw.sqlite3_prepare_v2(db, "ATTACH DATABASE ':memory:' AS extra;", out var attachStmt);
                if (attachRc == raw.SQLITE_OK)
                {
                    Assert.NotNull(attachStmt);
                    try
                    {
                        var stepRc = raw.sqlite3_step(attachStmt);
                        Assert.Equal(raw.SQLITE_ERROR, stepRc);
                        Assert.Contains("attached", raw.sqlite3_errmsg(db).utf8_to_string(), StringComparison.OrdinalIgnoreCase);
                    }
                    finally
                    {
                        raw.sqlite3_finalize(attachStmt);
                    }
                }
                else if (attachStmt is not null)
                {
                    raw.sqlite3_finalize(attachStmt);
                }
            }
            finally
            {
                db.Dispose();
            }

            // Ordinary SqliteLocalMailStore operations on the same process remain unaffected.
            var ordinaryStore = new SqliteLocalMailStore(
                new TapalStoreOptions(Path.Combine(root, "ordinary.db"), Path.Combine(root, "ordinary-blobs"),
                    EncryptAtRest: false, EnableFullTextSearch: true),
                new InMemorySecretStore());
            await ordinaryStore.InitializeAsync(CancellationToken.None);
            await ordinaryStore.UpsertAccountAsync(
                new MailAccount("acct-ord", "Ordinary", "ord@example.test", MailProviderKind.ImapSmtp, false),
                CancellationToken.None);
            Assert.Single(await ordinaryStore.ListAccountsAsync(CancellationToken.None));
        }
        finally
        {
            SafeDelete(root);
        }
    }
}
