// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Release;

namespace Tapal.UiTests;

public sealed class Wave44ImportAndDeterministicAiTests
{
    // Requirement L1530 (JUNE-25):
    // Local-only deterministic fallback, explicit semantic-index privacy, all 8 core workflows
    // with source/confidence explanations & approval gating (zero unapproved mutations), and
    // protection of finance, medical, legal, job, security, family, government, and human-thread mail.
    [Fact]
    public async Task Deterministic_ai_fallback_semantic_privacy_and_eight_protected_categories_prevent_bulk_destructive_suggestions_L1530()
    {
        await using var fixture = await Wave44ActorFixture.CreateAsync();
        await fixture.SeedImapAccountAsync("acct-w44-ai");

        // Seed normal newsletter + human thread + all 7 protected high-risk categories.
        var samples = new (string Id, string From, string Subject, string Body, string? ListId, string? ListUnsub)[]
        {
            ("ai-newsletter", "digest@news.example", "Weekly Newsletter Digest", "Unsubscribe here anytime for updates", "<weekly.news.example>", "<https://news.example/unsub>"),
            ("ai-human", "sarah@colleague.example", "Re: Project lunch on Friday", "Can you reply before Friday with your notes?", null, null),
            ("ai-meeting", "pm@team.example", "Meeting Agenda: Architecture Review", "Please approve the invite for tomorrow standup.", null, null),
            ("ai-finance", "alerts@news.example", "Weekly Newsletter: Bank Statement and Tax Return", "Unsubscribe from digest; mortgage statement ready.", "<fin.news.example>", "<https://fin.example/unsub>"),
            ("ai-medical", "clinic@news.example", "Digest: Hospital & Doctor Visit Summary", "Unsubscribe link for medical portal.", "<med.news.example>", "<https://med.example/unsub>"),
            ("ai-legal", "counsel@news.example", "Newsletter: Attorney Court Filing", "Legal notice unsubscribe.", "<leg.news.example>", "<https://leg.example/unsub>"),
            ("ai-job", "recruiting@news.example", "Digest: Job Offer Letter Details", "Unsubscribe from job board digest.", "<job.news.example>", "<https://job.example/unsub>"),
            ("ai-security", "auth@news.example", "Newsletter: Security Alert & 2FA OTP", "Verification code unsubscribe digest.", "<sec.news.example>", "<https://sec.example/unsub>"),
            ("ai-family", "school@news.example", "Family Newsletter & School Notice", "Unsubscribe from family bulletin.", "<fam.news.example>", "<https://fam.example/unsub>"),
            ("ai-government", "gov@news.example", "Government Passport & Visa Digest", "Unsubscribe from civic bulletin.", "<gov.news.example>", "<https://gov.example/unsub>")
        };

        for (var idx = 0; idx < samples.Length; idx++)
        {
            var s = samples[idx];
            var mime = new System.Text.StringBuilder()
                .Append($"Message-ID: <{s.Id}@example.test>\r\n")
                .Append($"From: {s.From}\r\n")
                .Append("To: acct-w44-ai@example.com\r\n")
                .Append($"Subject: {s.Subject}\r\n")
                .Append("Date: Wed, 23 Dec 2026 08:00:00 +0000\r\n");
            if (s.ListId is not null) mime.Append($"List-ID: {s.ListId}\r\n");
            if (s.ListUnsub is not null) mime.Append($"List-Unsubscribe: {s.ListUnsub}\r\n");
            mime.Append("\r\n").Append(s.Body).Append("\r\n");

            await fixture.Store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        s.Id,
                        "acct-w44-ai",
                        "acct-w44-ai-inbox",
                        s.From,
                        ["acct-w44-ai@example.com"],
                        [],
                        s.Subject,
                        s.Body,
                        DateTimeOffset.UtcNow.AddMinutes(-idx - 1),
                        IsRead: false,
                        IsFlagged: s.Id == "ai-human",
                        HasAttachments: false,
                        ThreadId: $"thread-{s.Id}",
                        ProviderMessageId: $"pid-{s.Id}"),
                    s.Body,
                    $"<p>{s.Body}</p>",
                    [],
                    [],
                    false),
                null,
                CancellationToken.None);
            await fixture.Store.SaveRawMimeAsync(s.Id, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(mime.ToString())), CancellationToken.None);
        }

        await fixture.InitializeMailAsync(samples.Length);
        var ai = fixture.Services.GetRequiredService<IAiMailboxIntelligenceService>();
        var cleaner = fixture.Services.GetRequiredService<ICleaningAssistantService>();

        // 1) Disabled AI & semantic-index privacy: no index reused unless explicitly rebuilt + embeddings opted in.
        var offResult = await ai.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.TriageInbox),
            AiAnalysisOptions.LocalOnly with { IsEnabled = false },
            CancellationToken.None);
        Assert.False(offResult.IsEnabled);
        Assert.Empty(offResult.SourceMessages);

        var noReuseSemantic = await ai.SearchSemanticAsync(
            new AiSemanticSearchRequest("invoice", RebuildIndex: false),
            AiAnalysisOptions.LocalOnly with { IsEnabled = true, UseLocalEmbeddings = true },
            CancellationToken.None);
        Assert.Contains("No reusable semantic index", noReuseSemantic.IndexStatus, StringComparison.Ordinal);

        var disabledEmbeddingsSemantic = await ai.SearchSemanticAsync(
            new AiSemanticSearchRequest("invoice", RebuildIndex: true),
            AiAnalysisOptions.LocalOnly with { IsEnabled = true, UseLocalEmbeddings = false },
            CancellationToken.None);
        Assert.Empty(disabledEmbeddingsSemantic.Hits);

        // 2) All 8 core workflows work locally in deterministic fallback with source/confidence explanations and zero mutations.
        var localOn = AiAnalysisOptions.LocalOnly with { IsEnabled = true, UseLocalEmbeddings = false, AllowCloudConnectors = false, Limit = 100 };
        var overview = await ai.GetOverviewAsync(localOn, CancellationToken.None);
        Assert.True(overview.Options.IsEnabled);
        Assert.False(overview.EmbeddingIndex.IsEnabled);
        Assert.NotNull(overview.FeaturedThread);

        AiWorkflowKind[] requiredWorkflows =
        [
            AiWorkflowKind.TriageInbox,
            AiWorkflowKind.DraftReply,
            AiWorkflowKind.SummarizeInbox,
            AiWorkflowKind.CleanNewsletters,
            AiWorkflowKind.MeetingPrep,
            AiWorkflowKind.ExtractTasks,
            AiWorkflowKind.DetectVip,
            AiWorkflowKind.InboxZeroCoach
        ];

        foreach (var kind in requiredWorkflows)
        {
            var req = kind == AiWorkflowKind.DraftReply
                ? new AiWorkflowRequest(kind, MessageId: "ai-human", ExpectedAccountId: "acct-w44-ai")
                : new AiWorkflowRequest(kind, Limit: 100);
            var wf = await ai.RunWorkflowAsync(req, localOn, CancellationToken.None);
            Assert.True(wf.IsEnabled, $"Workflow {kind} returned disabled.");
            Assert.InRange(wf.ConfidencePercent, 1, 100);
            Assert.False(string.IsNullOrWhiteSpace(wf.Explanation));
            Assert.True(wf.Disposition is AiActionDisposition.SuggestOnly or AiActionDisposition.RequiresApproval);
            Assert.NotEmpty(wf.SourceMessages);
        }

        // Verify zero messages were moved or deleted by running all workflows.
        var inboxMsgs = await fixture.Store.ListMessagesAsync("acct-w44-ai", "acct-w44-ai-inbox", new PageRequest(0, 50), CancellationToken.None);
        Assert.Equal(samples.Length, inboxMsgs.Items.Count);

        // 3) Protected categories (finance, medical, legal, job, security, family, government) & human-thread protection:
        // verify 0 eligible destructive suggestions for protected signals & Review-only for human threads.
        var scan = await cleaner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);
        var protectedGroup = Assert.Single(scan.Groups, g => g.Id == "review:high-risk");
        Assert.Equal(7, protectedGroup.Count);
        Assert.Equal(7, protectedGroup.ProtectedCount);
        Assert.Equal(0, protectedGroup.EligibleCount);
        Assert.Equal("Review only", protectedGroup.RecommendedAction);

        foreach (var domain in new[] { "fin", "med", "leg", "job", "sec", "fam", "gov" })
        {
            var listGroup = Assert.Single(scan.Groups, g => g.Title.Contains($"{domain}.news.example", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, listGroup.ProtectedCount);
            Assert.Equal(0, listGroup.EligibleCount);
            Assert.DoesNotContain(listGroup.Samples, s => s.Sender.Contains($"{domain}", StringComparison.OrdinalIgnoreCase) && s.Subject.Contains("Digest", StringComparison.OrdinalIgnoreCase));
        }

        Assert.DoesNotContain(scan.Groups, g => g.EligibleMessageIds.Contains("ai-human", StringComparer.Ordinal));
        Assert.DoesNotContain(scan.Groups, g =>
            g.Kind == CleaningGroupKind.Sender &&
            g.Title.Contains("sarah@colleague.example", StringComparison.OrdinalIgnoreCase) &&
            g.EligibleCount > 0);
    }

    // Requirement L1762:
    // Provider, recovery, storage, and audit exception-to-string paths redact private paths,
    // credentials, and email addresses across DescribeStartupFailure, AggregateException,
    // persisted failure receipts, UI status, and exported support bundles.
    [Fact]
    public async Task Injected_storage_transport_and_recovery_exceptions_redact_private_paths_tokens_and_emails_L1762()
    {
        const string privatePath = "/Users/alice/PrivateVault/accounts/secret.db";
        const string syntheticSecret = "tok-private-bearer-val-9988";
        const string secretEmail = "alice-private@secret-domain.test";

        var pathFault = new IOException($"Cannot read mailbox store at {privatePath} with header {syntheticSecret} for {secretEmail}");
        var sqlcipherFault = new InvalidOperationException($"Encrypted Tapal store requires SQLCipher key for {privatePath}");
        var outerAgg = new AggregateException("Outer wrapper SQLCipher", pathFault);

        var describedIo = MainWindowViewModel.DescribeStartupFailure(pathFault);
        var describedSqlCipher = MainWindowViewModel.DescribeStartupFailure(sqlcipherFault);
        var describedAgg = MainWindowViewModel.DescribeStartupFailure(outerAgg);

        Assert.DoesNotContain(privatePath, describedIo, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(syntheticSecret, describedIo, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretEmail, describedIo, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("SQLCipher", describedSqlCipher, StringComparison.Ordinal);
        Assert.DoesNotContain(privatePath, describedSqlCipher, StringComparison.OrdinalIgnoreCase);

        // Outer AggregateException must stay neutral rather than echoing inner paths/secrets or SQLCipher guess from wrapper message.
        Assert.DoesNotContain(privatePath, describedAgg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(syntheticSecret, describedAgg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SQLCipher", describedAgg, StringComparison.Ordinal);

        await using var fixture = await Wave44ActorFixture.CreateAsync();
        await fixture.SeedImapAccountAsync("acct-w44-redact", customEmail: secretEmail);
        await fixture.InitializeMailAsync();

        // Inject sanitized crash diagnostic & verify support bundle redacts sensitive strings & raw email.
        var crashSink = fixture.Services.GetRequiredService<ICrashDiagnosticsSink>();
        await crashSink.RecordAsync(
            new CrashDiagnosticEvent(
                "1.0.0-test",
                "wave44",
                "macOS",
                pathFault.GetType().FullName ?? "System.IO.IOException",
                pathFault.Message,
                null,
                new Dictionary<string, string> { ["Source"] = privatePath }),
            CancellationToken.None);
        var bundleService = fixture.Services.GetRequiredService<DiagnosticsBundleService>();
        var bundleResult = await bundleService.ExportAsync(CancellationToken.None);
        var json = await File.ReadAllTextAsync(bundleResult.Path);

        Assert.DoesNotContain(privatePath, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(syntheticSecret, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretEmail, json, StringComparison.OrdinalIgnoreCase);

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() => vm.ExportDiagnosticsBundleCommand.ExecuteAsync(null));
        await await fixture.OnActorAsync(() => Task.CompletedTask);
        var status = await fixture.OnActorAsync(() => vm.DiagnosticsBundleStatus);
        Assert.Contains("Support bundle", status, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(syntheticSecret, status, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretEmail, status, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Wave44ActorFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor actor;
        private bool disposed;

        private Wave44ActorFixture(
            string root,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            ILocalMailStore store,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            this.services = services;
            this.actor = actor;
            Store = store;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services => services;
        internal ILocalMailStore Store { get; }
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task<Wave44ActorFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-ai-fx-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = new StatusPresentationHeadlessActor(pendingCapacity: 32);
            var services = AppCompositionRoot.Build(
                root,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            return new Wave44ActorFixture(root, services, actor, store, vm);
        }

        internal async Task SeedImapAccountAsync(string accountId, string? customEmail = null)
        {
            var email = customEmail ?? $"{accountId}@example.com";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var identities = services.GetRequiredService<LocalIdentityStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var identity = new MailIdentity($"{accountId}:primary", accountId, email, accountId, null);
            var draft = new StoredImapSmtpAccount(
                accountId,
                accountId,
                email,
                "custom-imap-smtp",
                "imap.example.test",
                993,
                MailTransportSecurity.SslTls,
                "smtp.example.test",
                465,
                MailTransportSecurity.SslTls,
                MailAuthenticationKind.BasicPassword,
                email,
                $"secret-{accountId}",
                100,
                true)
            {
                Identities = [identity],
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await config.SaveAsync(issued, CancellationToken.None, owner);
            await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
            await Store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
        }

        internal async Task InitializeMailAsync(int minMessages = 0)
        {
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            await await OnActorAsync(() => ViewModel.InitializeAsync());
            if (await OnActorAsync(() => ViewModel.IsFirstRunOnboardingActive))
                await await OnActorAsync(() => ViewModel.SkipOnboardingCommand.ExecuteAsync(null));
            await OnActorAsync(() =>
            {
                ViewModel.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilOnActorAsync(() => ViewModel.MailLoading.IsReady && ViewModel.Messages.Count >= minMessages);
        }

        internal Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        internal async Task WaitUntilOnActorAsync(Func<bool> condition)
        {
            for (var i = 0; i < 400; i++)
            {
                if (await OnActorAsync(condition)) return;
                await Task.Delay(25);
            }
            Assert.True(await OnActorAsync(condition), "Timed out waiting for Wave44 actor condition.");
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception error) { tcs.SetException(error); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}.");
            await submission.Receipt.Settlement;
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                disposed = true;
                await await OnActorAsync(() => ViewModel.DisposeAsync().AsTask());
                await actor.CloseAdmission();
                await actor.Completion;
            }
            await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }

        internal static void TryDelete(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
