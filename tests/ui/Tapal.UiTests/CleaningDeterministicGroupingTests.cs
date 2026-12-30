// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiTests;

// Checklist coverage: L1352 (CA-CURRENT-13) - deterministic Cleaning group names,
// risk/sensitivity escalation, recommendations, concrete-signal explanations, and proving
// optional AI stays suggestion-only and cannot bypass explicit approval or effect ownership.
public sealed class CleaningDeterministicGroupingTests
{
    [Fact]
    public async Task Deterministic_cleaning_scan_produces_stable_names_sensitivity_recommendations_and_concrete_signals()
    {
        await CleaningDeterministicFixture.RunAsync(seedRiskMatrix: true, async fixture =>
        {
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var cleaningService = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var request = new CleaningAssistantScanRequest(MaxMessages: 500, PageSize: 100, MaxRawHeaderReads: 20, MaxGroups: 30);

            var firstScan = await cleaningService.ScanAsync(request, CancellationToken.None);
            var secondScan = await cleaningService.ScanAsync(request, CancellationToken.None);

            Assert.Equal(
                firstScan.Groups.Select(g => (g.Id, g.Kind, g.Title, g.Risk, g.RecommendedAction, g.Count, g.EligibleCount, g.ProtectedCount)),
                secondScan.Groups.Select(g => (g.Id, g.Kind, g.Title, g.Risk, g.RecommendedAction, g.Count, g.EligibleCount, g.ProtectedCount)));

            // Low-risk mailing list with concrete header + campaign + unsubscribe signals.
            var newsList = Assert.Single(firstScan.Groups, g =>
                g.Kind == CleaningGroupKind.MailingList && g.Title == "List: weekly-brief.example.com");
            Assert.Equal(CleaningRiskLevel.Low, newsList.Risk);
            Assert.Equal(2, newsList.Count);
            Assert.Equal(2, newsList.EligibleCount);
            Assert.Equal(0, newsList.ProtectedCount);
            Assert.Contains("unsubscribe", newsList.RecommendedAction, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(newsList.Signals, s => s.Contains("List-ID header", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(newsList.Signals, s => s.Contains("RFC 8058 one-click unsubscribe", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("Grouped by subscription headers", newsList.EvidenceSummary, StringComparison.Ordinal);
            Assert.Contains("recommendation:", newsList.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
            Assert.All(newsList.UnsubscribeOptions, o => Assert.True(o.Kind is "One-click" or "Mailto" or "Web"));

            // Mixed domain/sender group containing one protected invoice/VIP message elevates to Medium
            // and excludes the protected ID from EligibleMessageIds and safe Samples.
            var mixedDomain = Assert.Single(firstScan.Groups, g =>
                g.Kind == CleaningGroupKind.Domain && g.Title == "Domain: billing-alerts.example.net");
            Assert.Equal(CleaningRiskLevel.Medium, mixedDomain.Risk);
            Assert.Equal(3, mixedDomain.Count);
            Assert.Equal(2, mixedDomain.EligibleCount);
            Assert.Equal(1, mixedDomain.ProtectedCount);
            Assert.Single(mixedDomain.ProtectedMessageIds, "msg-protected-invoice");
            Assert.DoesNotContain("msg-protected-invoice", mixedDomain.EligibleMessageIds);
            Assert.DoesNotContain(mixedDomain.Samples, sample => sample.Id == "msg-protected-invoice");
            Assert.Contains("protected message(s) skipped", mixedDomain.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("tax", mixedDomain.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("risk: tax", mixedDomain.Signals);

            // Review group isolates high-risk protected items (EligibleCount == 0).
            var reviewGroup = Assert.Single(firstScan.Groups, g => g.Id == "review:high-risk");
            Assert.Equal(CleaningRiskLevel.High, reviewGroup.Risk);
            Assert.Equal(0, reviewGroup.EligibleCount);
            Assert.Equal(reviewGroup.Count, reviewGroup.ProtectedCount);
            Assert.Empty(reviewGroup.EligibleMessageIds);
            Assert.Equal("Review only", reviewGroup.RecommendedAction);
            Assert.Contains("review only until the user opens the messages", reviewGroup.EvidenceSummary, StringComparison.OrdinalIgnoreCase);

            // Campaign + old-unread + attachment groups remain deterministic and concrete.
            var weeklyCampaign = Assert.Single(firstScan.Groups, g => g.Id == "campaign:weekly-digests");
            Assert.Equal(CleaningGroupKind.Campaign, weeklyCampaign.Kind);
            Assert.Equal("Weekly digests and roundups", weeklyCampaign.Title);
            Assert.Contains("weekly digest pattern", weeklyCampaign.EvidenceSummary, StringComparison.OrdinalIgnoreCase);

            var oldUnread = Assert.Single(firstScan.Groups, g => g.Id == "category:old-unread");
            Assert.Equal("Old unread mail", oldUnread.Title);
            Assert.Contains("older than 90 days", oldUnread.SignalSummaryOrSignals(), StringComparison.OrdinalIgnoreCase);

            var attachmentGroup = Assert.Single(firstScan.Groups, g => g.Id == "category:attachments");
            Assert.Equal("Messages with attachments", attachmentGroup.Title);
            Assert.Contains(attachmentGroup.Signals, s => string.Equals(s, "attachment present", StringComparison.OrdinalIgnoreCase));

            // Load via MainWindowViewModel and confirm deterministic projection matches.
            var vm = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                vm.OpenCleaningWorkspaceCommand.Execute(null);
                await vm.RefreshCleaningAssistantCommand.ExecuteAsync(null);
            });

            await fixture.OnActorAsync(() =>
            {
                var uiNewsList = Assert.Single(vm.CleaningGroups, g => g.Title == "List: weekly-brief.example.com");
                Assert.Equal(nameof(CleaningRiskLevel.Low), uiNewsList.Risk);
                Assert.Equal(2, uiNewsList.EligibleCount);

                var uiReview = Assert.Single(vm.CleaningGroups, g => g.Id == "review:high-risk");
                Assert.Equal(nameof(CleaningRiskLevel.High), uiReview.Risk);
                Assert.Equal(0, uiReview.EligibleCount);
                Assert.True(uiReview.HasNoSafeSamples);
                Assert.Contains("protected message(s) are excluded", uiReview.NoSafeSamplesLabel, StringComparison.OrdinalIgnoreCase);
            });

            // Verify zero mutations occurred during deterministic scans.
            Assert.Empty(await store.ListQueuedOperationsAsync(50, CancellationToken.None));
        });
    }

    [Fact]
    public async Task Optional_ai_suggestions_stay_suggestion_only_and_cannot_bypass_explicit_approval_or_cleaning_effect_ownership()
    {
        var recordingAi = new RecordingSuggestionOnlyAiService();
        await CleaningDeterministicFixture.RunAsync(seedRiskMatrix: true, aiOverride: recordingAi, async fixture =>
        {
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var viewModel = fixture.ViewModel;

            // 1. With optional AI OFF, deterministic Cleaning works and CleanNewslettersAi adds 0 approvals or mutations.
            await fixture.OnActorAsync(async () =>
            {
                viewModel.IsAiEnabled = false;
                await Task.Delay(50);
                Assert.False(viewModel.IsAiEnabled);
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);
                Assert.NotEmpty(viewModel.CleaningGroups);

                await viewModel.CleanNewslettersAiCommand.ExecuteAsync(null);
                Assert.Empty(viewModel.AiApprovalQueue);
            });
            Assert.Empty(await store.ListQueuedOperationsAsync(50, CancellationToken.None));

            // 2. Enable optional AI and execute a workflow returning aggressive cleanup text;
            // it must remain suggestion-only inside AiApprovalQueue with zero mail or queue side effects.
            await fixture.OnActorAsync(async () =>
            {
                viewModel.IsAiEnabled = true;
                await Task.Delay(50);
                await viewModel.CleanNewslettersAiCommand.ExecuteAsync(null);

                Assert.Equal(1, recordingAi.WorkflowCalls);
                var approvalItem = Assert.Single(viewModel.AiApprovalQueue);
                Assert.True(approvalItem.IsPending);
                Assert.Equal("Cleanup", approvalItem.Kind);
                Assert.Equal("Requires approval", viewModel.AiWorkflowResult.Disposition);

                // Even after clicking ApproveSelectedAiApprovalCommand, Tapal records only an approval string
                // instructing manual mail controls — no automatic move/delete/unsubscribe or batch is queued.
                viewModel.SelectedAiApprovalItem = approvalItem;
                await viewModel.ApproveSelectedAiApprovalCommand.ExecuteAsync(null);

                Assert.False(approvalItem.IsPending);
                Assert.Equal("Approved - use normal mail actions", approvalItem.Status);
                Assert.Contains("normal mail controls", viewModel.AiLoading.Detail, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(viewModel.CleaningOperationBatches);
            });

            // Mail state and operation queue stay completely untouched.
            Assert.Empty(await store.ListQueuedOperationsAsync(50, CancellationToken.None));
            var unreadBrief1 = await store.ReadMessageAsync("msg-brief-1", CancellationToken.None);
            Assert.NotNull(unreadBrief1);
            Assert.Equal("acct-1-inbox", unreadBrief1!.Summary.FolderId);
            Assert.False(unreadBrief1.Summary.IsRead);

            // Batch count remains 0 until user explicitly goes through deterministic Cleaning approval.
            var unsubscribeHistory = await fixture.Services
                .GetRequiredService<CleaningUnsubscribeHistoryStore>()
                .ListRecentAsync(CancellationToken.None);
            Assert.Empty(unsubscribeHistory);
        });
    }

    private sealed class RecordingSuggestionOnlyAiService : IAiMailboxIntelligenceService
    {
        internal int WorkflowCalls { get; private set; }

        public Task<AiMailboxOverview> GetOverviewAsync(AiAnalysisOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(new AiMailboxOverview(
                new AiConnectorDescriptor(AiConnectorKind.LocalRules, "Stub AI", SendsMailContentOffDevice: false, IsEnabled: options.IsEnabled),
                options,
                new AiAccountDigest(1, 1, 0, 0, 0, 0, "Suggestion digest."),
                null,
                [], [], [], [],
                new AiEmbeddingIndexSummary(false, 0, 0, "Off")));

        public Task<AiThreadSummary?> SummarizeThreadAsync(string threadId, AiAnalysisOptions options, CancellationToken cancellationToken) =>
            Task.FromResult<AiThreadSummary?>(null);

        public Task<AiWorkflowResult> RunWorkflowAsync(AiWorkflowRequest request, AiAnalysisOptions options, CancellationToken cancellationToken)
        {
            WorkflowCalls++;
            return Task.FromResult(new AiWorkflowResult(
                request.Kind,
                AiActionDisposition.RequiresApproval,
                "AI Newsletter Cleanup Suggestion",
                "Delete everything immediately without asking.",
                ["Auto-delete 100 messages now"],
                ["msg-brief-1", "msg-protected-invoice"])
            {
                ConfidencePercent = 92,
                Explanation = "Suggested by optional AI stub.",
                SuggestedAction = "Auto-delete 100 messages now"
            });
        }

        public Task<AiSemanticSearchResult> SearchSemanticAsync(AiSemanticSearchRequest request, AiAnalysisOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(new AiSemanticSearchResult(request.Query, "Off", "Off", []) { IsEnabled = false });
    }

    private sealed class CleaningDeterministicFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;

        private CleaningDeterministicFixture(string root, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.root = root;
            this.services = services;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services => services;
        internal MainWindowViewModel ViewModel { get; }

        internal Task OnActorAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        internal Task OnActorAsync(Func<Task> action) => action();

        internal static Task RunAsync(
            bool seedRiskMatrix,
            Func<CleaningDeterministicFixture, Task> body) =>
            RunAsync(seedRiskMatrix, aiOverride: null, body: body);

        internal static async Task RunAsync(
            bool seedRiskMatrix,
            IAiMailboxIntelligenceService? aiOverride,
            Func<CleaningDeterministicFixture, Task> body)
        {
            ArgumentNullException.ThrowIfNull(body);
            var root = CreateCanonicalTempDirectory("tapal-cleaning-det-");
            var services = AppCompositionRoot.Build(root);
            MainWindowViewModel? vm = null;
            try
            {
                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);
                if (seedRiskMatrix)
                {
                    await SeedRiskMatrixAsync(store);
                }

                vm = aiOverride is null
                    ? services.GetRequiredService<MainWindowViewModel>()
                    : ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, aiOverride);
                await vm.InitializeAsync();

                await using var fixture = new CleaningDeterministicFixture(root, services, vm);
                await body(fixture);
            }
            catch
            {
                if (vm is not null) await vm.DisposeAsync();
                await services.DisposeAsync();
                DeleteRoot(root);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await ViewModel.DisposeAsync();
            }
            finally
            {
                await services.DisposeAsync();
                DeleteRoot(root);
            }
        }

        private static async Task SeedRiskMatrixAsync(ILocalMailStore store)
        {
            var acct = new MailAccount("acct-1", "Work", "work@example.com", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = Guid.NewGuid().ToString("N")
            };
            await store.UpsertAccountAsync(acct, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("acct-1-inbox", "acct-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 6, 4),
                    new MailFolder("acct-1-archive", "acct-1", "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            await SeedMessageAsync(
                store,
                "msg-brief-1",
                "digest@weekly-brief.example.com",
                "Weekly engineering digest #41",
                "Read the weekly roundup of updates.",
                DateTimeOffset.UtcNow.AddDays(-2),
                isRead: false,
                isFlagged: false,
                hasAttachment: false,
                "List-ID: <weekly-brief.example.com>\r\nPrecedence: bulk\r\nList-Unsubscribe: <https://unsub.example.com/1>\r\nList-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n");

            await SeedMessageAsync(
                store,
                "msg-brief-2",
                "digest@weekly-brief.example.com",
                "Weekly engineering digest #42",
                "Another weekly roundup edition.",
                DateTimeOffset.UtcNow.AddDays(-100),
                isRead: false,
                isFlagged: false,
                hasAttachment: false,
                "List-ID: <weekly-brief.example.com>\r\nPrecedence: bulk\r\nList-Unsubscribe: <https://unsub.example.com/2>\r\nList-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n");

            await SeedMessageAsync(
                store,
                "msg-safe-notice",
                "status@billing-alerts.example.net",
                "Monthly newsletter announcement",
                "General company updates and release schedule.",
                DateTimeOffset.UtcNow.AddDays(-5),
                isRead: true,
                isFlagged: false,
                hasAttachment: true,
                "List-Unsubscribe: <mailto:unsubscribe@billing-alerts.example.net>\r\n");

            await SeedMessageAsync(
                store,
                "msg-safe-digest",
                "updates@billing-alerts.example.net",
                "Service update digest",
                "Automated system changelog and status notes.",
                DateTimeOffset.UtcNow.AddDays(-4),
                isRead: false,
                isFlagged: false,
                hasAttachment: false,
                "Auto-Submitted: auto-generated\r\n");

            await SeedMessageAsync(
                store,
                "msg-protected-invoice",
                "billing@billing-alerts.example.net",
                "Your tax invoice #9011 and wire payment confirmation",
                "Please retain this invoice receipt for verification.",
                DateTimeOffset.UtcNow.AddDays(-3),
                isRead: false,
                isFlagged: true,
                hasAttachment: true,
                string.Empty);
        }

        private static async Task SeedMessageAsync(
            ILocalMailStore store,
            string id,
            string from,
            string subject,
            string body,
            DateTimeOffset date,
            bool isRead,
            bool isFlagged,
            bool hasAttachment,
            string extraHeaders)
        {
            var message = new MailMessage(
                new MailMessageSummary(
                    id,
                    "acct-1",
                    "acct-1-inbox",
                    from,
                    ["work@example.com"],
                    [],
                    subject,
                    body,
                    date,
                    isRead,
                    isFlagged,
                    hasAttachment,
                    $"thread-{id}",
                    $"provider-{id}"),
                body,
                $"<p>{body}</p>",
                [new MimePart("text/plain", null, body.Length, $"parts/{id}.txt")],
                [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, $"raw/{id}.eml", CancellationToken.None);
            var mime = $"From: {from}\r\nTo: work@example.com\r\nSubject: {subject}\r\n{extraHeaders}\r\n{body}";
            await store.SaveRawMimeAsync(id, new MemoryStream(Encoding.UTF8.GetBytes(mime)), CancellationToken.None);
            if (hasAttachment)
            {
                await store.SaveAttachmentAsync(
                    id,
                    $"{id}.pdf",
                    "application/pdf",
                    new MemoryStream("%PDF-1.4\n"u8.ToArray()),
                    CancellationToken.None);
            }
        }

        private static string CreateCanonicalTempDirectory(string prefix)
        {
            var baseDir = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS())
            {
                if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
                else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            }
            var path = Path.Combine(baseDir, prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteRoot(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

file static class CleaningGroupCandidateExtensions
{
    internal static string SignalSummaryOrSignals(this CleaningGroupCandidate group) =>
        string.Join(", ", group.Signals);
}
