using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.OAuth;
using Tapal.App.Diagnostics;
using Tapal.App.Services;

namespace Tapal.IntegrationTests;

[CollectionDefinition("TapalWave18StartupTraceSequential", DisableParallelization = true)]
public sealed class TapalWave18StartupTraceCollection;

public sealed class Wave18Batch2GmailAndSqliteIntegrationTests
{
    private const string BoundaryFailureCopy =
        "Gmail could not choose a unique multipart boundary. Review the message before retrying; no new Gmail send or draft request was made.";

    private const string BodyFailureCopy =
        "Gmail cannot serialize the selected body as bounded UTF-8 MIME text. Review the message before retrying; no new Gmail send or draft request was made.";

    private const string FilenameFailureCopy =
        "Gmail cannot serialize the attachment filename safely. Review the message before retrying; no new Gmail send or draft request was made.";

    private static string MailboxFailureCopy(string fieldName) =>
        $"Gmail cannot serialize the {fieldName} mailbox safely. Review the message before retrying; no new Gmail send or draft request was made.";

    private static GmailDraftRequest ValidMultipartDraft(string? bodyLine = null) => new(
        From: "reader@gmail.com",
        To: ["target@example.com"],
        Cc: [],
        Bcc: [],
        Subject: "Wave 18 boundary check",
        PlainTextBody: bodyLine is null ? "Safe plain line." : $"Before\r\n{bodyLine}\r\nAfter",
        HtmlBody: "<p>Safe html body</p>",
        Attachments:
        [
            new GmailAttachment("att-1", "note.txt", "text/plain", Encoding.UTF8.GetBytes("hello"))
        ],
        ClientOperationId: "op-wave18-boundary-1");

    [Fact]
    public void Gmail_boundary_admission_retries_collisions_then_succeeds_and_throws_on_four_collisions()
    {
        var sequence = new Queue<string>(["collide-1", "collide-html", "excluded-0", "clean-4"]);
        var retryDraft = ValidMultipartDraft() with
        {
            PlainTextBody = "Line one\r\n--collide-1-suffix\r\nLine two",
            HtmlBody = "<p>Start</p>\r\n--collide-html\r\n<p>End</p>"
        };

        var chosen = GmailMimeBoundaryAdmission.Choose(
            retryDraft,
            CancellationToken.None,
            excludedBoundary: "excluded-0",
            candidateFactory: () => sequence.Dequeue());

        Assert.Equal("clean-4", chosen);
        Assert.Empty(sequence);

        var attempts = 0;
        var exhaustedDraft = ValidMultipartDraft("--always-collides");
        var error = Assert.Throws<InvalidOperationException>(() =>
            GmailMimeBoundaryAdmission.Choose(
                exhaustedDraft,
                CancellationToken.None,
                candidateFactory: () =>
                {
                    attempts++;
                    return "always-collides";
                }));

        Assert.Equal(4, attempts);
        Assert.Equal(BoundaryFailureCopy, error.Message);
    }

    [Fact]
    public async Task Gmail_direct_send_and_draft_fail_with_zero_http_calls_on_boundary_exhaustion()
    {
        var handler = new RecordingHttpHandler();
        var client = new GmailHttpApiClient(new HttpClient(handler))
        {
            MimeBoundaryCandidateFactoryForTests = () => "colliding-direct-boundary"
        };
        var settings = new GmailAccountSettings("acct-direct-b", "Gmail", "reader@gmail.com", "sec-direct-b");
        var request = ValidMultipartDraft("--colliding-direct-boundary");

        var sendEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAsync(settings, "tok", request, CancellationToken.None));
        Assert.Equal(BoundaryFailureCopy, sendEx.Message);

