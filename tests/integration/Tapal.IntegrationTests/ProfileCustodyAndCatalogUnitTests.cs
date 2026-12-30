using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

/// <summary>
/// Internal and public-contract integration tests for RuleDesktopProfileCatalog, RuleFreshProfileCreator,
/// RuleFreshProfileEnrollmentSession, document buffer/text custody, SourceInspection, and Source9 SQL lower custody.
/// </summary>
[Collection("TapalIntegrationHeavySequential")]
public sealed class ProfileCustodyAndCatalogUnitTests
{
    [Fact]
    public async Task CatalogEnumeratorBodyBoundary_lists_sorted_recorded_profile_ids_ignores_decoys_and_releases_directory_handles()
    {
        var root = CreatePrivateTempDirectory("tapal-int-catalog-enum-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var dataDir = Path.Combine(root, "data");
            CreatePrivateSubdirectory(dataDir);
            var secretsDir = Path.Combine(root, "secrets");
            CreatePrivateSubdirectory(secretsDir);
            var secrets = new FileDevelopmentSecretStore(secretsDir);

            var storeA = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            var storeB = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();

            var first = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                dataDir,
                secrets,
                issuer => new TestNativeBacking(storeA, issuer),
                ct);
            var second = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                dataDir,
                secrets,
                issuer => new TestNativeBacking(storeB, issuer),
                ct);

            var profilesCollectionDir = Path.Combine(dataDir, "profiles-v1");
            await File.WriteAllTextAsync(Path.Combine(profilesCollectionDir, "not-a-profile.txt"), "decoy", ct);
            await File.WriteAllTextAsync(Path.Combine(profilesCollectionDir, "stray.creation.v1.bak"), "decoy", ct);
            Directory.CreateDirectory(Path.Combine(profilesCollectionDir, "stray-directory"));

            var recorded = await RuleDesktopProfileCatalog.ListRecordedProfileIdsAsync(dataDir, ct);
            var expectedSorted = new[] { first.Binding.ProfileFingerprint, second.Binding.ProfileFingerprint }
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(expectedSorted, recorded);

            var selectedFirst = await RuleDesktopProfileCatalog.SelectExistingOnConfiguredPlatformAsync(
                dataDir, first.Binding.ProfileFingerprint, ct);
            var selectedSecond = await RuleDesktopProfileCatalog.SelectExistingOnConfiguredPlatformAsync(
                dataDir, second.Binding.ProfileFingerprint, ct);
            Assert.Equal(first.Binding, selectedFirst.Binding);
            Assert.Equal(second.Binding, selectedSecond.Binding);

            SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
            Assert.False(Directory.Exists(dataDir));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task CatalogEnrollmentNativeLowerCustody_creator_enrolls_one_shot_and_faulted_native_release_still_retires_outer_creator()
    {
        var root = CreatePrivateTempDirectory("tapal-int-enrollment-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var okRoot = Path.Combine(root, "ok");
            CreatePrivateSubdirectory(okRoot);
            var okProfilesRoot = Path.Combine(okRoot, "profiles-v1");
            CreatePrivateSubdirectory(okProfilesRoot);
            var okSecretsDir = Path.Combine(okRoot, "secrets");
            CreatePrivateSubdirectory(okSecretsDir);
            var okSecrets = new FileDevelopmentSecretStore(okSecretsDir);
            const string installationId = "11111111111111111111111111111111";

            var store = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            var events = new List<string>();

            await using (var creator = new RuleFreshProfileCreator(okProfilesRoot, installationId, okSecrets))
            {
                await using var creation = await creator.CreateDistinctAsync(ct);
                Assert.True(creator.OwnsReceipt(creation));
                Assert.True(creation.IsCurrentlyOwned);

                var journal = await creation.ObserveJournalAsync(ct);
                Assert.True(journal.AccountsEmpty);
                Assert.Equal(0, journal.CompleteOriginalCount);
                Assert.Equal(0, journal.JournalHead);
                Assert.Equal(creation.Binding.DatabaseEpoch, journal.DatabaseEpoch);

                var session = new RuleFreshProfileEnrollmentSession(
                    creator,
                    new TestNativeBacking(store, creator, events));
                var enrolled = await session.EnrollAsync(creation, ct);

                Assert.Equal(RuleFreshProfileEnrollmentDisposition.ReadyWrittenAndReadBack, enrolled.Disposition);
                Assert.Null(enrolled.HeldReason);
                Assert.True(enrolled.ReadyWriteAndReadbackKnown);
                Assert.False(string.IsNullOrWhiteSpace(enrolled.AuthorityGeneration));
                Assert.False(string.IsNullOrWhiteSpace(enrolled.WholeMarkerSha256));
                enrolled.RequireCompletedRoutingFacts();
                Assert.False(creation.IsCurrentlyOwned);

                var addKeyIndex = events.IndexOf("Add:MarkerKey");
                var addAnchorIndex = events.IndexOf("Add:Anchor");
                var releaseEndIndex = events.LastIndexOf("ReleaseExclusion:End");
                Assert.True(addKeyIndex >= 0);
                Assert.True(addAnchorIndex > addKeyIndex);
                Assert.True(releaseEndIndex > addAnchorIndex);

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    creation.RunEnrollmentOnceAsync(() => Task.FromResult(1), ct));
                var retryException = await Record.ExceptionAsync(() =>
                    new RuleFreshProfileEnrollmentSession(creator, new TestNativeBacking(store, creator))
                        .EnrollAsync(creation, ct));
                Assert.NotNull(retryException);
            }

            // Fault during native exclusion release (close B): enrollment must preserve held failure
            // and never leave SQL/creator lifecycle unretired.
            var failRoot = Path.Combine(root, "fail-release");
            CreatePrivateSubdirectory(failRoot);
            var failProfilesRoot = Path.Combine(failRoot, "profiles-v1");
            CreatePrivateSubdirectory(failProfilesRoot);
            var failSecretsDir = Path.Combine(failRoot, "secrets");
            CreatePrivateSubdirectory(failSecretsDir);
            var failSecrets = new FileDevelopmentSecretStore(failSecretsDir);

            await using var failingCreator = new RuleFreshProfileCreator(failProfilesRoot, installationId, failSecrets);
            await using var failingCreation = await failingCreator.CreateDistinctAsync(ct);
            var failingBacking = new TestNativeBacking(
                new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>(),
                failingCreator,
                onReleaseAsync: _ => throw new IOException("Simulated lower native exclusion close failure."));
            var failingSession = new RuleFreshProfileEnrollmentSession(failingCreator, failingBacking);

            RuleFreshProfileEnrollmentResult? failingResult = null;
            var caught = await Record.ExceptionAsync(async () =>
                failingResult = await failingSession.EnrollAsync(failingCreation, ct));

            Assert.True(caught is not null || failingResult?.Disposition == RuleFreshProfileEnrollmentDisposition.Held);
            Assert.False(failingCreation.IsCurrentlyOwned);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task DocumentCommonReadAndSelectedTextBufferCustody_exercises_encrypted_reads_legacy_backup_and_utf8_no_bom_writes()
    {
        var root = CreatePrivateTempDirectory("tapal-int-doc-buffers-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var appRoot = Path.Combine(root, "app");
            var profileRoot = Path.Combine(appRoot, "profiles-v1", "default");
            CreatePrivateSubdirectory(appRoot);
            CreatePrivateSubdirectory(Path.Combine(appRoot, "profiles-v1"));
            CreatePrivateSubdirectory(profileRoot);

            var platform = new LocalDevelopmentPlatformServices(profileRoot);
            var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, ct);
            var bindings = ProfileDocumentMutationOwnership.CreateBindings(domain);

            try
            {
                Directory.CreateDirectory(platform.Paths.ConfigDirectory);
                Directory.CreateDirectory(platform.Paths.DataDirectory);

                var appearance = new AppearancePreferenceService(platform);
                var appearanceParticipant = domain.BindParticipant(appearance, ProfileMutationFamily.PrivateDocument);
                bindings.BindOwner(appearance, appearanceParticipant);

                await appearance.SaveAsync(
                    AppearancePreferenceService.DarkThemeMode,
                    AppearancePreferenceService.CompactDensity,
                    reducedMotionOverride: true,
                    highContrastEnabled: false,
                    ct);
                var loadedAppearance = await appearance.LoadWithStatusAsync(ct);
                Assert.Equal(AppearancePreferenceReadState.Current, loadedAppearance.State);
                Assert.Equal(AppearancePreferenceService.DarkThemeMode, loadedAppearance.Preferences.ThemeMode);
                Assert.Equal(AppearancePreferenceService.CompactDensity, loadedAppearance.Preferences.Density);

                var appearancePath = Path.Combine(platform.Paths.ConfigDirectory, "appearance-preferences.json");
                await File.WriteAllTextAsync(appearancePath, "{broken-json", ct);
                var malformedAppearance = await appearance.LoadWithStatusAsync(ct);
                Assert.Equal(AppearancePreferenceReadState.PreservedMalformed, malformedAppearance.State);

                // Seed plaintext v1 cleaning document to trigger ProfileDocumentPhysicalFile.ReadAllBytesAsync + buffer scope backup path.
                var cleaningPath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-preferences.json");
                var legacyV1Json = """
                    {
                      "schemaVersion": 1,
                      "preferences": [
                        {
                          "groupId": "grp-legacy",
                          "groupTitle": "Newsletters",
                          "kind": "Keep",
                          "actionKey": null,
                          "actionLabel": null,
                          "updatedAtUtc": "2026-01-01T00:00:00Z",
                          "note": "legacy-v1-note",
                          "accountId": "acct-legacy"
                        }
                      ]
                    }
                    """;
                await File.WriteAllTextAsync(cleaningPath, legacyV1Json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);

                var cleaning = new CleaningPreferenceService(platform);
                var cleaningParticipant = domain.BindParticipant(cleaning, ProfileMutationFamily.PrivateDocument);
                bindings.BindOwner(cleaning, cleaningParticipant);

                await cleaning.SaveAsync(
                    "acct-1",
                    "grp-2",
                    "Promotions",
                    CleaningGroupPreferenceKind.NeverSuggest,
                    actionKey: null,
                    actionLabel: null,
                    note: "v2-choice",
                    ct);

                var legacyBackupPath = cleaningPath + ".v1.encrypted-backup";
                Assert.True(File.Exists(legacyBackupPath));
                var encryptedBackupText = await File.ReadAllTextAsync(legacyBackupPath, ct);
                Assert.Contains("AES-256-GCM", encryptedBackupText, StringComparison.Ordinal);
                Assert.DoesNotContain("legacy-v1-note", encryptedBackupText, StringComparison.Ordinal);

                // LocalTaskStore.SaveAsync exercises ProfileDocumentPhysicalFile.WriteAllTextAsync (selected UTF-8 no-BOM write).
                var taskStore = new LocalTaskStore(platform);
                var taskParticipant = domain.BindParticipant(taskStore, ProfileMutationFamily.PrivateDocument);
                bindings.BindOwner(taskStore, taskParticipant);

                var savedTask = await taskStore.SaveAsync(
                    new LocalTaskDraft(null, "Custody UTF-8 Task", "Body without BOM", LocalTaskStatus.Open),
                    ct);
                var taskDocPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
                var rawTaskBytes = await File.ReadAllBytesAsync(taskDocPath, ct);
                Assert.False(
                    rawTaskBytes.Length >= 3 &&
                    rawTaskBytes[0] == 0xEF &&
                    rawTaskBytes[1] == 0xBB &&
                    rawTaskBytes[2] == 0xBF);
                Assert.DoesNotContain("Custody UTF-8 Task", Encoding.UTF8.GetString(rawTaskBytes), StringComparison.Ordinal);

                var searched = await taskStore.SearchAsync(new LocalTaskQuery(), new PageRequest(0, 10), ct);
                Assert.Contains(searched.Items, item => item.Id == savedTask.Id && item.Title == "Custody UTF-8 Task");
            }
            finally
            {
                await bindings.CloseProfileDocumentBindingsAsync();
                await domain.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Source9NullLowerLifecycleAndNativeSqlLowerCustody_verifies_null_and_domain_sql_reads_and_key_or_native_failures()
    {
        var root = CreatePrivateTempDirectory("tapal-int-source9-sql-");
        SqliteLocalMailStore? mailStore = null;
        var sourceLifetimeClosed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            var dataDir = Path.Combine(root, "data");
            CreatePrivateSubdirectory(dataDir);
            var secretsDir = Path.Combine(root, "secrets");
            CreatePrivateSubdirectory(secretsDir);
            var secrets = new FileDevelopmentSecretStore(secretsDir);

            var nativeStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            var events = new List<string>();
            Func<RuleContinuityNativeItem, byte[]?>? readInterceptor = null;

            var enrolled = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                dataDir,
                secrets,
                issuer => new TestNativeBacking(nativeStore, issuer, events, () => readInterceptor),
                ct);

            var reopened = await RuleDesktopProfileCatalog.SelectExistingOnConfiguredPlatformAsync(
                dataDir,
                enrolled.Binding.ProfileFingerprint,
                ct);

            var coordinator = new RuleOriginalContinuityStoreCoordinator(
                reopened.Binding,
                new TestNativeBacking(nativeStore, events: events, interceptorAccessor: () => readInterceptor),
                reopened.PrivateRulesRoot);
            mailStore = new SqliteLocalMailStore(reopened.Options, secrets);
            mailStore.BindRuleOriginalContinuityIssuer(coordinator);
            mailStore.BindRuleOriginalSourceInspector(coordinator);
            await mailStore.InitializeAsync(ct);

            // L3300: StartSourceSnapshot is the null-intent path (no ProfileMutationReadLease).
            events.Clear();
            await using (var nullOp = mailStore.StartSourceSnapshot(ct))
            {
                await using var nullResult = await nullOp.TakeResultAsync(ct);
                Assert.True(mailStore.OwnsSourceSnapshotResult(nullResult));
                Assert.Null(nullResult.FirstFailure);

                await nullResult.RunRetainedExportUseAsync(async obs =>
                {
                    Assert.Equal(reopened.Binding, obs.ExpectedBinding);
                    Assert.Equal(RuleOriginalSourceSnapshotFault.None, obs.FirstFault);
                    Assert.NotNull(obs.Continuity);
                    Assert.True(obs.PhysicalRetirementAttempted);
                    Assert.False(obs.PhysicalRetirementFailed);
                    Assert.True(obs.SqlCanonicalBytes.Length > 0);
                    Assert.Contains("ReleaseExclusion:End", events);

                    await Assert.ThrowsAsync<InvalidOperationException>(() => nullResult.DisposeAsync().AsTask());
                    return true;
                }, ct);
            }

            // L3295: StartProfileLogicalSqlRead binds native-to-SQL custody with ProfileMutationDomain.
            var domain = await ProfileMutationDomain.CreateAsync(dataDir, reopened.ProfileDirectory, ct);
            var logicalCoordinator = new RuleOriginalContinuityStoreCoordinator(
                reopened.Binding,
                new TestNativeBacking(nativeStore, events: events, interceptorAccessor: () => readInterceptor),
                reopened.PrivateRulesRoot);
            var logicalStore = new SqliteLocalMailStore(reopened.Options, secrets);
            try
            {
                logicalStore.BindRuleOriginalContinuityIssuer(logicalCoordinator);
                logicalStore.BindRuleOriginalSourceInspector(logicalCoordinator);
                logicalStore.BindProfileMutationDomain(domain);
                await logicalStore.InitializeAsync(ct);
                var observedTables = new List<string>();

                await using (var pause = await domain.PauseWritersAsync(ct))
                await using (var readLease = logicalStore.RetainProfileCaptureRead(domain, pause))
                await using (var logicalOp = logicalStore.StartProfileLogicalSqlRead(
                    readLease,
                    (table, _) =>
                    {
                        observedTables.Add(table.Name);
                        return Task.CompletedTask;
                    },
                    ct))
                {
                    await using var logicalResult = await logicalOp.TakeResultAsync(ct);
                    Assert.True(logicalStore.OwnsSourceSnapshotResult(logicalResult));
                    Assert.Null(logicalResult.FirstFailure);

                    var section = logicalStore.GetObservedProfileSqlSection(logicalResult);
                    Assert.Equal(ProfileLogicalSqlReadState.Complete, section.ReadState);
                    Assert.Null(section.Fault);
                    Assert.Equal(reopened.Binding.DatabaseEpoch, section.ObservedDatabaseEpoch);
                    Assert.NotEmpty(section.Tables);
                }
            }
            finally
            {
                await logicalStore.CloseSourceStoreLifetimeAsync();
                await domain.CloseProfileMutationDomainAsync();
            }

            // L3295 failure path A: SqlKeyUnavailable after initialization must record fault cleanly without leaking handles.
            var keyBytes = Encoding.UTF8.GetBytes(reopened.Options.EncryptionKeyName);
            var hexKeyFile = Path.Combine(secretsDir, $"{Convert.ToHexString(keyBytes)}.secret");
            var hashedKeyFile = Path.Combine(secretsDir, $"sha256-{Convert.ToHexString(SHA256.HashData(keyBytes))}.secret");
            var sqlKeyFile = File.Exists(hexKeyFile) ? hexKeyFile : hashedKeyFile;
            Assert.True(File.Exists(sqlKeyFile));
            var savedKeyBytes = await File.ReadAllBytesAsync(sqlKeyFile, ct);
            File.Delete(sqlKeyFile);

            RuleOriginalSourceSnapshotObservation? missingKeyObs = null;
            var keyEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            {
                await using var missingKeyOp = mailStore.StartSourceSnapshot(ct);
                await using var missingKeyResult = await missingKeyOp.TakeResultAsync(ct);
                await missingKeyResult.RunRetainedExportUseAsync(obs =>
                {
                    missingKeyObs = obs;
                    return Task.FromResult(true);
                }, ct);
            });
            Assert.Contains("SQL key is unavailable", keyEx.Message, StringComparison.Ordinal);
            Assert.NotNull(missingKeyObs);
            Assert.Equal(RuleOriginalSourceSnapshotFault.SqlKeyUnavailable, missingKeyObs!.FirstFault);

            // Restore key file and test native read failure (L3295 source-inspection fault path).
            await File.WriteAllBytesAsync(sqlKeyFile, savedKeyBytes, ct);
            readInterceptor = _ => throw new IOException("Simulated native inspection read failure.");

            RuleOriginalSourceSnapshotResult? failingNativeResultRef = null;
            var nativeEx = await Assert.ThrowsAsync<IOException>(async () =>
            {
                await using var failingNativeOp = mailStore.StartSourceSnapshot(ct);
                await using var failingNativeResult = await failingNativeOp.TakeResultAsync(ct);
                failingNativeResultRef = failingNativeResult;
                Assert.IsType<IOException>(failingNativeResult.FirstFailure);
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                    failingNativeResult.RunRetainedExportUseAsync(_ => Task.FromResult(true), ct));
            });
            Assert.Equal("Simulated native inspection read failure.", nativeEx.Message);
            Assert.Same(nativeEx, failingNativeResultRef?.FirstFailure);

            await Assert.ThrowsAsync<IOException>(() => mailStore.CloseSourceSnapshotReadsAsync());
            Assert.ThrowsAny<Exception>(() => mailStore.StartSourceSnapshot(ct));
            await Assert.ThrowsAsync<IOException>(() => mailStore.CloseSourceStoreLifetimeAsync());
            sourceLifetimeClosed = true;
        }
        finally
        {
            if (mailStore is not null && !sourceLifetimeClosed)
            {
                try { await mailStore.CloseSourceStoreLifetimeAsync(); } catch { }
            }
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task CatalogEnumeratorBodyBoundary_enforces_64_profile_limit_malformed_filenames_and_symlink_root_with_clean_handle_release()
    {
        var root = CreatePrivateTempDirectory("tapal-int-catalog-enum-bounds-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var dataDir = Path.Combine(root, "data");
            var secretsDir = Path.Combine(root, "secrets");
            CreatePrivateSubdirectory(dataDir);
            CreatePrivateSubdirectory(secretsDir);
            var secrets = new FileDevelopmentSecretStore(secretsDir);
            var store = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();

            var enrolled = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                dataDir,
                secrets,
                issuer => new TestNativeBacking(store, issuer),
                ct);
            var profilesCollectionDir = Path.Combine(dataDir, "profiles-v1");

            // Seed additional valid 64-hex .selected.v1 files out of ordinal order up to exact 64 cap.
            for (var index = 63; index >= 1; index--)
            {
                var syntheticId = $"{index:x2}".PadRight(64, 'a');
                if (string.Equals(syntheticId, enrolled.Binding.ProfileFingerprint, StringComparison.Ordinal))
                    syntheticId = $"{index:x2}".PadRight(64, 'b');
                var markerFile = Path.Combine(profilesCollectionDir, $"{syntheticId}.selected.v1");
                if (!File.Exists(markerFile))
                {
                    await File.WriteAllTextAsync(markerFile, "synthetic", ct);
                    if (OperatingSystem.IsMacOS())
                        File.SetUnixFileMode(markerFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }

            var exact64 = await RuleDesktopProfileCatalog.ListRecordedProfileIdsAsync(dataDir, ct);
            Assert.True(exact64.Count <= 64);
            Assert.Equal(exact64.OrderBy(static id => id, StringComparer.Ordinal), exact64);

            // Adding a 65th valid entry exceeds the 64-profile boundary and refuses while closing enumerator cleanly.
            for (var extra = 1; File.Exists(Path.Combine(profilesCollectionDir, $"{extra:x2}".PadRight(64, 'c') + ".selected.v1")) || exact64.Count + extra <= 65; extra++)
            {
                var extraPath = Path.Combine(profilesCollectionDir, $"{extra:x2}".PadRight(64, 'c') + ".selected.v1");
                await File.WriteAllTextAsync(extraPath, "overflow", ct);
                if (OperatingSystem.IsMacOS())
                    File.SetUnixFileMode(extraPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                if (Directory.GetFiles(profilesCollectionDir, "*.selected.v1").Length > 64)
                    break;
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RuleDesktopProfileCatalog.ListRecordedProfileIdsAsync(dataDir, ct));

            // Confirm no leaked directory enumerator blocks deletion of the collection folder.
            Directory.Delete(profilesCollectionDir, recursive: true);
            CreatePrivateSubdirectory(profilesCollectionDir);

            // Malformed .selected.v1 leaf refuses cleanly.
            var malformedLeaf = Path.Combine(profilesCollectionDir, "not-valid-hex.selected.v1");
            await File.WriteAllTextAsync(malformedLeaf, "bad", ct);
            if (OperatingSystem.IsMacOS())
                File.SetUnixFileMode(malformedLeaf, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                RuleDesktopProfileCatalog.ListRecordedProfileIdsAsync(dataDir, ct));

            if (!OperatingSystem.IsWindows())
            {
                var linkDataDir = Path.Combine(root, "linked-data");
                CreatePrivateSubdirectory(linkDataDir);
                var realTarget = Path.Combine(root, "real-profiles-target");
                CreatePrivateSubdirectory(realTarget);
                Directory.CreateSymbolicLink(Path.Combine(linkDataDir, "profiles-v1"), realTarget);
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    RuleDesktopProfileCatalog.ListRecordedProfileIdsAsync(linkDataDir, ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Source9NullLowerLifecycleCustody_unconfigured_null_intent_retains_slot_and_closes_when_read_fails()
    {
        var root = CreatePrivateTempDirectory("tapal-int-source9-null-slot-");
        SqliteLocalMailStore? nullIntentStore = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var dataDir = Path.Combine(root, "data");
            var secretsDir = Path.Combine(root, "secrets");
            CreatePrivateSubdirectory(dataDir);
            CreatePrivateSubdirectory(secretsDir);
            var secrets = new FileDevelopmentSecretStore(secretsDir);
            var nativeStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();

            var enrolled = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                dataDir,
                secrets,
                issuer => new TestNativeBacking(store: nativeStore, trustedFreshIssuer: issuer),
                ct);
            var reopened = await RuleDesktopProfileCatalog.SelectExistingOnConfiguredPlatformAsync(
                dataDir, enrolled.Binding.ProfileFingerprint, ct);

            // Seed database first so lifecycle lock and schema exist, then corrupt database bytes to force historical SQL failure
            // while ProfileMutationParticipant remains null (intent-null path).
            var setupStore = new SqliteLocalMailStore(reopened.Options, secrets);
            try
            {
                var setupCoord = new RuleOriginalContinuityStoreCoordinator(
                    reopened.Binding, new TestNativeBacking(nativeStore), reopened.PrivateRulesRoot);
                setupStore.BindRuleOriginalContinuityIssuer(setupCoord);
                await setupStore.InitializeAsync(ct);
            }
            finally
            {
                await setupStore.CloseSourceStoreLifetimeAsync();
            }
            SqliteConnection.ClearAllPools();
            await File.WriteAllBytesAsync(reopened.Options.DatabasePath, Encoding.UTF8.GetBytes("not-a-valid-sqlite-header"), ct);

            var coordinator = new RuleOriginalContinuityStoreCoordinator(
                reopened.Binding, new TestNativeBacking(nativeStore), reopened.PrivateRulesRoot);
            nullIntentStore = new SqliteLocalMailStore(reopened.Options, secrets);
            nullIntentStore.BindRuleOriginalContinuityIssuer(coordinator);
            nullIntentStore.BindRuleOriginalSourceInspector(coordinator);

            var participant = typeof(SqliteLocalMailStore)
                .GetProperty("ProfileMutationParticipant", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(nullIntentStore);
            Assert.Null(participant);

            var op = nullIntentStore.StartSourceSnapshot(ct);
            RuleOriginalSourceSnapshotResult? result = null;
            try
            {
                result = await op.TakeResultAsync(ct);
                Assert.NotNull(result.FirstFailure);
                var observed = await result.RunRetainedExportUseAsync(obs => Task.FromResult(obs), ct);
                Assert.Equal(RuleOriginalSourceSqlReadState.Unavailable, observed.Sql.ReadState);
                Assert.Equal(RuleOriginalSourceSnapshotFault.SqlSnapshot, observed.FirstFault);
                Assert.True(observed.PhysicalRetirementAttempted);
                Assert.False(observed.PhysicalRetirementFailed);
            }
            finally
            {
                if (result is not null)
                    await Assert.ThrowsAnyAsync<Exception>(() => result.DisposeAsync().AsTask());
                await Assert.ThrowsAnyAsync<Exception>(() => op.DisposeAsync().AsTask());
            }

            // After retained fault propagation and physical retirement, store close settles cleanly without stranding ownership.
            await nullIntentStore.CloseSourceSnapshotReadsAsync();
            await nullIntentStore.CloseSourceStoreLifetimeAsync();
            nullIntentStore = null;
        }
        finally
        {
            if (nullIntentStore is not null)
            {
                try { await nullIntentStore.CloseSourceStoreLifetimeAsync(); } catch { }
            }
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task SourceInspection_nested_TaskRun_ancestor_self_wait_and_oversized_anchor_helper_debt_are_enforced()
    {
        var root = CreatePrivateTempDirectory("tapal-int-source-inspection-nested-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var profilesRoot = Path.Combine(root, "profiles-v1");
            var secretsDir = Path.Combine(root, "secrets");
            CreatePrivateSubdirectory(profilesRoot);
            CreatePrivateSubdirectory(secretsDir);
            var secrets = new FileDevelopmentSecretStore(secretsDir);
            var store = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();

            await using var creator = new RuleFreshProfileCreator(profilesRoot, "11111111111111111111111111111111", secrets);
            await using var creation = await creator.CreateDistinctAsync(ct);
            var enrollResult = await new RuleFreshProfileEnrollmentSession(creator, new TestNativeBacking(store, creator))
                .EnrollAsync(creation, ct);
            Assert.Equal(RuleFreshProfileEnrollmentDisposition.ReadyWrittenAndReadBack, enrollResult.Disposition);

            var events = new List<string>();
            var coordinator = new RuleOriginalContinuityStoreCoordinator(
                creation.Binding, new TestNativeBacking(store, events: events), creation.PrivateRulesRoot);
            var issuer = new LocalSourceReadOwnerIssuer();
            coordinator.BindSourceReadOwnerIssuer(issuer);

            RuleOriginalSourceInspectionLease? outerLease = null;
            var nestedSelfWaitChecked = false;
            var context = new LocalSourceReadContext(issuer, creation.Binding, creation.PrivateRulesRoot, () =>
            {
                if (events.Contains("Read:MarkerKey") && !nestedSelfWaitChecked && outerLease is { } activeLease)
                {
                    nestedSelfWaitChecked = true;
                    Task.Run(async () =>
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(() => activeLease.DisposeAsync().AsTask());
                        await Assert.ThrowsAsync<InvalidOperationException>(() => activeLease.JoinPhysicalRetirementAsync());
                    }).GetAwaiter().GetResult();
                }
                return true;
            });

            outerLease = await coordinator.AcquireSourceInspectionAsync(context, ct);
            var facts = await outerLease.ReadSourceDomainsAsync(ct);
            Assert.True(nestedSelfWaitChecked);
            await outerLease.DisposeAsync();

            await facts.RunRetainedUseAsync(async obs =>
            {
                Assert.Equal(RuleOriginalSourceDomainReadState.Observed, obs.AnchorReadState);
                await Task.Run(async () =>
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => facts.DisposeAsync().AsTask());
                    await Assert.ThrowsAsync<InvalidOperationException>(() => facts.JoinBufferRetirementAsync());
                }, ct);
                return true;
            }, ct);
            await facts.DisposeAsync();

            // Oversized anchor payload exceeding RuleContinuityAnchorCodec.MaximumUtf8Bytes must zero anchorCopyHelper
            // without transferring unvalidated bytes to Facts, and release native exclusion only after cleanup.
            var oversizedEvents = new List<string>();
            store[RuleContinuityNativeItem.Anchor] = new byte[RuleContinuityAnchorCodec.MaximumUtf8Bytes + 128];
            Array.Fill(store[RuleContinuityNativeItem.Anchor], (byte)'a');
            var oversizedCoord = new RuleOriginalContinuityStoreCoordinator(
                creation.Binding, new TestNativeBacking(store, events: oversizedEvents), creation.PrivateRulesRoot);
            oversizedCoord.BindSourceReadOwnerIssuer(issuer);

            var oversizedLease = await oversizedCoord.AcquireSourceInspectionAsync(
                new LocalSourceReadContext(issuer, creation.Binding, creation.PrivateRulesRoot), ct);
            var oversizedFacts = await oversizedLease.ReadSourceDomainsAsync(ct);
            await Assert.ThrowsAsync<InvalidDataException>(() => oversizedLease.DisposeAsync().AsTask());
            await Assert.ThrowsAsync<InvalidDataException>(() => oversizedLease.JoinPhysicalRetirementAsync());
            await Assert.ThrowsAsync<InvalidDataException>(() => oversizedFacts.DisposeAsync().AsTask());
            Assert.Contains("ReleaseExclusion:End", oversizedEvents);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private sealed class LocalSourceReadOwnerIssuer : IRuleOriginalSourceReadOwnerIssuer
    {
        public bool OwnsSourceReadContext(RuleOriginalSourceReadContext context) =>
            context is LocalSourceReadContext && ReferenceEquals(context.Issuer, this);
    }

    private sealed class LocalSourceReadContext(
        IRuleOriginalSourceReadOwnerIssuer issuer,
        RuleContinuityProfileBinding binding,
        string privateRulesRoot,
        Func<bool>? isOwnedHook = null)
        : RuleOriginalSourceReadContext(issuer, binding, privateRulesRoot)
    {
        public override bool IsCurrentlyOwned => isOwnedHook?.Invoke() ?? true;
    }

    private static string CreatePrivateTempDirectory(string prefix)
    {
        var raw = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(raw, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return ResolveDirectoryRealPath(raw);
    }

    private static void CreatePrivateSubdirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string ResolveDirectoryRealPath(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return Path.GetFullPath(directoryPath);

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
    }

    private static void DeleteDirectorySafe(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class TestNativeBacking(
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer = null,
        List<string>? events = null,
        Func<Func<RuleContinuityNativeItem, byte[]?>?>? interceptorAccessor = null,
        Func<RuleContinuityNativeCallFacts, ValueTask>? onReleaseAsync = null)
        : IRuleContinuityNativeBacking
    {
        public Task<RuleContinuityNativeLease> AcquireAsync(
            RuleContinuityProfileBinding expectedBinding,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<RuleContinuityNativeLease>(new TestNativeLease(
                expectedBinding,
                store,
                trustedFreshIssuer,
                events,
                interceptorAccessor?.Invoke(),
                onReleaseAsync));
        }
    }

    private sealed class TestNativeLease(
        RuleContinuityProfileBinding binding,
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer,
        List<string>? events,
        Func<RuleContinuityNativeItem, byte[]?>? readInterceptor,
        Func<RuleContinuityNativeCallFacts, ValueTask>? onReleaseAsync)
        : RuleContinuityNativeLeaseOwner(binding, trustedFreshIssuer)
    {
        private int exclusionHeld = 1;

        protected override bool ExclusionIsHeld => Volatile.Read(ref exclusionHeld) != 0;

        protected override void ValidateExclusion()
        {
            if (!ExclusionIsHeld)
                throw new InvalidOperationException("Native exclusion is released.");
        }

        protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
        {
            events?.Add($"Read:{item}");
            if (readInterceptor is not null)
                return readInterceptor(item);

            return store.TryGetValue(item, out var existing) ? (byte[])existing.Clone() : null;
        }

        protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            events?.Add($"Add:{item}");
            var added = store.TryAdd(item, (byte[])candidate.Clone());
            facts.WriteState = added ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
            return added;
        }

        protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            events?.Add($"Replace:{item}");
            store[item] = (byte[])candidate.Clone();
            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
        }

        protected override async ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
        {
            events?.Add("ReleaseExclusion:Start");
            try
            {
                if (onReleaseAsync is not null)
                    await onReleaseAsync(facts).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref exclusionHeld, 0);
                events?.Add("ReleaseExclusion:End");
            }
        }
    }
}
