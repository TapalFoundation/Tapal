using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
#if INNVT_FRAMEWORK_OPENSOURCE
using Innvt.Framework.Contracts.Storage;
#else
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Core.Recovery;
#endif
using Tapal.Core.Contracts;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Security;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : ILocalMailStore, IFolderMetadataWriteStore, IAttachmentMemoryService, INotificationBadgeStore, IMailCommandService, IAgentAuditStore, IProviderMessageIdentityStore
{
    private const string UncertainProviderOutcomeMessage =
        "Tapal stopped before it could confirm this provider action. Review Sent or Drafts before deciding whether to discard the local retry.";
    private const string InterruptedIdempotentOperationMessage =
        "Tapal recovered this action after an interrupted provider request. Provider state must be verified before the action is repeated.";
    private const string ExpiredGraphCategoryOperationMessage =
        "Tapal lost ownership while verifying a Microsoft Graph category action. Review the message and queued label action before retrying.";
    private const string ExpiredGraphMessageOperationMessage =
        "Tapal lost ownership of a Microsoft Graph message action before confirming its provider result. Review the message and queued action before retrying.";
    // Match the outbound JSON admission budget. SQLite measures the stored TEXT
    // before Microsoft.Data.Sqlite is allowed to turn it into a managed string.
    private const int MaximumQueuedOutboundPayloadBytes = 64 * 1024 * 1024;
    private const int MaximumSyncCheckpointStateBytes = 64 * 1024 * 1024;
    private const int MaximumMailPageLimit = 10_000;
    private const int MaximumContactWriteBatch = 10_000;
    // A reserved historical sample ID is an exclusion fence, not a fixture
    // ownership receipt or authority to delete any current row.
    private const string ExcludeLegacySampleMessageSql =
        "m.account_id <> '" + LegacySampleMailboxIdentity.AccountId + "'";
    private const string OversizedQueuedOutboundPayloadMessage =
        "This queued Send or SaveDraft request exceeds the local payload limit. Tapal stopped automatic replay; review the original queued action before deciding what to do.";

    private readonly TapalStoreOptions options;
    private readonly MailStoreLayout layout;
    private readonly ISecretStore? secretStore;
    private readonly IRetainedMailRuleDocumentIssuer? ruleDocumentIssuer;
    private readonly AttachmentBlobStore blobStore;
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private readonly SqlCipherDerivedKeyCache derivedKeyCache = new();
    internal Func<string, Exception?>? BeforeApplyMigrationTestHook { get; set; }
    public bool LastMigrationRestoredPreMigrationSnapshot { get; private set; }
    public string? LastMigrationSnapshotPath { get; private set; }
    public string? LastMigrationSnapshotSha384 { get; private set; }
#if !INNVT_FRAMEWORK_OPENSOURCE
    public InnvtDatabaseMigrationReport? LastMigrationReport { get; private set; }
#endif
    private bool initializedBacking;
    private long normalAccountMutationEpoch;
    private int normalAccountMutationInFlight;

    public long? NormalAccountMutationEpoch => Volatile.Read(ref normalAccountMutationEpoch);
    public int NormalAccountMutationInFlight => Volatile.Read(ref normalAccountMutationInFlight);
    private bool initialized
    {
        get
        {
            if (options.RequiredExistingProfile is null) return initializedBacking;
            lock (selectedInitializationFlightGate)
                return !selectedInitializationClosing && initializedBacking && selectedInitializationFlight?.Producer is { IsCompletedSuccessfully: true };
        }
        set => initializedBacking = value;
    }

    public SqliteLocalMailStore(
        TapalStoreOptions options,
        ISecretStore? secretStore = null,
        IRetainedMailRuleDocumentIssuer? ruleDocumentIssuer = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.RequiredExistingProfile is not null && !options.EncryptAtRest)
            throw new ArgumentException("Selected established profiles require their existing encryption keys.");
        layout = new MailStoreLayout(options);
        this.options = layout.Options;
        this.secretStore = secretStore;
        this.ruleDocumentIssuer = ruleDocumentIssuer;
        blobStore = new AttachmentBlobStore(
            this.options.BlobRoot,
            secretStore,
            this.options.EncryptAtRest,
            $"{this.options.EncryptionKeyName}.blobs.v1",
            requireExistingEncryptionKey: this.options.RequiredExistingProfile is not null);
    }

    // The rule-only conditional action uses this issuer-bound admission. The
    // issuer retains its file gate until the command settles; ordinary mail
    // commands never use this seam.
    private IRetainedMailRuleDocumentOperation RetainRuleDocumentOperation(
        IRetainedMailRuleDocumentAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(admission);
        var issuer = ruleDocumentIssuer ?? throw new InvalidOperationException(
            "This mail store has no bound rules-document issuer.");
        return issuer.RetainOperation(admission);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (options.RequiredExistingProfile is not null)
        {
            await InitializeSelectedExistingAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    // Every public operation owns the same-path lease through all physical
    // connection disposal and blob work. Core methods must not reacquire it.
    // Durable recovery generations and exclusive blob-root registration remain
    // separate required work; this lease does not establish those guarantees.
    private async Task<ProfileOwnedDatabaseLease> AcquireOperationLeaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            MailStoreLayout.ResolvedLayout? beforeLease = null;
            var existingDiagnostic = completionSqlFaultScope.Value is { } diagnostic && ReferenceEquals(diagnostic.Owner.Store, this)
            ? diagnostic.Diagnostics : null;
            var lease = await ProfileOwnedDatabaseLease.AcquireCoreAsync(options.DatabasePath,
                ProfileMutationParticipant, this, cancellationToken, options.RequiredExistingProfile is not null,
                existingDiagnostic, beforeLowerAcquisition: () =>
                { RequireSelectedProfileFiles(); beforeLease = layout.Inspect(); }).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                layout.Admit(beforeLease!);
                RequireSelectedProfileFiles();
                return lease;
            }
            catch (Exception admissionFailure)
            {
                lease.RecordBodyFailure(admissionFailure);
                var failedAdmissionDiagnostic = completionSqlFaultScope.Value;
                if (failedAdmissionDiagnostic is not null && ReferenceEquals(failedAdmissionDiagnostic.Owner.Store, this)) failedAdmissionDiagnostic.Diagnostics.RecordBodyFailure(admissionFailure);
                if (options.RequiredExistingProfile is null) await lease.DisposeAsync();
                else try { await lease.DisposeAsync(); } catch (Exception cleanup) {
                    var scope = completionSqlFaultScope.Value;
                    if (scope is not null && ReferenceEquals(scope.Owner.Store, this)) scope.Diagnostics.RecordRetirementFailure(cleanup);
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(admissionFailure).Throw();
                throw;
            }
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            var failedAcquisitionDiagnostic = completionSqlFaultScope.Value;
            if (failedAcquisitionDiagnostic is not null && ReferenceEquals(failedAcquisitionDiagnostic.Owner.Store, this))
                failedAcquisitionDiagnostic.Diagnostics.RecordBodyFailure(exception);
            throw translated;
        }
    }

    // Read-only original journal observations require an already established
    // physical lifecycle lock; this route never creates a lock or directory.
    private async Task<ProfileOwnedDatabaseLease> AcquireExistingOperationLeaseAsync(CancellationToken cancellationToken,
        SourceSnapshotPhysicalCustody? sourcePhysical = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            MailStoreLayout.ResolvedLayout? beforeLease = null;
            var lease = sourcePhysical is not null && ProfileMutationParticipant is null
                ? await sourcePhysical.AcquireUnconfiguredExistingLifecycleAsync(options.DatabasePath,
                    cancellationToken, () => beforeLease = layout.Inspect()).ConfigureAwait(false)
                : await ProfileOwnedDatabaseLease.AcquireCoreAsync(options.DatabasePath,
                    ProfileMutationParticipant, this, cancellationToken, requireExisting: true,
                    existingDiagnostics: null, beforeLowerAcquisition: () => beforeLease = layout.Inspect(),
                    beforePhysicalAcquisition: sourcePhysical is null ? null : sourcePhysical.AttachToCurrentWriterAsync).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                layout.Admit(beforeLease!);
                RequireSelectedProfileFiles();
                return lease;
            }
            catch (Exception admissionFailure)
            {
                lease.RecordBodyFailure(admissionFailure);
                if (options.RequiredExistingProfile is null) await lease.DisposeAsync();
                else try { await lease.DisposeAsync(); } catch (Exception) { /* first admission fault retained */ }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(admissionFailure).Throw();
                throw;
            }
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private void RequireSelectedProfileFiles()
    {
        if (options.RequiredExistingProfile is not { } binding) return;
        if (!IsLowerHex(binding.InstallationId, 32) || !IsLowerHex(binding.ProfileFingerprint, 64) ||
            !IsLowerHex(binding.DatabaseEpoch, 32)) throw new InvalidDataException("Selected profile binding is invalid.");
        FreshProfilePhysicalClaim.RequirePrivateDirectory(Path.GetDirectoryName(options.DatabasePath)!);
        FreshProfilePhysicalClaim.RequirePrivateDirectory(options.BlobRoot);
        FreshProfilePhysicalClaim.RequirePrivateFile(options.DatabasePath);
        var lockPath = options.DatabasePath + ".lifecycle.lock";
        if (!File.Exists(lockPath) || new FileInfo(lockPath).LinkTarget is not null ||
            (File.GetAttributes(lockPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The selected profile lifecycle is unavailable.");
    }

    private async Task RequireSelectedProfileEpochAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (options.RequiredExistingProfile is not { } binding) return;
        Microsoft.Data.Sqlite.SqliteTransaction? transaction = null; Exception? first = null;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var actual = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (actual is null || actual.Value.Epoch != binding.DatabaseEpoch)
                throw new InvalidDataException("The selected profile database epoch changed; no migration was admitted.");
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); RecordCompletionSqlBodyFailure(connection, error); }
        finally { if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); } catch (Exception error) { first ??= error; RecordCompletionSqlRetirementFailure(connection, error); } }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        if (options.RequiredExistingProfile is not null)
        {
            // Borrowed operation lifecycles never perform selected migration or
            // publish readiness before their encompassing owner retires. Actual
            // selected startup must await the explicit InitializeAsync owner.
            if (!initialized) throw new InvalidOperationException("Selected-profile initialization has not settled.");
            return;
        }
        if (initialized)
        {
            return;
        }

        await initializationGate.WaitAsync(cancellationToken);
        StartupRecoveryEvidence? attemptedEvidence = null;
        try
        {
            if (initialized)
            {
                return;
            }

            startupRecoveryObservation = null;
            // Capture before SQLite/blob initialization can modify the input set.
            // A later failure cannot authorize recovery of a different file set.
            attemptedEvidence = await CaptureStartupRecoveryEvidenceOwnedAsync(cancellationToken);
            var databaseDirectory = Path.GetDirectoryName(options.DatabasePath)!;
            Directory.CreateDirectory(databaseDirectory);
            Directory.CreateDirectory(options.BlobRoot);
            RestrictDirectoryPermissions(databaseDirectory);
            RestrictDirectoryPermissions(options.BlobRoot);
            await ValidateWalHeaderAsync(cancellationToken);

            var (connection, resolvedEncryptionKey) = await OpenConnectionWithKeyAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken);
                // Check retained history before WAL selection or any migration write.
                // An older binary must not mutate a mailbox opened by a newer one.
                await RequireCompatibleMigrationHistoryAsync(connection, cancellationToken);
                await blobStore.InitializeEncryptionAsync(cancellationToken);
                await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken);
                await ExecuteNonQueryAsync(connection, "PRAGMA synchronous = NORMAL;", cancellationToken);

                await ExecuteNonQueryAsync(
                    connection,
                """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                id TEXT PRIMARY KEY NOT NULL,
                applied_at_utc TEXT NOT NULL
            );
            """,
                    cancellationToken);

                var pendingMigrations = new List<(string Id, string Sql)>();
                var appliedCount = 0;
                foreach (var row in SqliteSchema.Migrations)
                {
                    if (await MigrationAppliedAsync(connection, row.Id, cancellationToken))
                    {
                        appliedCount++;
                    }
                    else
                    {
                        pendingMigrations.Add(row);
                    }
                }

                if (pendingMigrations.Count > 0)
                {
                    if (appliedCount > 0)
                    {
                        await ExecuteProtectedMailUpgradeAsync(
                            connection,
                            resolvedEncryptionKey,
                            appliedCount,
                            pendingMigrations,
                            cancellationToken);
                    }
                    else
                    {
                        await ApplyPendingMailMigrationsAsync(connection, pendingMigrations, cancellationToken);
                        await ExecuteNonQueryAsync(
                            connection,
                            $"PRAGMA user_version = {SqliteSchema.Migrations.Count};",
                            cancellationToken);
                    }
                }

                await EstablishFilesSearchIndexStartupBaselineAsync(connection, cancellationToken).ConfigureAwait(false);
                initialized = true;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            // Display classification is not recovery authority. Diagnose a stable
            // private copy independently; blob/migration/key errors alone cannot
            // authorize moving the mailbox. Unreadable schema/configuration is ambiguous.
            if (translated.Kind == LocalStoreFailureKind.Corrupt)
            {
                startupRecoveryObservation = attemptedEvidence is null ? null :
                    await DiagnoseStartupRecoveryOwnedAsync(attemptedEvidence, cancellationToken);
                if (startupRecoveryObservation is null) throw RecoveryAdmissionUnavailable();
            }
            throw translated;
        }
        finally
        {
            initializationGate.Release();
        }
    }

    public async Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical4 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {

                var hasMessagesTable = await ScalarAsync<long>(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'messages';",
                    cancellationToken) > 0;
                var hasFtsTable = await ScalarAsync<long>(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'messages_fts';",
                    cancellationToken) > 0;
                var encryptionAvailable = !options.EncryptAtRest ||
                    !string.IsNullOrWhiteSpace(await TryReadScalarStringAsync(connection, "PRAGMA cipher_version;", cancellationToken));
                var integrityResult = await TryReadScalarStringAsync(connection, "PRAGMA quick_check(1);", cancellationToken);
                var integrityAvailable = string.Equals(integrityResult, "ok", StringComparison.OrdinalIgnoreCase);

                return new StoreHealth(
                    DatabaseAvailable: hasMessagesTable && integrityAvailable,
                    FullTextSearchAvailable: options.EnableFullTextSearch && hasFtsTable,
                    EncryptionAvailable: encryptionAvailable,
                    Summary: hasMessagesTable && integrityAvailable
                        ? "Tapal local store is initialized."
                        : hasMessagesTable
                            ? "Tapal local store failed its integrity check."
                            : "Tapal local store has not completed initialization.");

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    /// <summary>
    /// Identifies failures caused by an existing encrypted mailbox having no matching key in the active secure store.
    /// </summary>
    public static bool IsMissingMailboxEncryptionKeyException(Exception exception) =>
        exception is InvalidOperationException &&
        exception.Message.Contains(
            "The secure store has no key for the existing encrypted mailbox",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Identifies fail-closed downgrade refusals when a database was saved by a newer version of Tapal.
    /// </summary>
    public static bool IsDowngradeRequiredException(Exception exception) =>
        exception is LocalStoreFailureException failure &&
        (failure.Kind == LocalStoreFailureKind.DowngradeRequired || failure.IsDowngradeRequired);

    /// <summary>
    /// Identifies interrupted database updates that automatically restored the verified pre-update snapshot.
    /// </summary>
    public static bool IsMigrationFailedRestoredException(Exception exception) =>
        exception is LocalStoreFailureException { Kind: LocalStoreFailureKind.MigrationFailedRestored };

    private async Task ApplyPendingMailMigrationsAsync(
        SqliteConnection connection,
        IReadOnlyList<(string Id, string Sql)> pendingMigrations,
        CancellationToken cancellationToken)
    {
        foreach (var (id, sql) in pendingMigrations)
        {
            var transaction = await AcquireProfileSqlPhysicalResourceAsync(async () => await connection.BeginTransactionAsync(cancellationToken));
            await using var profilePhysical3 = RetainProfileSqlResource(transaction);
            try
            {
                if (BeforeApplyMigrationTestHook?.Invoke(id) is { } injectedFailure)
                {
                    throw injectedFailure;
                }

                if (id == SqliteSchema.MailSubscriptionCatalogueMigrationId || id == SqliteSchema.MailSubscriptionUserMarksMigrationId ||
                    id == SqliteSchema.MailFutureRoutingMigrationId || id == SqliteSchema.FutureRuleExecutionMigrationId ||
                    id == SqliteSchema.MimeCleaningProtectionEvidenceMigrationId || id == SqliteSchema.MailCleaningCohortsMigrationId ||
                    id == SqliteSchema.MailSubscriptionCurrentActionsMigrationId || id == SqliteSchema.StopRetentionAndVcardOriginMigrationId)
                {
                    var predecessor = await ReadExactSelectedCatalogAsync(connection,
                        (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
                    var requiredPredecessor = id == SqliteSchema.StopRetentionAndVcardOriginMigrationId ? 122 : id == SqliteSchema.MailSubscriptionCurrentActionsMigrationId ? 121 : id == SqliteSchema.MailCleaningCohortsMigrationId ? 120 : id == SqliteSchema.MimeCleaningProtectionEvidenceMigrationId ? 119 : id == SqliteSchema.FutureRuleExecutionMigrationId ? 118 : id == SqliteSchema.MailFutureRoutingMigrationId ? 117 :
                        id == SqliteSchema.MailSubscriptionUserMarksMigrationId ? 116 : 115;
                    if (predecessor != requiredPredecessor) throw SelectedMigrationHeld();
                    await RequireExactSelectedOriginalSchemaAsync(connection,
                        (SqliteTransaction)transaction, predecessor, cancellationToken).ConfigureAwait(false);
                    if (id == SqliteSchema.FutureRuleExecutionMigrationId)
                        await RequireFuture119MigrationDependenciesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
                    if (id == SqliteSchema.MailCleaningCohortsMigrationId)
                        await RequireFuture119MigrationDependenciesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
                    if (id == SqliteSchema.MailSubscriptionCurrentActionsMigrationId)
                        await RequireSubscriptionCurrentActions122MigrationDependenciesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
                    if (id == SqliteSchema.StopRetentionAndVcardOriginMigrationId)
                        await RequireStopRetentionAndVcardOrigin123MigrationDependenciesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
                    if (id == SqliteSchema.MimeCleaningProtectionEvidenceMigrationId)
                        await RequireMimeCleaning120MigrationDependenciesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
                }

                var legacyAlterTable = id == SqliteSchema.GenericBlobWriterBindingsMigrationId;
                if (legacyAlterTable)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        "PRAGMA legacy_alter_table = ON;",
                        cancellationToken,
                        (SqliteTransaction)transaction);
                }

                Exception? migrationFailure = null;
                try
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        sql,
                        cancellationToken,
                        (SqliteTransaction)transaction);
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
                            await ExecuteNonQueryAsync(
                                connection,
                                "PRAGMA legacy_alter_table = OFF;",
                                migrationFailure is null ? cancellationToken : CancellationToken.None,
                                (SqliteTransaction)transaction);
                        }
                        catch (Exception) when (migrationFailure is not null)
                        {
                        }
                    }
                }

                await ExecuteNonQueryAsync(
                    connection,
                    "INSERT INTO schema_migrations (id, applied_at_utc) VALUES ($id, $appliedAt);",
                    cancellationToken,
                    (SqliteTransaction)transaction,
                    ("$id", id),
                    ("$appliedAt", FormatInstant(DateTimeOffset.UtcNow)));
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception profileBodyFailure)
            {
                profilePhysical3.RecordBodyFailure(profileBodyFailure);
                ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                throw;
            }
        }
    }

    private async Task ExecuteProtectedMailUpgradeAsync(
        SqliteConnection connection,
        string? resolvedEncryptionKey,
        int baselineCount,
        IReadOnlyList<(string Id, string Sql)> pendingMigrations,
        CancellationToken cancellationToken)
    {
        void OnStateChange(object? _, System.Data.StateChangeEventArgs args)
        {
            if (args.CurrentState != System.Data.ConnectionState.Open)
            {
                return;
            }

            if (options.EncryptAtRest && !string.IsNullOrEmpty(resolvedEncryptionKey))
            {
                using var keyCmd = connection.CreateCommand();
                keyCmd.CommandText = $"PRAGMA key = '{EscapePragmaString(resolvedEncryptionKey)}';";
                keyCmd.ExecuteNonQuery();
            }

            using var pragmaCmd = connection.CreateCommand();
            pragmaCmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
            pragmaCmd.ExecuteNonQuery();
        }

        connection.StateChange += OnStateChange;
        try
        {
#if INNVT_FRAMEWORK_OPENSOURCE
            var guardOptions = new InnvtContractDatabaseMigrationOptions
            {
                ApplicationId = "com.tapal.app",
                CurrentAppVersion = ProductionDefaults.CurrentProductVersion,
                DatabaseFilePath = options.DatabasePath,
                MaxRetainedSnapshots = 3,
                DeleteTemporarySnapshotAfterVerifiedSuccess = true,
                RequireIntegrityCheckBeforeAndAfter = true,
                LegacyBaselineVersionProbeAsync = (_, _) => ValueTask.FromResult(baselineCount),
                PrepareDatabaseFileReplacementAsync = _ =>
                {
                    derivedKeyCache.Clear();
                    SqliteConnection.ClearAllPools();
                    return ValueTask.CompletedTask;
                },
            };

            var report = await InnvtContractDatabaseMigrationSnapshotGuard.ExecuteProtectedUpgradeAsync(
                connection,
                guardOptions,
                SqliteSchema.Migrations.Count,
                async (conn, ct) =>
                {
                    await ApplyPendingMailMigrationsAsync((SqliteConnection)conn, pendingMigrations, ct).ConfigureAwait(false);
                    await ExecuteNonQueryAsync(
                        (SqliteConnection)conn,
                        $"PRAGMA user_version = {SqliteSchema.Migrations.Count};",
                        ct).ConfigureAwait(false);
                    return SqliteSchema.Migrations.Count;
                },
                cancellationToken).ConfigureAwait(false);

            LastMigrationSnapshotPath = report.PreMigrationSnapshotPath;
            LastMigrationSnapshotSha384 = report.PreMigrationSnapshotSha384;
            LastMigrationRestoredPreMigrationSnapshot = report.RestoredFromSnapshot;

            switch (report.Outcome)
            {
                case InnvtContractMigrationOutcome.Migrated:
                case InnvtContractMigrationOutcome.UpToDate:
                    if (connection.State != System.Data.ConnectionState.Open)
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return;
                case InnvtContractMigrationOutcome.RestoredPreMigrationSnapshotAfterFailure:
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.MigrationFailedRestored,
                        "A database update could not finish cleanly, so Tapal automatically restored your pre-update snapshot with zero data loss.",
                        "Try opening Tapal again or review technical details.",
                        new InvalidOperationException(report.DiagnosticMessage ?? "Database migration failed and snapshot was restored."));
                case InnvtContractMigrationOutcome.IntegrityCheckFailedBeforeMigration:
                    throw LocalStoreFailures.Corrupt(new InvalidDataException(
                        report.DiagnosticMessage ?? "Pre-migration database integrity check failed."));
                default:
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.Unavailable,
                        "Tapal could not finish updating the local mailbox.",
                        "Retry or restore from backup.",
                        new InvalidOperationException(report.DiagnosticMessage ?? "Database migration failed."));
            }
#else
            var guardOptions = new InnvtDatabaseMigrationOptions
            {
                ApplicationId = "com.tapal.app",
                CurrentAppVersion = ProductionDefaults.CurrentProductVersion,
                DatabaseFilePath = options.DatabasePath,
                MaxRetainedSnapshots = 3,
                DeleteTemporarySnapshotAfterVerifiedSuccess = true,
                RequireIntegrityCheckBeforeAndAfter = true,
                LegacyBaselineVersionProbeAsync = (_, _) => ValueTask.FromResult(baselineCount),
                PrepareDatabaseFileReplacementAsync = _ =>
                {
                    derivedKeyCache.Clear();
                    SqliteConnection.ClearAllPools();
                    return ValueTask.CompletedTask;
                },
            };

            var report = await InnvtDatabaseMigrationSnapshotGuard.ExecuteProtectedUpgradeAsync(
                connection,
                guardOptions,
                SqliteSchema.Migrations.Count,
                async (conn, ct) =>
                {
                    await ApplyPendingMailMigrationsAsync((SqliteConnection)conn, pendingMigrations, ct).ConfigureAwait(false);
                    await ExecuteNonQueryAsync(
                        (SqliteConnection)conn,
                        $"PRAGMA user_version = {SqliteSchema.Migrations.Count};",
                        ct).ConfigureAwait(false);
                    return SqliteSchema.Migrations.Count;
                },
                cancellationToken).ConfigureAwait(false);

            LastMigrationReport = report;
            LastMigrationSnapshotPath = report.PreMigrationSnapshotPath;
            LastMigrationSnapshotSha384 = report.PreMigrationSnapshotSha384;
            LastMigrationRestoredPreMigrationSnapshot = report.RestoredFromSnapshot;

            switch (report.Outcome)
            {
                case InnvtMigrationOutcome.Migrated:
                case InnvtMigrationOutcome.UpToDate:
                    if (connection.State != System.Data.ConnectionState.Open)
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return;
                case InnvtMigrationOutcome.RestoredPreMigrationSnapshotAfterFailure:
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.MigrationFailedRestored,
                        "A database update could not finish cleanly, so Tapal automatically restored your pre-update snapshot with zero data loss.",
                        "Try opening Tapal again or review technical details.",
                        new InvalidOperationException(report.DiagnosticMessage ?? "Database migration failed and snapshot was restored."));
                case InnvtMigrationOutcome.IntegrityCheckFailedBeforeMigration:
                    throw LocalStoreFailures.Corrupt(new InvalidDataException(
                        report.DiagnosticMessage ?? "Pre-migration database integrity check failed."));
                default:
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.Unavailable,
                        "Tapal could not finish updating the local mailbox.",
                        "Retry or restore from backup.",
                        new InvalidOperationException(report.DiagnosticMessage ?? "Database migration failed."));
            }
