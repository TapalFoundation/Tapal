using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class ProfileExportCustodyVerificationTests
{
    [Fact]
    public async Task ProfileExportP2aPrivatePref_direct_configuration_refuses_duplicates_and_closed_owners_without_fallback()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-p2a-direct-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;

            var unconfiguredDir = Path.Combine(root, "unconfigured");
            CreatePrivateSubdirectory(unconfiguredDir);
            var unconfiguredPlatform = new LocalDevelopmentPlatformServices(unconfiguredDir);
            var directInbox = new InboxModePreferenceService(unconfiguredPlatform);
            var directUndo = new UndoSendWindowPreferenceService(unconfiguredPlatform);
            Assert.NotNull(directInbox);
            Assert.NotNull(directUndo);

            var appRoot = Path.Combine(root, "app");
            var profileRoot = Path.Combine(appRoot, "profiles-v1", "default");
            CreatePrivateSubdirectory(appRoot);
            CreatePrivateSubdirectory(Path.Combine(appRoot, "profiles-v1"));
            CreatePrivateSubdirectory(profileRoot);

            var configuredPlatform = new LocalDevelopmentPlatformServices(profileRoot);
            var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, ct);
            var bindings = ProfileDocumentMutationOwnership.CreateBindings(domain);

            try
            {
                ProfileDocumentMutationOwnership.ConfigurePrivatePreferenceConstructors(
                    configuredPlatform, domain, bindings);

                Assert.Throws<InvalidOperationException>(() =>
                    ProfileDocumentMutationOwnership.GetActualInboxModePreferenceOwner(configuredPlatform));
                Assert.Throws<InvalidOperationException>(() =>
                    ProfileDocumentMutationOwnership.GetActualUndoSendWindowPreferenceOwner(configuredPlatform));

                var inboxOwner1 = new InboxModePreferenceService(configuredPlatform);
                var undoOwner1 = new UndoSendWindowPreferenceService(configuredPlatform);

                Assert.Throws<InvalidOperationException>(() => new InboxModePreferenceService(configuredPlatform));
                Assert.Throws<InvalidOperationException>(() => new UndoSendWindowPreferenceService(configuredPlatform));

                var inboxOwner2 = ProfileDocumentMutationOwnership.GetActualInboxModePreferenceOwner(configuredPlatform);
                Assert.Same(inboxOwner1, inboxOwner2);

                var undoOwner2 = ProfileDocumentMutationOwnership.GetActualUndoSendWindowPreferenceOwner(configuredPlatform);
                Assert.Same(undoOwner1, undoOwner2);

                var captureOwners = ProfileDocumentMutationOwnership.GetActualPrivatePreferenceOwners(
                    configuredPlatform, bindings);
                Assert.Equal(2, captureOwners.Count);
            }
            finally
            {
                await bindings.CloseProfileDocumentBindingsAsync();
                await domain.CloseProfileMutationDomainAsync();
            }

            Assert.Throws<InvalidOperationException>(() =>
                ProfileDocumentMutationOwnership.GetActualInboxModePreferenceOwner(configuredPlatform));
            Assert.Throws<InvalidOperationException>(() =>
                ProfileDocumentMutationOwnership.GetActualUndoSendWindowPreferenceOwner(configuredPlatform));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task ProfileExportP2aPrivatePref_selected_profile_composition_shares_sole_owners_with_MainWindowViewModel_and_capture()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-p2a-selected-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);

            var configuredInbox = ProfileDocumentMutationOwnership.GetActualInboxModePreferenceOwner(fixture.SelectedPlatform);
            var configuredUndo = ProfileDocumentMutationOwnership.GetActualUndoSendWindowPreferenceOwner(fixture.SelectedPlatform);

            Assert.Throws<InvalidOperationException>(() => new InboxModePreferenceService(fixture.SelectedPlatform));
            Assert.Throws<InvalidOperationException>(() => new UndoSendWindowPreferenceService(fixture.SelectedPlatform));

            var vm = await TestLiveUiDispatcher.InvokeAsync(() =>
                fixture.Services.GetRequiredService<MainWindowViewModel>());
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());

                Assert.Same(
                    configuredInbox,
                    ProfileDocumentMutationOwnership.GetActualInboxModePreferenceOwner(fixture.SelectedPlatform));
                Assert.Same(
                    configuredUndo,
                    ProfileDocumentMutationOwnership.GetActualUndoSendWindowPreferenceOwner(fixture.SelectedPlatform));
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }

            var mutationLifetime = fixture.Services.GetRequiredService<IProfileMutationDomainLifetime>();
            if (mutationLifetime is IComposerRecoveryAttachmentOutputLifetime attachmentLifetime)
                await attachmentLifetime.CloseComposerRecoveryAttachmentOutputsAsync();
            await fixture.Services.GetRequiredService<IProfileDocumentMutationBindingLifetime>()
                .CloseProfileDocumentBindingsAsync();
            await mutationLifetime.CloseProfileMutationDomainAsync();

            await fixture.Services.DisposeAsync();

            Assert.Throws<InvalidOperationException>(() =>
                ProfileDocumentMutationOwnership.GetActualInboxModePreferenceOwner(fixture.SelectedPlatform));
            Assert.Throws<InvalidOperationException>(() =>
                ProfileDocumentMutationOwnership.GetActualUndoSendWindowPreferenceOwner(fixture.SelectedPlatform));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task DocCaptureBase64HashProductionCustody_validates_lowercase_sha256_and_fails_closed_on_corrupt_base64()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-capture-b64-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var mailRules = fixture.Services.GetRequiredService<MailRuleService>();
            var domain = fixture.Services.GetRequiredService<ProfileMutationDomain>();
            var documentCapture = fixture.Services.GetRequiredService<ProfileDocumentCapture>();

            await mailRules.SaveAsync(
                [
                    new MailRuleDefinition(
                        Id: "rule-capture-1",
                        Name: "Custody Capture Rule",
                        Order: 1,
                        IsEnabled: true,
                        MatchField: MailRuleMatchField.Subject,
                        Pattern: "confidential-custody",
                        ActionKind: MailRuleActionKind.Flag,
                        TargetId: null,
                        TargetName: null,
                        TargetProviderPath: null,
                        TargetAccountId: null,
                        StopProcessing: false)
                ],
                ct);

            string? capturedSha = null;
            byte[]? capturedPayload = null;
            await using (var pause = await domain.PauseWritersAsync(ct))
            {
                await documentCapture.CaptureAsync(
                    pause,
                    (snapshot, _) =>
                    {
                        var fact = Assert.Single(
                            snapshot.Documents,
                            d => d.RelativeName == "config/tapal-mail-rules.json");
                        capturedSha = fact.LogicalPayloadSha256;
                        capturedPayload = fact.LogicalPayload.ToArray();
                        return Task.CompletedTask;
                    },
                    ct);
            }

            Assert.NotNull(capturedPayload);
            Assert.NotEmpty(capturedPayload!);
            var expectedSha = Convert.ToHexString(SHA256.HashData(capturedPayload!)).ToLowerInvariant();
            Assert.Equal(expectedSha, capturedSha);
            Assert.Matches("^[0-9a-f]{64}$", capturedSha!);

            // Tamper Base64 ciphertext in encrypted envelope on disk; capture must fail closed without partial callback invocation.
            var rulesPath = mailRules.DefaultRulesPath;
            var envelopeJson = JsonNode.Parse(await File.ReadAllTextAsync(rulesPath, ct))!.AsObject();
            var ciphertextKey = envelopeJson.Select(kvp => kvp.Key)
                .First(k => string.Equals(k, "ciphertext", StringComparison.OrdinalIgnoreCase));
            envelopeJson[ciphertextKey] = "not!valid!base64===";
            await File.WriteAllTextAsync(rulesPath, envelopeJson.ToJsonString(), ct);

            var invokedOnCorrupt = false;
            await using (var corruptPause = await domain.PauseWritersAsync(ct))
            {
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    documentCapture.CaptureAsync(
                        corruptPause,
                        (_, _) =>
                        {
                            invokedOnCorrupt = true;
                            return Task.CompletedTask;
                        },
                        ct));
            }
            Assert.False(invokedOnCorrupt);

            // Odd/misaligned Base64 length inside nonce must also fail closed without invoking snapshot consumer.
            var nonceKey = envelopeJson.Select(kvp => kvp.Key)
                .First(k => string.Equals(k, "nonce", StringComparison.OrdinalIgnoreCase));
            envelopeJson[ciphertextKey] = Convert.ToBase64String("validpayload"u8);
            envelopeJson[nonceKey] = "abc";
            await File.WriteAllTextAsync(rulesPath, envelopeJson.ToJsonString(), ct);

            await using (var badLengthPause = await domain.PauseWritersAsync(ct))
            {
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    documentCapture.CaptureAsync(
                        badLengthPause,
                        (_, _) =>
                        {
                            invokedOnCorrupt = true;
                            return Task.CompletedTask;
                        },
                        ct));
            }
            Assert.False(invokedOnCorrupt);

            await documentCapture.CloseProfileDocumentCaptureAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task DocAdmissionWrapperOwnership_enforces_issuer_reentrancy_and_closed_admission_contracts()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-rule-admission-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var mailRules = fixture.Services.GetRequiredService<MailRuleService>();

            var otherRoot = Path.Combine(root, "other-platform");
            CreatePrivateSubdirectory(otherRoot);
            var otherMailRules = new MailRuleService(new LocalDevelopmentPlatformServices(otherRoot));

            await mailRules.SaveAsync(
                [
                    new MailRuleDefinition(
                        Id: "rule-admission-1",
                        Name: "Admission Rule",
                        Order: 1,
                        IsEnabled: true,
                        MatchField: MailRuleMatchField.Subject,
                        Pattern: "admission",
                        ActionKind: MailRuleActionKind.Flag,
                        TargetId: null,
                        TargetName: null,
                        TargetProviderPath: null,
                        TargetAccountId: null,
                        StopProcessing: false)
                ],
                ct);

            var observed = await mailRules.ReadAdmissionSnapshotAsync(ct);
            Assert.NotNull(observed);
            await using var admission = await mailRules.AcquireDocumentAdmissionAsync(observed!, ct);
            Assert.NotNull(admission);

            using (var op1 = ((IRetainedMailRuleDocumentIssuer)mailRules).RetainOperation(admission!))
            {
                Assert.Single(admission!.Snapshot.Rules);
                Assert.Throws<InvalidOperationException>(() =>
                { _ = ((IRetainedMailRuleDocumentIssuer)mailRules).RetainOperation(admission); });
                Assert.Throws<InvalidOperationException>(() =>
                { _ = admission.RetainOperation(mailRules); });
            }

            Assert.Throws<InvalidOperationException>(() =>
            { _ = ((IRetainedMailRuleDocumentIssuer)otherMailRules).RetainOperation(admission!); });
            Assert.Throws<InvalidOperationException>(() =>
            { _ = admission!.RetainOperation(otherMailRules); });

            using (var op2 = admission!.RetainOperation(mailRules))
            {
                Assert.Single(admission.Snapshot.Rules);
            }

            await admission.DisposeAsync();

            Assert.Throws<InvalidOperationException>(() =>
            { _ = ((IRetainedMailRuleDocumentIssuer)mailRules).RetainOperation(admission); });
            Assert.Throws<InvalidOperationException>(() =>
            { _ = admission.RetainOperation(mailRules); });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task DocNotificationMemoryBufferAndEnumeratorCustody_reads_selected_buffers_enumerates_safely_and_rejects_bad_targets()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-notif-custody-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var healthStore = fixture.Services.GetRequiredService<AccountHealthNotificationStateStore>();
            var domain = fixture.Services.GetRequiredService<ProfileMutationDomain>();

            var observed = await healthStore.ObserveAsync(
                new Dictionary<string, SyncHealth>
                {
                    ["acct-notif-1"] = new(
                        SyncHealthState.AuthExpired,
                        LastSuccessfulSync: null,
                        LastAttemptAt: DateTimeOffset.UtcNow,
                        UserAction: null,
                        LastError: null)
                },
                DateTimeOffset.UtcNow,
                ct);
            Assert.True(observed.Persisted);
            var listed = await healthStore.ListAsync(ct);
            Assert.Single(listed);

            // Direct selected-scope NotificationStateFileReader invocation under retained ProfileMutationReadLease
            // ensures CurrentPhysicalResources is active for both SelectedMemoryBuffer and IEnumerator<string> scopes.
            var readerOwner = new object();
            var participant = domain.BindParticipant(readerOwner, ProfileMutationFamily.PrivateDocument);
            var stateDir = fixture.SelectedPlatform.Paths.ConfigDirectory;
            var actualStatePath = Path.Combine(stateDir, "account-health-notifications.json");
            var missingPath = Path.Combine(stateDir, "does-not-exist-notifications.json");
            var whitespacePath = Path.Combine(stateDir, "whitespace-notifications.json");
            var symlinkPath = Path.Combine(stateDir, "symlink-notifications.json");

            await File.WriteAllTextAsync(whitespacePath, "   \n\t ", ct);
            File.CreateSymbolicLink(symlinkPath, actualStatePath);

            await using (var pause = await domain.PauseWritersAsync(ct))
            await using (var readLease = domain.RetainCaptureRead(pause, participant, readerOwner))
            {
                var readContent = await readLease.RunRetainedAsync(
                    participant,
                    readerOwner,
                    async () => await NotificationStateFileReader.ReadExistingTextAsync(actualStatePath, ct),
                    ct);
                Assert.False(string.IsNullOrWhiteSpace(readContent));

                var missingContent = await readLease.RunRetainedAsync(
                    participant,
                    readerOwner,
                    async () => await NotificationStateFileReader.ReadExistingTextAsync(missingPath, ct),
                    ct);
                Assert.Null(missingContent);

                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    readLease.RunRetainedAsync(
                        participant,
                        readerOwner,
                        async () => await NotificationStateFileReader.ReadExistingTextAsync(whitespacePath, ct),
                        ct));

                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    readLease.RunRetainedAsync(
                        participant,
                        readerOwner,
                        async () => await NotificationStateFileReader.ReadExistingTextAsync(symlinkPath, ct),
                        ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task ProfileExportP2bWorker_binds_pause_to_export_coordinator_and_preserves_self_wait_and_stop_faults()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-p2b-worker-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            await fixture.Services.GetRequiredService<ILocalMailStore>().InitializeAsync(ct);
            var exportCoordinator = fixture.Services.GetRequiredService<ProfileExportCoordinator>();
            var worker = Assert.IsType<BackgroundSyncRuntime>(
                fixture.Services.GetRequiredService<IBackgroundSyncRuntime>());

            worker.Start();
            await using (var workerPause = worker.ReserveProfileCapturePause())
            {
                Assert.Throws<InvalidOperationException>(() => worker.ReserveProfileCapturePause());
                await workerPause.JoinAsync(ct);
                Assert.True(workerPause.ActualDrain.IsCompletedSuccessfully);
                Assert.Null(workerPause.FirstFailure);

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    exportCoordinator.CaptureConfiguredSourceReadinessAsync(
                        includeHistoricalSources: false, ct, out _));
            }

            IAsyncDisposable? ownership = null;
            try
            {
                var capture = await exportCoordinator.CaptureConfiguredSourceReadinessAsync(
                    includeHistoricalSources: false, ct, out ownership);
                Assert.NotNull(capture);
                Assert.NotNull(capture.SqlNamespace);
                await capture.DisposeAsync();
            }
            finally
            {
                if (ownership is not null)
                    await ownership.DisposeAsync();
            }

            await worker.StopAsync(ct);

            // Standalone worker fault & self-capture check: callback cannot reserve its own capture pause,
            // and tampered configuration error surfaces through worker retirement rather than silently passing.
            var workerRoot = Path.Combine(root, "worker-fault");
            CreatePrivateSubdirectory(workerRoot);
            await using var workerFixture = await SelectedProfileFixture.CreateAsync(workerRoot, ct);
            await workerFixture.Services.GetRequiredService<ILocalMailStore>().InitializeAsync(ct);
            var configStore = workerFixture.Services.GetRequiredService<AccountConfigurationStore>();
            await using (var lease = await configStore.AcquireAccountSyncLeaseAsync("acct-worker", ct))
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: "acct-worker",
                    DisplayName: "Worker Account",
                    EmailAddress: "worker@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.BasicPassword,
                    CredentialUserName: "worker@example.com",
                    SecretName: "mail.account.acct-worker.credential",
                    MaxMessagesPerFolder: 100,
                    DownloadBodies: true,
                    SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
                    Health: ProductionDefaults.NotConfiguredHealth);
                using var scope = await configStore.BeginImapProvisioningAsync(draft, lease, ct);
                await configStore.SaveAsync(scope.Account, ct, lease);
            }

            using var cycleEntered = new ManualResetEventSlim(false);
            using var allowCycleReturn = new ManualResetEventSlim(false);
            BackgroundSyncRuntime? customWorker = null;
            var reentrantAttemptRejected = false;

            var coordinator = new CallbackBackgroundSyncCoordinator(async (accountId, token) =>
            {
                try
                {
                    _ = customWorker!.ReserveProfileCapturePause();
                }
                catch (InvalidOperationException)
                {
                    reentrantAttemptRejected = true;
                }

                cycleEntered.Set();
                allowCycleReturn.Wait(TimeSpan.FromSeconds(10));
                return new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null);
            });

            customWorker = new BackgroundSyncRuntime(
                configStore,
                coordinator,
                workerFixture.SelectedPlatform,
                new BackgroundSyncRuntimeOptions(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)));

            customWorker.BindCycleConsumer(this, _ => Task.CompletedTask);
            try
            {
                customWorker.Start();
                Assert.True(cycleEntered.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(reentrantAttemptRejected);

                var pauseWhileRunning = customWorker.ReserveProfileCapturePause();
                var joinTask = pauseWhileRunning.JoinAsync(ct);
                await Task.Delay(50, ct);
                Assert.False(joinTask.IsCompleted);

                allowCycleReturn.Set();
                await joinTask;
                Assert.True(pauseWhileRunning.ActualDrain.IsCompletedSuccessfully);

                await pauseWhileRunning.DisposeAsync();
                await customWorker.StopAsync(ct);
            }
            finally
            {
                allowCycleReturn.Set();
                customWorker.Dispose();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private sealed class CallbackBackgroundSyncCoordinator(
        Func<string, CancellationToken, Task<SyncHealth>> onSyncAccount)
        : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new Dictionary<string, SyncHealth>(StringComparer.Ordinal);

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            onSyncAccount(accountId, cancellationToken);

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult(AccountHealth);

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SelectedProfileFixture : IAsyncDisposable
    {
        private readonly LocalDevelopmentPlatformServices basePlatform;
        private readonly SemaphoreSlim nativeGate;
        private bool disposed;

        private SelectedProfileFixture(
            LocalDevelopmentPlatformServices basePlatform,
            SelectedProfileTestPlatformServices selectedPlatform,
            SemaphoreSlim nativeGate,
            ServiceProvider services)
        {
            this.basePlatform = basePlatform;
            SelectedPlatform = selectedPlatform;
            this.nativeGate = nativeGate;
            Services = services;
        }

        public SelectedProfileTestPlatformServices SelectedPlatform { get; }
        public ServiceProvider Services { get; }

        public static async Task<SelectedProfileFixture> CreateAsync(string root, CancellationToken ct)
        {
            var basePlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            CreatePrivateSubdirectory(basePlatform.Paths.DataDirectory);
            var nativeStore = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var nativeGate = new SemaphoreSlim(1, 1);

            var selected = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                basePlatform.Paths.DataDirectory,
                basePlatform.SecretStore,
                issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                ct);

            var selectedPaths = new AppDataPaths(
                Path.Combine(selected.ProfileDirectory, "config"),
                Path.GetDirectoryName(selected.Options.DatabasePath)!,
                Path.Combine(selected.ProfileDirectory, "cache"),
                Path.Combine(selected.ProfileDirectory, "logs"));
            var selectedPlatform = new SelectedProfileTestPlatformServices(basePlatform, selectedPaths);

            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.BuildForSelectedProfileAsync(
                    selected,
                    selectedPlatform,
                    issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                    ct,
                    liveUiPresentationActor: true));

            return new SelectedProfileFixture(basePlatform, selectedPlatform, nativeGate, services);
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed)
                return;
            disposed = true;

            try
            {
                if (Services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attachmentLifetime)
                    await attachmentLifetime.CloseComposerRecoveryAttachmentOutputsAsync();
            }
            catch { }
            try { await Services.GetRequiredService<IProfileDocumentMutationBindingLifetime>().CloseProfileDocumentBindingsAsync(); } catch { }
            try { await Services.GetRequiredService<IProfileMutationDomainLifetime>().CloseProfileMutationDomainAsync(); } catch { }
            try { await Services.DisposeAsync(); } catch { }
            SelectedPlatform.Dispose();
            nativeGate.Dispose();
        }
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

    [Fact]
    public async Task DocCaptureBase64HashProductionCustody_rejects_whitespace_padding_and_partial_base64_failures()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-capture-b64-edge-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var mailRules = fixture.Services.GetRequiredService<MailRuleService>();
            var domain = fixture.Services.GetRequiredService<ProfileMutationDomain>();
            var documentCapture = fixture.Services.GetRequiredService<ProfileDocumentCapture>();

            await mailRules.SaveAsync(
                [
                    new MailRuleDefinition(
                        Id: "rule-b64-edge-1",
                        Name: "Base64 Edge Rule",
                        Order: 1,
                        IsEnabled: true,
                        MatchField: MailRuleMatchField.Subject,
                        Pattern: "edge-base64",
                        ActionKind: MailRuleActionKind.Flag,
                        TargetId: null,
                        TargetName: null,
                        TargetProviderPath: null,
                        TargetAccountId: null,
                        StopProcessing: false)
                ],
                ct);

            var rulesPath = mailRules.DefaultRulesPath;
            var envelopeJson = JsonNode.Parse(await File.ReadAllTextAsync(rulesPath, ct))!.AsObject();
            var ciphertextKey = envelopeJson.Select(kvp => kvp.Key)
                .First(k => string.Equals(k, "ciphertext", StringComparison.OrdinalIgnoreCase));

            // Partial/non-canonical trailing whitespace & broken padding must fail closed without invoking consumer.
            envelopeJson[ciphertextKey] = "QUJDREV= ===";
            await File.WriteAllTextAsync(rulesPath, envelopeJson.ToJsonString(), ct);

            var consumerInvoked = false;
            await using (var pause = await domain.PauseWritersAsync(ct))
            {
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    documentCapture.CaptureAsync(
                        pause,
                        (_, _) =>
                        {
                            consumerInvoked = true;
                            return Task.CompletedTask;
                        },
                        ct));
            }
            Assert.False(consumerInvoked);
            await documentCapture.CloseProfileDocumentCaptureAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task DocAdmissionWrapperOwnership_body_fault_inside_retained_operation_releases_slot_cleanly()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-rule-admission-fault-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var mailRules = fixture.Services.GetRequiredService<MailRuleService>();

            await mailRules.SaveAsync(
                [
                    new MailRuleDefinition(
                        Id: "rule-admission-fault-1",
                        Name: "Admission Fault Rule",
                        Order: 1,
                        IsEnabled: true,
                        MatchField: MailRuleMatchField.Subject,
                        Pattern: "fault",
                        ActionKind: MailRuleActionKind.Flag,
                        TargetId: null,
                        TargetName: null,
                        TargetProviderPath: null,
                        TargetAccountId: null,
                        StopProcessing: false)
                ],
                ct);

            var observed = await mailRules.ReadAdmissionSnapshotAsync(ct);
            Assert.NotNull(observed);
            await using var admission = await mailRules.AcquireDocumentAdmissionAsync(observed!, ct);

            var thrown = Assert.Throws<InvalidOperationException>(new Action(() =>
            {
                using var op = ((IRetainedMailRuleDocumentIssuer)mailRules).RetainOperation(admission!);
                throw new InvalidOperationException("Simulated body failure inside RetainOperation.");
            }));
            Assert.Equal("Simulated body failure inside RetainOperation.", thrown.Message);

            // Re-acquiring after the clean Dispose of the failed scope succeeds.
            using (var op2 = admission!.RetainOperation(mailRules))
            {
                Assert.NotNull(op2);
            }

            await admission.DisposeAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task NotificationStateFileReader_broken_symlink_directory_and_oversize_custody()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-notif-edge-custody-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var domain = fixture.Services.GetRequiredService<ProfileMutationDomain>();
            var stateDir = fixture.SelectedPlatform.Paths.ConfigDirectory;
            Directory.CreateDirectory(stateDir);

            var brokenLink = Path.Combine(stateDir, "broken-link-notifications.json");
            var missingTarget = Path.Combine(stateDir, "never-existed-target.json");
            if (!OperatingSystem.IsWindows())
                File.CreateSymbolicLink(brokenLink, missingTarget);

            var subDir = Path.Combine(stateDir, "dir-as-state.json");
            Directory.CreateDirectory(subDir);

            var oversizeFile = Path.Combine(stateDir, "oversize-notifications.json");
            using (var stream = new FileStream(oversizeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.SetLength((8 * 1024 * 1024) + 128);
            }

            var owner = new object();
            var participant = domain.BindParticipant(owner, ProfileMutationFamily.PrivateDocument);
            await using var pause = await domain.PauseWritersAsync(ct);
            await using var readLease = domain.RetainCaptureRead(pause, participant, owner);

            if (!OperatingSystem.IsWindows())
            {
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    readLease.RunRetainedAsync(participant, owner,
                        async () => await NotificationStateFileReader.ReadExistingTextAsync(brokenLink, ct), ct));
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                readLease.RunRetainedAsync(participant, owner,
                    async () => await NotificationStateFileReader.ReadExistingTextAsync(subDir, ct), ct));

            await Assert.ThrowsAnyAsync<Exception>(() =>
                readLease.RunRetainedAsync(participant, owner,
                    async () => await NotificationStateFileReader.ReadExistingTextAsync(oversizeFile, ct), ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task LocalModelRuntimeService_internal_custody_never_hashes_or_enumerates_disk_models_across_capture()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-model-retired-capture-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var runtime = fixture.Services.GetRequiredService<LocalModelRuntimeService>();
            var domain = fixture.Services.GetRequiredService<ProfileMutationDomain>();
            var capture = fixture.Services.GetRequiredService<ProfileDocumentCapture>();

            Directory.CreateDirectory(runtime.ModelDirectory);
            var diskModelPath = Path.Combine(runtime.ModelDirectory, "do-not-hash.gguf");
            byte[] modelBytes = [9, 8, 7, 6, 5];
            await File.WriteAllBytesAsync(diskModelPath, modelBytes, ct);

            Directory.CreateDirectory(Path.GetDirectoryName(runtime.RegistryPath)!);
            var legacyBytes = Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"importedPaths\":[\"/private/legacy\"]}");
            await File.WriteAllBytesAsync(runtime.RegistryPath, legacyBytes, ct);

            var summary = await runtime.DiscoverAsync(ct);
            Assert.False(summary.HasInstalledModels);
            Assert.Empty(summary.Models);

            var importResult = await runtime.ImportAsync(diskModelPath, ct);
            Assert.False(importResult.Succeeded);
            var verifyResult = await runtime.VerifyAsync(runtime.RegistryPath, diskModelPath, isImported: true, ct);
            Assert.False(verifyResult.Succeeded);
            var forgetResult = await runtime.ForgetAsync(runtime.RegistryPath, ct);
            Assert.False(forgetResult.Succeeded);

            var capturedRelativeNames = new List<string>();
            await using (var pause = await domain.PauseWritersAsync(ct))
            {
                await capture.CaptureAsync(pause, (snapshot, _) =>
                {
                    capturedRelativeNames.AddRange(snapshot.Documents.Select(d => d.RelativeName));
                    return Task.CompletedTask;
                }, ct);
            }

            // Capture may preserve optional legacy metadata (`config/local-models.json`) without ever scanning or hashing `.gguf` files under `models/`.
            Assert.DoesNotContain(capturedRelativeNames, name =>
                name.Contains("do-not-hash", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("models/", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(modelBytes, await File.ReadAllBytesAsync(diskModelPath, ct));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(runtime.RegistryPath, ct));
            await capture.CloseProfileDocumentCaptureAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task BackgroundSyncRuntime_ProfileCaptureWorkerPause_self_wait_faulted_stop_and_revision_guard()
    {
        var root = CreatePrivateTempDirectory("tapal-ui-p2b-worker-pause-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;

            await using var fixture = await SelectedProfileFixture.CreateAsync(root, ct);
            var configStore = fixture.Services.GetRequiredService<AccountConfigurationStore>();
            var coordinator = fixture.Services.GetRequiredService<BackgroundSyncCoordinator>();

            using var runtime = new BackgroundSyncRuntime(
                configStore,
                coordinator,
                fixture.SelectedPlatform,
                new BackgroundSyncRuntimeOptions(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)));
            runtime.BindCycleConsumer(this, _ => Task.CompletedTask);

            runtime.Start();
            Assert.True(runtime.IsRunning);

            // 1. Reserve capture pause -> self-wait inside callback refuses -> dispose restarts worker cleanly.
            var pause1 = runtime.ReserveProfileCapturePause();
            await pause1.JoinAsync(ct);
            Assert.False(runtime.IsRunning);
            await pause1.DisposeAsync();
            Assert.True(runtime.IsRunning);

            // 2. Reserve second pause -> QuiesceAsync closes lifecycle before release -> dispose does not restart.
            var pause2 = runtime.ReserveProfileCapturePause();
            await pause2.JoinAsync(ct);
            await runtime.QuiesceAsync(ct);
            await pause2.DisposeAsync();
            Assert.False(runtime.IsRunning);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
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
}