        var draftEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CreateDraftAsync(settings, "tok", request, CancellationToken.None));
        Assert.Equal(BoundaryFailureCopy, draftEx.Message);

        Assert.Equal(0, handler.TotalRequests);
    }

    [Fact]
    public async Task Gmail_replay_four_helper_failures_permit_observation_reads_emit_zero_send_draft_calls_and_hold()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w18-gmail-replay-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(root, "tapal.db"),
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false),
                platform.SecretStore);
            await store.InitializeAsync(CancellationToken.None);
            var configStore = new Tapal.App.Services.AccountConfigurationStore(platform, store);

            const string accountId = "acct-gmail-w18";
            const string email = "sender@gmail.com";
            const string subject = "google-sub-w18";
            var principal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, subject);

            Tapal.App.Services.StoredImapSmtpAccount provisioned;
            await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var candidate = new Tapal.App.Services.StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "Gmail Wave 18",
                    EmailAddress: email,
                    ProviderProfileId: GmailProvider.Descriptor.Id,
                    ImapHost: "imap.gmail.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.gmail.com",
                    SmtpPort: 465,
                    SmtpSecurity: MailTransportSecurity.SslTls,
                    AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                    CredentialUserName: email,
                    SecretName: $"mail.account.{accountId}.oauth",
                    MaxMessagesPerFolder: 100,
                    DownloadBodies: true,
                    SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
                    Health: new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
                {
                    GooglePrincipal = principal,
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var scope = await configStore.BeginGmailProvisioningAsync(candidate, owner, CancellationToken.None);
                provisioned = scope.Account;
                await configStore.SaveAsync(provisioned, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(accountId, provisioned.DisplayName, provisioned.EmailAddress, MailProviderKind.Gmail, true)
                    {
                        AccountIncarnationId = provisioned.AccountIncarnationId
                    },
                    CancellationToken.None);
            }

            await platform.SecretStore.SaveAsync(provisioned.SecretName, "valid-access-token", CancellationToken.None);
            var settings = new GmailAccountSettings(accountId, provisioned.DisplayName, provisioned.EmailAddress, provisioned.SecretName)
            {
                AccountIncarnationId = provisioned.AccountIncarnationId,
                GooglePrincipal = provisioned.GooglePrincipal,
                WriterGeneration = provisioned.WriterGeneration
            };

            var handler = new RecordingHttpHandler(email, subject);
            var identityHandler = new RecordingIdentityHttpHandler(subject);
            var client = new GmailHttpApiClient(
                new HttpClient(handler),
                identityHttpClient: new HttpClient(identityHandler))
            {
                MimeBoundaryCandidateFactoryForTests = () => "colliding-replay-boundary"
            };
            var sync = new GmailSyncService(
                client,
                store,
                platform.SecretStore,
                queueCreationIdentityIssuer: configStore);

            // Queue a valid Send whose body triggers 4x boundary collision at ToRawMime during replay.
            var queuedBoundaryOp = await sync.QueueSendAsync(
                settings,
                ValidMultipartDraft("--colliding-replay-boundary"),
                CancellationToken.None);

            // Also seed legacy-shaped queued rows directly to cover all 4 replay helper error messages.
            await EnqueueLegacyRawOperationAsync(
                store, configStore, provisioned, MessageOperationKind.SaveDraft,
                ValidMultipartDraft(new string('b', 999)) with { Attachments = [] });
            await EnqueueLegacyRawOperationAsync(
                store, configStore, provisioned, MessageOperationKind.SaveDraft,
                ValidMultipartDraft() with { To = ["bad@ünicode.example"], Attachments = [] });
            await EnqueueLegacyRawOperationAsync(
                store, configStore, provisioned, MessageOperationKind.SaveDraft,
                ValidMultipartDraft() with
                {
                    Attachments = [new GmailAttachment("att-1", new string('€', 3000) + ".pdf", "application/pdf", [1, 2])]
                });

            var replay = await sync.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
            Assert.Equal(0, replay.Succeeded);
            Assert.True(replay.Failed >= 1);

            // Identity/state GET reads were permitted; zero POST send/draft calls were made.
            Assert.True(identityHandler.CallCount >= 1);
            Assert.True(handler.GetRequests >= 1);
            Assert.Equal(0, handler.PostRequests);

            var persisted = await store.ListQueuedOperationsAsync(10, CancellationToken.None);
            var reviewBoundary = Assert.Single(persisted, item => item.Id == queuedBoundaryOp.Id);
            Assert.Equal("review_required", reviewBoundary.QueueStatus);
            Assert.True(reviewBoundary.RequiresReview);
            Assert.Equal(0, (await store.GetPendingOperationsAsync(10, CancellationToken.None))
                .Count(item => item.Id == queuedBoundaryOp.Id));

            // Confirm direct client emits all 4 exact corrected helper messages cleanly too.
            Assert.Equal(BodyFailureCopy, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateDraftAsync(settings, "tok", ValidMultipartDraft(new string('x', 999)), CancellationToken.None))).Message);
            Assert.Equal(MailboxFailureCopy("To"), (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateDraftAsync(settings, "tok", ValidMultipartDraft() with { To = ["bad@ünicode.example"] }, CancellationToken.None))).Message);
            Assert.Equal(FilenameFailureCopy, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateDraftAsync(settings, "tok", ValidMultipartDraft() with
                {
                    Attachments = [new GmailAttachment("att-2", new string('€', 3000) + ".pdf", "application/pdf", [1])]
                }, CancellationToken.None))).Message);
            Assert.Equal(0, handler.PostRequests);
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }

    private static async Task EnqueueLegacyRawOperationAsync(
        SqliteLocalMailStore store,
        Tapal.App.Services.AccountConfigurationStore configStore,
        Tapal.App.Services.StoredImapSmtpAccount account,
        MessageOperationKind kind,
        GmailDraftRequest draft)
    {
        var identity = new QueueCreationIdentity(
            account.AccountId, account.AccountIncarnationId!, MailProviderKind.Gmail,
            account.EmailAddress, account.GooglePrincipal!.Issuer, account.GooglePrincipal.Subject);
        await using var admission = await ((IRetainedQueueCreationIdentityIssuer)configStore)
            .AcquireSameCurrentAdmissionAsync(identity, account.SecretName, account.WriterGeneration, CancellationToken.None);
        var op = new QueuedMailOperation(
            Id: $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Kind: kind,
            AccountId: account.AccountId,
            MessageId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: JsonSerializer.Serialize(draft),
            AttemptCount: 0)
        {
            CreationIdentity = admission.Identity
        };
        await store.EnqueueOperationAsync(op, admission, CancellationToken.None);
    }

    [Fact]
    public async Task Normal_account_mutation_disposal_hook_holds_in_flight_and_preserves_first_error_across_upsert_and_enable()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w18-end08-").FullName;
        try
        {
            // Subcase 1: Async pause in physical/lifecycle disposal keeps InFlight==1 across Upsert & SetAccountEnabled.
            {
                var sub = Path.Combine(root, "pause");
                var appRoot = Path.Combine(sub, "app");
                var profileRoot = Path.Combine(sub, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var platform = new LocalDevelopmentPlatformServices(profileRoot);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var useHook = false;

                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    platform.SecretStore)
                {
                    NormalAccountMutationDisposalHookForTests = async () =>
                    {
                        if (!useHook) return;
                        entered.TrySetResult();
                        await release.Task;
                    }
                };
                store.BindProfileMutationDomain(domain);
                await store.InitializeAsync(CancellationToken.None);
                var incarnation = Guid.NewGuid().ToString("N");
                await store.UpsertAccountAsync(
                    new MailAccount("acct-pause", "Pause Test", "p@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incarnation
                    },
                    CancellationToken.None);

                useHook = true;
                var pendingDisable = store.SetAccountEnabledAsync("acct-pause", false, CancellationToken.None);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(pendingDisable.IsCompleted);
                Assert.Equal(1, store.NormalAccountMutationInFlight);
                release.SetResult();
                await pendingDisable.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, store.NormalAccountMutationInFlight);

                // Repeat pause on UpsertAccountAsync too.
                entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pendingUpsert = store.UpsertAccountAsync(
                    new MailAccount("acct-pause", "Pause Test Updated", "p@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incarnation
                    },
                    CancellationToken.None);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(pendingUpsert.IsCompleted);
                Assert.Equal(1, store.NormalAccountMutationInFlight);
                release.SetResult();
                await pendingUpsert.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, store.NormalAccountMutationInFlight);

                await domain.CloseProfileMutationDomainAsync();
            }

            // Subcase 2: Clean body + failing disposal propagates disposal failure on SetAccountEnabled & resets InFlight==0.
            {
                var sub = Path.Combine(root, "disposal-fail");
                var appRoot = Path.Combine(sub, "app");
                var profileRoot = Path.Combine(sub, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var platform = new LocalDevelopmentPlatformServices(profileRoot);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var throwOnDispose = false;
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    platform.SecretStore)
                {
                    NormalAccountMutationDisposalHookForTests = () => throwOnDispose
                        ? ValueTask.FromException(new ObjectDisposedException("simulated-sql-retirement-fault"))
                        : ValueTask.CompletedTask
                };
                store.BindProfileMutationDomain(domain);
                await store.InitializeAsync(CancellationToken.None);
                var incA = Guid.NewGuid().ToString("N");
                await store.UpsertAccountAsync(
                    new MailAccount("acct-fault", "Original Name", "f@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incA
                    },
                    CancellationToken.None);

                throwOnDispose = true;
                var cleanupError = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                    store.SetAccountEnabledAsync("acct-fault", false, CancellationToken.None));
                Assert.Contains("simulated-sql-retirement-fault", cleanupError.Message, StringComparison.Ordinal);
                Assert.Equal(0, store.NormalAccountMutationInFlight);
                var domainCloseError = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                    domain.CloseProfileMutationDomainAsync());
                Assert.Contains("simulated-sql-retirement-fault", domainCloseError.Message, StringComparison.Ordinal);
            }

            // Subcase 3: Body failure + failing disposal in an isolated ProfileMutationDomain preserves first body error.
            {
                var sub = Path.Combine(root, "body-and-disposal-fail");
                var appRoot = Path.Combine(sub, "app");
                var profileRoot = Path.Combine(sub, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var platform = new LocalDevelopmentPlatformServices(profileRoot);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var throwOnDispose = false;
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    platform.SecretStore)
                {
                    NormalAccountMutationDisposalHookForTests = () => throwOnDispose
                        ? ValueTask.FromException(new ObjectDisposedException("simulated-sql-retirement-fault"))
                        : ValueTask.CompletedTask
                };
                store.BindProfileMutationDomain(domain);
                await store.InitializeAsync(CancellationToken.None);
                var incA = Guid.NewGuid().ToString("N");
                await store.UpsertAccountAsync(
                    new MailAccount("acct-fault", "Original Name", "f@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incA
                    },
                    CancellationToken.None);

                throwOnDispose = true;
                var firstError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.UpsertAccountAsync(
                        new MailAccount("acct-fault", "Wrong Incarnation", "f@example.com", MailProviderKind.ImapSmtp, true)
                        {
                            AccountIncarnationId = Guid.NewGuid().ToString("N")
                        },
                        CancellationToken.None));
                Assert.Contains("different or unverified incarnation", firstError.Message, StringComparison.Ordinal);
                Assert.Equal(0, store.NormalAccountMutationInFlight);
                var combinedCloseError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    domain.CloseProfileMutationDomainAsync());
                Assert.Contains("different or unverified incarnation", combinedCloseError.Message, StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(profileRoot, "mail.db.lifecycle.lock")));
            }

            // Subcase 4: Body failure with clean disposal preserves the original row and incarnation intact.
            {
                var sub = Path.Combine(root, "body-fail-clean-disposal");
                var appRoot = Path.Combine(sub, "app");
                var profileRoot = Path.Combine(sub, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var platform = new LocalDevelopmentPlatformServices(profileRoot);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    platform.SecretStore);
                store.BindProfileMutationDomain(domain);
                await store.InitializeAsync(CancellationToken.None);
                var incA = Guid.NewGuid().ToString("N");
                await store.UpsertAccountAsync(
                    new MailAccount("acct-fault", "Original Name", "f@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incA
                    },
                    CancellationToken.None);

                var firstError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.UpsertAccountAsync(
                        new MailAccount("acct-fault", "Wrong Incarnation", "f@example.com", MailProviderKind.ImapSmtp, true)
                        {
                            AccountIncarnationId = Guid.NewGuid().ToString("N")
                        },
                        CancellationToken.None));
                Assert.Contains("different or unverified incarnation", firstError.Message, StringComparison.Ordinal);
                Assert.Equal(0, store.NormalAccountMutationInFlight);

                var preserved = Assert.Single(await store.ListAccountsAsync(CancellationToken.None), a => a.Id == "acct-fault");
                Assert.Equal("Original Name", preserved.DisplayName);
                Assert.Equal(incA, preserved.AccountIncarnationId);
                await domain.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task RightRailModulePreferenceService_enforces_locked_core_and_malformed_file_hold()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w18-rail-prefs-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var service = new RightRailModulePreferenceService(platform);

            var defaults = RightRailModulePreferenceService.Defaults();
            Assert.Equal(14, defaults.ModuleOrder.Length);

            Assert.Throws<InvalidDataException>(() => RightRailModulePreferenceService.Normalize(new RightRailModulePreferenceDocument(
                RightRailModulePreferenceService.CurrentSchemaVersion,
                ["calendar", "tasks"],
                ["mail", "settings", "shortcuts"],
                RightRailModulePreferenceService.CollapsedStartupMode)));

            var normalized = RightRailModulePreferenceService.Normalize(new RightRailModulePreferenceDocument(
                RightRailModulePreferenceService.CurrentSchemaVersion,
                ["calendar", "tasks"],
                ["shortcuts"],
                RightRailModulePreferenceService.CollapsedStartupMode));
            Assert.DoesNotContain("mail", normalized.HiddenModuleIds);
            Assert.DoesNotContain("settings", normalized.HiddenModuleIds);
            Assert.Contains("shortcuts", normalized.HiddenModuleIds);
            Assert.Equal(14, normalized.ModuleOrder.Length);

            var applyReceipt = await service.ApplyAsync(normalized, CancellationToken.None);
            Assert.Equal(RightRailModulePreferenceWriteKind.Applied, applyReceipt.Kind);
            var (loaded, heldBeforeCorrupt) = await service.LoadWithStatusAsync(CancellationToken.None);
            Assert.False(heldBeforeCorrupt);
            Assert.Equal(RightRailModulePreferenceService.CollapsedStartupMode, loaded.StartupMode);

            var prefFile = Path.Combine(platform.Paths.ConfigDirectory, "right-rail-module-preferences.json");
            Assert.True(File.Exists(prefFile));
            await File.WriteAllTextAsync(prefFile, "{corrupt json");
            var (_, heldAfterCorrupt) = await service.LoadWithStatusAsync(CancellationToken.None);
            Assert.True(heldAfterCorrupt);

            await Assert.ThrowsAnyAsync<JsonException>(() => service.ResetAsync(CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }

    private sealed class RecordingHttpHandler(string email = "sender@gmail.com", string subject = "sub") : HttpMessageHandler
    {
        private int getCount;
        private int postCount;
        private int totalCount;

        public int GetRequests => Volatile.Read(ref getCount);
        public int PostRequests => Volatile.Read(ref postCount);
        public int TotalRequests => Volatile.Read(ref totalCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref totalCount);
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref getCount);
                var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
                var json = uri.Contains("users/me/profile", StringComparison.Ordinal)
                    ? JsonSerializer.Serialize(new { emailAddress = email })
                    : uri.Contains("users/me/messages", StringComparison.Ordinal)
                        ? """{"messages":[]}"""
                        : $$"""{"id":"{{subject}}"}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            Interlocked.Increment(ref postCount);
            throw new InvalidOperationException($"Unexpected Gmail HTTP {request.Method} to {request.RequestUri}.");
        }
    }

    private sealed class RecordingIdentityHttpHandler(string subject) : HttpMessageHandler
    {
        private int calls;
        public int CallCount => Volatile.Read(ref calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(new { sub = subject }), Encoding.UTF8, "application/json")
            });
        }
    }
}

[Collection("TapalWave18StartupTraceSequential")]
public sealed class Wave18Batch2StartupTraceTests
{
    [Fact]
    public void AppStartupTrace_writes_no_startup_log_files_on_disk_and_honors_injected_sink()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w18-trace-").FullName;
        var priorHome = Environment.GetEnvironmentVariable("TAPAL_HOME");
        var priorTrace = Environment.GetEnvironmentVariable("TAPAL_STARTUP_TRACE");
        var priorSink = AppStartupTrace.DiagnosticSink;
        try
        {
            var captured = new ConcurrentQueue<string>();
            Environment.SetEnvironmentVariable("TAPAL_HOME", root);
            Environment.SetEnvironmentVariable("TAPAL_STARTUP_TRACE", "1");
            AppStartupTrace.DiagnosticSink = captured.Enqueue;

            AppStartupTrace.Initialize(root);
            AppStartupTrace.Write("wave18-stage-1");
            AppStartupTrace.WriteException("wave18-stage-err", new InvalidOperationException("safe test fault"));

            Assert.Empty(Directory.GetFiles(root, "startup.log", SearchOption.AllDirectories));
            Assert.Contains(captured, line => line.Contains("wave18-stage-1", StringComparison.Ordinal));
            Assert.Contains(captured, line => line.Contains("wave18-stage-err", StringComparison.Ordinal));
        }
        finally
        {
            AppStartupTrace.DiagnosticSink = priorSink;
            Environment.SetEnvironmentVariable("TAPAL_STARTUP_TRACE", priorTrace);
            Environment.SetEnvironmentVariable("TAPAL_HOME", priorHome);
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }
}