#endif
        }
        finally
        {
            connection.StateChange -= OnStateChange;
        }
    }

    public async Task<LocalStoreRecoveryResult> PreserveAndRebuildAsync(
        CancellationToken cancellationToken)
    {
        if (options.RequiredExistingProfile is not null)
            throw new InvalidOperationException("Selected profile rebuild requires supported restore admission; existing files were preserved.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical6 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical6.EnterLifecycleExecution();
        try
        {
            await initializationGate.WaitAsync(cancellationToken);
            string recoveryId;
            DateTimeOffset preservedAt;
            var preservedItemCount = 0;
            var recoveryAdmitted = false;
            try
            {
                await RequireStartupRecoveryObservationOwnedAsync(cancellationToken);
                recoveryAdmitted = true;
                derivedKeyCache.Clear();

                preservedAt = DateTimeOffset.UtcNow;
                recoveryId = $"local-mailbox-{preservedAt:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
                var databaseDirectory = Path.GetDirectoryName(options.DatabasePath)!;
                var recoveryDirectory = Path.Combine(databaseDirectory, "recovery", recoveryId);
                Directory.CreateDirectory(recoveryDirectory);
                RestrictDirectoryPermissions(recoveryDirectory);
                // Keep configured DB filenames in their own namespace. Flattening a
                // DB named recovery.json here would let the evidence write overwrite
                // its preserved bytes; a DB named blobs would collide with blob moves.
                var preservedDatabaseDirectory = Path.Combine(recoveryDirectory, "database");
                Directory.CreateDirectory(preservedDatabaseDirectory);
                RestrictDirectoryPermissions(preservedDatabaseDirectory);
                var movedItems = new List<(string Source, string Destination)>();
                try
                {
                    foreach (var source in new[]
                             {
                                 options.DatabasePath,
                                 options.DatabasePath + "-wal",
                                 options.DatabasePath + "-shm"
                             })
                    {
                        if (!File.Exists(source))
                        {
                            continue;
                        }

                        var destination = Path.Combine(preservedDatabaseDirectory, Path.GetFileName(source));
                        File.Move(source, destination);
                        movedItems.Add((source, destination));
                    }

                    if (Directory.Exists(options.BlobRoot))
                    {
                        var destination = Path.Combine(recoveryDirectory, "blobs");
                        Directory.Move(options.BlobRoot, destination);
                        movedItems.Add((options.BlobRoot, destination));
                    }

                    preservedItemCount = movedItems.Count;
                    var recoveryEvidencePath = Path.Combine(recoveryDirectory, "recovery.json");
                    var recoveryEvidence = DataJsonSerializer.SerializeRecoveryEvidence(
                        new LocalStoreRecoveryEvidence(
                            recoveryId,
                            FormatInstant(preservedAt),
                            preservedItemCount,
                            "Tapal local mailbox recovery evidence",
                            FormatVersion: 2,
                            DatabaseDirectory: "database",
                            DatabaseFileName: Path.GetFileName(options.DatabasePath)));
                    var evidenceOptions = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous
                    };
                    if (!OperatingSystem.IsWindows())
                        evidenceOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    // A preexisting report is a conflict, never permission to truncate
                    // recovery evidence. Close the writer before any rollback starts.
                    {
                        var evidence = AcquireProfileSqlPhysicalResource(() => new FileStream(recoveryEvidencePath, evidenceOptions));
                        await using var profilePhysical7 = RetainProfileSqlResource(evidence);
                        try
                        {
                            await evidence.WriteAsync(Encoding.UTF8.GetBytes(recoveryEvidence), cancellationToken);
                            await evidence.FlushAsync(cancellationToken);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    RestrictFilePermissions(recoveryEvidencePath);
                }
                catch
                {
                    foreach (var moved in movedItems.AsEnumerable().Reverse())
                    {
                        try
                        {
                            if (File.Exists(moved.Destination))
                            {
                                File.Move(moved.Destination, moved.Source);
                            }
                            else if (Directory.Exists(moved.Destination))
                            {
                                Directory.Move(moved.Destination, moved.Source);
                            }
                        }
                        catch (Exception rollbackException) when (
                            rollbackException is IOException or UnauthorizedAccessException)
                        {
                        }
                    }

                    throw;
                }
            }
            catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                throw translated;
            }
            finally
            {
                if (recoveryAdmitted) derivedKeyCache.Clear();
                initializationGate.Release();
            }

            await InitializeCoreAsync(cancellationToken);
            return new LocalStoreRecoveryResult(recoveryId, preservedAt, preservedItemCount);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    /// <summary>
    /// Verifies and atomically restores a pre-update SQLite snapshot into <see cref="SqliteLocalMailStoreOptions.DatabasePath"/>
    /// after preserving the current database and WAL files inside a timestamped recovery archive.
    /// Never deletes user files.
    /// </summary>
    public async Task<LocalStoreRecoveryResult> RestorePreMigrationSnapshotAsync(
        string snapshotPath,
        string? expectedSha384,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);
        if (options.RequiredExistingProfile is not null)
        {
            throw new InvalidOperationException("Selected profile restore requires supported admission; existing files were preserved.");
        }

        var fullSnapshotPath = Path.GetFullPath(snapshotPath);
        var snapshotInfo = new FileInfo(fullSnapshotPath);
        if (snapshotInfo.LinkTarget is not null || snapshotInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidDataException("Refusing to restore a symlinked snapshot file.");
        }

        if (!snapshotInfo.Exists || snapshotInfo.Length == 0)
        {
            throw new FileNotFoundException("Pre-update snapshot file does not exist or is empty.", fullSnapshotPath);
        }

        var snapshotBytes = await File.ReadAllBytesAsync(fullSnapshotPath, cancellationToken).ConfigureAwait(false);
        var actualSha384 = Convert.ToHexStringLower(System.Security.Cryptography.SHA384.HashData(snapshotBytes));
        if (!string.IsNullOrWhiteSpace(expectedSha384) &&
            !string.Equals(actualSha384, expectedSha384.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Pre-update snapshot checksum verification failed; existing files were left unchanged.");
        }

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysicalRestore = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysicalRestore.EnterLifecycleExecution();
        try
        {
            await initializationGate.WaitAsync(cancellationToken);
            string recoveryId;
            DateTimeOffset preservedAt;
            var preservedItemCount = 0;
            var gateCleared = false;
            try
            {
                SqliteConnection.ClearAllPools();
                derivedKeyCache.Clear();
                initializedBacking = false;
                gateCleared = true;

                var databaseDirectory = Path.GetDirectoryName(options.DatabasePath)!;
                Directory.CreateDirectory(databaseDirectory);
                preservedAt = DateTimeOffset.UtcNow;
                recoveryId = $"pre-restore-{preservedAt:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
                var recoveryDirectory = Path.Combine(databaseDirectory, "recovery", recoveryId);
                Directory.CreateDirectory(recoveryDirectory);
                RestrictDirectoryPermissions(recoveryDirectory);
                var preservedDatabaseDirectory = Path.Combine(recoveryDirectory, "database");
                Directory.CreateDirectory(preservedDatabaseDirectory);
                RestrictDirectoryPermissions(preservedDatabaseDirectory);

                var movedItems = new List<(string Source, string Destination)>();
                var tempRestorePath = Path.Combine(databaseDirectory, $".snapshot-restore-{Guid.NewGuid():N}.tmp");
                try
                {
                    foreach (var source in new[]
                             {
                                 options.DatabasePath,
                                 options.DatabasePath + "-wal",
                                 options.DatabasePath + "-shm"
                             })
                    {
                        if (!File.Exists(source))
                        {
                            continue;
                        }

                        var destination = Path.Combine(preservedDatabaseDirectory, Path.GetFileName(source));
                        File.Move(source, destination);
                        movedItems.Add((source, destination));
                    }

                    preservedItemCount = movedItems.Count;

                    var tempOptions = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous
                    };
                    if (!OperatingSystem.IsWindows())
                    {
                        tempOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    await using (var tempStream = new FileStream(tempRestorePath, tempOptions))
                    {
                        await tempStream.WriteAsync(snapshotBytes, cancellationToken).ConfigureAwait(false);
                        await tempStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        tempStream.Flush(flushToDisk: true);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(tempRestorePath, options.DatabasePath, overwrite: true);
                    RestrictFilePermissions(options.DatabasePath);

                    var recoveryEvidencePath = Path.Combine(recoveryDirectory, "recovery.json");
                    var recoveryEvidence = DataJsonSerializer.SerializeRecoveryEvidence(
                        new LocalStoreRecoveryEvidence(
                            recoveryId,
                            FormatInstant(preservedAt),
                            preservedItemCount,
                            "Tapal restored a verified pre-update local mailbox snapshot after preserving previous files",
                            FormatVersion: 2,
                            DatabaseDirectory: "database",
                            DatabaseFileName: Path.GetFileName(options.DatabasePath)));
                    var evidenceOptions = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous
                    };
                    if (!OperatingSystem.IsWindows())
                    {
                        evidenceOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    await using (var evidence = new FileStream(recoveryEvidencePath, evidenceOptions))
                    {
                        await evidence.WriteAsync(Encoding.UTF8.GetBytes(recoveryEvidence), cancellationToken).ConfigureAwait(false);
                        await evidence.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }

                    RestrictFilePermissions(recoveryEvidencePath);
                    LastMigrationSnapshotPath = fullSnapshotPath;
                    LastMigrationSnapshotSha384 = actualSha384;
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tempRestorePath))
                        {
                            File.Delete(tempRestorePath);
                        }
                    }
                    catch
                    {
                    }

                    foreach (var moved in movedItems.AsEnumerable().Reverse())
                    {
                        try
                        {
                            if (File.Exists(moved.Destination))
                            {
                                File.Move(moved.Destination, moved.Source, overwrite: true);
                            }
                        }
                        catch (Exception rollbackException) when (
                            rollbackException is IOException or UnauthorizedAccessException)
                        {
                        }
                    }

                    throw;
                }
            }
            catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                throw translated;
            }
            finally
            {
                if (gateCleared)
                {
                    derivedKeyCache.Clear();
                }

                initializationGate.Release();
            }

            await InitializeCoreAsync(cancellationToken);
            return new LocalStoreRecoveryResult(recoveryId, preservedAt, preservedItemCount);
        }
        catch (Exception profileBodyFailure)
        {
            profilePhysicalRestore.RecordBodyFailure(profileBodyFailure);
            ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
            throw;
        }
    }

    public int CurrentDatabaseSchemaVersion => SqliteSchema.Migrations.Count;

    public string DatabasePath => options.DatabasePath;

    public async Task<string> GetEncryptionKeyFingerprintSha256Async(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!options.EncryptAtRest)
        {
            return "unencrypted-local-dev";
        }

        var key = await ReadEncryptionKeyAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    public async Task ExportConsistentEncryptedDatabaseSnapshotAsync(
        string destinationFilePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullDestinationPath = Path.GetFullPath(destinationFilePath);
        var pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(fullDestinationPath, options.DatabasePath, pathComparison))
        {
            throw new ArgumentException("Backup snapshot path must differ from the active local database path.", nameof(destinationFilePath));
        }

        var destinationDirectory = Path.GetDirectoryName(fullDestinationPath);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new ArgumentException("Backup snapshot destination directory is invalid.", nameof(destinationFilePath));
        }

        Directory.CreateDirectory(destinationDirectory);

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var profilePhysicalExport = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysicalExport.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            await initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using (var connectionScope = RetainProfileSqlResource(connection))
                {
                    try
                    {
                        await ExecuteNonQueryAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception profileBodyFailure)
                    {
                        connectionScope.RecordBodyFailure(profileBodyFailure);
                        ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                        throw;
                    }
                }

                var tempSnapshotPath = Path.Combine(
                    destinationDirectory,
                    $".{Path.GetFileName(fullDestinationPath)}.{Guid.NewGuid():N}.tmp");
                try
                {
                    var writeOptions = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                    };
                    if (!OperatingSystem.IsWindows())
                    {
                        writeOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    await using (var sourceStream = new FileStream(
                        options.DatabasePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await using (var targetStream = new FileStream(tempSnapshotPath, writeOptions))
                    {
                        await sourceStream.CopyToAsync(targetStream, 81920, cancellationToken).ConfigureAwait(false);
                        await targetStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        targetStream.Flush(flushToDisk: true);
                    }

                    // Convert the isolated snapshot header from WAL to DELETE journal mode so
                    // backup verification or cloud mounts never spawn -wal/-shm sidecars.
                    await NormalizeSnapshotJournalModeToDeleteAsync(tempSnapshotPath, cancellationToken)
                        .ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(tempSnapshotPath, fullDestinationPath, overwrite: true);
                    RestrictFilePermissions(fullDestinationPath);
                }
                catch
                {
                    TryDeleteFileQuietly(tempSnapshotPath);
                    TryDeleteFileQuietly(tempSnapshotPath + "-wal");
                    TryDeleteFileQuietly(tempSnapshotPath + "-shm");

                    throw;
                }
            }
            finally
            {
                initializationGate.Release();
            }
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
        catch (Exception profileBodyFailure)
        {
            profilePhysicalExport.RecordBodyFailure(profileBodyFailure);
            ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
            throw;
        }
    }

    public async Task<bool> VerifyEncryptedDatabaseSnapshotAsync(
        string snapshotFilePath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(snapshotFilePath))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var fullSnapshotPath = Path.GetFullPath(snapshotFilePath);
        FileInfo snapshotInfo;
        try
        {
            snapshotInfo = new FileInfo(fullSnapshotPath);
            if (!snapshotInfo.Exists ||
                snapshotInfo.Length == 0 ||
                snapshotInfo.LinkTarget is not null ||
                snapshotInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }

        var walSidecarPath = fullSnapshotPath + "-wal";
        var shmSidecarPath = fullSnapshotPath + "-shm";
        var hadWalSidecar = File.Exists(walSidecarPath);
        var hadShmSidecar = File.Exists(shmSidecarPath);

        SqliteConnection? connection = null;
        try
        {
            var encryptionKey = await TryReadSnapshotEncryptionKeyAsync(cancellationToken).ConfigureAwait(false);
            if (options.EncryptAtRest && string.IsNullOrWhiteSpace(encryptionKey))
            {
                return false;
            }

            SqliteRuntime.Initialize();
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = fullSnapshotPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            if (options.EncryptAtRest)
            {
                await using var keyCmd = connection.CreateCommand();
                keyCmd.CommandText = $"PRAGMA key = '{EscapePragmaString(encryptionKey!)}';";
                await keyCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var checkCmd = connection.CreateCommand();
            checkCmd.CommandText = "PRAGMA integrity_check(1);";
            var scalar = await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return string.Equals(scalar?.ToString(), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (connection is not null)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    SqliteConnection.ClearPool(connection);
                }
                catch
                {
                }
            }

            if (!hadWalSidecar && IsZeroLengthRegularFile(walSidecarPath))
            {
                TryDeleteFileQuietly(walSidecarPath);
            }

            if (!hadShmSidecar && !File.Exists(walSidecarPath) && File.Exists(shmSidecarPath))
            {
                TryDeleteFileQuietly(shmSidecarPath);
            }
        }
    }

    private async Task<string?> TryReadSnapshotEncryptionKeyAsync(CancellationToken cancellationToken)
    {
        if (!options.EncryptAtRest || secretStore is null)
        {
            return null;
        }

        return await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken).ConfigureAwait(false);
    }

    private async Task NormalizeSnapshotJournalModeToDeleteAsync(string snapshotPath, CancellationToken cancellationToken)
    {
        var encryptionKey = await TryReadSnapshotEncryptionKeyAsync(cancellationToken).ConfigureAwait(false);
        if (options.EncryptAtRest && string.IsNullOrWhiteSpace(encryptionKey))
        {
            throw new InvalidOperationException("Encryption key is unavailable to finalize exported SQLCipher backup snapshot.");
        }

        SqliteRuntime.Initialize();
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        SqliteConnection? conn = null;
        try
        {
            conn = new SqliteConnection(connString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            if (options.EncryptAtRest)
            {
                await using var keyCmd = conn.CreateCommand();
                keyCmd.CommandText = $"PRAGMA key = '{EscapePragmaString(encryptionKey!)}';";
                await keyCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var modeCmd = conn.CreateCommand();
            modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
            await modeCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (conn is not null)
            {
                try
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    SqliteConnection.ClearPool(conn);
                }
                catch
                {
                }
            }

            TryDeleteFileQuietly(snapshotPath + "-wal");
            TryDeleteFileQuietly(snapshotPath + "-shm");
        }
    }

    private static bool IsZeroLengthRegularFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == 0 && info.LinkTarget is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public Task PurgeKnownDemoDataAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Compatibility entry point only. No verified fixture-creation receipt
        // exists for legacy rows. Subjects, addresses and ID prefixes are user
        // data, not deletion authority; startup must preserve them and must not
        // infer ownership or initialize storage to perform a heuristic purge.
        return Task.CompletedTask;
    }

    internal Func<ValueTask>? NormalAccountMutationDisposalHookForTests { get; init; }

    private sealed class TestNormalAccountMutationDisposalResource(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        private Exception? bodyFailure;
        internal void RecordBodyFailure(Exception error) => bodyFailure ??= error;

        public async ValueTask DisposeAsync()
        {
            if (bodyFailure is null)
            {
                await onDispose().ConfigureAwait(false);
                return;
            }

            try
            {
                await onDispose().ConfigureAwait(false);
            }
            catch when (ProfileMutationDomain.CurrentPhysicalResources is null)
            {
                // Preserve earlier body failure even when running without a ProfileMutationDomain loan.
            }
        }
    }

    private async Task RunNormalAccountMutationAsync(Func<Task> mutation)
    {
        Interlocked.Increment(ref normalAccountMutationInFlight);
        try
        {
            Interlocked.Increment(ref normalAccountMutationEpoch);
            await mutation().ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref normalAccountMutationInFlight); }
    }

    public Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken) =>
        RunNormalAccountMutationAsync(() => UpsertAccountCoreAsync(account, cancellationToken));

    private async Task UpsertAccountCoreAsync(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(account.Id))
            throw new InvalidOperationException("The legacy sample account ID is held for recovery review.");
        if (account.AccountIncarnationId is not null &&
            (account.ProviderKind is not (MailProviderKind.ImapSmtp or MailProviderKind.MicrosoftGraph or MailProviderKind.Gmail) ||
             !Guid.TryParseExact(account.AccountIncarnationId, "N", out var parsedIncarnation) ||
             parsedIncarnation == Guid.Empty ||
             !string.Equals(parsedIncarnation.ToString("N"), account.AccountIncarnationId, StringComparison.Ordinal)))
            throw new InvalidOperationException("Only a freshly provisioned provider account can carry a canonical account incarnation.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical8 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical8.EnterLifecycleExecution();
        var testDisposalResource = NormalAccountMutationDisposalHookForTests is { } disposalHook
            ? new TestNormalAccountMutationDisposalResource(disposalHook)
            : null;
        await using var testDisposalScope = testDisposalResource is null
            ? null
            : RetainProfileSqlResource(testDisposalResource);
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical9 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical10 = RetainProfileSqlResource(transaction);
                try
                {
                    bool exists;
                    string? storedIncarnation = null;
                    {
                        var read = CreateCommand(connection,
                            "SELECT id, account_incarnation_id FROM accounts WHERE id = $id LIMIT 1;", transaction);
                        await using var profilePhysical11 = RetainProfileSqlResource(read);
                        try
                        {
                            AddParameter(read, "$id", account.Id);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await read.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical12 = RetainProfileSqlResource(reader);
                            try
                            {
                                exists = await reader.ReadAsync(cancellationToken);
                                if (exists)
                                {
                                    if (LegacySampleMailboxIdentity.IsReservedAccountId(reader.GetString(0)))
                                        throw new InvalidOperationException("The legacy sample account ID is held for recovery review.");
                                    if (!reader.IsDBNull(1)) storedIncarnation = reader.GetString(1);
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    if (exists && !string.Equals(storedIncarnation, account.AccountIncarnationId, StringComparison.Ordinal))
                        throw new InvalidOperationException("The local account ID belongs to a different or unverified incarnation. Explicit recovery is required.");
                    // A retained S21 case can outlive its SQL account after an old/partial
                    // removal. Its account ID is not permission to create a new lifetime.
                    // Check inside this immediate transaction so cooperating upserts cannot
                    // race the retained intent read with their own account INSERT.
        if (!exists && await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents
                    WHERE account_id IS $accountId);
                """, cancellationToken, transaction, ("$accountId", account.Id)) != 0)
                        throw new InvalidOperationException(
                            "A retained IMAP move recovery case holds this account ID. Explicit recovery is required.");

                    await WriteAccountMetadataRowAsync(connection, transaction, account, exists, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {
            testDisposalResource?.RecordBodyFailure(profileBodyFailure);
            testDisposalScope?.RecordBodyFailure(profileBodyFailure);
            profilePhysical8.RecordBodyFailure(profileBodyFailure);
            ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
            throw;
        }
    }

    private static Task WriteAccountMetadataRowAsync(SqliteConnection connection, SqliteTransaction transaction,
        MailAccount account, bool update, CancellationToken token)
    {
        if (update)
            return ExecuteNonQueryAsync(connection, """
                UPDATE accounts SET display_name=$displayName, primary_address=$primaryAddress,
                    provider_kind=$providerKind, is_enabled=$isEnabled
                WHERE id=$id AND account_incarnation_id IS $incarnation;
                """, token, transaction, ("$id", account.Id),
                ("$displayName", account.DisplayName), ("$primaryAddress", account.PrimaryAddress),
                ("$providerKind", account.ProviderKind.ToString()),
                ("$isEnabled", account.IsEnabled ? 1 : 0),
                ("$incarnation", account.AccountIncarnationId));

        var initialPolicy = account.InitialSpecialFolderPolicy ?? MailSpecialFolderViewPolicy.NewInstall;
        return ExecuteNonQueryAsync(connection, """
            INSERT INTO accounts(id,display_name,primary_address,provider_kind,is_enabled,account_incarnation_id,
                special_show_sent,special_show_drafts,special_include_junk,special_include_trash,
                special_policy_new_install_baseline)
            VALUES($id,$displayName,$primaryAddress,$providerKind,$isEnabled,$incarnation,
                $showSent,$showDrafts,$includeJunk,$includeTrash,$newBaseline);
            """, token, transaction, ("$id", account.Id), ("$displayName", account.DisplayName),
        ("$primaryAddress", account.PrimaryAddress), ("$providerKind", account.ProviderKind.ToString()),
        ("$isEnabled", account.IsEnabled ? 1 : 0), ("$incarnation", account.AccountIncarnationId),
        ("$showSent", initialPolicy.ShowSentFolder ? 1 : 0),
        ("$showDrafts", initialPolicy.ShowDraftsFolder ? 1 : 0),
        ("$includeJunk", initialPolicy.IncludeJunkInAllMail ? 1 : 0),
        ("$includeTrash", initialPolicy.IncludeTrashInAllMail ? 1 : 0),
        ("$newBaseline", (account.InitialSpecialFolderBaselineNewInstall ?? true) ? 1 : 0));
    }

    public async Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical13 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical13.EnterLifecycleExecution();
        try
        {
            return await GetAccountLocalDataSummaryCoreAsync(accountId, cancellationToken);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<AccountLocalDataSummary> GetAccountLocalDataSummaryCoreAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeCoreAsync(cancellationToken);
        var connection = await OpenConnectionAsync(cancellationToken);
        await using var profilePhysical14 = RetainProfileSqlResource(connection);
        try
        {

            async Task<long> CountAsync(string sql) =>
                await ScalarAsync<long>(
                    connection,
                    sql,
                    cancellationToken,
                    parameters: [("$accountId", accountId)]);

            return new AccountLocalDataSummary(
                AccountExists: await CountAsync("SELECT COUNT(*) FROM accounts WHERE id = $accountId;") > 0,
                FolderCount: await CountAsync("SELECT COUNT(*) FROM folders WHERE account_id = $accountId;"),
                MessageCount: await CountAsync("SELECT COUNT(*) FROM messages WHERE account_id = $accountId;"),
                AttachmentCount: await CountAsync(
                    "SELECT COUNT(*) FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);"),
                AttachmentBytes: await CountAsync(
                    "SELECT COALESCE(SUM(size_bytes), 0) FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);"),
                PendingOperationCount: await CountAsync(
                    "SELECT COUNT(*) FROM operation_queue WHERE account_id = $accountId AND status NOT IN ('completed', 'cancelled');"),
                SyncCheckpointCount: await CountAsync(
                    "SELECT COUNT(*) FROM sync_checkpoints WHERE account_id = $accountId;"),
                ContactCount: await CountAsync(
                    "SELECT COUNT(*) FROM contacts WHERE source_account_id = $accountId;"),
                CalendarEventCount: await CountAsync(
                    "SELECT COUNT(*) FROM calendar_events WHERE source_account_id = $accountId;"));

        }
        catch (Exception profileBodyFailure)
        {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task SetAccountEnabledAsync(string accountId, bool isEnabled, CancellationToken cancellationToken) =>
        RunNormalAccountMutationAsync(() => SetAccountEnabledCoreAsync(accountId, isEnabled, cancellationToken));

    private async Task SetAccountEnabledCoreAsync(
        string accountId,
        bool isEnabled,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical15 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical15.EnterLifecycleExecution();
        var testDisposalResource = NormalAccountMutationDisposalHookForTests is { } disposalHook
            ? new TestNormalAccountMutationDisposalResource(disposalHook)
            : null;
        await using var testDisposalScope = testDisposalResource is null
            ? null
            : RetainProfileSqlResource(testDisposalResource);
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical16 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(
                    connection,
                    "UPDATE accounts SET is_enabled = $isEnabled WHERE id = $accountId;",
                    cancellationToken,
                    parameters:
                    [
                        ("$isEnabled", isEnabled ? 1 : 0),
                        ("$accountId", accountId)
                    ]);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {
            testDisposalResource?.RecordBodyFailure(profileBodyFailure);
            testDisposalScope?.RecordBodyFailure(profileBodyFailure);
            profilePhysical15.RecordBodyFailure(profileBodyFailure);
            ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
            throw;
        }
    }

    public async Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical17 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical17.EnterLifecycleExecution();
        try
        {
            return await GetNotificationBadgeMailboxStateCoreAsync(null, cancellationToken);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        IReadOnlyCollection<string> accountIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        cancellationToken.ThrowIfCancellationRequested();
        var capturedAccountIds = accountIds.ToArray();
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical18 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical18.EnterLifecycleExecution();
        try
        {
            return await GetNotificationBadgeMailboxStateCoreAsync(capturedAccountIds, cancellationToken);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateCoreAsync(
        IReadOnlyCollection<string>? accountIds,
        CancellationToken cancellationToken)
    {
        var normalizedAccountIds = accountIds?
            .Where(accountId => !string.IsNullOrWhiteSpace(accountId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (accountIds is not null && normalizedAccountIds?.Length == 0)
        {
            return new NotificationBadgeMailboxState(0, 0, 0);
        }

        await InitializeCoreAsync(cancellationToken);
        var connection = await OpenConnectionAsync(cancellationToken);
        await using var profilePhysical19 = RetainProfileSqlResource(connection);
        try
        {
            await QuarantineExpiredUncertainOperationsAsync(
                connection,
                accountId: null,
                DateTimeOffset.UtcNow,
                cancellationToken);
            var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            using var profilePhysical20 = RetainProfileSqlResourceSynchronously(transaction);
            try
            {
                if (normalizedAccountIds is null)
                {
                    var completeState = await ReadNotificationBadgeMailboxStateBatchAsync(
                        connection, transaction, null, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return completeState;
                }

                long allUnread = 0;
                long priorityUnread = 0;
                long operationAttention = 0;
                foreach (var batch in normalizedAccountIds.Chunk(256))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var state = await ReadNotificationBadgeMailboxStateBatchAsync(
                        connection, transaction, batch, cancellationToken);
                    allUnread = checked(allUnread + state.AllUnread);
                    priorityUnread = checked(priorityUnread + state.PriorityUnread);
                    operationAttention = checked(operationAttention + state.OperationAttention);
                }
                await transaction.CommitAsync(cancellationToken);
                return new NotificationBadgeMailboxState(allUnread, priorityUnread, operationAttention);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical20.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical19.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<NotificationBadgeMailboxState> ReadNotificationBadgeMailboxStateBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string>? accountIds,
        CancellationToken cancellationToken)
    {
        var accountParameterList = accountIds is null
            ? string.Empty
            : string.Join(", ", accountIds.Select((_, index) => $"$notificationAccount{index}"));
        var messageAccountFilter = accountIds is null
            ? string.Empty
            : $" AND account.id IN ({accountParameterList})";
        var operationAccountFilter = accountIds is null
            ? string.Empty
            : $" AND operation_account.id IN ({accountParameterList})";
        var command = CreateCommand(
            connection,
            $"""
            SELECT
                COALESCE(SUM(CASE WHEN m.is_read = 0 THEN 1 ELSE 0 END), 0) AS all_unread,
                COALESCE(SUM(CASE WHEN m.is_read = 0 AND m.is_flagged = 1 THEN 1 ELSE 0 END), 0) AS priority_unread,
                (
                    SELECT COUNT(*)
                    FROM operation_queue AS operation
                    JOIN accounts AS operation_account ON operation_account.id = operation.account_id
                    WHERE operation_account.is_enabled = 1
                      AND operation.status IN ('review_required', 'conflict')
                      AND operation_account.id <> '{LegacySampleMailboxIdentity.AccountId}'
                      {operationAccountFilter}
                ) AS operation_attention
            FROM messages AS m
            JOIN accounts AS account ON account.id = m.account_id
            JOIN folders AS folder ON folder.id = m.folder_id
            WHERE account.is_enabled = 1
              AND account.id <> '{LegacySampleMailboxIdentity.AccountId}'
              AND folder.kind NOT IN ('Junk', 'Trash')
              {messageAccountFilter};
            """, transaction);
        await using var profilePhysical21 = RetainProfileSqlResource(command);
        try
        {
            if (accountIds is not null)
            {
                for (var index = 0; index < accountIds.Count; index++)
                {
                    AddParameter(command, $"$notificationAccount{index}", accountIds[index]);
                }
            }

            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical22 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return new NotificationBadgeMailboxState(0, 0, 0);
                }

                return new NotificationBadgeMailboxState(
                    AllUnread: reader.GetInt64(0),
                    PriorityUnread: reader.GetInt64(1),
                    OperationAttention: reader.GetInt64(2));

            }
            catch (Exception profileBodyFailure)
            {profilePhysical22.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical21.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxFromSendersAsync(
        IReadOnlyCollection<string> senderEmailAddresses,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(senderEmailAddresses);
        cancellationToken.ThrowIfCancellationRequested();
        var exactSenders = senderEmailAddresses
            .Select(MailAddressIdentity.Normalize)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (exactSenders.Count == 0)
        {
            return [];
        }

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical23 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical23.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical24 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id, m.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql}
            FROM messages AS m
            JOIN accounts AS account ON account.id = m.account_id
            JOIN folders AS folder ON folder.id = m.folder_id
            WHERE account.is_enabled = 1
              AND {ExcludeLegacySampleMessageSql}
              AND folder.account_id = m.account_id
              AND folder.kind = 'Inbox'
              AND m.is_read = 0
            ORDER BY m.date_utc DESC, m.id;
            """);
                await using var profilePhysical25 = RetainProfileSqlResource(command);
                try
                {
                    var maximum = Math.Clamp(limit, 1, 512);
                    var matches = new List<MailMessageSummary>(maximum);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical26 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (matches.Count < maximum && await reader.ReadAsync(cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (exactSenders.Contains(MailAddressIdentity.Normalize(reader.GetString(3))))
                                matches.Add(ReadSummaryRow(reader));
                        }
                        return matches;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical26.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical25.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical24.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical23.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxSecurityCandidatesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical27 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical27.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical28 = RetainProfileSqlResource(connection);
            try
            {
                var subjectPredicates = SecurityAttentionClassifier.SubjectSignals
                    .Select((_, index) => $"LOWER(m.subject) LIKE $securitySignal{index} ESCAPE '\\'")
                    .ToArray();
                var command = CreateCommand(
                    connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id, m.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql}
            FROM messages AS m
            JOIN accounts AS account ON account.id = m.account_id
            JOIN folders AS folder ON folder.id = m.folder_id
            WHERE account.is_enabled = 1
              AND {ExcludeLegacySampleMessageSql}
              AND folder.account_id = m.account_id
              AND folder.kind = 'Inbox'
              AND m.is_read = 0
              AND (
                    {string.Join(" OR ", subjectPredicates)}
                    OR EXISTS (
                        SELECT 1
                        FROM message_labels AS message_label
                        JOIN labels AS label ON label.id = message_label.label_id
                        WHERE message_label.message_id = m.id
                          AND label.account_id = m.account_id
                          AND LOWER(label.name) IN ('security', 'account security')
                    )
              )
            ORDER BY m.date_utc DESC
            LIMIT $limit;
            """);
                await using var profilePhysical29 = RetainProfileSqlResource(command);
                try
                {
                    for (var index = 0; index < SecurityAttentionClassifier.SubjectSignals.Count; index++)
                    {
                        AddParameter(
                            command,
                            $"$securitySignal{index}",
                            LikePattern(SecurityAttentionClassifier.SubjectSignals[index].ToLowerInvariant()));
                    }

                    AddParameter(command, "$limit", Math.Clamp(limit, 1, 512));
                    return await ReadSummariesAsync(command, cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical29.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical28.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical27.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task PrepareAccountLocalArchiveAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException("Legacy sample-account queue history needs recovery review before local archive.");
        cancellationToken.ThrowIfCancellationRequested();
        // A name-only archive request cannot settle the reviewed account,
        // queue/POP history and configuration together. Preserve every row.
        await Task.CompletedTask;
        throw new NotSupportedException(
            "Local archive preparation requires an exact admitted removal operation.");
    }

    public Task PrepareAccountLocalArchiveForRemovalAsync(
        string accountId, string expectedGeneration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedGeneration);
        return PrepareAccountLocalArchiveAsync(accountId, cancellationToken);
    }

    private async Task PrepareAccountLocalArchiveCoreAsync(
        string accountId, CancellationToken cancellationToken,
        AccountRemovalIntentMutation intentMutation)
    {
        ArgumentNullException.ThrowIfNull(intentMutation);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException("Legacy sample-account queue history needs recovery review before local archive.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical30 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical30.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical31 = RetainProfileSqlResource(connection);
            try
            {
                await RequireDeletionForeignKeysAsync(connection, cancellationToken);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical32 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var sqliteTransaction = transaction;
                    await RequireAccountRemovalMutationAsync(connection, sqliteTransaction, accountId,
                        intentMutation, cancellationToken);
                    await RequireNoUnsettledMailCleaningForAccountRemovalAsync(connection, sqliteTransaction,
                        accountId, cancellationToken).ConfigureAwait(false);
                    await RequireNoLegacySampleQueueHistoryForAccountArchiveAsync(
                        connection, sqliteTransaction, accountId, cancellationToken);
                    await RequireSameOwnerQueueFootprintForAccountArchiveAsync(
                        connection, sqliteTransaction, accountId, cancellationToken);
                    // An archive removes the live connection needed to resolve a retained
                    // destination scan. Recheck inside the same transaction before deleting
                    // queue/checkpoint rows or disabling the account.
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents
                    WHERE account_id IS $accountId);
                """, cancellationToken, sqliteTransaction, ("$accountId", accountId)) != 0)
                        throw new InvalidOperationException(
                            "Local archive conversion is held because an IMAP destination scan intent needs review.");
                    await ExecuteNonQueryAsync(
                        connection,
                        "DELETE FROM operation_queue WHERE account_id = $accountId;",
                        cancellationToken,
                        sqliteTransaction,
                        ("$accountId", accountId));
                    await ExecuteNonQueryAsync(
                        connection,
                        "DELETE FROM sync_checkpoints WHERE account_id = $accountId;",
                        cancellationToken,
                        sqliteTransaction,
                        ("$accountId", accountId));
                    await ExecuteNonQueryAsync(
                        connection,
                        "UPDATE accounts SET is_enabled = 0 WHERE id = $accountId AND is_enabled = 1;",
                        cancellationToken,
                        sqliteTransaction,
                        ("$accountId", accountId));
                    await WriteAccountRemovalSqlStageAsync(connection, sqliteTransaction, accountId,
                        intentMutation.OperationId, AccountRemovalSqlStage.LocalArchived, cancellationToken);
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, sqliteTransaction,
                        accountId, intentMutation.OperationId, intentMutation.ExpectedGeneration,
                        intentMutation.Mode, terminalDeleted: false, cancellationToken: cancellationToken);
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical32.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical31.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical30.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        RequireNonLegacySamplePersonalInformationAccount(accountId);
        cancellationToken.ThrowIfCancellationRequested();
        // This direct route cannot capture the operation-bound contact-photo
        // pointer preimage or SQL cleanup receipt before removing PIM rows.
        await Task.CompletedTask;
        throw new NotSupportedException(
            "Account personal-information deletion requires an exact admitted removal operation.");
    }

    public Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationForRemovalAsync(
        string accountId, string expectedGeneration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedGeneration);
        return DeleteAccountPersonalInformationAsync(accountId, cancellationToken);
    }

    public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ValidateDeletionIdentity(accountId, nameof(accountId));
        cancellationToken.ThrowIfCancellationRequested();
        // This name-only route cannot prove an exact removal operation or its
        // cross-store prerequisites. Keep the SQL account and local data intact.
        return Task.FromException<AccountLocalDataDeletionResult>(new NotSupportedException(
            "Local account deletion requires an exact admitted removal operation."));
    }

    public async Task UpsertFoldersAsync(
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var snapshot = folders.ToArray();
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical33 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical33.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical34 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical35 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    // Hold the complete incoming batch before any folder INSERT or UPDATE.
                    // The actual stored owner matters even when the caller names another account.
                    foreach (var folder in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ArgumentNullException.ThrowIfNull(folder);
                        if (LegacySampleMailboxIdentity.IsReservedAccountId(folder.AccountId) ||
                await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM folders
                        WHERE id = $id AND account_id COLLATE BINARY = $reservedAccount);
                    """, cancellationToken, transaction,
                                ("$id", folder.Id), ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 0)
                            throw new InvalidOperationException("A legacy sample-account folder requires recovery review.");
                    }

                    foreach (var folder in snapshot)
                    {
                        // A future INSERT fence must distinguish a new folder from an
                        // existing exact-owner update before either statement runs. Keep
                        // that decision and the mutation under one SQLite writer lock.
            var existing = await ScalarAsync<long>(connection, """
                SELECT CASE
                    WHEN NOT EXISTS(SELECT 1 FROM accounts WHERE id = $accountId) THEN -1
                    WHEN EXISTS(SELECT 1 FROM folders WHERE id = $id AND account_id = $accountId) THEN 1
                    WHEN EXISTS(SELECT 1 FROM folders WHERE id = $id) THEN -1
                    ELSE 0 END;
                """, cancellationToken, transaction,
                            ("$id", folder.Id), ("$accountId", folder.AccountId));
                        if (existing < 0)
                            throw new InvalidOperationException("A folder identity already belongs to another or missing account.");
                        await ExecuteNonQueryAsync(
                            connection,
                            existing == 1
                    ? """
                      UPDATE folders SET account_id = $accountId, name = $name,
                          kind = $kind, provider_path = $providerPath,
                          total_count = $totalCount, unread_count = $unreadCount
                      WHERE id = $id AND account_id = $accountId;
                      """
                    : """
                      INSERT INTO folders (id, account_id, name, kind, provider_path, total_count, unread_count)
                      VALUES ($id, $accountId, $name, $kind, $providerPath, $totalCount, $unreadCount);
                      """,
                            cancellationToken,
                            transaction,
                            ("$id", folder.Id),
                            ("$accountId", folder.AccountId),
                            ("$name", folder.Name),
                            ("$kind", folder.Kind.ToString()),
                            ("$providerPath", folder.ProviderPath),
                            ("$totalCount", folder.TotalCount),
                            ("$unreadCount", folder.UnreadCount));
                        if (await ScalarAsync<long>(connection,
                                "SELECT EXISTS(SELECT 1 FROM folders WHERE id = $id AND account_id = $accountId);",
                                cancellationToken, transaction,
                                ("$id", folder.Id), ("$accountId", folder.AccountId)) != 1)
                            throw new InvalidOperationException("A folder identity already belongs to another account.");
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical35.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical34.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical33.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task UpsertLabelsAsync(
        IReadOnlyList<MailLabel> labels,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var snapshot = labels.ToArray();
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical36 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical36.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical37 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical38 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    // Hold the complete incoming batch before any label INSERT or UPDATE.
                    foreach (var label in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ArgumentNullException.ThrowIfNull(label);
                        if (LegacySampleMailboxIdentity.IsReservedAccountId(label.AccountId) ||
                await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM labels
                        WHERE id = $id AND account_id COLLATE BINARY = $reservedAccount);
                    """, cancellationToken, transaction,
                                ("$id", label.Id), ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 0)
                            throw new InvalidOperationException("A legacy sample-account label requires recovery review.");
                    }

                    foreach (var label in snapshot)
                    {
            var existing = await ScalarAsync<long>(connection, """
                SELECT CASE
                    WHEN NOT EXISTS(SELECT 1 FROM accounts WHERE id = $accountId) THEN -1
                    WHEN EXISTS(SELECT 1 FROM labels WHERE id = $id AND account_id = $accountId) THEN 1
                    WHEN EXISTS(SELECT 1 FROM labels WHERE id = $id) THEN -1
                    ELSE 0 END;
                """, cancellationToken, transaction,
                            ("$id", label.Id), ("$accountId", label.AccountId));
                        if (existing < 0)
                            throw new InvalidOperationException("A label identity already belongs to another or missing account.");
                        await ExecuteNonQueryAsync(
                            connection,
                            existing == 1
                    ? """
                      UPDATE labels SET account_id = $accountId, name = $name,
                          color = $color, provider_path = $providerPath
                      WHERE id = $id AND account_id = $accountId;
                      """
                    : """
                      INSERT INTO labels (id, account_id, name, color, provider_path)
                      VALUES ($id, $accountId, $name, $color, $providerPath);
                      """,
                            cancellationToken,
                            transaction,
                            ("$id", label.Id),
                            ("$accountId", label.AccountId),
                            ("$name", label.Name),
                            ("$color", label.Color),
                            ("$providerPath", label.ProviderPath));
                        if (await ScalarAsync<long>(connection,
                                "SELECT EXISTS(SELECT 1 FROM labels WHERE id = $id AND account_id = $accountId);",
                                cancellationToken, transaction,
                                ("$id", label.Id), ("$accountId", label.AccountId)) != 1)
                            throw new InvalidOperationException("A label identity already belongs to another account.");
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical38.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical37.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical36.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireNonLegacySampleMessageWriteAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId,
        string? incomingAccountId, CancellationToken cancellationToken)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(incomingAccountId) ||
            await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages
                    WHERE id = $messageId AND account_id COLLATE BINARY = $reservedAccount);
                """, cancellationToken, transaction,
                ("$messageId", messageId), ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 0)
            throw new InvalidOperationException("A legacy sample-account message requires recovery review.");
    }

    public async Task UpsertMessageLabelsAsync(
        string messageId,
        IReadOnlyList<string> labelIds,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(labelIds);
        cancellationToken.ThrowIfCancellationRequested();
        var incomingLabels = labelIds.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var labelId in incomingLabels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(labelId);
        }

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical39 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical39.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical40 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical41 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireNonLegacySampleMessageWriteAsync(connection, transaction, messageId,
                        null, cancellationToken);

                    // A summary may intentionally skip an absent message with queued local
                    // intent. Its subsequent label refresh must not resurrect associations
                    // or fail before operation replay can process that intent.
                    if (await ScalarAsync<long>(connection,
                        "SELECT EXISTS(SELECT 1 FROM messages WHERE id = $messageId);",
                        cancellationToken, transaction, ("$messageId", messageId)) == 0)
                        return;

                    // This replacement serves remote summary refresh and seeders. User edits
                    // and replay use their own delta/queue commands, so they are not blocked
                    // by preserving an unresolved optimistic association set here.
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM messages m WHERE m.id = $messageId AND EXISTS(
                SELECT 1 FROM operation_queue q
                WHERE (q.message_id = m.id OR (q.account_id = m.account_id
                    AND (q.message_id IS NULL OR typeof(q.message_id) != 'text' OR length(trim(q.message_id)) = 0
                        OR length(CAST(q.message_id AS BLOB)) > 16384)))
                  AND q.status IS NOT 'completed' AND q.status IS NOT 'cancelled'
                  AND (q.kind IN ('ApplyLabel','RemoveLabel','Move','Restore','Archive','Delete','Send','SaveDraft')
                    OR (q.kind IN ('MarkRead','MarkUnread','Flag','Unflag') AND
                        EXISTS(SELECT 1 FROM accounts a WHERE a.id = m.account_id AND a.provider_kind = 'Gmail'))
                    OR q.account_id IS NOT m.account_id OR q.message_id IS NOT m.id
                    OR typeof(q.status) != 'text' OR q.status NOT IN ('pending','paused','processing','review_required','conflict')
                    OR typeof(q.kind) != 'text' OR q.kind NOT IN
                        ('Send','SaveDraft','Move','Delete','Restore','Flag','Unflag','MarkRead','MarkUnread','Archive','ApplyLabel','RemoveLabel'))));
            """, cancellationToken, transaction, ("$messageId", messageId)) != 0)
                        return;

                    // Independent message/label foreign keys do not enforce account ownership.
                    // Admit the whole replacement before deleting any current association.
        if (await ScalarAsync<long>(connection, """
            SELECT NOT EXISTS(SELECT 1 FROM messages m JOIN accounts a ON a.id = m.account_id
                    JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
                    WHERE m.id = $messageId AND typeof(m.id) = 'text'
                      AND typeof(m.account_id) = 'text' AND typeof(m.folder_id) = 'text'
                      AND typeof(f.id) = 'text' AND typeof(f.account_id) = 'text')
                OR EXISTS(SELECT 1 FROM message_labels ml JOIN messages m ON m.id = ml.message_id
                    LEFT JOIN labels l ON l.id = ml.label_id
                    WHERE m.id = $messageId AND
                        (typeof(ml.message_id) != 'text' OR typeof(ml.label_id) != 'text'
                         OR l.id IS NULL OR typeof(l.account_id) != 'text'
                         OR l.account_id IS NOT m.account_id));
            """, cancellationToken, transaction, ("$messageId", messageId)) != 0)
                        throw new InvalidOperationException("The current message labels do not have verified account ownership.");
                    foreach (var labelId in incomingLabels)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages m JOIN labels l ON l.account_id = m.account_id
                    WHERE m.id = $messageId AND l.id = $labelId);
                """, cancellationToken, transaction, ("$messageId", messageId), ("$labelId", labelId)) != 1)
                            throw new InvalidOperationException("Every refreshed label must belong to the message's account.");
                    }

                    await ExecuteNonQueryAsync(
                        connection,
                        "DELETE FROM message_labels WHERE message_id = $messageId;",
                        cancellationToken,
                        transaction,
                        ("$messageId", messageId));

                    foreach (var labelId in incomingLabels)
                    {
                        await ExecuteNonQueryAsync(
                            connection,
                """
                -- The distinct incoming set follows a complete DELETE in this
                -- transaction; an ignored conflict would conceal changed data.
                INSERT INTO message_labels (message_id, label_id)
                VALUES ($messageId, $labelId);
                """,
                            cancellationToken,
                            transaction,
                            ("$messageId", messageId),
                            ("$labelId", labelId));
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical41.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical40.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical39.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static (string Name, object? Value)[] ContactWriteValues(Contact contact) =>
    [
        ("$id", contact.Id), ("$displayName", contact.DisplayName),
        ("$emailJson", DataJsonSerializer.SerializeStrings(contact.EmailAddresses)),
        ("$organization", contact.Organization), ("$notes", contact.Notes),
        ("$isFavorite", contact.IsFavorite ? 1 : 0), ("$externalUid", contact.ExternalUid),
        ("$photoUri", contact.PhotoUri), ("$sourceAccountId", contact.SourceAccountId)
    ];

    // Original INSERT/binding only. Callers retain their own admitted receipt,
    // actual operation/connection/transaction, commit and physical retirement.
    private async Task<(long Changed, string EmailJson)> InsertContactRowAsync(
        SqliteConnection connection, SqliteTransaction transaction, Contact contact, CancellationToken token)
    {
        var values = ContactWriteValues(contact);
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO contacts (id, display_name, email_json, organization, notes, is_favorite,
                external_uid, photo_uri, source_account_id)
            VALUES ($id, $displayName, $emailJson, $organization, $notes, $isFavorite,
                $externalUid, $photoUri, $sourceAccountId)
            ON CONFLICT(id) DO NOTHING;
            """, token, transaction, values).ConfigureAwait(false);
        var inserted = await ScalarAsync<long>(connection, "SELECT changes();", token, transaction).ConfigureAwait(false);
        if (inserted is < 0 or > 1)
            throw new InvalidOperationException("Contact insertion returned an invalid row count.");
        return (inserted, (string)values[2].Value!);
    }

    public async Task UpsertContactsAsync(
        IReadOnlyList<Contact> contacts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        var snapshot = new List<Contact>();
        foreach (var contact in contacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count == MaximumContactWriteBatch)
                throw new ArgumentException("Contact write batch exceeds its contact limit.", nameof(contacts));
            snapshot.Add(contact);
        }
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical42 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical42.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical43 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical44 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    var incomingContactOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var contact in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ArgumentNullException.ThrowIfNull(contact);
                        if (incomingContactOwners.TryGetValue(contact.Id, out var earlierSourceAccountId) &&
                            !string.Equals(earlierSourceAccountId, contact.SourceAccountId, StringComparison.Ordinal))
                            throw new InvalidOperationException(PimOwnerCollisionHold);
                        incomingContactOwners[contact.Id] = contact.SourceAccountId;
                        await RequireWritableLegacySampleContactTargetAsync(connection, transaction,
                            contact.Id, contact.SourceAccountId, cancellationToken);
                        await RequireMatchingContactOwnerForUpsertAsync(connection, transaction,
                            contact, cancellationToken);
                        await RequireNoGraphContactClaimForGenericWriteAsync(connection, transaction,
                            contact.Id, cancellationToken);
                    }

                    foreach (var contact in snapshot)
                    {
                        var witness = contact.ProviderPrincipalWitness;
                        if (witness is not null && !witness.IsValidFor(contact))
                            throw new InvalidOperationException("The contact principal witness does not match its provider link.");
                        await ExecuteNonQueryAsync(
                            connection,
                """
                INSERT INTO contacts (
                    id, display_name, email_json, organization, notes, is_favorite,
                    external_uid, photo_uri, source_account_id,
                    provider_witness_id, provider_witness_account_id, provider_witness_incarnation_id,
                    provider_witness_issuer, provider_witness_subject, provider_witness_resource_id)
                VALUES (
                    $id, $displayName, $emailJson, $organization, $notes, $isFavorite,
                    $externalUid, $photoUri, $sourceAccountId,
                    $witnessId, $witnessAccountId, $witnessIncarnationId,
                    $witnessIssuer, $witnessSubject, $witnessResourceId)
                ON CONFLICT(id) DO UPDATE SET
                    display_name = excluded.display_name,
                    email_json = excluded.email_json,
                    organization = excluded.organization,
                    notes = excluded.notes,
                    is_favorite = excluded.is_favorite,
                    external_uid = excluded.external_uid,
                    photo_uri = excluded.photo_uri,
                    source_account_id = excluded.source_account_id,
                    provider_witness_id = excluded.provider_witness_id,
                    provider_witness_account_id = excluded.provider_witness_account_id,
                    provider_witness_incarnation_id = excluded.provider_witness_incarnation_id,
                    provider_witness_issuer = excluded.provider_witness_issuer,
                    provider_witness_subject = excluded.provider_witness_subject,
                    provider_witness_resource_id = excluded.provider_witness_resource_id;
                """,
                            cancellationToken,
                            (SqliteTransaction)transaction,
                            [.. ContactWriteValues(contact),
                                ("$witnessId", witness?.ProviderId), ("$witnessAccountId", witness?.AccountId),
                                ("$witnessIncarnationId", witness?.AccountIncarnationId), ("$witnessIssuer", witness?.Issuer),
                                ("$witnessSubject", witness?.Subject), ("$witnessResourceId", witness?.ResourceId)]);
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical44.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical43.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical42.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task DeleteContactsAsync(
        IReadOnlyList<string> contactIds,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical45 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical45.EnterLifecycleExecution();
        try
        {
            if (contactIds.Count == 0)
            {
                return;
            }

            var targets = contactIds.Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal).ToArray();
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical46 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical47 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    foreach (var contactId in targets)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await RequireWritableLegacySampleContactTargetAsync(connection, transaction,
                            contactId, null, cancellationToken);
                        await RequireNoGraphContactClaimForGenericWriteAsync(connection, transaction,
                            contactId, cancellationToken);
                    }

                    foreach (var contactId in targets)
                    {
                        await ExecuteNonQueryAsync(
                            connection,
                """
                DELETE FROM contacts
                WHERE id = $id;
                """,
                            cancellationToken,
                            (SqliteTransaction)transaction,
                            ("$id", contactId));
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical47.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical46.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical45.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task UpsertCalendarEventsAsync(
        IReadOnlyList<CalendarEvent> events,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        cancellationToken.ThrowIfCancellationRequested();
        var count = events.Count;
        if (count is < 0 or > 10_000) throw new ArgumentException("Calendar write batch exceeds its event limit.", nameof(events));
        var sourceZoneSession = new CalendarSourceZoneSession();
        var snapshot = new CalendarEvent[count];
        long temporalCollectionItems = 0;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var calendarEvent = events[index];
            ArgumentNullException.ThrowIfNull(calendarEvent);
            var temporal = calendarEvent.Temporal is null ? null
                : CalendarTemporalResolver.ValidateCompatibilityProjection(calendarEvent, sourceZoneSession, cancellationToken);
            if (temporal is not null)
            {
                temporalCollectionItems += temporal.TimeZones.Count + temporal.RecurrenceDates.Count + temporal.ExclusionDates.Count;
                if (temporalCollectionItems > 262_144)
                    throw new ArgumentException("Calendar write batch exceeds its temporal collection limit.", nameof(events));
            }
            snapshot[index] = calendarEvent with
            {
                AttendeeEmails = SnapshotCalendarWriteList(calendarEvent.AttendeeEmails, cancellationToken),
                ReminderOffsetsMinutesBefore = calendarEvent.ReminderOffsetsMinutesBefore is null ? null
                    : SnapshotCalendarWriteList(calendarEvent.ReminderOffsetsMinutesBefore, cancellationToken),
                Temporal = temporal
            };
        }
        return UpsertCalendarEventsCoreAsync(snapshot, sourceZoneSession, cancellationToken);
    }

    private async Task UpsertCalendarEventsCoreAsync(CalendarEvent[] events,
        CalendarSourceZoneSession sourceZoneSession, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical48 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical48.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical49 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical50 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var incomingCalendarOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var calendarEvent in events)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (incomingCalendarOwners.TryGetValue(calendarEvent.Id, out var earlierSourceAccountId) &&
                            !string.Equals(earlierSourceAccountId, calendarEvent.SourceAccountId, StringComparison.Ordinal))
                            throw new InvalidOperationException(PimOwnerCollisionHold);
                        incomingCalendarOwners[calendarEvent.Id] = calendarEvent.SourceAccountId;
                    }
                    foreach (var calendarEvent in events)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (calendarEvent.RecurrenceParentId is not null &&
                            incomingCalendarOwners.TryGetValue(calendarEvent.RecurrenceParentId, out var parentSourceAccountId) &&
                            !string.Equals(parentSourceAccountId, calendarEvent.SourceAccountId, StringComparison.Ordinal))
                            throw new InvalidOperationException(PimOwnerCollisionHold);
                        await RequireWritableLegacySampleCalendarTargetAsync(connection, transaction,
                            calendarEvent, cancellationToken);
                    }

                    // Existing children of a newly inserted parent are not in the incoming
                    // batch. Scan each distinct incoming ID once, using the recurrence index
                    // and one aggregate budget, before any calendar row is written.
                    var scannedChildRows = 0;
                    long scannedChildIdentityBytes = 0;
                    foreach (var (eventId, sourceAccountId) in incomingCalendarOwners)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (rows, identityBytes) = await RequireMatchingCalendarChildrenForUpsertAsync(
                            connection, transaction, eventId, sourceAccountId,
                            Math.Min(MaximumCalendarFamilyAdmissionRows - 1,
                                MaximumCalendarUpsertAdmissionRows - scannedChildRows),
                            MaximumCalendarFamilyAdmissionBytes - scannedChildIdentityBytes,
                            cancellationToken);
                        scannedChildRows += rows;
                        scannedChildIdentityBytes += identityBytes;
                    }

                    long temporalBytes = 0;
                    foreach (var calendarEvent in events)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var temporalJson = await ResolveCalendarTemporalWriteAsync(connection, transaction, calendarEvent, sourceZoneSession, cancellationToken);
                        temporalBytes += temporalJson is null ? 0 : Encoding.UTF8.GetByteCount(temporalJson);
                        if (temporalBytes > CalendarQueryMaximumMetadataBytes)
                            throw new InvalidDataException("Calendar write batch exceeds its temporal byte limit.");
                        await ExecuteNonQueryAsync(
                            connection,
                """
                INSERT INTO calendar_events (
                    id, external_uid, summary, starts_at_utc, ends_at_utc,
                    location, organizer_email, attendee_json, recurrence_rule,
                    reminder_minutes_before, time_zone_id, availability_status,
                    recurrence_parent_id, recurrence_original_starts_at_utc,
                    recurrence_exception_kind, reminder_offsets_json,
                    source_account_id, temporal_json)
                VALUES (
                    $id, $externalUid, $summary, $startsAt, $endsAt,
                    $location, $organizerEmail, $attendeeJson, $recurrenceRule,
                    $reminderMinutesBefore, $timeZoneId, $availabilityStatus,
                    $recurrenceParentId, $recurrenceOriginalStartsAt,
                    $recurrenceExceptionKind, $reminderOffsetsJson,
                    $sourceAccountId, $temporalJson)
                ON CONFLICT(id) DO UPDATE SET
                    external_uid = excluded.external_uid,
                    summary = excluded.summary,
                    starts_at_utc = excluded.starts_at_utc,
                    ends_at_utc = excluded.ends_at_utc,
                    location = excluded.location,
                    organizer_email = excluded.organizer_email,
                    attendee_json = excluded.attendee_json,
                    recurrence_rule = excluded.recurrence_rule,
                    reminder_minutes_before = excluded.reminder_minutes_before,
                    time_zone_id = excluded.time_zone_id,
                    availability_status = excluded.availability_status,
                    recurrence_parent_id = excluded.recurrence_parent_id,
                    recurrence_original_starts_at_utc = excluded.recurrence_original_starts_at_utc,
                    recurrence_exception_kind = excluded.recurrence_exception_kind,
                    reminder_offsets_json = excluded.reminder_offsets_json,
                    source_account_id = excluded.source_account_id,
                    temporal_json = excluded.temporal_json;
                """,
                            cancellationToken,
                            (SqliteTransaction)transaction,
                            ("$id", calendarEvent.Id),
                            ("$externalUid", calendarEvent.ExternalUid),
                            ("$summary", calendarEvent.Summary),
                            ("$startsAt", FormatInstant(calendarEvent.StartsAt)),
                            ("$endsAt", FormatInstant(calendarEvent.EndsAt)),
                            ("$location", calendarEvent.Location),
                            ("$organizerEmail", calendarEvent.OrganizerEmail),
                            ("$attendeeJson", DataJsonSerializer.SerializeStrings(calendarEvent.AttendeeEmails)),
                            ("$recurrenceRule", calendarEvent.RecurrenceRule),
                            ("$reminderMinutesBefore", calendarEvent.ReminderMinutesBefore),
                            ("$timeZoneId", calendarEvent.TimeZoneId),
                            ("$availabilityStatus", calendarEvent.AvailabilityStatus),
                            ("$recurrenceParentId", calendarEvent.RecurrenceParentId),
                            ("$recurrenceOriginalStartsAt", calendarEvent.RecurrenceOriginalStartsAt is null
                                ? null
                                : FormatInstant(calendarEvent.RecurrenceOriginalStartsAt.Value)),
                            ("$recurrenceExceptionKind", calendarEvent.RecurrenceExceptionKind),
                            ("$reminderOffsetsJson", SerializeReminderOffsets(calendarEvent)),
                            ("$sourceAccountId", calendarEvent.SourceAccountId),
                            ("$temporalJson", temporalJson));
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical50.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical49.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical48.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task UpsertMessageSummariesAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        await WriteSynchronizedSummaryPageCoreAsync(messages.ToArray(),
            categoryProofs: null, cancellationToken);
    }

    public async Task UpsertMessageAsync(
        MailMessage message,
        string? rawMimeStorageKey,
        CancellationToken cancellationToken)
    {
        var captured = CaptureGenericMessageReferences(message, cancellationToken);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical51 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical51.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical52 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical53 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    await UpsertMessageCoreAsync(connection, transaction, message, rawMimeStorageKey,
                        cancellationToken, preserveUnspecifiedRawMime: true, capturedSource: captured);
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical53.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical52.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical51.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireFreshRestoredMessageIdentityAsync(SqliteConnection connection,
        SqliteTransaction transaction, string id, CancellationToken token)
    {
        // Before the original summary writer chooses INSERT rather than UPDATE.
        // These observations confer no provider/creation/queued operation rights.
        if (await ScalarAsync<long>(connection,"""
            SELECT (SELECT count(*) FROM messages WHERE id=$id COLLATE BINARY)+
                (SELECT count(*) FROM message_row_incarnations WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM message_folder_placements WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM message_mime_list_evidence WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM message_labels WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM attachments WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM mime_parts WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM provider_content_publications WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM provider_content_previous_messages WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM local_import_message_creations WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM local_import_blob_publications WHERE message_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM local_import_owned_items WHERE item_kind='Message' AND local_id=$id COLLATE BINARY)+
                (SELECT count(*) FROM generic_blob_publications WHERE message_id=$id COLLATE BINARY);
            """,token,transaction,("$id",id)).ConfigureAwait(false)!=0) throw InvalidPeerRestore();
    }

    private async Task UpsertMessageCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailMessage message,
        string? rawMimeStorageKey,
        CancellationToken cancellationToken,
        bool preserveUnspecifiedRawMime = false,
        GenericMessageWriteSnapshot? capturedSource = null)
    {
        // Public borrowed inputs are captured before their first await; the draft
        // caller already owns its deserialized lists and is captured here.
        var captured = capturedSource ?? CaptureGenericMessageReferences(message, cancellationToken);
        message = captured.Message;
        await RequireNonLegacySampleMessageWriteAsync(connection, transaction,
            message.Summary.Id, message.Summary.AccountId, cancellationToken);
        // A full-content upsert may preserve an existing raw MIME pointer and
        // attachment rows. Never rehome those bytes to another account by
        // changing the owner of a colliding logical message ID.
        var invalidOwner = await ScalarAsync<long>(connection, """
            SELECT NOT EXISTS(SELECT 1 FROM accounts a JOIN folders f ON f.account_id = a.id
                WHERE a.id = $account AND f.id = $folder)
              OR EXISTS(SELECT 1 FROM messages m WHERE m.id = $message AND (
                  m.account_id IS NOT $account OR
                  NOT EXISTS(SELECT 1 FROM folders f
                      WHERE f.id = m.folder_id AND f.account_id = $account)));
            """, cancellationToken, transaction,
            ("$account", message.Summary.AccountId), ("$folder", message.Summary.FolderId),
            ("$message", message.Summary.Id));
        if (invalidOwner != 0)
            throw new InvalidOperationException(
                "A full-message write requires the current message and both folders to belong to the same account.");
        await CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Message,
            message.Summary.Id, rawMimeStorageKey, preserveUnspecifiedRawMime,
            captured.IncomingAttachmentsJson, attachmentId: null, cancellationToken);
        // A generic full-content input carries no parser-issued List-ID proof.
        // Clear retained evidence even if its scalar fields compare equal and it
        // happens to have no MIME-part or attachment rows for child triggers.
        await ExecuteNonQueryAsync(connection,
            "DELETE FROM message_mime_list_evidence WHERE message_id = $messageId;",
            cancellationToken, transaction, ("$messageId", message.Summary.Id));
        // This is an explicit content mutation, not summary-only synchronization;
        // preserve the caller's envelope edits and let schema36 invalidate lineage.
        await UpsertMessageSummaryAsync(connection, transaction, message.Summary, cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE messages
            SET raw_mime_storage_key = CASE
                    WHEN $preserveUnspecifiedRawMime = 1 AND $rawMimeStorageKey IS NULL
                    THEN raw_mime_storage_key ELSE $rawMimeStorageKey END,
                plain_text_body = $plainTextBody,
                html_body = $htmlBody,
                is_body_truncated = $isBodyTruncated,
                bcc_json = COALESCE($bccJson, bcc_json)
            WHERE id = $id;
            """,
            cancellationToken,
            transaction,
            ("$id", message.Summary.Id),
            ("$rawMimeStorageKey", rawMimeStorageKey),
            ("$preserveUnspecifiedRawMime", preserveUnspecifiedRawMime ? 1 : 0),
            ("$plainTextBody", message.PlainTextBody),
            ("$htmlBody", message.HtmlBody),
            ("$isBodyTruncated", message.IsBodyTruncated ? 1 : 0),
            ("$bccJson", message.Bcc is null ? null : DataJsonSerializer.SerializeStrings(message.Bcc)));

        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM mime_parts WHERE message_id = $messageId;",
            cancellationToken,
            transaction,
            ("$messageId", message.Summary.Id));
        // Retain incoming identities so an older caller's unknown MIME metadata
        // can preserve known fields when the attachment payload is unchanged.
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM attachments
            WHERE message_id = $messageId
              AND NOT EXISTS (
                  SELECT 1 FROM json_each($incomingAttachments) AS incoming
                  WHERE json_extract(incoming.value, '$.id') = attachments.id
              );
            """,
            cancellationToken,
            transaction,
            ("$messageId", message.Summary.Id),
            ("$incomingAttachments", captured.IncomingAttachmentsJson));

        foreach (var part in message.Parts)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT INTO mime_parts (message_id, content_type, file_name, size_bytes, storage_key)
                VALUES ($messageId, $contentType, $fileName, $sizeBytes, $storageKey);
                """,
                cancellationToken,
                transaction,
                ("$messageId", message.Summary.Id),
                ("$contentType", part.ContentType),
                ("$fileName", part.FileName),
                ("$sizeBytes", part.SizeBytes),
                ("$storageKey", part.StorageKey));
        }

        foreach (var attachment in message.Attachments)
        {
            await InsertAttachmentAsync(connection, transaction, message.Summary.Id, attachment, cancellationToken);
        }

        await RefreshFtsAsync(
            connection,
            transaction,
            message.Summary,
            message.Attachments.Select(attachment => attachment.FileName).ToArray(),
            cancellationToken);

    }

    public async Task ReplaceCleaningSearchCandidatesAsync(
        IReadOnlyCollection<string> messageIds,
        DateTimeOffset generatedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedIds = messageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical54 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical54.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical55 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical56 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    // An older candidate pointing at a reserved message is retained for
                    // review; replacement must not erase that stored association either.
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM cleaning_search_candidates AS candidate
                JOIN messages AS message ON message.id = candidate.message_id
                WHERE message.account_id COLLATE BINARY = $reservedAccount);
            """, cancellationToken, transaction,
                        ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 0)
                        throw new InvalidOperationException(
                            "Existing Cleaning candidates include a legacy sample-account message that requires recovery review.");

                    const int insertBatchSize = 5_000;
                    // The caller's whole selection is admitted under one writer lock before
                    // clearing prior candidates. Match the INSERT join exactly so a selected
                    // reserved row cannot be introduced by a later batch.
                    for (var offset = 0; offset < normalizedIds.Length; offset += insertBatchSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = Math.Min(insertBatchSize, normalizedIds.Length - offset);
                        var batch = normalizedIds.AsSpan(offset, count).ToArray();
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages AS message
                    JOIN json_each($messageIds) AS candidate
                      ON CAST(candidate.value AS TEXT) = message.id
                    WHERE message.account_id COLLATE BINARY = $reservedAccount);
                """, cancellationToken, transaction,
                            ("$messageIds", DataJsonSerializer.SerializeStrings(batch)),
                            ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 0)
                            throw new InvalidOperationException(
                                "Cleaning candidates include a legacy sample-account message that requires recovery review.");
                    }

                    await ExecuteNonQueryAsync(
                        connection,
                        "DELETE FROM cleaning_search_candidates;",
                        cancellationToken,
                        transaction);
                    for (var offset = 0; offset < normalizedIds.Length; offset += insertBatchSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = Math.Min(insertBatchSize, normalizedIds.Length - offset);
                        var batch = normalizedIds.AsSpan(offset, count).ToArray();
                        await ExecuteNonQueryAsync(
                            connection,
                """
                INSERT OR IGNORE INTO cleaning_search_candidates (message_id, generated_at_utc)
                SELECT message.id, $generatedAtUtc
                FROM messages AS message
                JOIN json_each($messageIds) AS candidate
                  ON CAST(candidate.value AS TEXT) = message.id;
                """,
                            cancellationToken,
                            transaction,
                            ("$generatedAtUtc", FormatInstant(generatedAtUtc)),
                            ("$messageIds", DataJsonSerializer.SerializeStrings(batch)));
                    }

                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical56.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical55.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical54.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task SaveRawMimeAsync(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken)
    {
        ValidateBlobSaveInput(messageId, rawMime);
        cancellationToken.ThrowIfCancellationRequested();
        if (ProfileMutationParticipant is not null)
        {
            await SaveSelectedStagingAsync(messageId, null, null, rawMime, cancellationToken).ConfigureAwait(false);
            return;
        }
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical57 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical57.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical58 = RetainProfileSqlResource(connection);
            try
            {
                // Keep the existing target stable while consuming the borrowed stream.
                // A future prepare/finalize protocol may shorten this write reservation.
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical59 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireBlobSaveTargetAsync(connection, transaction, messageId, cancellationToken);
                    // Admit the known old raw reference before consuming the stream or
                    // creating a file; this inspection alone records no retirement.
                    await CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Raw,
                        messageId, newStorageKey: null, preserveUnspecifiedRaw: false, "[]", attachmentId: null,
                        cancellationToken, inspectOnly: true);
                    var storageKey = await blobStore.SaveRawMimeAsync(messageId, rawMime, cancellationToken);
                    await CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Raw,
                        messageId, storageKey, preserveUnspecifiedRaw: false, "[]", attachmentId: null, cancellationToken);
                    await ExecuteNonQueryAsync(
                        connection,
                        "UPDATE messages SET raw_mime_storage_key = $storageKey WHERE id = $messageId;",
                        cancellationToken,
                        transaction,
                        ("$messageId", messageId),
                        ("$storageKey", storageKey));
                    await RequireBlobSaveTargetChangedAsync(connection, transaction, cancellationToken);
                    // Never unlink either generation on failure: publication or commit may
                    // have completed even when a later operation or disposal throws.
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical59.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical58.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical57.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void ValidateBlobSaveInput(string messageId, Stream content)
    {
        if (messageId is null || messageId.Length == 0 || messageId.Length > 4096 ||
            string.IsNullOrWhiteSpace(messageId))
            throw new ArgumentException("A bounded nonempty message identity is required.", nameof(messageId));
        for (var index = 0; index < messageId.Length; index++)
        {
            var character = messageId[index];
            if (char.IsControl(character))
                throw new ArgumentException("Message identities cannot contain control characters.", nameof(messageId));
            if (char.IsHighSurrogate(character))
            {
                if (++index >= messageId.Length || !char.IsLowSurrogate(messageId[index]))
                    throw new ArgumentException("Message identities must contain valid Unicode.", nameof(messageId));
            }
            else if (char.IsLowSurrogate(character))
                throw new ArgumentException("Message identities must contain valid Unicode.", nameof(messageId));
        }
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead)
            throw new ArgumentException("A readable content stream is required.", nameof(content));
    }

    private static async Task RequireBlobSaveTargetAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId, CancellationToken token)
    {
        // Both public blob writes call this before consuming the stream or
        // publishing a file. Inspect the actual stored owner under their writer
        // transaction, including when the caller knows only the message ID.
        var target = await ScalarAsync<long>(connection, """
            SELECT CASE
                WHEN NOT EXISTS(SELECT 1 FROM messages WHERE id = $id) THEN 0
                WHEN EXISTS(SELECT 1 FROM messages
                    WHERE id = $id AND account_id COLLATE BINARY = $reservedAccount) THEN -1
                ELSE 1 END;
            """, token, transaction,
            ("$id", messageId), ("$reservedAccount", LegacySampleMailboxIdentity.AccountId));
        if (target == 0)
            throw new InvalidOperationException("Saving message content requires an existing message.");
        if (target != 1)
            throw new InvalidOperationException("A legacy sample-account message requires recovery review.");
    }

    private static async Task RequireBlobSaveTargetChangedAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        if (await ScalarAsync<long>(connection, "SELECT changes();", token, transaction) != 1)
            throw new InvalidOperationException("The message content target could not be updated.");
    }

    public async Task<string?> ReadRawMimeAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadRawMimeBytesAsync(messageId, cancellationToken);
        if (bytes is null) return null;
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task<byte[]?> ReadRawMimeBytesAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        try
        {
            var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical60 = RetainProfileSqlResource(lifecycleLease);
            using var lifecycleLeaseExecution = profilePhysical60.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var profilePhysical61 = RetainProfileSqlResource(connection);
                try
                {
                    var command = CreateCommand(
                        connection,
                        "SELECT raw_mime_storage_key FROM messages WHERE id = $messageId AND account_id COLLATE BINARY <> $legacySampleAccountId;");
                    await using var profilePhysical62 = RetainProfileSqlResource(command);
                    try
                    {
                        AddParameter(command, "$messageId", messageId);
                        AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);
                        var value = await command.ExecuteScalarAsync(cancellationToken);
                        if (value is not string storageKey || string.IsNullOrWhiteSpace(storageKey))
                            return null;

                        bytes = await blobStore.ReadBytesAsync(storageKey, cancellationToken);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical62.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical61.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical60.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch
        {
            // Ownership transfers only after the native/SQLite resources are
            // released successfully. A disposal failure must not strand bytes.
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            throw;
        }

        return bytes;
    }

    public async Task<byte[]?> ReadRawMimeBytesForAccountAsync(
        string messageId, string expectedAccountId, int maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        if (maximumBytes <= 0 || maximumBytes > AccountBoundMailExportLimits.MaximumArtifactBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes),
                "Account-bound export requires a positive maximum of at most 64 MiB.");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(expectedAccountId)) return null;
        byte[]? bytes = null;
        try
        {
            var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical63 = RetainProfileSqlResource(lifecycleLease);
            using var lifecycleLeaseExecution = profilePhysical63.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var profilePhysical64 = RetainProfileSqlResource(connection);
                try
                {
                    string? storageKey;
                    {
                        var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                        using var profilePhysical65 = RetainProfileSqlResourceSynchronously(transaction);
                        try
                        {
                            {
                    var command = CreateCommand(connection, """
                    SELECT raw_mime_storage_key FROM messages
                    WHERE id = $messageId AND account_id = $expectedAccountId
                      AND account_id COLLATE BINARY <> $legacySampleAccountId LIMIT 1;
                    """, transaction);
                                await using var profilePhysical66 = RetainProfileSqlResource(command);
                                try
                                {
                                    AddParameter(command, "$messageId", messageId);
                                    AddParameter(command, "$expectedAccountId", expectedAccountId);
                                    AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);
                                    storageKey = await command.ExecuteScalarAsync(cancellationToken) as string;
                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical66.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }

                            await transaction.CommitAsync(cancellationToken);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical65.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    if (string.IsNullOrWhiteSpace(storageKey)) return null;
                    // Raw publications use unique immutable storage keys. Losing the
                    // artifact after this snapshot is a missing read, never a reason
                    // to fall back to an ID-only export of another account's content.
                    bytes = await blobStore.ReadBytesWithoutMigrationAsync(storageKey, maximumBytes, cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical64.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical63.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            throw;
        }

        return bytes;
    }

    public async Task<string?> ResolveLocalImportMessageIdAsync(
        string canonicalId,
        IReadOnlyList<string> legacyCandidateIds,
        string accountId,
        string folderId,
        string contentFingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical67 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical67.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(canonicalId);
            ArgumentNullException.ThrowIfNull(legacyCandidateIds);
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
            ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
            ArgumentException.ThrowIfNullOrWhiteSpace(contentFingerprint);

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical68 = RetainProfileSqlResource(connection);
            try
            {
                if (await MessageExistsAsync(connection, canonicalId, cancellationToken))
                {
                    return canonicalId;
                }

                var durableLegacyId = await ReadLocalImportLegacyAliasAsync(
                    connection,
                    canonicalId,
                    accountId,
                    folderId,
                    contentFingerprint,
                    cancellationToken);
                var candidates = new[] { durableLegacyId }
                    .Concat(legacyCandidateIds)
                    .Where(candidate =>
                        !string.IsNullOrWhiteSpace(candidate) &&
                        !string.Equals(candidate, canonicalId, StringComparison.Ordinal))
                    .Select(candidate => candidate!)
                    .Distinct(StringComparer.Ordinal)
                    .Take(LocalImportLegacyMessageIds.MaximumCandidateCount)
                    .ToArray();

                foreach (var legacyId in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!await LegacyImportMessageMatchesAsync(
                            connection,
                            legacyId,
                            accountId,
                            folderId,
                            contentFingerprint,
                            cancellationToken))
                    {
                        continue;
                    }

                    if (await MessageExistsAsync(connection, canonicalId, cancellationToken))
                    {
                        return canonicalId;
                    }

                    if (await RecordLocalImportLegacyAliasAsync(
                            connection,
                            canonicalId,
                            legacyId,
                            accountId,
                            folderId,
                            contentFingerprint,
                            verifiedAtUtc,
                            cancellationToken))
                    {
                        return legacyId;
                    }
                }

                return null;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical68.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical67.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> MessageExistsAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(
            connection,
            "SELECT 1 FROM messages WHERE id = $messageId LIMIT 1;");
        await using var profilePhysical69 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);
            return await command.ExecuteScalarAsync(cancellationToken) is not null;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical69.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<string?> ReadLocalImportLegacyAliasAsync(
        SqliteConnection connection,
        string canonicalId,
        string accountId,
        string folderId,
        string contentFingerprint,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(
            connection,
            """
            SELECT legacy_id
            FROM local_import_legacy_aliases
            WHERE item_kind = $itemKind
              AND canonical_id = $canonicalId
              AND account_id = $accountId
              AND folder_id = $folderId
              AND content_fingerprint = $contentFingerprint;
            """);
        await using var profilePhysical70 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$itemKind", LocalImportOwnedItemKind.Message.ToString());
            AddParameter(command, "$canonicalId", canonicalId);
            AddParameter(command, "$accountId", accountId);
            AddParameter(command, "$folderId", folderId);
            AddParameter(command, "$contentFingerprint", contentFingerprint);
            return await command.ExecuteScalarAsync(cancellationToken) as string;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical70.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<bool> LegacyImportMessageMatchesAsync(
        SqliteConnection connection,
        string legacyId,
        string accountId,
        string folderId,
        string contentFingerprint,
        CancellationToken cancellationToken)
    {
        string? storageKey;
        {
            var command = CreateCommand(
                             connection,
                         """
                         SELECT raw_mime_storage_key
                         FROM messages
                         WHERE id = $legacyId
                           AND account_id = $accountId
                           AND folder_id = $folderId;
                         """);
            await using var profilePhysical71 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$legacyId", legacyId);
                AddParameter(command, "$accountId", accountId);
                AddParameter(command, "$folderId", folderId);
                storageKey = await command.ExecuteScalarAsync(cancellationToken) as string;
            }
            catch (Exception profileBodyFailure)
            {profilePhysical71.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        if (string.IsNullOrWhiteSpace(storageKey))
        {
            return false;
        }

        var bytes = await blobStore.ReadBytesAsync(storageKey, cancellationToken);
        if (bytes is null)
        {
            return false;
        }

        try
        {
            var raw = Encoding.UTF8.GetString(bytes);
            return string.Equals(
                LocalImportFingerprint.ForMessageRaw(raw),
                contentFingerprint,
                StringComparison.Ordinal);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task<bool> RecordLocalImportLegacyAliasAsync(
        SqliteConnection connection,
        string canonicalId,
        string legacyId,
        string accountId,
        string folderId,
        string contentFingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var timestamp = FormatInstant(verifiedAtUtc);
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT OR IGNORE INTO local_import_legacy_aliases (
                item_kind, canonical_id, legacy_id, account_id, folder_id,
                content_fingerprint, migrated_at_utc, last_verified_at_utc)
            VALUES (
                $itemKind, $canonicalId, $legacyId, $accountId, $folderId,
                $contentFingerprint, $migratedAtUtc, $lastVerifiedAtUtc);
            """,
            cancellationToken,
            parameters:
            [
                ("$itemKind", LocalImportOwnedItemKind.Message.ToString()),
                ("$canonicalId", canonicalId),
                ("$legacyId", legacyId),
                ("$accountId", accountId),
                ("$folderId", folderId),
                ("$contentFingerprint", contentFingerprint),
                ("$migratedAtUtc", timestamp),
                ("$lastVerifiedAtUtc", timestamp)
            ]);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE local_import_legacy_aliases
            SET last_verified_at_utc = $lastVerifiedAtUtc
            WHERE item_kind = $itemKind
              AND canonical_id = $canonicalId
              AND legacy_id = $legacyId
              AND account_id = $accountId
              AND folder_id = $folderId
              AND content_fingerprint = $contentFingerprint;
            """,
            cancellationToken,
            parameters:
            [
                ("$lastVerifiedAtUtc", timestamp),
                ("$itemKind", LocalImportOwnedItemKind.Message.ToString()),
                ("$canonicalId", canonicalId),
                ("$legacyId", legacyId),
                ("$accountId", accountId),
                ("$folderId", folderId),
                ("$contentFingerprint", contentFingerprint)
            ]);

        return string.Equals(
            await ReadLocalImportLegacyAliasAsync(
                connection,
                canonicalId,
                accountId,
                folderId,
                contentFingerprint,
                cancellationToken),
            legacyId,
            StringComparison.Ordinal);
    }

    public async Task RecordLocalImportOwnershipAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical72 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical72.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
            ArgumentException.ThrowIfNullOrWhiteSpace(localId);
            ArgumentException.ThrowIfNullOrWhiteSpace(contentFingerprint);
            if (state is not (LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed))
            {
                throw new ArgumentOutOfRangeException(nameof(state), state, "Only planned or committed ownership can be recorded.");
            }
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical73 = RetainProfileSqlResource(connection);
            try
            {
                var timestamp = FormatInstant(recordedAtUtc);
                if (state == LocalImportOwnedItemState.Planned)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                """
                INSERT OR IGNORE INTO local_import_owned_items (
                    run_fingerprint, item_kind, local_id, content_fingerprint,
                    state, recorded_at_utc, updated_at_utc)
                VALUES (
                    $runFingerprint, $itemKind, $localId, $contentFingerprint,
                    $state, $recordedAtUtc, $updatedAtUtc);
                """,
                        cancellationToken,
                        parameters:
                        [
                            ("$runFingerprint", runFingerprint),
                            ("$itemKind", kind.ToString()),
                            ("$localId", localId),
                            ("$contentFingerprint", contentFingerprint),
                            ("$state", state.ToString()),
                            ("$recordedAtUtc", timestamp),
                            ("$updatedAtUtc", timestamp)
                        ]);
                    return;
                }

                await ExecuteNonQueryAsync(
                    connection,
            """
            UPDATE local_import_owned_items
            SET state = $committedState,
                updated_at_utc = $updatedAtUtc
            WHERE run_fingerprint = $runFingerprint
              AND item_kind = $itemKind
              AND local_id = $localId
              AND content_fingerprint = $contentFingerprint
              AND (item_kind != 'Rule' OR rule_creation_token IS NULL)
              AND state = $plannedState;
            """,
                    cancellationToken,
                    parameters:
                    [
                        ("$committedState", LocalImportOwnedItemState.Committed.ToString()),
                        ("$updatedAtUtc", timestamp),
                        ("$runFingerprint", runFingerprint),
                        ("$itemKind", kind.ToString()),
                        ("$localId", localId),
                        ("$contentFingerprint", contentFingerprint),
                        ("$plannedState", LocalImportOwnedItemState.Planned.ToString())
                    ]);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical73.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical72.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<LocalImportOwnedItem>> ListLocalImportOwnedItemsAsync(
        string runFingerprint,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical74 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical74.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical75 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            """
            SELECT run_fingerprint, item_kind, local_id, content_fingerprint,
                   state, recorded_at_utc, updated_at_utc,
                   creation_token, account_id, folder_id,
                   rule_creation_token, rule_account_id, contact_creation_token
            FROM local_import_owned_items
            WHERE run_fingerprint = $runFingerprint
            ORDER BY item_kind, local_id;
            """);
                await using var profilePhysical76 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$runFingerprint", runFingerprint);
                    var items = new List<LocalImportOwnedItem>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical77 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            if (!Enum.TryParse<LocalImportOwnedItemKind>(reader.GetString(1), out var kind) ||
                                !Enum.TryParse<LocalImportOwnedItemState>(reader.GetString(4), out var state))
                            {
                                continue;
                            }

                            LocalImportMessageCreationIdentity? creation = null;
                            if (kind == LocalImportOwnedItemKind.Message &&
                                !reader.IsDBNull(7) && !reader.IsDBNull(8) && !reader.IsDBNull(9))
                            {
                                var token = reader.GetString(7);
                                var accountId = reader.GetString(8);
                                var folderId = reader.GetString(9);
                                if (Guid.TryParseExact(token, "N", out var parsedToken) &&
                                    string.Equals(token, parsedToken.ToString("N"), StringComparison.Ordinal) &&
                                    !string.IsNullOrWhiteSpace(accountId) && !string.IsNullOrWhiteSpace(folderId))
                                    creation = new LocalImportMessageCreationIdentity(token, accountId, folderId);
                            }

                            LocalImportRuleCreationIdentity? ruleCreation = null;
                            if (kind == LocalImportOwnedItemKind.Rule && !reader.IsDBNull(10) && !reader.IsDBNull(11))
                            {
                                var token = reader.GetString(10);
                                var accountId = reader.GetString(11);
                                if (Guid.TryParseExact(token, "N", out var parsedToken) && parsedToken != Guid.Empty &&
                                    string.Equals(token, parsedToken.ToString("N"), StringComparison.Ordinal) &&
                                    !string.IsNullOrWhiteSpace(accountId))
                                    ruleCreation = new LocalImportRuleCreationIdentity(token, accountId);
                            }

                            items.Add(new LocalImportOwnedItem(
                                reader.GetString(0),
                                kind,
                                reader.GetString(2),
                                reader.GetString(3),
                                state,
                                ParseInstant(reader.GetString(5)),
                                ParseInstant(reader.GetString(6)))
                            {
                                MessageCreation = creation,
                                RuleCreation = ruleCreation,
                                ContactCreationToken = kind == LocalImportOwnedItemKind.Contact && !reader.IsDBNull(12)
                                    ? reader.GetString(12) : null
                            });
                        }

                        return items;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical77.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical76.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical75.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical74.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<LocalImportOwnershipSummary>> ListLocalImportOwnershipSummariesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical78 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical78.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical79 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            """
            SELECT run_fingerprint,
                   SUM(CASE WHEN state = $planned THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state = $committed THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state = $rolledBack THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state = $preserved THEN 1 ELSE 0 END),
                   MAX(updated_at_utc)
            FROM local_import_owned_items
            GROUP BY run_fingerprint
            ORDER BY MAX(updated_at_utc) DESC
            LIMIT $limit;
            """);
                await using var profilePhysical80 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$planned", LocalImportOwnedItemState.Planned.ToString());
                    AddParameter(command, "$committed", LocalImportOwnedItemState.Committed.ToString());
                    AddParameter(command, "$rolledBack", LocalImportOwnedItemState.RolledBack.ToString());
                    AddParameter(command, "$preserved", LocalImportOwnedItemState.Preserved.ToString());
                    AddParameter(command, "$limit", Math.Clamp(limit, 1, 256));
                    var summaries = new List<LocalImportOwnershipSummary>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical81 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            summaries.Add(new LocalImportOwnershipSummary(
                                reader.GetString(0),
                                Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture),
                                Convert.ToInt32(reader.GetInt64(2), CultureInfo.InvariantCulture),
                                Convert.ToInt32(reader.GetInt64(3), CultureInfo.InvariantCulture),
                                Convert.ToInt32(reader.GetInt64(4), CultureInfo.InvariantCulture),
                                ParseInstant(reader.GetString(5))));
                        }

                        return summaries;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical81.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical80.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical79.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical78.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> SetLocalImportOwnedItemStateAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState expectedState,
        LocalImportOwnedItemState newState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical82 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical82.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical83 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(
                    connection,
            """
            UPDATE local_import_owned_items
            SET state = $newState,
                updated_at_utc = $updatedAtUtc
            WHERE run_fingerprint = $runFingerprint
              AND item_kind = $itemKind
              AND local_id = $localId
              AND content_fingerprint = $contentFingerprint
              AND state = $expectedState;
            """,
                    cancellationToken,
                    parameters:
                    [
                        ("$newState", newState.ToString()),
                        ("$updatedAtUtc", FormatInstant(updatedAtUtc)),
                        ("$runFingerprint", runFingerprint),
                        ("$itemKind", kind.ToString()),
                        ("$localId", localId),
                        ("$contentFingerprint", contentFingerprint),
                        ("$expectedState", expectedState.ToString())
                    ]);
                return await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken) > 0;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical83.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical82.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task<int> DeleteMessagesAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken)
    {
        // Capture caller-owned IDs before returning a task or awaiting a lease.
        var captured = CaptureDeletionMessageIds(messageIds, cancellationToken);
        return DeleteMessagesWithDeferredBlobsAsync(captured, cancellationToken);
    }

    public async Task<AttachmentMetadata> SaveAttachmentAsync(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken)
    {
        ValidateBlobSaveInput(messageId, content);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(contentType);
        cancellationToken.ThrowIfCancellationRequested();
        if (ProfileMutationParticipant is not null)
            return await SaveSelectedStagingAsync(messageId, fileName, contentType, content, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("The actual staged attachment did not produce its original metadata.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical84 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical84.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical85 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical86 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireBlobSaveTargetAsync(connection, transaction, messageId, cancellationToken);
                    var attachment = await blobStore.SaveAttachmentAsync(messageId, fileName, contentType, content, cancellationToken);
                    // The owner-restricted upsert rejects colliding logical IDs belonging to
                    // another message. Any newly published file remains preserved on failure.
                    await CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Attachment,
                        messageId, attachment.StorageKey, preserveUnspecifiedRaw: false, "[]", attachment.Id, cancellationToken);
                    await InsertAttachmentAsync(connection, transaction, messageId, attachment, cancellationToken);
                    await ExecuteNonQueryAsync(
                        connection,
                        "UPDATE messages SET has_attachments = 1 WHERE id = $messageId;",
                        cancellationToken,
                        transaction,
                        ("$messageId", messageId));
                    await RequireBlobSaveTargetChangedAsync(connection, transaction, cancellationToken);

                    var summary = await ReadSummaryAsync(connection, messageId, cancellationToken, transaction)
                        ?? throw new InvalidOperationException("The message content target is unavailable.");
                    var attachmentNames = await ReadAttachmentNamesAsync(connection, messageId, cancellationToken, transaction);
                    await RefreshFtsAsync(connection, transaction, summary, attachmentNames, cancellationToken);

                    await transaction.CommitAsync(cancellationToken);
                    return attachment;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical86.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical85.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical84.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task<byte[]?> ReadAttachmentAsync(
        string attachmentId,
        CancellationToken cancellationToken) =>
        ReadAttachmentBytesCoreAsync(attachmentId, Array.MaxLength, strictVerification: false, cancellationToken);

    public async Task<PageResult<AttachmentMemoryItem>> SearchAttachmentsAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var result = await SearchAttachmentMemoryCoreAsync(
            query, page, expectedWindow: null, coherentWindow: false,
            cancellationToken).ConfigureAwait(false);
        return result.Page;
    }

    public Task<QueuedMailOperation> QueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new InvalidOperationException(
            "Provider queue creation requires a retained selected-account admission."));

    public Task<QueuedMailOperation> QueueOperationAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        EnqueueOperationAsync(operation, admission, cancellationToken);

    public Task UpdateMessageStateAsync(
        string messageId,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException(
            "A local message state change requires its captured account ID."));

    public Task UpdateMessageStateAsync(
        string accountId,
        string messageId,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException(
            "A local message state change requires its observed row incarnation."));

    public async Task UpdateMessageStateAsync(
        string accountId,
        string messageId,
        string localIncarnationToken,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken)
    {
        _ = await UpdateMessageStateCoreAsync(accountId, messageId,
            localIncarnationToken, isRead, isFlagged, null, null, cancellationToken);
    }

    public async Task<AutomaticMarkReadResult> MarkOriginalMessageReadIfUnreadAsync(
        SelectedOriginalMessageSource source,
        Action<AutomaticMarkReadResult> onDurableCommit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(onDurableCommit);
        var committed = await UpdateMessageStateCoreAsync(source.AccountId,
            source.MessageId, source.MessageLocalIncarnationToken,
            true, null, source, onDurableCommit, cancellationToken);
        return new(source, committed ? AutomaticMarkReadDisposition.Committed
            : AutomaticMarkReadDisposition.AlreadyRead, null);
    }

    private async Task<bool> UpdateMessageStateCoreAsync(
        string accountId, string messageId, string localIncarnationToken,
        bool? isRead, bool? isFlagged,
        SelectedOriginalMessageSource? originalSource,
        Action<AutomaticMarkReadResult>? onAutomaticCommit,
        CancellationToken cancellationToken,
        MessageStateEffectRequest? exactRequest = null, Action? onExactCommit = null,
        Action? onExactNoEffect = null, SubscriptionActionTransaction? subscription = null)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical87 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical87.EnterLifecycleExecution();
        try
        {
            if (string.IsNullOrWhiteSpace(accountId) || !IsValidMessageIncarnation(localIncarnationToken))
                throw new InvalidOperationException("The local message identity is unavailable. Refresh before changing it.");
            if (isRead is null && isFlagged is null)
            {
                return false;
            }

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical88 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical89 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    if(subscription is not null &&
                        !await PrepareSubscriptionActionAsync(connection,transaction,subscription,null,cancellationToken).ConfigureAwait(false))
                        return false;
                    if (originalSource is not null &&
                        await IsOriginalAutomaticMessageAlreadyReadAsync(
                            connection, transaction, originalSource, cancellationToken))
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return false;
                    }
                    string? owner = null;
                    string? storedIncarnation = null;
                    {
                        var identityCommand = CreateCommand(connection,
            """
            SELECT m.account_id, v.incarnation
            FROM messages m LEFT JOIN message_row_incarnations v ON v.message_id = m.id
            WHERE m.id = $messageId;
            """, transaction);
                        await using var profilePhysical90 = RetainProfileSqlResource(identityCommand);
                        try
                        {
                            AddParameter(identityCommand, "$messageId", messageId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await identityCommand.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical91 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (await reader.ReadAsync(cancellationToken))
                                {
                                    owner = reader.GetValue(0) as string;
                                    storedIncarnation = reader.GetValue(1) as string;
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical91.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical90.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    if (owner is null || !string.Equals(owner, accountId, StringComparison.Ordinal))
                        throw new InvalidOperationException("The message no longer belongs to this command's account.");
                    if (!IsValidMessageIncarnation(storedIncarnation) ||
                        !string.Equals(storedIncarnation, localIncarnationToken, StringComparison.Ordinal))
                        throw new InvalidOperationException("The message row has changed since it was selected.");
                    if (LegacySampleMailboxIdentity.IsReservedAccountId(owner))
                        throw new InvalidOperationException("Historical sample mail is held for local ownership review.");
                    if (subscription is null && exactRequest is not null &&
                        !await MatchesOriginalMessageStateRequestAsync(
                            connection, transaction, exactRequest, cancellationToken))
                    {
                        onExactNoEffect?.Invoke();
                        return false;
                    }
                    if(subscription is not null)
                        await ApplySubscriptionReadProjectionAsync(connection,transaction,subscription,cancellationToken).ConfigureAwait(false);
                    else
                        await ApplyOriginalLocalStateProjectionAsync(connection, transaction,
                            accountId, messageId, localIncarnationToken, isRead, isFlagged, cancellationToken);

                    if (isRead is not null)
                    {
                        await RecalculateFolderCountsAsync(connection, accountId, cancellationToken, transaction);
                    }
                    if(subscription is not null)
                        await LinkSubscriptionCurrentActionCommitAsync(connection,transaction,subscription,null,null,null,null,null,cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken);
                    subscription?.ObserveCommitReturned();
                    if (originalSource is not null)
                        onAutomaticCommit!(new(originalSource,
                            AutomaticMarkReadDisposition.Committed, null));
                    onExactCommit?.Invoke();
                    return true;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical89.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical88.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical87.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task MoveMessageToFolderAsync(
        string messageId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical92 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical92.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical93 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = await AcquireProfileSqlPhysicalResourceAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken));
                await using var profilePhysical94 = RetainProfileSqlResource(transaction);
                try
                {
                    var summary = await ReadSummaryAsync(connection, messageId, cancellationToken, transaction);
                    if (summary is not null)
                    {
                        if (LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId))
                            throw new InvalidOperationException("Historical sample mail is held for local ownership review.");
                        var validDestination = await ScalarAsync<long>(connection,
                            "SELECT COUNT(*) FROM folders WHERE id = $folderId AND account_id = $accountId;", cancellationToken, transaction,
                            ("$folderId", folderId), ("$accountId", summary.AccountId));
                        if (validDestination != 1)
                            throw new InvalidOperationException("The destination folder must belong to the message's account.");
                        await PreserveInitialProviderLocationAsync(connection, transaction, summary.AccountId, messageId, cancellationToken);
                    }
                    await ExecuteNonQueryAsync(connection,
                        "UPDATE messages SET folder_id = $folderId WHERE id = $messageId;", cancellationToken, transaction,
                        ("$messageId", messageId), ("$folderId", folderId));
                    if (summary is not null)
                    {
                        await RecalculateFolderCountsAsync(connection, summary.AccountId, cancellationToken, transaction);
                    }
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical94.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical93.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical92.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task<QueuedMailOperation> EnqueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new InvalidOperationException(
            "Provider queue creation requires a retained current-account admission."));

    public async Task<QueuedMailOperation> EnqueueOperationAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
            throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
        using var retained = issuer.RetainOperation(admission, operation.AccountId);
        if (admission.Identity != operation.CreationIdentity)
            throw new InvalidOperationException("The live queue admission differs from the requested operation.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical95 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical95.EnterLifecycleExecution();
        try
        {
            return await EnqueueOperationCoreAsync(operation, cancellationToken);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical95.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<QueuedMailOperation> EnqueueOperationCoreAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if(operation.RulesOriginFormat!=0)throw new InvalidOperationException("Future origins require the original journal/work transaction.");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(operation.AccountId))
            throw new InvalidOperationException("Historical sample mail is held for local ownership review.");
        if (operation.IsAwaitingUndoWindow || operation.UndoPresentationGeneration is not null ||
            operation.QueueStatus == "send_undo_hold")
            throw new InvalidOperationException("Prepared sends must use the durable Undo-send protocol.");
        // Reject malformed or over-budget outbound JSON before SQLite binds it.
        // Queue identities are insert-only; reusing one must never reset a
        // processing lease or return review-required work to pending.
        var outbound = operation.Kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft
            ? InspectOutboundWriteOnce(operation, cancellationToken)
            : (QueuedOutboundPayloadInspection?)null;
        await InitializeCoreAsync(cancellationToken);
        var connection = await OpenConnectionAsync(cancellationToken);
        await using var profilePhysical96 = RetainProfileSqlResource(connection);
        try
        {
            var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            await using var profilePhysical97 = RetainProfileSqlResource(transaction);
            try
            {
                if (operation.MessageId is not null && LegacySampleMailboxIdentity.IsReservedAccountId(
                        await TryReadMessageAccountIdAsync(connection, operation.MessageId, cancellationToken, transaction)))
                    throw new InvalidOperationException("Historical sample mail is held for local ownership review.");
                var creationIdentity = await RequireQueueCreationIdentityForInsertAsync(
                    connection, transaction, operation, cancellationToken);
                if (creationIdentity.ProviderKind == MailProviderKind.ImapSmtp)
                    await AdmitDirectImapLocationChangingEnqueueAsync(
                        connection, transaction, operation, cancellationToken);
                if (outbound is { HasBcc: true })
                    await RequireCurrentBccProviderAsync(connection, transaction, operation.AccountId, cancellationToken);
                var command = CreateCommand(connection,
            $"""
            INSERT INTO operation_queue (
                id, kind, account_id, message_id, created_at_utc, payload,
                attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                original_available_at_utc, status, {QueueCreationIdentityColumnsSql})
            VALUES (
                $id, $kind, $accountId, $messageId, $createdAt, $payload,
                $attemptCount, $lastAttemptAt, $lastError, $availableAt,
                $availableAt, 'pending', {QueueCreationIdentityValuesSql})
            ON CONFLICT(id) DO NOTHING;
            """, transaction);
                await using var profilePhysical98 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operation.Id);
                    AddParameter(command, "$kind", operation.Kind.ToString());
                    AddParameter(command, "$accountId", operation.AccountId);
                    AddParameter(command, "$messageId", operation.MessageId);
                    AddParameter(command, "$createdAt", FormatInstant(operation.CreatedAt));
                    AddParameter(command, "$payload", operation.SerializedPayload);
                    AddParameter(command, "$attemptCount", operation.AttemptCount);
                    AddParameter(command, "$lastAttemptAt", operation.LastAttemptAt is null ? null : FormatInstant(operation.LastAttemptAt.Value));
                    AddParameter(command, "$lastError", operation.LastError);
                    AddParameter(command, "$availableAt", operation.AvailableAt is null ? null : FormatInstant(operation.AvailableAt.Value));
                    AddQueueCreationIdentityParameters(command, creationIdentity);
                    if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidOperationException("This operation ID is already queued and cannot be re-enqueued.");
                    await transaction.CommitAsync(cancellationToken);
                    return operation;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical98.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical97.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical96.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    // The outer identity check is deliberately paired with the finite scanner
    // once per outbound admission. Other replay/presentation call sites retain
    // their established shape-only compatibility wrapper.
    private static QueuedOutboundPayloadInspection InspectOutboundWriteOnce(
        QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        if (operation.Id is null || operation.Id.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operation.Id) ||
            operation.AccountId is null || operation.AccountId.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operation.AccountId) ||
            operation.MessageId?.Length > MaximumQueueReferenceCharacters)
            throw new InvalidOperationException("Queued outbound identity exceeds the supported local limit.");
        var inspection = QueuedOutboundPayloadAdmission.Inspect(operation, cancellationToken);
        TrackedSendOperationPayloads.RequireOriginalBinding(operation, inspection);
        return inspection;
    }

    // UpsertAccountAsync also takes BEGIN IMMEDIATE. Therefore this read and the
    // subsequent queue/held-send write observe one serializable provider state.
    // It is only an admission witness, not lifetime/replay authorization.
    private static async Task RequireCurrentBccProviderAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        var encoding = await ReadDraftAdmissionEncodingAsync(connection, transaction, cancellationToken);
        var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(provider_kind)='text'
                            AND length(CAST(provider_kind AS BLOB))<=16384
                        THEN CAST(provider_kind AS BLOB) ELSE NULL END,
                   is_enabled, typeof(is_enabled)
            FROM accounts WHERE id IS $accountId LIMIT 1;
            """, transaction);
        await using var profilePhysical99 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$accountId", accountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical100 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken) ||
                    reader.GetString(2) != "integer" ||
                    reader.GetInt64(1) != 1)
                    throw new InvalidOperationException(OutboundRecipientPrivacyAdmission.ProviderUnverifiedBccHoldMessage);

                var provider = ReadDraftScopeText(reader, 0, encoding);
                if (provider is null || !Enum.TryParse<MailProviderKind>(provider, out var kind) ||
                    !Enum.IsDefined(kind) || kind.ToString() != provider)
                    throw new InvalidOperationException(OutboundRecipientPrivacyAdmission.ProviderUnverifiedBccHoldMessage);
                if (kind == MailProviderKind.Gmail)
                    throw new InvalidOperationException(OutboundRecipientPrivacyAdmission.GmailBccHoldMessage);
                if (kind is not (MailProviderKind.ImapSmtp or MailProviderKind.MicrosoftGraph))
                    throw new InvalidOperationException(OutboundRecipientPrivacyAdmission.ProviderUnverifiedBccHoldMessage);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical100.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical99.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical101 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical101.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical102 = RetainProfileSqlResource(connection);
            try
            {
                var now = DateTimeOffset.UtcNow;
                await QuarantineExpiredUncertainOperationsAsync(connection, accountId: null, now, cancellationToken);
                await RecoverExpiredIdempotentOperationsAsync(connection, accountId: null, now, cancellationToken);
                var command = CreateCommand(
                    connection,
            $"""
            SELECT id, kind, account_id, message_id, created_at_utc,
                   CASE WHEN kind NOT IN ('Send', 'SaveDraft') THEN payload
                        WHEN length(payload) > $maximumPayloadBytes THEN NULL
                        WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
                        ELSE payload END AS payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc, 0 AS requires_review, 0 AS has_conflict,
                   0 AS is_paused,
                   CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                   undo_presentation_generation, status,
                   {QueueCreationIdentityProjectionSql}
            FROM operation_queue
            WHERE status = 'pending'
              AND ({OrdinaryQueueCreationWitnessSql})
              AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
              AND (operation_queue.message_id IS NULL OR EXISTS (
                  SELECT 1 FROM messages AS queue_owner
                  WHERE queue_owner.id = operation_queue.message_id COLLATE BINARY
                    AND queue_owner.account_id = operation_queue.account_id COLLATE BINARY
                    AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
              AND (available_at_utc IS NULL OR available_at_utc <= $now)
            ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC
            LIMIT $limit;
            """);
                await using var profilePhysical103 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$limit", Math.Max(1, limit));
                    AddParameter(command, "$now", FormatInstant(now));
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

                    var operations = new List<QueuedMailOperation>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical104 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            operations.Add(ReadQueuedOperation(reader));
                        }

                        return operations;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical104.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical103.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical102.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical101.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(
        string accountId,
        int limit,
        string leaseOwner,
        DateTimeOffset claimedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        // Selected stores claim only through their original registered owner.
        // The false/unbound branch retains its exact original body.
        if (RequiresOwnedClaimedCompletion) throw CompletionHeld();
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical105 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical105.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
            if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
                return Array.Empty<QueuedMailOperation>();
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            if (leaseOwner.Length > MaximumReplayLeaseOwnerBytes ||
                leaseOwner.Contains('\0') ||
                Encoding.UTF8.GetByteCount(leaseOwner) > MaximumReplayLeaseOwnerBytes)
                throw new ArgumentException("The replay lease owner exceeds its supported local limit.", nameof(leaseOwner));
            if (leaseExpiresAt <= claimedAt)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(leaseExpiresAt),
                    "The replay lease must expire after it is claimed.");
            }

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical106 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(connection, accountId, claimedAt, cancellationToken);
                await RecoverExpiredIdempotentOperationsAsync(connection, accountId, claimedAt, cancellationToken);
                await QuarantineOversizedPendingOutboundOperationsAsync(connection, accountId, claimedAt, cancellationToken);
                return await ClaimPendingOperationsCoreAsync(connection, null, accountId, limit,
                    leaseOwner, claimedAt, leaseExpiresAt, false, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical106.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical105.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string accountId, int limit,
        string leaseOwner, DateTimeOffset claimedAt, DateTimeOffset leaseExpiresAt,
        bool allKindsBound, CancellationToken cancellationToken,string? exactFutureOperationId=null)
    {
        var command = CreateCommand(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'processing',
                lease_owner = $leaseOwner,
                lease_expires_at_utc = $leaseExpiresAt,
                last_attempt_at_utc = $claimedAt
            WHERE id IN (
                SELECT candidate.id
                FROM operation_queue AS candidate
                WHERE candidate.account_id = $accountId
                  AND candidate.account_id <> $reservedAccount COLLATE BINARY
              AND (candidate.message_id IS NULL OR EXISTS (
                  SELECT 1 FROM messages AS queue_owner
                  WHERE queue_owner.id = candidate.message_id COLLATE BINARY
                    AND queue_owner.account_id = candidate.account_id COLLATE BINARY
                    AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
                  AND candidate.status = 'pending'
                  AND typeof(candidate.rules_origin_format)='integer'
                  AND ((candidate.rules_origin_format=0 AND $futureOperation IS NULL) OR
                       (candidate.rules_origin_format=4 AND candidate.id=$futureOperation COLLATE BINARY
                            AND candidate.attempt_count=0 AND candidate.last_attempt_at_utc IS NULL))
                  AND ({CandidateQueueCreationWitnessSql})
                  AND ({CandidateSubscriptionActionWitnessSql})
                  AND candidate.lease_owner IS NULL
                  AND candidate.lease_expires_at_utc IS NULL
                  AND (candidate.available_at_utc IS NULL OR candidate.available_at_utc <= $claimedAt)
                  AND {(allKindsBound ? "typeof(candidate.payload) = 'text' AND length(CAST(candidate.payload AS BLOB)) <= $maximumPayloadBytes" : "1")}
                  AND CASE
                        WHEN candidate.kind NOT IN ('Send', 'SaveDraft') THEN 1
                        WHEN length(candidate.payload) > $maximumPayloadBytes THEN 0
                        WHEN length(CAST(candidate.payload AS BLOB)) > $maximumPayloadBytes THEN 0
                        ELSE 1 END = 1
                  AND NOT EXISTS (
                      SELECT 1 FROM provider_message_locations AS location
                      WHERE location.account_id = candidate.account_id
                        AND location.message_id = candidate.message_id
                        AND location.pending_operation_id IS NOT NULL
                  )
                  AND NOT EXISTS (
                      SELECT 1 FROM operation_queue AS earlier
                      WHERE candidate.message_id IS NOT NULL
                        AND earlier.account_id = candidate.account_id
                        AND earlier.message_id = candidate.message_id
                        AND (earlier.created_at_utc < candidate.created_at_utc OR
                             (earlier.created_at_utc = candidate.created_at_utc AND earlier.rowid < candidate.rowid))
                        AND (earlier.status IN ('send_undo_hold', 'pending', 'paused', 'processing') OR
                             (earlier.status IN ('review_required', 'conflict')
                              AND (EXISTS (SELECT 1 FROM accounts AS account WHERE account.id = earlier.account_id
                                           AND account.provider_kind = 'ImapSmtp') OR
                                   (NOT EXISTS (SELECT 1 FROM accounts AS account WHERE account.id = earlier.account_id)
                                    AND CASE WHEN json_valid(earlier.payload)
                                        THEN json_type(earlier.payload, '$.Message.FolderProviderPath') = 'text' ELSE 0 END))
                              AND (earlier.kind IN ('Move', 'Restore', 'Archive') OR
                               (earlier.kind = 'Delete' AND CASE WHEN json_valid(earlier.payload)
                                THEN COALESCE(json_extract(earlier.payload, '$.Permanent'), 1) = 0 ELSE 0 END))))
                  )
                ORDER BY COALESCE(candidate.available_at_utc, candidate.created_at_utc) ASC, candidate.created_at_utc ASC
                LIMIT $limit
            )
            RETURNING id, kind, account_id, message_id, created_at_utc, payload,
                      attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                      lease_expires_at_utc, 0 AS requires_review, 0 AS has_conflict,
                      0 AS is_paused,
                      CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                      undo_presentation_generation, status,
                      {QueueCreationIdentityProjectionSql};
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$accountId", accountId);
            AddParameter(command, "$limit", Math.Max(1, limit));
            AddParameter(command, "$futureOperation", exactFutureOperationId);
            AddParameter(command, "$leaseOwner", leaseOwner);
            AddParameter(command, "$claimedAt", FormatInstant(claimedAt));
            AddParameter(command, "$leaseExpiresAt", FormatInstant(leaseExpiresAt));
            AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

            var operations = new List<QueuedMailOperation>();
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var readerRetirementScope = RetireCompletionSqlResource(connection, reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    operations.Add(ReadQueuedOperation(reader));
                }

                return operations
                    .OrderBy(operation => operation.AvailableAt ?? operation.CreatedAt)
                    .ThenBy(operation => operation.CreatedAt)
                    .ToArray();
            }
            catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    public async Task<bool> RenewClaimedOperationLeaseAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset renewedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical107 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical107.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            if (leaseExpiresAt <= renewedAt)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(leaseExpiresAt),
                    "The renewed replay lease must expire after its renewal time.");
            }

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical108 = RetainProfileSqlResource(connection);
            try
            {
                return await RenewClaimedOperationLeaseCoreAsync(connection, null, operationId, leaseOwner, renewedAt, leaseExpiresAt, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical108.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical107.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> RenewClaimedOperationLeaseCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string operationId, string leaseOwner, DateTimeOffset renewedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        // The caller may have waited for the cross-process lease. An already
        // expired claim cannot be revived using its earlier renewal timestamp.
        var checkedAt = DateTimeOffset.UtcNow;
        if (leaseExpiresAt <= checkedAt) return false;
        var command = CreateCommand(
            connection,
            $"""
            UPDATE operation_queue
            SET lease_expires_at_utc = $leaseExpiresAt
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND typeof(lease_expires_at_utc) = 'text'
              AND length(CAST(lease_expires_at_utc AS BLOB)) = 33
              AND lease_expires_at_utc GLOB '????-??-??T??:??:??.???????+00:00'
              AND julianday(lease_expires_at_utc) IS NOT NULL
              AND lease_expires_at_utc > $renewedAt
              AND lease_expires_at_utc > $checkedAt;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", operationId);
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(command, "$leaseOwner", leaseOwner);
            AddParameter(command, "$renewedAt", FormatInstant(renewedAt));
            AddParameter(command, "$checkedAt", FormatInstant(checkedAt));
            AddParameter(command, "$leaseExpiresAt", FormatInstant(leaseExpiresAt));
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical109 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical109.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical110 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(
                    connection,
                    accountId: null,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                var command = CreateCommand(
                    connection,
            $"""
            SELECT id, kind, account_id, message_id, created_at_utc,
                   CASE WHEN kind NOT IN ('Send', 'SaveDraft') THEN payload
                        WHEN length(payload) > $maximumPayloadBytes THEN NULL
                        WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
                        ELSE payload END AS payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc,
                   CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
                   CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
                   CASE WHEN status = 'paused' THEN 1 ELSE 0 END AS is_paused,
                   CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                   undo_presentation_generation, status,
                   {QueueCreationIdentityProjectionSql}
            FROM operation_queue
            WHERE status IN ('send_undo_hold', 'pending', 'paused', 'processing', 'review_required', 'conflict')
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
            ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC
            LIMIT $limit;
            """);
                await using var profilePhysical111 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$limit", Math.Max(1, limit));
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

                    var operations = new List<QueuedMailOperation>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical112 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            operations.Add(ReadQueuedOperation(reader));
                        }

                        return operations;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical112.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical111.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical110.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical109.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<QueuedMailOperation?> GetLatestUndoableSendAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical113 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical113.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical114 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            SELECT id, kind, account_id, message_id, created_at_utc,
                   CASE WHEN length(payload) > $maximumPayloadBytes THEN NULL
                        WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
                        ELSE payload END AS payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc, 0 AS requires_review, 0 AS has_conflict,
                   0 AS is_paused,
                   CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                   undo_presentation_generation, status,
                   {QueueCreationIdentityProjectionSql}
            FROM operation_queue
            WHERE status = 'pending'
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND kind = $kind
              AND attempt_count = 0
              AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL
              AND lease_expires_at_utc IS NULL
              AND available_at_utc > $now
            ORDER BY created_at_utc DESC
            LIMIT 1;
            """);
                await using var profilePhysical115 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$kind", MessageOperationKind.Send.ToString());
                    AddParameter(command, "$now", FormatInstant(now));
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical116 = RetainProfileSqlResource(reader);
                    try
                    {
                        return await reader.ReadAsync(cancellationToken)
                            ? ReadQueuedOperation(reader)
                            : null;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical116.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical115.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical114.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical113.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<int> CountOperationConflictsAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical117 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical117.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical118 = RetainProfileSqlResource(connection);
            try
            {
                return await ScalarAsync<int>(
                    connection,
                    "SELECT COUNT(*) FROM operation_queue WHERE account_id = $accountId AND status = 'conflict';",
                    cancellationToken,
                    parameters: [("$accountId", accountId)]);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical118.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical117.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> HasReviewRequiredOperationsAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical119 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical119.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical120 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(
                    connection, accountId, DateTimeOffset.UtcNow, cancellationToken);
                return await ScalarAsync<int>(
                    connection,
                    "SELECT EXISTS(SELECT 1 FROM operation_queue WHERE account_id = $accountId AND status = 'review_required');",
                    cancellationToken,
                    parameters: [("$accountId", accountId)]) == 1;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical120.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical119.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ListOutgoingOperationsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical121 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical121.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical122 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(
                    connection,
                    accountId: null,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                var command = CreateCommand(
                    connection,
            $"""
            SELECT id, kind, account_id, message_id, created_at_utc,
                   CASE WHEN length(payload) > $maximumPayloadBytes THEN NULL
                        WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
                        ELSE payload END AS payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc,
                   CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
                   CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
                   0 AS is_paused,
                   CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                   undo_presentation_generation, status,
                   {QueueCreationIdentityProjectionSql}
            FROM operation_queue
            WHERE status IN ('send_undo_hold', 'pending', 'processing', 'review_required', 'conflict')
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND kind IN ('Send', 'SaveDraft')
            ORDER BY CASE WHEN status IN ('review_required', 'conflict') THEN 0 ELSE 1 END,
                     COALESCE(available_at_utc, created_at_utc) ASC,
                     created_at_utc ASC
            LIMIT $limit;
            """);
                await using var profilePhysical123 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$limit", Math.Max(1, limit));
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

                    var operations = new List<QueuedMailOperation>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical124 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            operations.Add(ReadQueuedOperation(reader));
                        }

                        return operations;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical124.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical123.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical122.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical121.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(
        IReadOnlyCollection<string> operationIds,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical125 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical125.EnterLifecycleExecution();
        try
        {
            var ids = operationIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (ids.Length == 0)
            {
                return [];
            }

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical126 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(
                    connection,
                    accountId: null,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                var operations = new List<QueuedMailOperation>();
                foreach (var chunk in ids.Chunk(500))
                {
                    var parameterNames = chunk
                        .Select((_, index) => $"$id{index}")
                        .ToArray();
                    var command = CreateCommand(
                        connection,
                $"""
                SELECT id, kind, account_id, message_id, created_at_utc,
                       CASE WHEN kind NOT IN ('Send', 'SaveDraft') THEN payload
                            WHEN length(payload) > $maximumPayloadBytes THEN NULL
                            WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
                            ELSE payload END AS payload,
                       attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                       lease_expires_at_utc,
                       CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
                       CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
                       CASE WHEN status = 'paused' THEN 1 ELSE 0 END AS is_paused,
                       CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                       undo_presentation_generation, status,
                       {QueueCreationIdentityProjectionSql}
                FROM operation_queue
                WHERE status IN ('send_undo_hold', 'pending', 'paused', 'processing', 'review_required', 'conflict')
                AND {OrdinaryQueueOwnerSql}
                  AND id IN ({string.Join(", ", parameterNames)})
                ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC;
                """);
                    await using var profilePhysical127 = RetainProfileSqlResource(command);
                    try
                    {
                        for (var index = 0; index < chunk.Length; index++)
                        {
                            AddParameter(command, parameterNames[index], chunk[index]);
                        }
                        AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

                        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                        await using var profilePhysical128 = RetainProfileSqlResource(reader);
                        try
                        {
                            while (await reader.ReadAsync(cancellationToken))
                            {
                                operations.Add(ReadQueuedOperation(reader));
                            }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical128.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical127.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }

                return operations
                    .OrderBy(operation => operation.AvailableAt ?? operation.CreatedAt)
                    .ThenBy(operation => operation.CreatedAt)
                    .ToArray();

            }
            catch (Exception profileBodyFailure)
            {profilePhysical126.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical125.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(
        string accountId,
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical129 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical129.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical130 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(
                    connection,
                    accountId,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                var command = CreateCommand(
                    connection,
            $"""
            SELECT id, kind, account_id, message_id, created_at_utc,
                   CASE WHEN kind NOT IN ('Send', 'SaveDraft') THEN payload
                        WHEN length(payload) > $maximumPayloadBytes THEN NULL
                        WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
                        ELSE payload END AS payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc, 1 AS requires_review, 0 AS has_conflict,
                   0 AS is_paused,
                   CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
                   undo_presentation_generation, status,
                   {QueueCreationIdentityProjectionSql}
            FROM operation_queue
            WHERE account_id = $accountId
              AND {OrdinaryQueueOwnerSql}
              AND status = 'review_required'
            ORDER BY created_at_utc ASC
            LIMIT $limit;
            """);
                await using var profilePhysical131 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$accountId", accountId);
                    AddParameter(command, "$limit", Math.Max(1, limit));
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

                    var operations = new List<QueuedMailOperation>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical132 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            // Only this review-only reader may omit an oversized payload. The
                            // returned identity can be checked remotely, but cannot be replayed.
                            operations.Add(ReadQueuedOperation(reader, allowOmittedReviewPayload: true));
                        }

                        return operations;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical132.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical131.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical130.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical129.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task MarkOperationCompletedAsync(
        string operationId,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical133 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical133.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical134 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            UPDATE operation_queue
            SET status = 'completed',
                last_attempt_at_utc = $completedAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND status = 'pending'
              AND kind NOT IN ('Send', 'SaveDraft')
              AND attempt_count = 0
              AND last_attempt_at_utc IS NULL
              AND last_error IS NULL
              AND lease_owner IS NULL
              AND lease_expires_at_utc IS NULL
              AND undo_presentation_generation IS NULL
              AND NOT EXISTS (SELECT 1 FROM provider_message_locations AS location
                              WHERE location.account_id = operation_queue.account_id
                                AND location.message_id = operation_queue.message_id
                                AND location.pending_operation_id IS NOT NULL);
            """);
                await using var profilePhysical135 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                    AddParameter(command, "$completedAt", FormatInstant(completedAt));
                    if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                    {
                        throw new InvalidOperationException(
                            "Only a fresh, unclaimed, non-outbound pending operation can be completed without a replay lease.");
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical135.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical134.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical133.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> MarkClaimedOperationCompletedAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical136 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical136.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical137 = RetainProfileSqlResource(connection);
            try
            {
                return await MarkClaimedOperationCompletedCoreAsync(connection, null, operationId, leaseOwner, completedAt, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical137.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical136.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> MarkClaimedOperationCompletedCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string operationId, string leaseOwner, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        var command = CreateCommand(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'completed',
                last_attempt_at_utc = $completedAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $completedAt;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", operationId);
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(command, "$leaseOwner", leaseOwner);
            AddParameter(command, "$completedAt", FormatInstant(completedAt));
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    public async Task MarkOperationFailedAsync(
        QueuedMailOperation operation,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical138 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical138.EnterLifecycleExecution();
        try
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentException.ThrowIfNullOrWhiteSpace(operation.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(error);
            var nextAttemptAt = attemptedAt + ResolveRetryDelay(operation.AttemptCount + 1, error);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical139 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            UPDATE operation_queue
            SET status = 'pending',
                attempt_count = $attemptCount,
                last_attempt_at_utc = $attemptedAt,
                last_error = $lastError,
                available_at_utc = $availableAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND account_id = $accountId
              AND kind = $kind
              AND message_id IS $messageId
              AND ({OrdinaryQueueCreationWitnessSql})
              AND status = 'pending'
              AND kind NOT IN ('Send', 'SaveDraft')
              AND attempt_count = 0
              AND attempt_count = $expectedAttemptCount
              AND last_attempt_at_utc IS NULL
              AND last_error IS NULL
              AND lease_owner IS NULL
              AND lease_expires_at_utc IS NULL
              AND undo_presentation_generation IS NULL
              AND NOT EXISTS (SELECT 1 FROM provider_message_locations AS location
                              WHERE location.account_id = operation_queue.account_id
                                AND location.message_id = operation_queue.message_id
                                AND location.pending_operation_id IS NOT NULL);
            """);
                await using var profilePhysical140 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operation.Id);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                    AddParameter(command, "$accountId", operation.AccountId);
                    AddParameter(command, "$kind", operation.Kind.ToString());
                    AddParameter(command, "$messageId", operation.MessageId);
                    AddParameter(command, "$expectedAttemptCount", operation.AttemptCount);
                    AddParameter(command, "$attemptCount", operation.AttemptCount + 1);
                    AddParameter(command, "$attemptedAt", FormatInstant(attemptedAt));
                    AddParameter(command, "$lastError", error);
                    AddParameter(command, "$availableAt", FormatInstant(nextAttemptAt));
                    if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                    {
                        throw new InvalidOperationException(
                            "Only a fresh, unclaimed, non-outbound pending operation can fail without a replay lease.");
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical140.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical139.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical138.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> MarkClaimedOperationFailedAsync(
        QueuedMailOperation operation,
        string leaseOwner,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical141 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical141.EnterLifecycleExecution();
        try
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            var nextAttemptAt = attemptedAt + ResolveRetryDelay(operation.AttemptCount + 1, error);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical142 = RetainProfileSqlResource(connection);
            try
            {
                return await MarkClaimedOperationFailedCoreAsync(connection, null, operation, leaseOwner, error, attemptedAt, cancellationToken, nextAttemptAt);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical142.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical141.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> MarkClaimedOperationFailedCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, QueuedMailOperation operation, string leaseOwner, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken, DateTimeOffset? capturedNextAttemptAt = null)
    {
        var nextAttemptAt = capturedNextAttemptAt ?? attemptedAt + ResolveRetryDelay(operation.AttemptCount + 1, error);
        var command = CreateCommand(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'pending',
                attempt_count = $attemptCount,
                last_attempt_at_utc = $attemptedAt,
                last_error = $lastError,
                available_at_utc = $availableAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND account_id = $accountId COLLATE BINARY
              AND kind = $kind COLLATE BINARY
              AND message_id IS $messageId
              AND created_at_utc = $createdAt
              AND attempt_count = $expectedAttemptCount
              AND ({QueueCreationIdentityExactMatchSql})
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $attemptedAt;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", operation.Id);
            AddParameter(command, "$accountId", operation.AccountId);
            AddParameter(command, "$kind", operation.Kind.ToString());
            AddParameter(command, "$messageId", operation.MessageId);
            AddParameter(command, "$createdAt", FormatInstant(operation.CreatedAt));
            AddParameter(command, "$expectedAttemptCount", operation.AttemptCount);
            AddQueueCreationIdentityParameters(command, operation.CreationIdentity);
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(command, "$leaseOwner", leaseOwner);
            AddParameter(command, "$attemptCount", operation.AttemptCount + 1);
            AddParameter(command, "$attemptedAt", FormatInstant(attemptedAt));
            AddParameter(command, "$lastError", error);
            AddParameter(command, "$availableAt", FormatInstant(nextAttemptAt));
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    public async Task<bool> MarkClaimedOperationRequiresReviewAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical143 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical143.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical144 = RetainProfileSqlResource(connection);
            try
            {
                return await MarkClaimedOperationRequiresReviewCoreAsync(connection, null, operationId, leaseOwner, reason, detectedAt, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical144.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical143.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> MarkClaimedOperationRequiresReviewCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken)
    {
        var command = CreateCommand(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $detectedAt),
                last_error = $reason,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id COLLATE BINARY
              AND {QueueReviewHoldOwnerSql}
              AND status = 'processing'
              AND lease_owner = $leaseOwner COLLATE BINARY;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", operationId);
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(command, "$leaseOwner", leaseOwner);
            AddParameter(command, "$detectedAt", FormatInstant(detectedAt));
            AddParameter(command, "$reason", reason);
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    public async Task<bool> MarkClaimedOperationConflictAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical145 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical145.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical146 = RetainProfileSqlResource(connection);
            try
            {
                return await MarkClaimedOperationConflictCoreAsync(connection, null, operationId, leaseOwner, reason, detectedAt, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical146.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical145.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> MarkClaimedOperationConflictCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken)
    {
        var command = CreateCommand(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'conflict',
                last_attempt_at_utc = $detectedAt,
                last_error = $reason,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $detectedAt;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", operationId);
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(command, "$leaseOwner", leaseOwner);
            AddParameter(command, "$reason", reason);
            AddParameter(command, "$detectedAt", FormatInstant(detectedAt));
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    public Task<bool> MarkOperationReconciledAsync(
        string operationId,
        DateTimeOffset reconciledAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        cancellationToken.ThrowIfCancellationRequested();
        // An ID and timestamp do not prove which mailbox item was observed or
        // that the credential still belongs to the reviewed operation's owner.
        // Keep the row held until a provider-scoped, durable proof protocol exists.
        return Task.FromResult(false);
    }

    public async Task<bool> RetryOperationAfterUserReviewAsync(
        ReviewedOperationRetryDecision decision,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical147 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical147.EnterLifecycleExecution();
        try
        {
            ArgumentNullException.ThrowIfNull(decision);
            ArgumentException.ThrowIfNullOrWhiteSpace(decision.OperationId);
            ArgumentException.ThrowIfNullOrWhiteSpace(decision.AccountId);
            if (decision.OperationId.Length > MaximumQueueReferenceCharacters ||
                decision.AccountId.Length > MaximumQueueReferenceCharacters ||
                decision.ObservedMessageId?.Length > MaximumQueueReferenceCharacters ||
                decision.ObservedAttemptCount < 0 ||
                decision.ObservedErrorPreview?.Length > MaximumQueueDiagnosticCharacters * 2 ||
                (decision.ObservedErrorWasTruncated && decision.ObservedErrorPreview is null) ||
                decision.ReviewGeneration <= 0 ||
                !Enum.IsDefined(decision.Kind))
            {
                return false;
            }

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical148 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical149 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    // The review decision is itself retained evidence; hold ambiguous or
                    // reserved historical rows before inserting that receipt.
                    if (!await IsOrdinaryQueueTargetAsync(connection, transaction, decision.OperationId, cancellationToken))
                        return false;
                    {
            var receipt = CreateCommand(connection, $"""
            INSERT INTO operation_review_decisions
                (operation_id, review_generation, account_id, operation_kind, decision,
                 decided_at_utc, observed_last_attempt_at_utc)
            SELECT id, review_generation, account_id, kind, 'UserRetry',
                   $confirmedAt, last_attempt_at_utc
            FROM operation_queue
            WHERE id = $id AND account_id = $accountId AND kind = $kind
              AND rules_origin_format=0
              AND message_id IS $observedMessageId
              AND attempt_count = $observedAttemptCount
              AND last_attempt_at_utc IS $observedLastAttemptAt
              AND (CASE WHEN last_error IS NULL THEN NULL
                        ELSE substr(last_error, 1, $maximumDiagnosticCharacters) END) IS $observedErrorPreview
              AND (CASE WHEN last_error IS NOT NULL AND length(last_error) > $maximumDiagnosticCharacters
                        THEN 1 ELSE 0 END) = $observedErrorWasTruncated
              AND status = 'review_required' AND review_generation = $reviewGeneration
              AND ({OrdinaryQueueCreationWitnessSql})
              AND review_generation > 0
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND undo_presentation_generation IS NULL
              AND CASE
                    WHEN kind NOT IN ('Send', 'SaveDraft') THEN 1
                    WHEN length(payload) > $maximumPayloadBytes THEN 0
                    WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN 0
                    ELSE 1 END = 1
              AND NOT EXISTS (SELECT 1 FROM provider_message_locations AS location
                              WHERE location.pending_operation_id = operation_queue.id)
              AND NOT EXISTS (SELECT 1 FROM operation_review_decisions AS prior
                              WHERE prior.operation_id = operation_queue.id
                                AND prior.review_generation = operation_queue.review_generation);
            """, transaction);
                        await using var profilePhysical150 = RetainProfileSqlResource(receipt);
                        try
                        {
                            AddParameter(receipt, "$id", decision.OperationId);
                            AddParameter(receipt, "$accountId", decision.AccountId);
                            AddParameter(receipt, "$kind", decision.Kind.ToString());
                            AddParameter(receipt, "$observedMessageId", decision.ObservedMessageId);
                            AddParameter(receipt, "$observedAttemptCount", decision.ObservedAttemptCount);
                            AddParameter(receipt, "$observedLastAttemptAt", decision.ObservedLastAttemptAt is null
                                ? null : FormatInstant(decision.ObservedLastAttemptAt.Value));
                            AddParameter(receipt, "$observedErrorPreview", decision.ObservedErrorPreview);
                            AddParameter(receipt, "$observedErrorWasTruncated", decision.ObservedErrorWasTruncated ? 1 : 0);
                            AddParameter(receipt, "$maximumDiagnosticCharacters", MaximumQueueDiagnosticCharacters);
                            AddParameter(receipt, "$reviewGeneration", decision.ReviewGeneration);
                            AddParameter(receipt, "$confirmedAt", FormatInstant(decision.ConfirmedAt));
                            AddParameter(receipt, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                            if (await receipt.ExecuteNonQueryAsync(cancellationToken) != 1)
                            {
                                await transaction.RollbackAsync(CancellationToken.None);
                                return false;
                            }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical150.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    {
            var command = CreateCommand(connection, $"""
            UPDATE operation_queue
            SET status = 'pending',
                last_error = NULL,
                available_at_utc = $confirmedAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id AND account_id = $accountId AND kind = $kind
              AND rules_origin_format=0
              AND message_id IS $observedMessageId
              AND attempt_count = $observedAttemptCount
              AND last_attempt_at_utc IS $observedLastAttemptAt
              AND (CASE WHEN last_error IS NULL THEN NULL
                        ELSE substr(last_error, 1, $maximumDiagnosticCharacters) END) IS $observedErrorPreview
              AND (CASE WHEN last_error IS NOT NULL AND length(last_error) > $maximumDiagnosticCharacters
                        THEN 1 ELSE 0 END) = $observedErrorWasTruncated
              AND status = 'review_required' AND review_generation = $reviewGeneration
              AND ({OrdinaryQueueCreationWitnessSql})
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND undo_presentation_generation IS NULL
              AND EXISTS (SELECT 1 FROM operation_review_decisions AS decision
                          WHERE decision.operation_id = operation_queue.id
                            AND decision.review_generation = operation_queue.review_generation
                            AND decision.decision = 'UserRetry')
              AND NOT EXISTS (SELECT 1 FROM provider_message_locations AS location
                              WHERE location.pending_operation_id = operation_queue.id);
            """, transaction);
                        await using var profilePhysical151 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$id", decision.OperationId);
                            AddParameter(command, "$accountId", decision.AccountId);
                            AddParameter(command, "$kind", decision.Kind.ToString());
                            AddParameter(command, "$observedMessageId", decision.ObservedMessageId);
                            AddParameter(command, "$observedAttemptCount", decision.ObservedAttemptCount);
                            AddParameter(command, "$observedLastAttemptAt", decision.ObservedLastAttemptAt is null
                                ? null : FormatInstant(decision.ObservedLastAttemptAt.Value));
                            AddParameter(command, "$observedErrorPreview", decision.ObservedErrorPreview);
                            AddParameter(command, "$observedErrorWasTruncated", decision.ObservedErrorWasTruncated ? 1 : 0);
                            AddParameter(command, "$maximumDiagnosticCharacters", MaximumQueueDiagnosticCharacters);
                            AddParameter(command, "$reviewGeneration", decision.ReviewGeneration);
                            AddParameter(command, "$confirmedAt", FormatInstant(decision.ConfirmedAt));
                            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                            {
                                await transaction.RollbackAsync(CancellationToken.None);
                                return false;
                            }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical151.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return true;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical149.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical148.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical147.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task<bool> RetryOperationAfterReviewAsync(
        string operationId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        return Task.FromException<bool>(new NotSupportedException(
            "An ID-only reviewed retry has no user-decision authority. Use RetryOperationAfterUserReviewAsync."));
    }

    public async Task<bool> CancelOperationAsync(
        string operationId,
        DateTimeOffset cancelledAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical152 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical152.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical153 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            UPDATE operation_queue
            SET status = 'cancelled',
                last_attempt_at_utc = $cancelledAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND status IN ('pending', 'paused', 'review_required', 'conflict');
            """);
                await using var profilePhysical154 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                    AddParameter(command, "$cancelledAt", FormatInstant(cancelledAt));
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical154.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical153.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical152.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> PauseOperationAsync(
        string operationId,
        DateTimeOffset pausedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical155 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical155.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical156 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            UPDATE operation_queue
            SET status = 'paused',
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND status = 'pending'
              AND (lease_expires_at_utc IS NULL OR lease_expires_at_utc <= $pausedAt);
            """);
                await using var profilePhysical157 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                    AddParameter(command, "$pausedAt", FormatInstant(pausedAt));
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical157.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical156.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical155.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> ResumeOperationAsync(
        string operationId,
        DateTimeOffset resumedAt,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical158 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical158.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical159 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            $"""
            UPDATE operation_queue
            SET status = 'pending',
                available_at_utc = CASE
                    WHEN available_at_utc IS NULL OR available_at_utc < $resumedAt THEN $resumedAt
                    ELSE available_at_utc
                END,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND {OrdinaryQueueOwnerSql}
              AND status = 'paused'
              AND ({OrdinaryQueueCreationWitnessSql})
              AND (kind NOT IN ('Send', 'SaveDraft') OR
                   length(CAST(payload AS BLOB)) <= $maximumPayloadBytes);
            """);
                await using var profilePhysical160 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                    AddParameter(command, "$resumedAt", FormatInstant(resumedAt));
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical160.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical159.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical158.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task SaveSyncCheckpointAsync(
        SyncCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical161 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical161.EnterLifecycleExecution();
        try
        {
            ArgumentNullException.ThrowIfNull(checkpoint);
            if (checkpoint.ProviderState is null ||
                new UTF8Encoding(false, true).GetByteCount(checkpoint.ProviderState) > MaximumSyncCheckpointStateBytes)
                throw new InvalidDataException("The provider sync checkpoint exceeds its supported byte limit.");
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical162 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(
                    connection,
            """
            INSERT INTO sync_checkpoints (account_id, folder_id, provider_state, updated_at_utc)
            VALUES ($accountId, $folderId, $providerState, $updatedAt)
            ON CONFLICT(account_id, folder_id) DO UPDATE SET
                provider_state = excluded.provider_state,
                updated_at_utc = excluded.updated_at_utc;
            """,
                    cancellationToken,
                    parameters:
                    [
                        ("$accountId", checkpoint.AccountId),
                        ("$folderId", checkpoint.FolderId),
                        ("$providerState", checkpoint.ProviderState),
                        ("$updatedAt", FormatInstant(checkpoint.UpdatedAt))
                    ]);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical162.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical161.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<SyncCheckpoint?> ReadSyncCheckpointAsync(
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical163 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical163.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical164 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            """
            SELECT account_id, folder_id,
                CASE WHEN typeof(provider_state)='text'
                          AND length(CAST(provider_state AS BLOB))<=$maximumStateBytes
                    THEN provider_state ELSE NULL END,
                updated_at_utc
            FROM sync_checkpoints
            WHERE account_id = $accountId
              AND folder_id = $folderId;
            """);
                await using var profilePhysical165 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$accountId", accountId);
                    AddParameter(command, "$folderId", folderId);
                    AddParameter(command, "$maximumStateBytes", MaximumSyncCheckpointStateBytes);

                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical166 = RetainProfileSqlResource(reader);
                    try
                    {
                        if (!await reader.ReadAsync(cancellationToken))
                        {
                            return null;
                        }

                        if (reader.IsDBNull(2))
                            throw new InvalidDataException("The saved provider sync checkpoint is not a bounded text value.");

                        return new SyncCheckpoint(
                            AccountId: reader.GetString(0),
                            FolderId: reader.GetString(1),
                            ProviderState: reader.GetString(2),
                            UpdatedAt: ParseInstant(reader.GetString(3)));

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical166.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical165.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical164.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical163.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical167 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical167.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical168 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            """
            SELECT id, display_name, primary_address, provider_kind, is_enabled, account_incarnation_id
            FROM accounts
            ORDER BY display_name COLLATE NOCASE;
            """);
                await using var profilePhysical169 = RetainProfileSqlResource(command);
                try
                {

                    var accounts = new List<MailAccount>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical170 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            accounts.Add(new MailAccount(
                                Id: reader.GetString(0),
                                DisplayName: reader.GetString(1),
                                PrimaryAddress: reader.GetString(2),
                                ProviderKind: Enum.Parse<MailProviderKind>(reader.GetString(3)),
                                IsEnabled: reader.GetInt64(4) == 1)
                            {
                                AccountIncarnationId = reader.IsDBNull(5) ? null : reader.GetString(5)
                            });
                        }

                        return accounts;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical170.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical169.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical168.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical167.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<MailFolder>> ListFoldersAsync(
        string? accountId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId)) return [];
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical171 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical171.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical172 = RetainProfileSqlResource(connection);
            try
            {
                var sql = string.IsNullOrWhiteSpace(accountId)
            ? """
              SELECT id, account_id, name, kind, provider_path, total_count, unread_count
              FROM folders
              WHERE account_id <> $legacySampleAccountId
              ORDER BY account_id, kind, name COLLATE NOCASE;
              """
            : """
              SELECT id, account_id, name, kind, provider_path, total_count, unread_count
              FROM folders
              WHERE account_id = $accountId
              ORDER BY kind, name COLLATE NOCASE;
              """;
                var command = CreateCommand(connection, sql);
                await using var profilePhysical173 = RetainProfileSqlResource(command);
                try
                {
                    if (string.IsNullOrWhiteSpace(accountId))
                        AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);
                    else
                        AddParameter(command, "$accountId", accountId);

                    return await ReadFoldersAsync(command, cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical173.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical172.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical171.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<MailLabel>> ListLabelsAsync(
        string? accountId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId)) return [];
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical174 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical174.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical175 = RetainProfileSqlResource(connection);
            try
            {
                var sql = string.IsNullOrWhiteSpace(accountId)
            ? """
              SELECT id, account_id, name, color, provider_path
              FROM labels
              WHERE account_id <> $legacySampleAccountId
              ORDER BY account_id, name COLLATE NOCASE;
              """
            : """
              SELECT id, account_id, name, color, provider_path
              FROM labels
              WHERE account_id = $accountId
              ORDER BY name COLLATE NOCASE;
              """;
                var command = CreateCommand(connection, sql);
                await using var profilePhysical176 = RetainProfileSqlResource(command);
                try
                {
                    if (string.IsNullOrWhiteSpace(accountId))
                        AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);
                    else
                        AddParameter(command, "$accountId", accountId);

                    return await ReadLabelsAsync(command, cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical176.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical175.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical174.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical177 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical177.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical178 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical179 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var labels = await ReadMessageLabelsInTransactionAsync(connection, transaction, messageId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return labels;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical179.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical178.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical177.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<MailLabel>> ReadMessageLabelsInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string messageId,
        CancellationToken cancellationToken)
    {
        // A legacy association may have individually valid foreign keys but
        // cross the account boundary, or retain a missing endpoint. Report a
        // hold instead of presenting foreign labels or a misleading empty set.
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM messages m
                LEFT JOIN folders f ON f.id = m.folder_id
                WHERE m.id = $messageId AND
                    (f.id IS NULL OR f.account_id IS NOT m.account_id))
              OR EXISTS(SELECT 1 FROM message_labels ml
                LEFT JOIN messages m ON m.id = ml.message_id
                LEFT JOIN labels l ON l.id = ml.label_id
                WHERE ml.message_id = $messageId AND
                    (m.id IS NULL OR l.id IS NULL OR l.account_id IS NOT m.account_id));
            """, cancellationToken, transaction, ("$messageId", messageId)) != 0)
            throw new InvalidOperationException(
                "The message folder or labels have unresolved account ownership.");
        var command = CreateCommand(
            connection,
            """
            SELECT l.id, l.account_id, l.name, l.color, l.provider_path
            FROM message_labels ml
            JOIN messages m ON m.id = ml.message_id
            JOIN labels l ON l.id = ml.label_id AND l.account_id = m.account_id
            WHERE m.id = $messageId
            ORDER BY l.name COLLATE NOCASE;
            """, transaction);
        await using var profilePhysical180 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);
            return await ReadLabelsAsync(command, cancellationToken);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical180.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ValidateMailPage(page);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical181 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical181.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical182 = RetainProfileSqlResource(connection);
            try
            {

                var total = await ScalarAsync<long>(
                    connection,
            $"""
            SELECT COUNT(*)
            FROM messages m
            JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
            WHERE f.kind = 'Inbox'
              AND {ExcludeLegacySampleMessageSql};
            """,
                    cancellationToken);

                var command = CreateCommand(
                    connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id, m.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql}
            FROM messages m
            JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
            WHERE f.kind = 'Inbox'
              AND {ExcludeLegacySampleMessageSql}
            ORDER BY m.date_utc DESC, m.id
            LIMIT $limit OFFSET $offset;
            """);
                await using var profilePhysical183 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$limit", page.Limit);
                    AddParameter(command, "$offset", page.Offset);

                    var messages = await ReadSummariesAsync(command, cancellationToken);
                    return ToPage(messages, page, total);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical183.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical182.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical181.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<PageResult<MailMessageSummary>> ListMessagesAsync(
        string accountId,
        string folderId,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ValidateMailPage(page);
        cancellationToken.ThrowIfCancellationRequested();
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return new PageResult<MailMessageSummary>([], page.Offset, page.Limit, 0, false);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical184 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical184.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical185 = RetainProfileSqlResource(connection);
            try
            {

                var total = await ScalarAsync<long>(
                    connection,
                    "SELECT COUNT(*) FROM messages WHERE account_id = $accountId AND folder_id = $folderId " +
                    "AND EXISTS(SELECT 1 FROM folders f WHERE f.id = messages.folder_id AND f.account_id = messages.account_id);",
                    cancellationToken,
                    parameters:
                    [
                        ("$accountId", accountId),
                        ("$folderId", folderId)
                    ]);

                var command = CreateCommand(
                    connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json, m.subject,
                   body_preview, date_utc, is_read, is_flagged, has_attachments,
                   thread_id, provider_message_id, has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql}
            FROM messages AS m
            WHERE m.account_id = $accountId AND m.folder_id = $folderId
              AND EXISTS(SELECT 1 FROM folders f WHERE f.id = m.folder_id AND f.account_id = m.account_id)
            ORDER BY m.date_utc DESC, m.id
            LIMIT $limit OFFSET $offset;
            """);
                await using var profilePhysical186 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$accountId", accountId);
                    AddParameter(command, "$folderId", folderId);
                    AddParameter(command, "$limit", page.Limit);
                    AddParameter(command, "$offset", page.Offset);

                    var messages = await ReadSummariesAsync(command, cancellationToken);
                    return ToPage(messages, page, total);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical186.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical185.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical184.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<MailMessage?> ReadMessageAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical187 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical187.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical188 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical189 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    var summary = await ReadSummaryAsync(connection, messageId, cancellationToken, transaction);
                    if (summary is null || LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId)) return null;
                    var result = await ReadMessageInTransactionAsync(connection, transaction, summary, cancellationToken);
                    if (result is null) return null;
                    await transaction.CommitAsync(cancellationToken);
                    return result;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical189.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical188.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical187.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<MailMessage?> ReadMessageInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailMessageSummary summary,
        CancellationToken cancellationToken)
    {
        var messageId = summary.Id;
        var observation = await ReadProviderContentObservationAsync(
            connection, transaction, messageId, summary.AccountId, cancellationToken);
        if (observation.RequiresProjectionHold)
        {
            // Preserve summary identity and exact-original recovery separately.
            // Empty collections here mean unavailable, not known absent content.
            return new MailMessage(summary, string.Empty, null, [], [], IsBodyTruncated: true)
            {
                Bcc = null,
                ContentObservation = observation
            };
        }

        string plainText;
        string? html;
        bool truncated;
        IReadOnlyList<string> bcc;
        {
            var bodyCommand = CreateCommand(connection,
                "SELECT plain_text_body, html_body, is_body_truncated, bcc_json FROM messages WHERE id = $messageId;",
                transaction);
            await using var profilePhysical190 = RetainProfileSqlResource(bodyCommand);
            try
            {
                AddParameter(bodyCommand, "$messageId", messageId);
                var bodyReader = await AcquireProfileSqlPhysicalResourceAsync(async () => await bodyCommand.ExecuteReaderAsync(cancellationToken));
                await using var profilePhysical191 = RetainProfileSqlResource(bodyReader);
                try
                {
                    if (!await bodyReader.ReadAsync(cancellationToken)) return null;
                    plainText = bodyReader.IsDBNull(0) ? string.Empty : bodyReader.GetString(0);
                    html = bodyReader.IsDBNull(1) ? null : bodyReader.GetString(1);
                    // Summary-only rows are not a complete empty body, even when an old
                    // stored truncation flag is false.
                    truncated = bodyReader.GetInt64(2) == 1 || (bodyReader.IsDBNull(0) && bodyReader.IsDBNull(1));
                    bcc = DataJsonSerializer.DeserializeStrings(bodyReader.GetString(3)) ?? [];

                }
                catch (Exception profileBodyFailure)
                {profilePhysical191.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical190.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        var parts = await ReadPartsAsync(connection, messageId, cancellationToken, transaction);
        var attachments = await ReadAttachmentsAsync(connection, messageId, cancellationToken, transaction);
        var result = new MailMessage(summary, plainText, html, parts, attachments, truncated)
        {
            Bcc = bcc,
            ContentObservation = observation
        };
        return result;
    }

    public async Task<PageResult<MailMessageSummary>> SearchAsync(
        MailSearchQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ValidateMailPage(page);
        _ = MailSearchQuery.ResolveReadState(query.UnreadOnly, query.ReadOnly);
        _ = MailSearchImportancePolicy.Resolve(query.Importance);
        if (query.ExpectedAccountIncarnationId is not null || query.SpecialFolderAccountPolicies is not null || query.VipContactsOnly)
        {
            ValidateExpectedSearchAccountIncarnation(query);
            if (ExceedsMailWindowSearchBudget(query))
                throw new ArgumentException("The selected search account scope is too large.", nameof(query));
            query = ((SearchMailQueryWindowScope)CaptureMailWindowScope(new SearchMailQueryWindowScope(query))).Query;
        }
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical192 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical192.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical193 = RetainProfileSqlResource(connection);
            try
            {
                await PrepareIncludedMessageIdsAsync(connection, query.IncludedMessageIds, cancellationToken);

                // Account/policy and VIP-contact scopes share the original read snapshot.
                // Keep the genuine requested COUNT and LIMIT/OFFSET, without
                // materializing a prefix or imposing the prefix depth budget.
                var transaction = query.ExpectedAccountIncarnationId is null &&
                    query.SpecialFolderAccountPolicies is null && !query.VipContactsOnly ? null :
                    AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var accountScopePhysical = transaction is null ? null :
                    RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    if (transaction is not null)
                    {
                        var hold = await FindMailWindowScopeHoldAsync(connection, transaction,
                            new SearchMailQueryWindowScope(query), cancellationToken);
                        if (hold is not null) throw new InvalidOperationException(hold);
                    }
                VipContactRead? vipRead = null;
                if (query.VipContactsOnly)
                {
                    vipRead = await PrepareVipContactReadAsync(connection, transaction!,
                        BuildMailSearchRelation(query with { VipContactsOnly = false }), cancellationToken);
                    if (vipRead.HoldReason is { } vipHold) throw new InvalidOperationException(vipHold);
                }
                var (fromClause, whereClause, parameters) = BuildSearchSql(query, options.EnableFullTextSearch);
                if (vipRead is { IsEmpty: true })
                {
                    await transaction!.CommitAsync(cancellationToken);
                    return ToPage(Array.Empty<MailMessageSummary>(), page, 0);
                }
                var countCommand = CreateCommand(
                    connection,
                    $"SELECT COUNT(*) {fromClause} {whereClause};", transaction);
                await using var profilePhysical194 = RetainProfileSqlResource(countCommand);
                try
                {
                    foreach (var parameter in parameters)
                    {
                        AddParameter(countCommand, parameter.Name, parameter.Value);
                    }

                    object? countResult;
                    try { countResult = await countCommand.ExecuteScalarAsync(cancellationToken); }
                    catch { vipRead?.ThrowIfFailed(); throw; }
                    vipRead?.ThrowIfFailed();
                    var total = (long)(countResult ?? 0L);

                    var command = CreateCommand(
                        connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id, m.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql}
            {fromClause}
            {whereClause}
            ORDER BY m.date_utc DESC, m.id
            LIMIT $limit OFFSET $offset;
            """, transaction);
                    await using var profilePhysical195 = RetainProfileSqlResource(command);
                    try
                    {
                        foreach (var parameter in parameters)
                        {
                            AddParameter(command, parameter.Name, parameter.Value);
                        }

                        AddParameter(command, "$limit", page.Limit);
                        AddParameter(command, "$offset", page.Offset);

                        var messages = await ReadSummariesAsync(command, cancellationToken, vipRead);
                        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                        return ToPage(messages, page, total);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical195.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical194.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                { accountScopePhysical?.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical193.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical192.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task PrepareIncludedMessageIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<string>? messageIds,
        CancellationToken cancellationToken)
    {
        if (messageIds is null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await ExecuteNonQueryAsync(
            connection,
            """
            PRAGMA temp_store = MEMORY;
            CREATE TEMP TABLE IF NOT EXISTS tapal_search_message_ids (
                id TEXT PRIMARY KEY NOT NULL
            ) WITHOUT ROWID;
            DELETE FROM tapal_search_message_ids;
            """,
            cancellationToken);
        const int insertBatchSize = 10_000;
        var normalizedIds = messageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        for (var offset = 0; offset < normalizedIds.Length; offset += insertBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(insertBatchSize, normalizedIds.Length - offset);
            var batch = normalizedIds.AsSpan(offset, count).ToArray();
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT OR IGNORE INTO tapal_search_message_ids (id)
                SELECT CAST(value AS TEXT) FROM json_each($messageIds);
                """,
                cancellationToken,
                parameters: [("$messageIds", DataJsonSerializer.SerializeStrings(batch))]);
        }
    }

    public async Task<PageResult<Contact>> ListContactsAsync(
        ContactQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ValidateMailPage(page);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical196 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical196.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical197 = RetainProfileSqlResource(connection);
            try
            {

                // Apply the same candidate exclusion before both count and page. The
                // optional OR search must stay grouped beneath the mandatory boundary.
                var search = string.IsNullOrWhiteSpace(query.Query)
                    ? string.Empty
                    : " AND (id LIKE $query ESCAPE '\\' OR display_name LIKE $query ESCAPE '\\' " +
                      "OR email_json LIKE $query ESCAPE '\\' OR organization LIKE $query ESCAPE '\\' " +
                      "OR notes LIKE $query ESCAPE '\\' OR external_uid LIKE $query ESCAPE '\\' " +
                      "OR photo_uri LIKE $query ESCAPE '\\')";
                var where = $"WHERE {VisibleLegacySampleContactPredicateSql}{search}";
                var countCommand = CreateCommand(
                    connection,
                    $"SELECT COUNT(*) FROM contacts {where};");
                await using var profilePhysical198 = RetainProfileSqlResource(countCommand);
                try
                {
                    if (!string.IsNullOrWhiteSpace(query.Query))
                    {
                        AddParameter(countCommand, "$query", LikePattern(query.Query));
                    }

                    var total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken) ?? 0L);
                    var limit = Math.Min(Math.Max(1, query.Limit), page.Limit);
                    var command = CreateCommand(
                        connection,
            $"""
            SELECT id, display_name, email_json, organization, notes, is_favorite,
                   external_uid, photo_uri, source_account_id,
                   provider_witness_id, provider_witness_account_id, provider_witness_incarnation_id,
                   provider_witness_issuer, provider_witness_subject, provider_witness_resource_id,
                   (SELECT claim_instance_id FROM graph_contact_link_claims claim
                    WHERE claim.contact_id=contacts.id COLLATE BINARY)
            FROM contacts
            {where}
            ORDER BY display_name COLLATE NOCASE, id
            LIMIT $limit OFFSET $offset;
            """);
                    await using var profilePhysical199 = RetainProfileSqlResource(command);
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(query.Query))
                        {
                            AddParameter(command, "$query", LikePattern(query.Query));
                        }

                        AddParameter(command, "$limit", limit);
                        AddParameter(command, "$offset", page.Offset);

                        var contacts = await ReadContactsAsync(command, cancellationToken);
                        return new PageResult<Contact>(
                            contacts,
                            page.Offset,
                            limit,
                            total,
                            (long)page.Offset + contacts.Count < total);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical199.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical198.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical197.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical196.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<Contact?> ReadContactAsync(
        string contactId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical200 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical200.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(contactId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical201 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            """
            SELECT id, display_name, email_json, organization, notes, is_favorite,
                   external_uid, photo_uri, source_account_id,
                   provider_witness_id, provider_witness_account_id, provider_witness_incarnation_id,
                   provider_witness_issuer, provider_witness_subject, provider_witness_resource_id,
                   (SELECT claim_instance_id FROM graph_contact_link_claims claim
                    WHERE claim.contact_id=contacts.id COLLATE BINARY)
            FROM contacts
            WHERE id = $contactId
            LIMIT 1;
            """);
                await using var profilePhysical202 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$contactId", contactId);
                    return (await ReadContactsAsync(command, cancellationToken)).FirstOrDefault();

                }
                catch (Exception profileBodyFailure)
                {profilePhysical202.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical201.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical200.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<ContactCard?> GetContactCardAsync(
        string emailAddress,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical203 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical203.EnterLifecycleExecution();
        try
        {
            if (string.IsNullOrWhiteSpace(emailAddress))
            {
                return null;
            }

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical204 = RetainProfileSqlResource(connection);
            try
            {
                var normalizedAddress = MailAddressIdentity.Normalize(emailAddress);
                Contact? contact = null;
                if (normalizedAddress.Length > 0)
                {
                    // A substring of a JSON address is not a contact identity. Scan
                    // ordered rows without an arbitrary candidate cap and retain only
                    // the first exact normalized address member.
            var contactCommand = CreateCommand(connection, $"""
                SELECT id, display_name, email_json, organization, notes, is_favorite,
                       external_uid, photo_uri, source_account_id,
                       provider_witness_id, provider_witness_account_id, provider_witness_incarnation_id,
                       provider_witness_issuer, provider_witness_subject, provider_witness_resource_id,
                   (SELECT claim_instance_id FROM graph_contact_link_claims claim
                    WHERE claim.contact_id=contacts.id COLLATE BINARY)
                FROM contacts
                WHERE {VisibleLegacySampleContactPredicateSql}
                ORDER BY display_name COLLATE NOCASE, id;
                """);
                    await using var profilePhysical205 = RetainProfileSqlResource(contactCommand);
                    try
                    {
                        var contactReader = await AcquireProfileSqlPhysicalResourceAsync(async () => await contactCommand.ExecuteReaderAsync(cancellationToken));
                        await using var profilePhysical206 = RetainProfileSqlResource(contactReader);
                        try
                        {
                            while (await contactReader.ReadAsync(cancellationToken))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var candidate = ReadContactRow(contactReader);
                                if (!HasExactEmail(candidate.EmailAddresses, normalizedAddress)) continue;
                                contact = candidate;
                                break;
                            }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical206.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical205.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                contact ??= new Contact(
                    StableId("contact", emailAddress.Trim().ToLowerInvariant()),
                    emailAddress,
                    [emailAddress]);

                if (normalizedAddress.Length == 0) return new ContactCard(contact, 0, null);

                // Sender and recipient identity is checked against each parsed address,
                // not the serialized JSON's substring. Stream the whole mailbox so an
                // arbitrary candidate cap cannot suppress an older exact match.
        var messageCommand = CreateCommand(connection, """
            SELECT from_address, to_json, cc_json, date_utc, has_known_date
            FROM messages
            WHERE account_id COLLATE NOCASE <> $legacySampleAccountId;
            """);
                await using var profilePhysical207 = RetainProfileSqlResource(messageCommand);
                try
                {
                    AddParameter(messageCommand, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await messageCommand.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical208 = RetainProfileSqlResource(reader);
                    try
                    {
                        long relatedCount = 0;
                        DateTimeOffset? latestKnownDate = null;
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!string.Equals(MailAddressIdentity.Normalize(reader.GetString(0)), normalizedAddress,
                                    StringComparison.OrdinalIgnoreCase) &&
                                !HasExactEmail(DeserializeStringList(reader.GetString(1)), normalizedAddress) &&
                                !HasExactEmail(DeserializeStringList(reader.GetString(2)), normalizedAddress))
                                continue;
                            relatedCount++;
                            if (reader.GetInt64(4) != 1) continue;
                            var date = ParseInstant(reader.GetString(3));
                            if (latestKnownDate is null || date > latestKnownDate.Value) latestKnownDate = date;
                        }

                        return new ContactCard(
                            contact,
                            checked((int)relatedCount),
                            latestKnownDate);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical208.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical207.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical204.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical203.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task DeleteCalendarEventAsync(
        string eventId,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical209 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical209.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical210 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical211 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireWritableLegacySampleCalendarFamilyAsync(connection, transaction,
                        eventId, cancellationToken);
                    await ExecuteNonQueryAsync(
                        connection,
                        "DELETE FROM calendar_events WHERE id = $eventId OR recurrence_parent_id = $eventId;",
                        cancellationToken, transaction, ("$eventId", eventId));
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical211.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical210.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical209.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task AppendAgentAuditEventAsync(
        AgentAuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical212 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical212.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical213 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(
                    connection,
            """
            INSERT INTO agent_audit_events (
                id, timestamp_utc, client_id, client_display_name,
                surface, action, outcome, detail)
            VALUES (
                $id, $timestamp, $clientId, $clientDisplayName,
                $surface, $action, $outcome, $detail)
            ON CONFLICT(id) DO UPDATE SET
                timestamp_utc = excluded.timestamp_utc,
                client_id = excluded.client_id,
                client_display_name = excluded.client_display_name,
                surface = excluded.surface,
                action = excluded.action,
                outcome = excluded.outcome,
                detail = excluded.detail;
            """,
                    cancellationToken,
                    parameters:
                    [
                        ("$id", auditEvent.Id),
                        ("$timestamp", FormatInstant(auditEvent.Timestamp)),
                        ("$clientId", auditEvent.ClientId),
                        ("$clientDisplayName", auditEvent.ClientDisplayName),
                        ("$surface", auditEvent.Surface),
                        ("$action", auditEvent.Action),
                        ("$outcome", auditEvent.Outcome),
                        ("$detail", auditEvent.Detail)
                    ]);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical213.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical212.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<AgentAuditEvent>> ListAgentAuditEventsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical214 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical214.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical215 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
            """
            SELECT id, timestamp_utc, client_id, client_display_name,
                   surface, action, outcome, detail
            FROM agent_audit_events
            ORDER BY timestamp_utc DESC, id DESC
            LIMIT $limit;
            """);
                await using var profilePhysical216 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$limit", Math.Max(1, limit));

                    var events = new List<AgentAuditEvent>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical217 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            events.Add(new AgentAuditEvent(
                                Id: reader.GetString(0),
                                Timestamp: ParseInstant(reader.GetString(1)),
                                ClientId: reader.GetString(2),
                                ClientDisplayName: reader.GetString(3),
                                Surface: reader.GetString(4),
                                Action: reader.GetString(5),
                                Outcome: reader.GetString(6),
                                Detail: reader.GetString(7)));
                        }

                        return events;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical217.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical216.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical215.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical214.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<string>> GetAppliedMigrationsAsync(CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical218 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical218.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical219 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(
                    connection,
                    "SELECT id FROM schema_migrations ORDER BY id;");
                await using var profilePhysical220 = RetainProfileSqlResource(command);
                try
                {

                    var migrations = new List<string>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical221 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            migrations.Add(reader.GetString(0));
                        }

                        return migrations;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical221.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical220.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical219.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical218.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task UpsertMessageSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailMessageSummary message,
        CancellationToken cancellationToken)
    {
        var exists = await MessageRowExistsForBranchAsync(connection, transaction, message.Id, cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            exists
                ? """
                  UPDATE messages SET
                      account_id = $accountId, folder_id = $folderId, thread_id = $threadId,
                      from_address = $fromAddress, to_json = $toJson, cc_json = $ccJson,
                      subject = $subject, body_preview = $bodyPreview,
                      date_utc = $dateUtc, has_known_date = $hasKnownDate,
                      is_read = $isRead, is_flagged = $isFlagged,
                      has_attachments = $hasAttachments, provider_message_id = $providerMessageId
                  WHERE id = $id AND account_id = $accountId;
                  """
                : """
                  INSERT INTO messages (
                      id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
                      subject, body_preview, date_utc, has_known_date, is_read, is_flagged, has_attachments,
                      provider_message_id, raw_mime_storage_key, plain_text_body, html_body, is_body_truncated)
                  VALUES (
                      $id, $accountId, $folderId, $threadId, $fromAddress, $toJson, $ccJson,
                      $subject, $bodyPreview, $dateUtc, $hasKnownDate, $isRead, $isFlagged, $hasAttachments,
                      $providerMessageId, NULL, NULL, NULL, 0);
                  """,
            cancellationToken,
            transaction,
            ("$id", message.Id),
            ("$accountId", message.AccountId),
            ("$folderId", message.FolderId),
            ("$threadId", message.ThreadId),
            ("$fromAddress", message.From),
            ("$toJson", DataJsonSerializer.SerializeStrings(message.To)),
            ("$ccJson", DataJsonSerializer.SerializeStrings(message.Cc)),
            ("$subject", message.Subject),
            ("$bodyPreview", message.BodyPreview),
            ("$dateUtc", FormatInstant(message.Date)),
            ("$hasKnownDate", message.HasKnownDate ? 1 : 0),
            ("$isRead", message.IsRead ? 1 : 0),
            ("$isFlagged", message.IsFlagged ? 1 : 0),
            ("$hasAttachments", message.HasAttachments ? 1 : 0),
            ("$providerMessageId", message.ProviderMessageId));
        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
            throw new InvalidOperationException("The admitted full-content message summary could not be stored.");
    }

    private static async Task InsertAttachmentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string messageId,
        AttachmentMetadata attachment,
        CancellationToken cancellationToken)
    {
        // Known metadata explicitly replaces both nullable headers. Unknown input
        // may retain them only for the same owner and declared hash/size identity.
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO attachments (
                id, message_id, file_name, content_type, size_bytes, content_hash, storage_key,
                mime_metadata_known, content_id, disposition)
            VALUES (
                $id, $messageId, $fileName, $contentType, $sizeBytes, $contentHash, $storageKey,
                $mimeMetadataKnown, $contentId, $disposition)
            ON CONFLICT(id) DO UPDATE SET
                file_name = excluded.file_name,
                content_type = excluded.content_type,
                size_bytes = excluded.size_bytes,
                content_hash = excluded.content_hash,
                storage_key = excluded.storage_key,
                mime_metadata_known = CASE WHEN excluded.mime_metadata_known = 1
                    THEN 1
                    WHEN attachments.content_hash = excluded.content_hash AND attachments.size_bytes = excluded.size_bytes
                    THEN attachments.mime_metadata_known ELSE 0 END,
                content_id = CASE WHEN excluded.mime_metadata_known = 1
                    THEN excluded.content_id
                    WHEN attachments.content_hash = excluded.content_hash AND attachments.size_bytes = excluded.size_bytes
                    THEN attachments.content_id ELSE NULL END,
                disposition = CASE WHEN excluded.mime_metadata_known = 1
                    THEN excluded.disposition
                    WHEN attachments.content_hash = excluded.content_hash AND attachments.size_bytes = excluded.size_bytes
                    THEN attachments.disposition ELSE NULL END
            WHERE attachments.message_id = excluded.message_id;
            """,
            cancellationToken,
            transaction,
            ("$id", attachment.Id),
            ("$messageId", messageId),
            ("$fileName", attachment.FileName),
            ("$contentType", attachment.ContentType),
            ("$sizeBytes", attachment.SizeBytes),
            ("$contentHash", attachment.ContentHash),
            ("$storageKey", attachment.StorageKey),
            ("$mimeMetadataKnown", attachment.MimeMetadata is null ? 0 : 1),
            ("$contentId", attachment.MimeMetadata?.ContentId),
            ("$disposition", attachment.MimeMetadata?.Disposition));
        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
            throw new InvalidOperationException("An attachment identity already belongs to another message.");
    }

    private async Task RefreshFtsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailMessageSummary message,
        IReadOnlyList<string> attachmentNames,
        CancellationToken cancellationToken)
    {
        if (!options.EnableFullTextSearch)
        {
            return;
        }

        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM messages_fts WHERE message_id = $messageId;",
            cancellationToken,
            transaction,
            ("$messageId", message.Id));
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO messages_fts (
                message_id, subject, sender, recipients, body_preview, attachment_names)
            VALUES (
                $messageId, $subject, $sender, $recipients, $bodyPreview, $attachmentNames);
            """,
            cancellationToken,
            transaction,
            ("$messageId", message.Id),
            ("$subject", message.Subject),
            ("$sender", message.From),
            ("$recipients", string.Join(' ', message.To.Concat(message.Cc))),
            ("$bodyPreview", message.BodyPreview),
            ("$attachmentNames", string.Join(' ', attachmentNames)));
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken, Action<Exception>? recordOpenFailure = null, Action<Exception>? recordOpenRetirement = null)
    {
        var (connection, _) = await OpenConnectionWithKeyAsync(cancellationToken, recordOpenFailure, recordOpenRetirement).ConfigureAwait(false);
        return connection;
    }

    private async Task<(SqliteConnection Connection, string? EncryptionKey)> OpenConnectionWithKeyAsync(
        CancellationToken cancellationToken,
        Action<Exception>? recordOpenFailure = null,
        Action<Exception>? recordOpenRetirement = null)
    {
        SqliteRuntime.Initialize();

        SqliteConnection? connection = null;
        try
        {
            // Resolve the key before opening SQLite: a missing or unavailable key
            // must not create a new file, replace a key, or move existing recovery evidence.
            var encryptionKey = options.EncryptAtRest
                ? await ReadEncryptionKeyAsync(cancellationToken)
                : null;

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Pooling = false,
                Mode = options.RequiredExistingProfile is null ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
            }.ToString();

            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(connectionString));
            var diagnostic = completionSqlFaultScope.Value;
            if (diagnostic is not null && ReferenceEquals(diagnostic.Owner.Store, this)) diagnostic.Connection = connection;
            await connection.OpenAsync(cancellationToken);

            if (options.EncryptAtRest)
            {
                if (!await derivedKeyCache.TryKeyExistingAsync(connection, options.DatabasePath,
                        encryptionKey!, cancellationToken, CompletionSqlDiagnostics(connection)))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        $"PRAGMA key = '{EscapePragmaString(encryptionKey!)}';",
                        cancellationToken);
                }
                await VerifyEncryptionAvailableAsync(connection, cancellationToken);
            }

            await RequireSelectedProfileEpochAsync(connection, cancellationToken);
            RestrictLocalStorePermissions();

            return (connection, encryptionKey);
        }
        catch (Exception exception)
        {
            if (connection is not null) RecordCompletionSqlBodyFailure(connection, exception);
            recordOpenFailure?.Invoke(exception);
            derivedKeyCache.Clear();
            if (connection is not null)
            {
                if (options.RequiredExistingProfile is null) await RetireProfileSqlResourceAsync(connection);
                else try { await RetireProfileSqlResourceAsync(connection); } catch (Exception cleanup) { recordOpenRetirement?.Invoke(cleanup); /* first open/epoch fault retained */ }
            }

            if (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                throw translated;
            }

            throw;
        }
    }

    private async Task ValidateWalHeaderAsync(CancellationToken cancellationToken)
    {
        const int walHeaderLength = 32;
        const uint walMagicBigEndianChecksum = 0x377F0682;
        const uint walMagicLittleEndianChecksum = 0x377F0683;
        var walPath = options.DatabasePath + "-wal";
        if (!File.Exists(walPath) || new FileInfo(walPath).Length == 0)
        {
            return;
        }

        var header = new byte[walHeaderLength];
        try
        {
            var stream = AcquireProfileSqlPhysicalResource(() => new FileStream(
                walPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: walHeaderLength,
                FileOptions.Asynchronous | FileOptions.SequentialScan));
            await using var profilePhysical222 = RetainProfileSqlResource(stream);
            try
            {
                var read = await stream.ReadAtLeastAsync(
                    header,
                    walHeaderLength,
                    throwOnEndOfStream: false,
                    cancellationToken);
                if (read < walHeaderLength)
                {
                    throw LocalStoreFailures.Corrupt(
                        new InvalidDataException("The SQLite write-ahead log header is incomplete."));
                }

                var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
                var encodedPageSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
                var pageSize = encodedPageSize == 1 ? 65536u : encodedPageSize;
                var validPageSize = pageSize is >= 512 and <= 65536 && (pageSize & (pageSize - 1)) == 0;
                if (magic is not (walMagicBigEndianChecksum or walMagicLittleEndianChecksum) || !validPageSize)
                {
                    throw LocalStoreFailures.Corrupt(
                        new InvalidDataException("The SQLite write-ahead log header is invalid."));
                }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical222.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (LocalStoreFailureException)
        {
            throw;
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task<string> ReadEncryptionKeyAsync(CancellationToken cancellationToken)
    {
        if (secretStore is null)
        {
            throw new InvalidOperationException("Encrypted Tapal store requires an ISecretStore.");
        }

        if (options.RequiredExistingProfile is null &&
            GetActualProfileSqlPhysicalLoan(typeof(ProfileSelectedSecretKeyBuffers)) is { } creationPhysicalLoan)
            return await ReadOwnedProfileEncryptionKeyAsync(creationPhysicalLoan, cancellationToken).ConfigureAwait(false);

        var key = options.RequiredExistingProfile is not null &&
            GetActualProfileSqlPhysicalLoan(typeof(PlatformSecretReadOperation)) is { } actualKeyPhysicalLoan
            ? await ProfileSecretRead.ReadAsync(secretStore, options.EncryptionKeyName,
                actualKeyPhysicalLoan, cancellationToken)
            : await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(key) && options.RequiredExistingProfile is not null)
            throw new InvalidOperationException("The selected profile mailbox key is unavailable; no replacement was created.");
        if (string.IsNullOrWhiteSpace(key))
        {
            // Recheck after the awaited lookup. Another instance may have
            // committed data while this read held an earlier missing result.
            if (HasNonemptyMailboxPhysicalData())
            {
                // Resolve a stale missing observation without replacing a key:
                // the writer which published these files may already have created it.
                key = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken);
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new InvalidOperationException(
                        "The secure store has no key for the existing encrypted mailbox. " +
                        "Existing mailbox files were left unchanged. Unlock or repair secure storage, then retry.");
                }
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                var generated = RandomNumberGenerator.GetBytes(32);
                try
                {
                    key = await secretStore.GetOrCreateAsync(
                        options.EncryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(generated);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("The secure store returned an invalid empty mailbox encryption key.");
        }

        return key;
    }


    private async Task<string> ReadOwnedProfileEncryptionKeyAsync(
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken)
    {
        try
        {
            var key = await ProfileSecretRead.ReadAsync(secretStore!, options.EncryptionKeyName,
                actualLoan, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(key))
            {
                if (HasNonemptyMailboxPhysicalData(actualLoan))
                {
                    key = await ProfileSecretRead.ReadAsync(secretStore!, options.EncryptionKeyName,
                        actualLoan, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(key))
                        throw new InvalidOperationException(
                            "The secure store has no key for the existing encrypted mailbox. " +
                            "Existing mailbox files were left unchanged. Unlock or repair secure storage, then retry.");
                }
                if (string.IsNullOrWhiteSpace(key))
                    key = await ProfileSelectedSecretKeyBuffers.GenerateAsync(secretStore!,
                        options.EncryptionKeyName, actualLoan, cancellationToken).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("The secure store returned an invalid empty mailbox encryption key.");
            return key;
        }
        catch (Exception error)
        {
            try { ProfileMutationDomain.RecordCurrentBodyFailure(error); } catch (Exception) { }
            throw;
        }
    }

    private bool HasNonemptyMailboxPhysicalData(ProfilePhysicalResourceLoan? actualLoan = null)
    {
        actualLoan ??= ProfileMutationDomain.CurrentPhysicalResources;
        foreach (var path in new[] { options.DatabasePath, options.DatabasePath + "-wal", options.DatabasePath + "-shm" })
        {
            if (OrdinaryKeyFileObservation.HasNonemptyOrdinaryFile(path, actualLoan,
                "A mailbox database path is not an ordinary file; no encryption key was created.")) return true;
        }
        return false;
    }

    private static async Task VerifyEncryptionAvailableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var cipherVersion = await TryReadScalarStringAsync(connection, "PRAGMA cipher_version;", cancellationToken);
        if (string.IsNullOrWhiteSpace(cipherVersion))
        {
            throw new InvalidOperationException("Encrypted Tapal store requires SQLCipher support. Refusing to open an unencrypted production mailbox.");
        }
    }

    private void RestrictLocalStorePermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        RestrictDirectoryPermissions(Path.GetDirectoryName(options.DatabasePath)!);
        RestrictDirectoryPermissions(options.BlobRoot);
        RestrictFilePermissions(options.DatabasePath);
        RestrictFilePermissions(options.DatabasePath + "-wal");
        RestrictFilePermissions(options.DatabasePath + "-shm");
    }

    private static void RestrictDirectoryPermissions(string path)
    {
        if (!OperatingSystem.IsWindows() && Directory.Exists(path))
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void RestrictFilePermissions(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static (string FromClause, string WhereClause, IReadOnlyList<SqlParameter> Parameters) BuildSearchSql(
        MailSearchQuery query, bool useFullTextSearch)
    {
        ValidateExpectedSearchAccountIncarnation(query);
        _ = MailSearchQuery.ResolveReadState(query.UnreadOnly, query.ReadOnly);
        _ = MailSearchImportancePolicy.Resolve(query.Importance);
        if (query.Subject is null || query.Subject.Length > MailSearchQuery.MaximumSubjectCharacters)
            throw new ArgumentException("Subject search exceeds its supported text limit.", nameof(query));
        var joins = new StringBuilder("FROM messages m");
        var predicates = new List<string>
        {
            ExcludeLegacySampleMessageSql,
            "EXISTS(SELECT 1 FROM folders scope_owner " +
            "WHERE scope_owner.id = m.folder_id AND scope_owner.account_id = m.account_id)"
        };
        var parameters = new List<SqlParameter>();

        // This opt-in scope applies only to virtual All Mail. A specifically
        // selected folder/kind always wins so Junk and Trash remain reachable.
        // Both direct SearchAsync and complete-prefix ReadMailWindowAsync call
        // this builder, keeping count and page membership identical.
        if (query.AllMailSpecialFolders is { } specialFolders &&
            string.IsNullOrWhiteSpace(query.FolderId) && query.FolderKind is null)
        {
            var excludedKinds = new List<string>(2);
            if (!specialFolders.IncludeJunkInAllMail) excludedKinds.Add("'Junk'");
            if (!specialFolders.IncludeTrashInAllMail) excludedKinds.Add("'Trash'");
            if (excludedKinds.Count > 0)
            {
                predicates.Add(
                    "NOT EXISTS(SELECT 1 FROM folders excluded_special " +
                    "WHERE excluded_special.id = m.folder_id " +
                    "AND excluded_special.account_id = m.account_id " +
                    $"AND excluded_special.kind IN ({string.Join(", ", excludedKinds)}))");
            }
        }
        else if (query.SpecialFolderAccountPolicies is not null &&
            string.IsNullOrWhiteSpace(query.FolderId) && query.FolderKind is null)
        {
            // Membership belongs to the cohort captured when this virtual
            // source was entered. A later preference save must not change an
            // already-open count, page, or Load More result.
            var cohort = query.SpecialFolderAccountPolicies;
            var memberParameters = new List<string>(cohort.Count);
            var junkParameters = new List<string>();
            var trashParameters = new List<string>();
            for (var index = 0; index < cohort.Count; index++)
            {
                var name = "$special_account_" + index;
                memberParameters.Add(name);
                parameters.Add(new SqlParameter(name, cohort[index].AccountId));
                if (!cohort[index].Policy.IncludeJunkInAllMail) junkParameters.Add(name);
                if (!cohort[index].Policy.IncludeTrashInAllMail) trashParameters.Add(name);
            }
            predicates.Add(memberParameters.Count == 0
                ? "1 = 0"
                : $"m.account_id IN ({string.Join(", ", memberParameters)})");
            if (junkParameters.Count > 0 || trashParameters.Count > 0)
            {
                var exclusions = new List<string>(2);
                if (junkParameters.Count > 0)
                    exclusions.Add($"(excluded_special.kind = 'Junk' AND m.account_id IN ({string.Join(", ", junkParameters)}))");
                if (trashParameters.Count > 0)
                    exclusions.Add($"(excluded_special.kind = 'Trash' AND m.account_id IN ({string.Join(", ", trashParameters)}))");
                predicates.Add("NOT EXISTS(SELECT 1 FROM folders excluded_special " +
                    "WHERE excluded_special.id = m.folder_id " +
                    "AND excluded_special.account_id = m.account_id " +
                    $"AND ({string.Join(" OR ", exclusions)}))");
            }
        }
        else if (query.SpecialFolderAccountPolicies is not null &&
            string.IsNullOrWhiteSpace(query.FolderId) &&
            query.FolderKind is (WellKnownFolder.Sent or WellKnownFolder.Drafts))
        {
            // The unified synthetic Sent/Drafts filter contains only accounts
            // whose navigation choice exposes that kind. A directly named
            // folder or explicit search never uses this cohort predicate.
            var visible = query.SpecialFolderAccountPolicies.Where(policy =>
                query.FolderKind == WellKnownFolder.Sent
                    ? policy.Policy.ShowSentFolder : policy.Policy.ShowDraftsFolder).ToArray();
            var visibleParameters = new List<string>(visible.Length);
            for (var index = 0; index < visible.Length; index++)
            {
                var name = "$special_visible_" + index;
                visibleParameters.Add(name);
                parameters.Add(new SqlParameter(name, visible[index].AccountId));
            }
            predicates.Add(visibleParameters.Count == 0
                ? "1 = 0"
                : $"m.account_id IN ({string.Join(", ", visibleParameters)})");
        }

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            if (useFullTextSearch)
            {
                joins.Append(" JOIN messages_fts ON messages_fts.message_id = m.id");
                predicates.Add("messages_fts MATCH $match");
                parameters.Add(new SqlParameter("$match", BuildFtsMatch(query.Query)));
            }
            else
            {
                // Disabled indexing must not silently turn every text search
                // into an empty FTS join. Use bounded token predicates over the
                // same stored envelope/preview/attachment-name sources.
                var tokens = query.Query.Split([' ', '\t', '\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (query.Query.Length > 4096 || tokens.Length > 32)
                    throw new ArgumentException("Text search exceeds the non-FTS fallback limit.", nameof(query));
                for (var index = 0; index < tokens.Length; index++)
                {
                    var parameter = $"$fallbackToken{index}";
                    predicates.Add($"""
                        (m.subject LIKE {parameter} ESCAPE '\'
                         OR m.from_address LIKE {parameter} ESCAPE '\'
                         OR m.to_json LIKE {parameter} ESCAPE '\'
                         OR m.cc_json LIKE {parameter} ESCAPE '\'
                         OR ((m.content_projection_status = 1 OR
                              (m.content_projection_status = 0 AND m.content_publication_token IS NULL))
                             AND (m.body_preview LIKE {parameter} ESCAPE '\'
                                  OR EXISTS (SELECT 1 FROM attachments AS a
                                             WHERE a.message_id = m.id
                                               AND a.file_name LIKE {parameter} ESCAPE '\'))))
                        """);
                    parameters.Add(new SqlParameter(parameter, LikePattern(tokens[index])));
                }
            }
        }

        if (query.AccountIds.Count > 0)
        {
            var accountPredicates = new List<string>();
            for (var index = 0; index < query.AccountIds.Count; index++)
            {
                var name = $"$account{index}";
                accountPredicates.Add(name);
                parameters.Add(new SqlParameter(name, query.AccountIds[index]));
            }

            predicates.Add($"m.account_id IN ({string.Join(", ", accountPredicates)})");
        }

        if (query.ExpectedAccountIncarnationId is { } expectedIncarnation)
        {
            predicates.Add("EXISTS(SELECT 1 FROM accounts expected_account " +
                "WHERE expected_account.id = m.account_id AND expected_account.account_incarnation_id = $expectedAccountIncarnation)");
            parameters.Add(new SqlParameter("$expectedAccountIncarnation", expectedIncarnation));
        }

        if (!string.IsNullOrWhiteSpace(query.FolderId))
        {
            predicates.Add("m.folder_id = $folderId");
            parameters.Add(new SqlParameter("$folderId", query.FolderId));
        }

        if (query.FolderKind is not null)
        {
            joins.Append(" JOIN folders sf ON sf.id = m.folder_id AND sf.account_id = m.account_id");
            predicates.Add("sf.kind = $folderKind");
            parameters.Add(new SqlParameter("$folderKind", query.FolderKind.Value.ToString()));
        }

        if (query.DraftsOnly)
        {
            predicates.Add("EXISTS(SELECT 1 FROM folders draft_scope " +
                "WHERE draft_scope.id = m.folder_id AND draft_scope.account_id = m.account_id " +
                "AND draft_scope.kind = 'Drafts')");
        }

        if (!string.IsNullOrWhiteSpace(query.LabelId))
        {
            joins.Append(" JOIN message_labels ml ON ml.message_id = m.id");
            joins.Append(" JOIN labels scope_label ON scope_label.id = ml.label_id " +
                "AND scope_label.account_id = m.account_id");
            predicates.Add("ml.label_id = $labelId");
            parameters.Add(new SqlParameter("$labelId", query.LabelId));
        }

        if (!string.IsNullOrWhiteSpace(query.Subject))
        {
            predicates.Add("m.subject LIKE $subject ESCAPE '\\'");
            parameters.Add(new SqlParameter("$subject", LikePattern(query.Subject)));
        }

        if (query.VipContactsOnly)
        {
            // WHERE terms may run in either order. Only this lazy CASE branch
            // can reach the managed callback, even for excluded source rows.
            predicates.Add(VipContactMatchSql + " = 1");
            parameters.Add(new SqlParameter(VipSenderLimitParameterName, MaximumVipSenderNativeBytes));
        }

        if (!string.IsNullOrWhiteSpace(query.From))
        {
            predicates.Add("m.from_address LIKE $from ESCAPE '\\'");
            parameters.Add(new SqlParameter("$from", LikePattern(query.From)));
        }

        if (!string.IsNullOrWhiteSpace(query.To))
        {
            predicates.Add("(m.to_json LIKE $to ESCAPE '\\' OR m.cc_json LIKE $to ESCAPE '\\')");
            parameters.Add(new SqlParameter("$to", LikePattern(query.To)));
        }

        if (query.AfterInstant is not null || query.After is not null ||
            query.BeforeInstantExclusive is not null || query.Before is not null)
        {
            predicates.Add("m.has_known_date = 1");
        }

        if (query.AfterInstant is not null)
        {
            predicates.Add("m.date_utc >= $afterInstant");
            parameters.Add(new SqlParameter("$afterInstant", FormatInstant(query.AfterInstant.Value)));
        }
        if (query.After is not null)
        {
            predicates.Add("m.date_utc >= $after");
            parameters.Add(new SqlParameter("$after", FormatInstant(query.After.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))));
        }

        if (query.BeforeInstantExclusive is not null)
        {
            predicates.Add("m.date_utc < $beforeInstantExclusive");
            parameters.Add(new SqlParameter("$beforeInstantExclusive", FormatInstant(query.BeforeInstantExclusive.Value)));
        }
        if (query.Before is not null)
        {
            predicates.Add("m.date_utc <= $before");
            parameters.Add(new SqlParameter("$before", FormatInstant(query.Before.Value.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc))));
        }

        if (query.UnreadOnly)
        {
            predicates.Add("m.is_read = 0");
        }
        if (query.ReadOnly)
        {
            predicates.Add("m.is_read = 1");
        }

        if (MailSearchImportancePolicy.Resolve(query.Importance) is { } importance)
        {
            predicates.Add("EXISTS(SELECT 1 FROM selected_message_mime_importance mie WHERE mie.message_id = m.id AND mie.importance = $importance)");
            parameters.Add(new SqlParameter("$importance", (int)importance));
        }

        if (query.FlaggedOnly)
        {
            predicates.Add("m.is_flagged = 1");
        }

        if (query.HasAttachments)
        {
            predicates.Add("m.has_attachments = 1");
        }

        if (query.CleanupCandidateOnly)
        {
            joins.Append(" JOIN cleaning_search_candidates csc ON csc.message_id = m.id");
        }

        if (query.IncludedMessageIds is not null)
        {
            if (query.IncludedMessageIds.Count == 0)
            {
                predicates.Add("0 = 1");
            }
            else
            {
                joins.Append(" JOIN tapal_search_message_ids search_ids ON search_ids.id = m.id");
            }
        }

        var where = predicates.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", predicates)}";
        return (joins.ToString(), where, parameters);
    }

    private static (string FromClause, string WhereClause, IReadOnlyList<SqlParameter> Parameters) BuildAttachmentMemorySql(
        AttachmentMemoryQuery query,
        bool useFullTextSearch)
    {
        var joins = new StringBuilder(
            "FROM attachments AS attachment " +
            "JOIN messages AS message ON message.id = attachment.message_id " +
            "JOIN accounts AS account ON account.id = message.account_id");
        var predicates = new List<string>
        {
            ExcludeLegacySampleMessageSql.Replace("m.account_id", "message.account_id", StringComparison.Ordinal)
        };
        var parameters = new List<SqlParameter>();

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            if (useFullTextSearch)
            {
                // Membership preserves the original base-table page ordering;
                // the selected index is keyed by the durable document integer identity.
                predicates.Add("attachment.id IN (SELECT attachment_id FROM files_search_fts " +
                    "WHERE files_search_fts MATCH $attachmentMatch)");
                parameters.Add(new SqlParameter("$attachmentMatch", BuildFtsMatch(query.Query)));
            }
            else
            {
                predicates.Add(
                    "(attachment.file_name LIKE $attachmentQuery ESCAPE '\\' " +
                    "OR attachment.content_type LIKE $attachmentQuery ESCAPE '\\' " +
                    "OR message.subject LIKE $attachmentQuery ESCAPE '\\' " +
                    "OR message.from_address LIKE $attachmentQuery ESCAPE '\\')");
                parameters.Add(new SqlParameter("$attachmentQuery", LikePattern(query.Query)));
            }
        }

        var accountIds = query.AccountIds
            .Where(accountId => !string.IsNullOrWhiteSpace(accountId))
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        if (accountIds.Length > 0)
        {
            var accountParameters = new List<string>(accountIds.Length);
            for (var index = 0; index < accountIds.Length; index++)
            {
                var name = $"$attachmentAccount{index}";
                accountParameters.Add(name);
                parameters.Add(new SqlParameter(name, accountIds[index]));
            }

            predicates.Add($"message.account_id IN ({string.Join(", ", accountParameters)})");
        }

        if (!string.IsNullOrWhiteSpace(query.ContentTypePrefix))
        {
            predicates.Add("attachment.content_type LIKE $contentTypePrefix ESCAPE '\\'");
            parameters.Add(new SqlParameter("$contentTypePrefix", LikePrefix(query.ContentTypePrefix)));
        }

        if (query.ScopedAccountIncarnationId is { } incarnation)
        {
            predicates.Add("account.account_incarnation_id = $attachmentAccountIncarnation");
            parameters.Add(new SqlParameter("$attachmentAccountIncarnation", incarnation));
        }
        if (query.ExactContentType is { } contentType)
        {
            predicates.Add("attachment.content_type = $attachmentExactType COLLATE NOCASE");
            parameters.Add(new SqlParameter("$attachmentExactType", contentType));
        }
        if (!string.IsNullOrWhiteSpace(query.SenderContains))
        {
            predicates.Add("message.from_address LIKE $attachmentSender ESCAPE '\\'");
            parameters.Add(new SqlParameter("$attachmentSender", LikePattern(query.SenderContains)));
        }
        if (query.DateAtOrAfterUtc is not null || query.DateBeforeUtc is not null)
            predicates.Add("message.has_known_date = 1"); // Never turn a fallback date into source evidence.
        if (query.DateAtOrAfterUtc is { } startsAt)
        {
            predicates.Add("message.date_utc >= $attachmentDateStart");
            parameters.Add(new SqlParameter("$attachmentDateStart", FormatInstant(startsAt)));
        }
        if (query.DateBeforeUtc is { } endsAt)
        {
            predicates.Add("message.date_utc < $attachmentDateEnd");
            parameters.Add(new SqlParameter("$attachmentDateEnd", FormatInstant(endsAt)));
        }
        if (query.MinimumSizeBytes is not null || query.MaximumSizeBytes is not null)
            predicates.Add("typeof(attachment.size_bytes) = 'integer' AND attachment.size_bytes >= 0");
        if (query.MinimumSizeBytes is { } minimumSize)
        {
            predicates.Add("attachment.size_bytes >= $attachmentMinimumSize");
            parameters.Add(new SqlParameter("$attachmentMinimumSize", minimumSize));
        }
        if (query.MaximumSizeBytes is { } maximumSize)
        {
            predicates.Add("attachment.size_bytes <= $attachmentMaximumSize");
            parameters.Add(new SqlParameter("$attachmentMaximumSize", maximumSize));
        }

        var where = predicates.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", predicates)}";
        return (joins.ToString(), where, parameters);
    }

    private static (string WhereClause, IReadOnlyList<SqlParameter> Parameters) BuildCalendarWhere(
        CalendarEventQuery query)
    {
        var predicates = new List<string> { VisibleLegacySampleCalendarPredicateSql("calendar_events") };
        var parameters = new List<SqlParameter>();

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            predicates.Add("(id LIKE $calendarQuery ESCAPE '\\' OR external_uid LIKE $calendarQuery ESCAPE '\\' " +
                           "OR summary LIKE $calendarQuery ESCAPE '\\' OR location LIKE $calendarQuery ESCAPE '\\' " +
                           "OR organizer_email LIKE $calendarQuery ESCAPE '\\' " +
                           "OR attendee_json LIKE $calendarQuery ESCAPE '\\')");
            parameters.Add(new SqlParameter("$calendarQuery", LikePattern(query.Query)));
        }

        return (predicates.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", predicates)}", parameters);
    }

    private static string BuildFtsMatch(string query)
    {
        var tokens = query
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token.Replace("\"", "\"\"", StringComparison.Ordinal))
            .Where(token => token.Length > 0)
            .Select(token => $"\"{token}\"*")
            .ToArray();

        return tokens.Length == 0 ? "\"\"" : string.Join(" AND ", tokens);
    }

    // Display observation from the SAME selected raw-MIME view and row read.
    // This adds no IO call, source issuer, provider state or mutation permission.
    private const string CurrentRecordedMimeImportanceProjectionSql = """
        (SELECT e.importance FROM selected_message_mime_importance e WHERE e.message_id = m.id)
        """;

    // A Positive is admitted with an issuer-bound Google principal. The
    // configuration writer keeps that principal immutable for the account
    // incarnation, while these SQL joins fence the account, provider row,
    // address, and row incarnation in the same query snapshot.
    private const string CurrentGmailCategoryProjectionSql = """
        (SELECT c.category_id
         FROM gmail_category_observations AS c
         JOIN accounts AS a ON a.id = c.account_id
         JOIN message_row_incarnations AS v ON v.message_id = c.message_id
         WHERE c.message_id IS m.id
           AND c.observation_state = 'Positive'
           AND c.category_id IS NOT NULL
           AND c.account_id IS m.account_id
           AND c.account_incarnation_id IS a.account_incarnation_id
           AND c.mailbox_email_address IS a.primary_address
           AND a.provider_kind = 'Gmail'
           AND typeof(a.is_enabled) = 'integer' AND a.is_enabled = 1
           AND c.message_row_incarnation IS v.incarnation
           AND c.requested_provider_message_id IS m.provider_message_id
           AND c.response_provider_message_id IS m.provider_message_id
           AND c.principal_issuer = 'https://accounts.google.com'
           AND c.principal_subject IS NOT NULL)
        """;

    private static async Task<MailMessageSummary?> ReadSummaryAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var command = CreateCommand(
            connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id, m.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql},
                   f.account_id
            FROM messages m LEFT JOIN folders f ON f.id = m.folder_id
            WHERE m.id = $messageId;
            """,
            transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$messageId", messageId);

            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var readerRetirementScope = RetireCompletionSqlResource(connection, reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                if (reader.IsDBNull(19) ||
                    !string.Equals(reader.GetString(19), reader.GetString(1), StringComparison.Ordinal))
                    throw new InvalidOperationException("The message folder has unresolved account ownership.");
                return ReadSummaryRow(reader);
            }
            catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static async Task<IReadOnlyList<MailMessageSummary>> ReadSummariesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken,
        VipContactRead? vipRead = null, bool hasFocusProjection = false)
    {
        var messages = new List<MailMessageSummary>();
        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () =>
        {
            try { return await command.ExecuteReaderAsync(cancellationToken); }
            catch { vipRead?.ThrowIfFailed(); throw; }
        });
        await using var profilePhysical223 = RetainProfileSqlResource(reader);
        try
        {
            // Actual reader receipt/alias/retention is established before checks.
            vipRead?.ThrowIfFailed();
            while (true)
            {
                bool hasRow;
                try { hasRow = await reader.ReadAsync(cancellationToken); }
                catch { vipRead?.ThrowIfFailed(); throw; }
                vipRead?.ThrowIfFailed();
                if (!hasRow) break;
                messages.Add(ReadSummaryRow(reader, hasFocusProjection));
            }

            return messages;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical223.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static MailMessageSummary ReadSummaryRow(SqliteDataReader reader, bool hasFocusProjection = false) =>
        new(
            Id: reader.GetString(0),
            AccountId: reader.GetString(1),
            FolderId: reader.GetString(2),
            From: reader.GetString(3),
            To: DeserializeStringList(reader.GetString(4)),
            Cc: DeserializeStringList(reader.GetString(5)),
            Subject: reader.GetString(6),
            BodyPreview: reader.GetString(7),
            Date: ParseInstant(reader.GetString(8)),
            IsRead: reader.GetInt64(9) == 1,
            IsFlagged: reader.GetInt64(10) == 1,
            HasAttachments: reader.GetInt64(11) == 1,
            ThreadId: reader.IsDBNull(12) ? null : reader.GetString(12),
            ProviderMessageId: reader.IsDBNull(13) ? null : reader.GetString(13))
        {
            HasKnownDate = reader.GetInt64(14) == 1,
            LocalIncarnationToken = reader.GetValue(15) is string token &&
                IsValidMessageIncarnation(token) ? token : null,
            MailingListEvidence = reader.IsDBNull(16)
                ? InboxMailingListEvidence.Unknown
                : new InboxMailingListEvidence(reader.GetString(16), InboxClassificationSource.VerifiedMimeListId),
            CategoryEvidence = reader.IsDBNull(17)
                ? InboxCategoryEvidence.Unknown
                : new InboxCategoryEvidence(reader.GetString(17), InboxClassificationSource.VerifiedProviderCategory),
            RecordedImportance = reader.GetValue(18) is long importance && importance is >= 1 and <= 3
                ? (MailImportance)importance : MailImportance.Unknown,
            FocusReason = hasFocusProjection ? ReadFocusQueryReason(reader) : null
        };

    private static bool IsValidMessageIncarnation(string? token) =>
        LocalArchiveGeneration.IsCanonical(token);

    private static async Task<IReadOnlyList<MailFolder>> ReadFoldersAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var folders = new List<MailFolder>();
        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
        await using var profilePhysical224 = RetainProfileSqlResource(reader);
        try
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                folders.Add(new MailFolder(
                    Id: reader.GetString(0),
                    AccountId: reader.GetString(1),
                    Name: reader.GetString(2),
                    Kind: Enum.Parse<WellKnownFolder>(reader.GetString(3)),
                    ProviderPath: reader.IsDBNull(4) ? null : reader.GetString(4),
                    TotalCount: reader.GetInt64(5),
                    UnreadCount: reader.GetInt64(6)));
            }

            return folders;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical224.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<MailLabel>> ReadLabelsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var labels = new List<MailLabel>();
        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
        await using var profilePhysical225 = RetainProfileSqlResource(reader);
        try
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                labels.Add(new MailLabel(
                    Id: reader.GetString(0),
                    AccountId: reader.GetString(1),
                    Name: reader.GetString(2),
                    Color: reader.IsDBNull(3) ? null : reader.GetString(3),
                    ProviderPath: reader.IsDBNull(4) ? null : reader.GetString(4)));
            }

            return labels;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical225.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<Contact>> ReadContactsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var contacts = new List<Contact>();
        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
        await using var profilePhysical226 = RetainProfileSqlResource(reader);
        try
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                contacts.Add(ReadContactRow(reader));
            }

            return contacts;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical226.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static Contact ReadContactRow(SqliteDataReader reader)
    {
        var contact = new Contact(
            Id: reader.GetString(0),
            DisplayName: reader.GetString(1),
            EmailAddresses: DeserializeStringList(reader.GetString(2)),
            Organization: reader.IsDBNull(3) ? null : reader.GetString(3),
            Notes: reader.IsDBNull(4) ? null : reader.GetString(4),
            IsFavorite: !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
            ExternalUid: reader.IsDBNull(6) ? null : reader.GetString(6),
            PhotoUri: reader.IsDBNull(7) ? null : reader.GetString(7),
            SourceAccountId: reader.IsDBNull(8) ? null : reader.GetString(8));
        if (reader.FieldCount >= 16 && !reader.IsDBNull(15) && contact.SourceAccountId is { } graphAccount)
            contact = contact with { GraphClaimInstance = new(contact.Id, graphAccount, reader.GetString(15)) };
        if (reader.FieldCount < 15 || Enumerable.Range(9, 6).All(reader.IsDBNull)) return contact;
        if (Enumerable.Range(9, 6).Any(reader.IsDBNull)) return contact;
        var witness = new ContactProviderPrincipalWitness(
            reader.GetString(9), reader.GetString(10), reader.GetString(11),
            reader.GetString(12), reader.GetString(13), reader.GetString(14));
        return witness.IsValidFor(contact) ? contact with { ProviderPrincipalWitness = witness } : contact;
    }

    private static bool HasExactEmail(IReadOnlyList<string> addresses, string normalizedAddress) =>
        addresses.Any(address => string.Equals(MailAddressIdentity.Normalize(address), normalizedAddress,
            StringComparison.OrdinalIgnoreCase));

    private static CalendarEvent ReadCalendarEvent(SqliteDataReader reader,
        CalendarSourceZoneSession sourceZoneSession, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var calendarEvent = new CalendarEvent(
                Id: reader.GetString(0),
                ExternalUid: reader.IsDBNull(1) ? null : reader.GetString(1),
                Summary: reader.GetString(2),
                StartsAt: ParseInstant(reader.GetString(3)),
                EndsAt: ParseInstant(reader.GetString(4)),
                Location: reader.IsDBNull(5) ? null : reader.GetString(5),
                OrganizerEmail: reader.IsDBNull(6) ? null : reader.GetString(6),
                AttendeeEmails: DeserializeStringList(reader.GetString(7)),
                RecurrenceRule: reader.IsDBNull(8) ? null : reader.GetString(8),
                ReminderMinutesBefore: reader.IsDBNull(9) ? null : Convert.ToInt32(reader.GetInt64(9), CultureInfo.InvariantCulture),
                TimeZoneId: reader.IsDBNull(10) ? null : reader.GetString(10),
                AvailabilityStatus: reader.IsDBNull(11) ? null : reader.GetString(11),
                RecurrenceParentId: reader.IsDBNull(12) ? null : reader.GetString(12),
                RecurrenceOriginalStartsAt: reader.IsDBNull(13) ? null : ParseInstant(reader.GetString(13)),
                RecurrenceExceptionKind: reader.IsDBNull(14) ? null : reader.GetString(14),
                ReminderOffsetsMinutesBefore: DeserializeReminderOffsets(
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.IsDBNull(9) ? null : Convert.ToInt32(reader.GetInt64(9), CultureInfo.InvariantCulture)),
                SourceAccountId: reader.IsDBNull(16) ? null : reader.GetString(16));
        if (reader.GetInt64(18) == 0) return calendarEvent;
        if (reader.IsDBNull(17)) throw new InvalidDataException("Stored calendar temporal metadata is invalid or oversized.");
        var temporal = CalendarTemporalJsonCodec.Deserialize(reader.GetString(17), cancellationToken);
        var known = calendarEvent with { Temporal = temporal };
        var validated = CalendarTemporalResolver.ValidateCompatibilityProjection(known, sourceZoneSession, cancellationToken);
        return known with { Temporal = validated };
    }

    private static async Task<string?> TryReadMessageAccountIdAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var command = CreateCommand(
            connection,
            "SELECT account_id FROM messages WHERE id = $messageId;", transaction);
        await using var profilePhysical227 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return result?.ToString();

        }
        catch (Exception profileBodyFailure)
        {profilePhysical227.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RecalculateFolderCountsAsync(
        SqliteConnection connection,
        string accountId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE folders
            SET total_count = (
                    SELECT COUNT(*)
                    FROM messages
                    WHERE messages.folder_id = folders.id
                      AND messages.account_id = folders.account_id
                ),
                unread_count = (
                    SELECT COUNT(*)
                    FROM messages
                    WHERE messages.folder_id = folders.id
                      AND messages.account_id = folders.account_id
                      AND messages.is_read = 0
                )
            WHERE account_id = $accountId;
            """,
            cancellationToken,
            transaction,
            ("$accountId", accountId));
    }

    private static async Task<IReadOnlyList<MimePart>> ReadPartsAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction transaction)
    {
        var command = CreateCommand(
            connection,
            """
            SELECT content_type, file_name, size_bytes, storage_key
            FROM mime_parts
            WHERE message_id = $messageId
            ORDER BY id;
            """,
            transaction);
        await using var profilePhysical228 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);

            var parts = new List<MimePart>();
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical229 = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    parts.Add(new MimePart(
                        ContentType: reader.GetString(0),
                        FileName: reader.IsDBNull(1) ? null : reader.GetString(1),
                        SizeBytes: reader.GetInt64(2),
                        StorageKey: reader.GetString(3)));
                }

                return parts;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical229.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical228.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<AttachmentMetadata>> ReadAttachmentsAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction transaction)
    {
        var command = CreateCommand(
            connection,
            """
            SELECT a.id, a.file_name, a.content_type, a.size_bytes,
                   a.content_hash, a.storage_key, a.mime_metadata_known,
                   a.content_id, a.disposition, incarnation.incarnation
            FROM attachments AS a
            LEFT JOIN attachment_row_incarnations AS incarnation
              ON incarnation.attachment_id COLLATE BINARY = a.id
            WHERE a.message_id = $messageId
            ORDER BY a.file_name;
            """,
            transaction);
        await using var profilePhysical230 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);

            var attachments = new List<AttachmentMetadata>();
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical231 = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    attachments.Add(new AttachmentMetadata(
                        Id: reader.GetString(0),
                        FileName: reader.GetString(1),
                        ContentType: reader.GetString(2),
                        SizeBytes: reader.GetInt64(3),
                        ContentHash: reader.GetString(4),
                        StorageKey: reader.GetString(5))
                    {
                        MimeMetadata = reader.GetInt32(6) == 1
                            ? new AttachmentMimeMetadata(
                                reader.IsDBNull(7) ? null : reader.GetString(7),
                                reader.IsDBNull(8) ? null : reader.GetString(8))
                            : null,
                        AttachmentRowIncarnationToken = reader.GetValue(9) is string token &&
                            IsValidMessageIncarnation(token) ? token : null
                    });
                }

                return attachments;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical231.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical230.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<string>> ReadAttachmentNamesAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction transaction)
    {
        var command = CreateCommand(
            connection,
            "SELECT file_name FROM attachments WHERE message_id = $messageId ORDER BY file_name;",
            transaction);
        await using var profilePhysical232 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);

            var names = new List<string>();
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical233 = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    names.Add(reader.GetString(0));
                }

                return names;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical233.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical232.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static PageResult<MailMessageSummary> ToPage(
        IReadOnlyList<MailMessageSummary> messages,
        PageRequest page,
        long total) =>
        new(
            Items: messages,
            Offset: page.Offset,
            Limit: page.Limit,
            Total: total,
            HasMore: (long)page.Offset + messages.Count < total);

    private static void ValidateMailPage(PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Offset < 0 || page.Limit is <= 0 or > MaximumMailPageLimit)
            throw new ArgumentOutOfRangeException(nameof(page),
                $"Mail and contact page limits must be between 1 and {MaximumMailPageLimit} with a nonnegative offset.");
    }

    private static async Task<bool> MigrationAppliedAsync(
        SqliteConnection connection,
        string id,
        CancellationToken cancellationToken)
    {
        var count = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM schema_migrations WHERE id = $id;",
            cancellationToken,
            parameters: [("$id", id)]);
        return count > 0;
    }

    private static async Task RequireCompatibleMigrationHistoryAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var userVersion = await ScalarAsync<long>(connection, "PRAGMA user_version;", cancellationToken);
        if (userVersion > SqliteSchema.Migrations.Count)
        {
            throw UnsupportedMigrationHistory(isDowngrade: true);
        }

        var migrationTableExists = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM sqlite_master
                WHERE type = 'table' AND name = 'schema_migrations');
            """, cancellationToken) == 1;
        if (!migrationTableExists)
        {
            // A new SQLite file has no application schema. Do not treat a
            // populated, unversioned or differently versioned file as new.
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM sqlite_master
                        WHERE substr(name, 1, 7) != 'sqlite_');
                    """, cancellationToken) != 0)
                throw UnsupportedMigrationHistory();
            return;
        }

        // Read at most one beyond the known list. SQLite measures the bytes
        // before a retained value is materialized as a managed string.
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, _) in SqliteSchema.Migrations) known.Add(id);
        var observed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var command = CreateCommand(connection, """
                SELECT CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) BETWEEN 1 AND 128
                        THEN id ELSE NULL END,
                       CASE WHEN typeof(applied_at_utc) = 'text'
                            AND length(CAST(applied_at_utc AS BLOB)) BETWEEN 1 AND 128
                        THEN 1 ELSE 0 END
                FROM schema_migrations LIMIT $maximum;
                """);
            await using var profilePhysical234 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$maximum", SqliteSchema.Migrations.Count + 1);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                await using var profilePhysical235 = RetainProfileSqlResource(reader);
                try
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (observed.Count >= SqliteSchema.Migrations.Count)
                            throw UnsupportedMigrationHistory(isDowngrade: true);
                        if (reader.IsDBNull(0) || reader.GetInt64(1) != 1)
                            throw UnsupportedMigrationHistory();
                        var id = reader.GetString(0);
                        if (!known.Contains(id)) throw UnsupportedMigrationHistory(isDowngrade: true);
                        if (!observed.Add(id)) throw UnsupportedMigrationHistory();
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical235.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical234.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            // A table named schema_migrations with incompatible columns must
            // not be repaired in place or mistaken for an empty history.
            throw UnsupportedMigrationHistory(exception);
        }
        // A normal migration run always leaves a contiguous prefix. Missing
        // historical receipts cannot grant permission to rerun old SQL.
        for (var index = 0; index < observed.Count; index++)
            if (!observed.Contains(SqliteSchema.Migrations[index].Id)) throw UnsupportedMigrationHistory();
        if (observed.Count == 0 && await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM sqlite_master
                    WHERE name != 'schema_migrations' AND substr(name, 1, 7) != 'sqlite_');
                """, cancellationToken) != 0)
            throw UnsupportedMigrationHistory();
    }

    private static LocalStoreFailureException UnsupportedMigrationHistory(
        Exception? reason = null,
        bool isDowngrade = false) => new(
        LocalStoreFailureKind.Unavailable,
        "Tapal cannot open this local mailbox because its migration history is newer or needs review.",
        "Open it with a compatible Tapal version or restore a known-good backup. The local mailbox was not rebuilt.",
        reason ?? new InvalidOperationException("The local mailbox has an unsupported migration history."))
    {
        IsDowngradeRequired = isDowngrade,
    };

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        params (string Name, object? Value)[] parameters)
    {
        var command = CreateCommand(connection, sql, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            foreach (var parameter in parameters)
            {
                AddParameter(command, parameter.Name, parameter.Value);
            }

            try
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                RecordCompletionSqlBodyFailure(connection, exception);
                throw translated;
            }
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static QueuedMailOperation ReadQueuedOperation(
        SqliteDataReader reader, bool allowOmittedReviewPayload = false)
    {
        // Current119 integer discriminator is admitted BEFORE payload materialization.
        if(reader.GetFieldType(27)!=typeof(long) || reader.GetInt64(27) is not (0 or 4))
            throw new InvalidDataException("The queued origin format is invalid.");
        var rulesOriginFormat=checked((int)reader.GetInt64(27));
        var kind = Enum.Parse<MessageOperationKind>(reader.GetString(1));
        var subscriptionOrigin=ReadSubscriptionActionQueueOrigin(reader,kind);
        // The review projection uses NULL only to avoid materializing an
        // oversized outbound payload. Its identity remains usable for remote
        // reconciliation; the empty in-memory value must never enter replay.
        string payload;
        if (reader.IsDBNull(5))
        {
            if (!allowOmittedReviewPayload || reader.GetInt32(11) != 1 ||
                kind is not (MessageOperationKind.Send or MessageOperationKind.SaveDraft))
                throw new InvalidOperationException("The original queued payload exceeds the replay limit and cannot be read here.");
            payload = string.Empty;
        }
        else
        {
            payload = reader.GetString(5);
        }

        var accountId = reader.GetString(2);
        return new(
            Id: reader.GetString(0),
            Kind: kind,
            AccountId: accountId,
            MessageId: reader.IsDBNull(3) ? null : reader.GetString(3),
            CreatedAt: ParseInstant(reader.GetString(4)),
            SerializedPayload: payload,
            AttemptCount: reader.GetInt32(6),
            LastAttemptAt: reader.IsDBNull(7) ? null : ParseInstant(reader.GetString(7)),
            LastError: reader.IsDBNull(8) ? null : reader.GetString(8),
            AvailableAt: reader.IsDBNull(9) ? null : ParseInstant(reader.GetString(9)),
            ReplayLeaseExpiresAt: reader.IsDBNull(10) ? null : ParseInstant(reader.GetString(10)),
            RequiresReview: reader.GetInt32(11) == 1,
            HasConflict: reader.GetInt32(12) == 1,
            IsPaused: reader.GetInt32(13) == 1,
            IsAwaitingUndoWindow: reader.GetInt32(14) == 1,
            UndoPresentationGeneration: reader.IsDBNull(15) ? null : reader.GetString(15),
            QueueStatus: reader.GetString(16))
        {
            CreationIdentity = ReadQueueCreationIdentity(reader, accountId),
            UndoWindowSeconds = reader.IsDBNull(26) ? null : reader.GetInt32(26),
            RulesOriginFormat = rulesOriginFormat,
            SubscriptionCurrentActions = subscriptionOrigin
        };
    }

    private static async Task QuarantineOversizedPendingOutboundOperationsAsync(
        SqliteConnection connection, string accountId, DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        // An oversized head row is held before the limited claim runs, so it
        // cannot consume every claim slot or reach managed GetString. The update
        // is confined to this account's unleased, eligible pending rows. It
        // keeps the original payload and previous attempt evidence intact.
        await ExecuteNonQueryAsync(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'review_required',
                last_error = COALESCE(last_error, $reason),
                available_at_utc = NULL
            WHERE account_id = $accountId
              AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
              AND (operation_queue.message_id IS NULL OR EXISTS (
                  SELECT 1 FROM messages AS queue_owner
                  WHERE queue_owner.id = operation_queue.message_id COLLATE BINARY
                    AND queue_owner.account_id = operation_queue.account_id COLLATE BINARY
                    AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
              AND status = 'pending'
              AND ({OrdinaryQueueCreationWitnessSql})
              AND kind IN ('Send', 'SaveDraft')
              AND lease_owner IS NULL
              AND lease_expires_at_utc IS NULL
              AND (available_at_utc IS NULL OR available_at_utc <= $detectedAt)
              AND CASE
                    WHEN length(payload) > $maximumPayloadBytes THEN 1
                    WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN 1
                    ELSE 0 END = 1;
            """,
            cancellationToken,
            parameters:
            [
                ("$accountId", accountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes),
                ("$reason", OversizedQueuedOutboundPayloadMessage)
            ]);
    }

    private static async Task QuarantineExpiredUncertainOperationsAsync(
        SqliteConnection connection,
        string? accountId,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        await QuarantineUnadmittedProcessingOperationsAsync(
            connection, accountId, detectedAt, cancellationToken);
        await QuarantineMalformedProcessingLeaseAsync(
            connection, accountId, cancellationToken);
        await QuarantineExpiredUnmatchedProcessingLeaseAsync(
            connection, accountId, detectedAt, cancellationToken);
        // The lease owner records the provider that claimed this attempt.
        // Account provider_kind may have changed since that claim.
        await ExecuteNonQueryAsync(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $detectedAt),
                last_error = CASE
                    WHEN EXISTS (SELECT 1 FROM provider_message_locations AS location
                        WHERE location.pending_operation_id = operation_queue.id) THEN $moveReason
                    WHEN kind IN ('ApplyLabel', 'RemoveLabel')
                      AND typeof(lease_owner) = 'text'
                      AND substr(lease_owner, 1, length('graph:' || account_id || ':')) =
                          'graph:' || account_id || ':' THEN $graphCategoryReason
                    WHEN kind IN ('Move', 'Restore', 'Archive', 'Delete',
                                  'MarkRead', 'MarkUnread', 'Flag', 'Unflag')
                      AND typeof(lease_owner) = 'text'
                      AND substr(lease_owner, 1, length('graph:' || account_id || ':')) =
                          'graph:' || account_id || ':' THEN $graphMessageReason
                    ELSE $reason END,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND ({OrdinaryQueueCreationWitnessSql})
              AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
              AND (operation_queue.message_id IS NULL OR EXISTS (
                  SELECT 1 FROM messages AS queue_owner
                  WHERE queue_owner.id = operation_queue.message_id COLLATE BINARY
                    AND queue_owner.account_id = operation_queue.account_id COLLATE BINARY
                    AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
              AND (kind IN ('Send', 'SaveDraft') OR EXISTS (
                  SELECT 1 FROM provider_message_locations AS location
                  WHERE location.pending_operation_id = operation_queue.id) OR
                  (kind IN ('Move', 'Restore', 'Archive', 'Delete',
                            'MarkRead', 'MarkUnread', 'Flag', 'Unflag',
                            'ApplyLabel', 'RemoveLabel')
                    AND typeof(lease_owner) = 'text'
                    AND substr(lease_owner, 1, length('graph:' || account_id || ':')) =
                        'graph:' || account_id || ':'))
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc <= $detectedAt
              AND ($accountId IS NULL OR account_id = $accountId);
            """,
            cancellationToken,
            parameters:
            [
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$reason", UncertainProviderOutcomeMessage),
                ("$moveReason", "Tapal stopped before it could confirm this message's new provider location. Review the move before further provider actions."),
                ("$graphCategoryReason", ExpiredGraphCategoryOperationMessage),
                ("$graphMessageReason", ExpiredGraphMessageOperationMessage),
                ("$accountId", accountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)
            ]);
    }

    private static async Task RecoverExpiredIdempotentOperationsAsync(
        SqliteConnection connection,
        string? accountId,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            $"""
            UPDATE operation_queue
            SET status = 'pending',
                attempt_count = attempt_count + 1,
                last_attempt_at_utc = $detectedAt,
                last_error = $reason,
                available_at_utc = $detectedAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND ({OrdinaryQueueCreationWitnessSql})
              AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
              AND (operation_queue.message_id IS NULL OR EXISTS (
                  SELECT 1 FROM messages AS queue_owner
                  WHERE queue_owner.id = operation_queue.message_id COLLATE BINARY
                    AND queue_owner.account_id = operation_queue.account_id COLLATE BINARY
                    AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
              AND kind NOT IN ('Send', 'SaveDraft')
              AND NOT (kind IN ('Move', 'Restore', 'Archive', 'Delete',
                               'MarkRead', 'MarkUnread', 'Flag', 'Unflag',
                               'ApplyLabel', 'RemoveLabel')
                AND typeof(lease_owner) = 'text'
                AND substr(lease_owner, 1, length('graph:' || account_id || ':')) =
                    'graph:' || account_id || ':')
              AND NOT EXISTS (SELECT 1 FROM provider_message_locations AS location
                              WHERE location.pending_operation_id = operation_queue.id)
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc <= $detectedAt
              AND ($accountId IS NULL OR account_id = $accountId);
            """,
            cancellationToken,
            parameters:
            [
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$reason", InterruptedIdempotentOperationMessage),
                ("$accountId", accountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)
            ]);
    }

    private static TimeSpan ResolveRetryDelay(int attemptCount, string error)
    {
        if (TryReadProviderRetryAfter(error, out var providerDelay))
        {
            return providerDelay;
        }

        return attemptCount switch
        {
            <= 1 => TimeSpan.FromMinutes(1),
            2 => TimeSpan.FromMinutes(5),
            3 => TimeSpan.FromMinutes(15),
            4 => TimeSpan.FromMinutes(30),
            _ => TimeSpan.FromHours(1)
        };
    }

    private static bool TryReadProviderRetryAfter(string error, out TimeSpan delay)
    {
        const string marker = "Retry after ";
        var markerIndex = error.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        var start = markerIndex + marker.Length;
        var end = start;
        while (end < error.Length && (char.IsDigit(error[end]) || error[end] == '.'))
        {
            end++;
        }

        if (end == start ||
            !double.TryParse(error[start..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            seconds <= 0)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        delay = TimeSpan.FromSeconds(Math.Min(seconds, 3600));
        return true;
    }

    private static async Task<T> ScalarAsync<T>(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        params (string Name, object? Value)[] parameters)
    {
        var command = CreateCommand(connection, sql, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            foreach (var parameter in parameters)
            {
                AddParameter(command, parameter.Name, parameter.Value);
            }

            try
            {
                var result = await command.ExecuteScalarAsync(cancellationToken);
                return (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
            }
            catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                RecordCompletionSqlBodyFailure(connection, exception);
                throw translated;
            }
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static async Task<string?> TryReadScalarStringAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        try
        {
            var command = CreateCommand(connection, sql);
            await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
            try
            {
                var result = await command.ExecuteScalarAsync(cancellationToken);
                return result?.ToString();
            }
            catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
        }
        catch (SqliteException exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            RecordCompletionSqlBodyFailure(connection, exception);
            throw translated;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, string sql,
        SqliteTransaction? transaction = null)
    {
        var command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
        var diagnostic = CompletionSqlDiagnostics(connection);
        try
        {
            command.CommandText = sql;
            command.Transaction = transaction;
            return command;
        }
        catch (Exception error)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
            diagnostic?.RecordBodyFailure(error);
            if (diagnostic is not null || RetainActualProfileSqlResource(command) is not null)
            try { RetireProfileSqlResourceSynchronously(command); }
            catch (Exception cleanup) { diagnostic?.RecordRetirementFailure(cleanup); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
    }

    private static SqliteParameter AddParameter(
        SqliteCommand command,
        string name,
        object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    private static MessageParameters CreateMessageParameters(SqliteCommand command) =>
        new(
            Id: AddParameter(command, "$id", string.Empty),
            AccountId: AddParameter(command, "$accountId", string.Empty),
            FolderId: AddParameter(command, "$folderId", string.Empty),
            ThreadId: AddParameter(command, "$threadId", DBNull.Value),
            FromAddress: AddParameter(command, "$fromAddress", string.Empty),
            ToJson: AddParameter(command, "$toJson", "[]"),
            CcJson: AddParameter(command, "$ccJson", "[]"),
            Subject: AddParameter(command, "$subject", string.Empty),
            BodyPreview: AddParameter(command, "$bodyPreview", string.Empty),
            DateUtc: AddParameter(command, "$dateUtc", string.Empty),
            HasKnownDate: AddParameter(command, "$hasKnownDate", 1),
            IsRead: AddParameter(command, "$isRead", 0),
            IsFlagged: AddParameter(command, "$isFlagged", 0),
            HasAttachments: AddParameter(command, "$hasAttachments", 0),
            ProviderMessageId: AddParameter(command, "$providerMessageId", DBNull.Value));

    private static void BindMessageParameters(
        MessageParameters parameters,
        MailMessageSummary message)
    {
        parameters.Id.Value = message.Id;
        parameters.AccountId.Value = message.AccountId;
        parameters.FolderId.Value = message.FolderId;
        parameters.ThreadId.Value = message.ThreadId ?? (object)DBNull.Value;
        parameters.FromAddress.Value = message.From;
        parameters.ToJson.Value = DataJsonSerializer.SerializeStrings(message.To);
        parameters.CcJson.Value = DataJsonSerializer.SerializeStrings(message.Cc);
        parameters.Subject.Value = message.Subject;
        parameters.BodyPreview.Value = message.BodyPreview;
        parameters.DateUtc.Value = FormatInstant(message.Date);
        parameters.HasKnownDate.Value = message.HasKnownDate ? 1 : 0;
        parameters.IsRead.Value = message.IsRead ? 1 : 0;
        parameters.IsFlagged.Value = message.IsFlagged ? 1 : 0;
        parameters.HasAttachments.Value = message.HasAttachments ? 1 : 0;
        parameters.ProviderMessageId.Value = message.ProviderMessageId ?? (object)DBNull.Value;
    }

    private static FtsParameters CreateFtsParameters(SqliteCommand command) =>
        new(
            MessageId: AddParameter(command, "$messageId", string.Empty),
            Subject: AddParameter(command, "$subject", string.Empty),
            Sender: AddParameter(command, "$sender", string.Empty),
            Recipients: AddParameter(command, "$recipients", string.Empty),
            BodyPreview: AddParameter(command, "$bodyPreview", string.Empty),
            AttachmentNames: AddParameter(command, "$attachmentNames", string.Empty));

    private static void BindFtsParameters(
        FtsParameters parameters,
        MailMessageSummary message,
        IReadOnlyList<string> attachmentNames)
    {
        parameters.MessageId.Value = message.Id;
        parameters.Subject.Value = message.Subject;
        parameters.Sender.Value = message.From;
        parameters.Recipients.Value = string.Join(' ', message.To.Concat(message.Cc));
        parameters.BodyPreview.Value = message.BodyPreview;
        parameters.AttachmentNames.Value = string.Join(' ', attachmentNames);
    }

    private static IReadOnlyList<string> DeserializeStringList(string json) =>
        DataJsonSerializer.DeserializeStrings(json) ?? [];

    private static string? SerializeReminderOffsets(CalendarEvent calendarEvent)
    {
        var offsets = CalendarReminderPolicy.Normalize(calendarEvent.ReminderOffsetsMinutesBefore, calendarEvent.ReminderMinutesBefore);
        return offsets.Count == 0
            ? null
            : DataJsonSerializer.SerializeIntegers(offsets);
    }

    private static IReadOnlyList<int> DeserializeReminderOffsets(string? json, int? fallback)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                return CalendarReminderPolicy.Normalize(DataJsonSerializer.DeserializeIntegers(json), fallback);
            }
            catch (JsonException)
            {
            }
        }

        return CalendarReminderPolicy.Normalize(null, fallback);
    }

    private static string LikePattern(string value) =>
        $"%{EscapeLikeLiteral(value.Trim())}%";

    private static string LikePrefix(string value) =>
        $"{EscapeLikeLiteral(value.Trim())}%";

    private static string EscapeLikeLiteral(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string FormatInstant(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseInstant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string EscapePragmaString(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record SqlParameter(string Name, object? Value);

    private sealed record MessageParameters(
        SqliteParameter Id,
        SqliteParameter AccountId,
        SqliteParameter FolderId,
        SqliteParameter ThreadId,
        SqliteParameter FromAddress,
        SqliteParameter ToJson,
        SqliteParameter CcJson,
        SqliteParameter Subject,
        SqliteParameter BodyPreview,
        SqliteParameter DateUtc,
        SqliteParameter HasKnownDate,
        SqliteParameter IsRead,
        SqliteParameter IsFlagged,
        SqliteParameter HasAttachments,
        SqliteParameter ProviderMessageId);

    private sealed record FtsParameters(
        SqliteParameter MessageId,
        SqliteParameter Subject,
        SqliteParameter Sender,
        SqliteParameter Recipients,
        SqliteParameter BodyPreview,
        SqliteParameter AttachmentNames);
}
