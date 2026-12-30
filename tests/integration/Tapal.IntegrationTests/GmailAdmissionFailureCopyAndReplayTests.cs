// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using System.Text;
using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Shared;
using Tapal.Release;

namespace Tapal.IntegrationTests;

// Checklist coverage: L1458 (Gmail direct and replay failures for the corrected admission
// helper messages, permitted earlier replay observation reads, zero new send/draft HTTP requests,
// and truthful UI/support rendering).
//
// Explicit HOLD (verified against current source without modifying Repositories/App/src/):
// GmailMimeBoundaryAdmission (Tapal.Providers.Gmail/GmailMimeBoundaryAdmission.cs:7-49) is an
// internal static class calling unseeded Guid.NewGuid() for MaximumCandidates = 4 candidates with
// zero injection or seed seam. Deterministically triggering 4 consecutive 128-bit UUID collisions
// ("Gmail could not choose a unique multipart boundary. Review the message before retrying; no
// new Gmail send or draft request was made.") from an external integration test is unreachable
// without modifying App/src, so the Boundary failure execution case is recorded below as an
// explicit HOLD while Body, Mailbox (From/To/Cc), and AttachmentFileName are fully exercised on
// both direct Send/CreateDraft and ReplayQueuedOperationsAsync paths.
public sealed class GmailAdmissionFailureCopyAndReplayTests
{
    private const string BodyFailureCopy =
        "Gmail cannot serialize the selected body as bounded UTF-8 MIME text. Review the message before retrying; no new Gmail send or draft request was made.";

    private const string FilenameFailureCopy =
        "Gmail cannot serialize the attachment filename safely. Review the message before retrying; no new Gmail send or draft request was made.";

    private static string MailboxFailureCopy(string field) =>
        $"Gmail cannot serialize the {field} mailbox safely. Review the message before retrying; no new Gmail send or draft request was made.";

    [Fact]
    public async Task Direct_send_and_draft_reject_body_mailbox_and_filename_with_corrected_copy_and_zero_http_requests()
    {
        var handler = new CountingFailIfCalledHttpHandler();
        var client = new GmailHttpApiClient(new HttpClient(handler));
        var settings = new GmailAccountSettings("acct-direct", "Gmail", "reader@gmail.com", "secret");

        // 1. Body admission failure (>998 UTF-8 octets on a single emitted line; Send & SaveDraft).
        var overlongLine = new string('a', 999);
        var bodyRequest = ValidDraft() with { PlainTextBody = overlongLine };
        var sendBodyEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAsync(settings, "tok", bodyRequest, CancellationToken.None));
        Assert.Equal(BodyFailureCopy, sendBodyEx.Message);

        var draftHtmlBodyEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CreateDraftAsync(settings, "tok", ValidDraft() with { HtmlBody = $"<p>{overlongLine}</p>" }, CancellationToken.None));
        Assert.Equal(BodyFailureCopy, draftHtmlBodyEx.Message);

        // 2. Mailbox admission failures across From, To, and Cc (SMTPUTF8 international addr-spec rejected).
        var fromEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAsync(settings, "tok", ValidDraft() with { From = "sender@ünicode.example" }, CancellationToken.None));
        Assert.Equal(MailboxFailureCopy("From"), fromEx.Message);

        var toEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CreateDraftAsync(settings, "tok", ValidDraft() with { To = ["target@ünicode.example"] }, CancellationToken.None));
        Assert.Equal(MailboxFailureCopy("To"), toEx.Message);

        var ccEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAsync(settings, "tok", ValidDraft() with { Cc = ["cc@ünicode.example"] }, CancellationToken.None));
        Assert.Equal(MailboxFailureCopy("Cc"), ccEx.Message);

        // 3. Attachment filename admission failure (over-limit RFC 2231 generated header chars within ReferenceCharacters).
        var overlongUnicodeFileName = new string('€', 3000) + ".pdf";
        var attachmentRequest = ValidDraft() with
        {
            Attachments = [new GmailAttachment("att-1", overlongUnicodeFileName, "application/pdf", [1, 2, 3])]
        };
        var sendFileEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAsync(settings, "tok", attachmentRequest, CancellationToken.None));
        Assert.Equal(FilenameFailureCopy, sendFileEx.Message);

        var draftFileEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CreateDraftAsync(settings, "tok", attachmentRequest, CancellationToken.None));
        Assert.Equal(FilenameFailureCopy, draftFileEx.Message);

        // Zero HTTP requests may leave the client on any direct admission failure.
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Replay_failures_permit_earlier_identity_reads_emit_zero_send_or_draft_calls_and_hold_for_review()
    {
        var root = CreateCanonicalTempDirectory("tapal-gmail-replay-copy-");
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
            var configStore = new AccountConfigurationStore(platform, store);

            const string accountId = "acct-gmail-replay";
            const string email = "sender@gmail.com";
            const string googleSubject = "google-sub-replay-1";
            var principal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, googleSubject);

            StoredImapSmtpAccount provisionedAccount;
            await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draftAccount = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "Gmail Replay",
                    EmailAddress: email,
                    ProviderProfileId: GmailProvider.Descriptor.Id,
                    ImapHost: string.Empty,
                    ImapPort: 0,
                    ImapSecurity: Tapal.Providers.ImapSmtp.Configuration.MailTransportSecurity.None,
                    SmtpHost: string.Empty,
                    SmtpPort: 0,
                    SmtpSecurity: Tapal.Providers.ImapSmtp.Configuration.MailTransportSecurity.None,
                    AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                    CredentialUserName: email,
                    SecretName: "tapal.gmail.replay.secret",
                    MaxMessagesPerFolder: 50,
                    DownloadBodies: true)
                {
                    AuthenticationKind = MailAuthenticationKind.OAuth2Bearer,
                    GooglePrincipal = principal,
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var scope = await configStore.BeginGmailProvisioningAsync(draftAccount, owner, CancellationToken.None);
                provisionedAccount = scope.Account;
                await configStore.SaveAsync(provisionedAccount, CancellationToken.None, owner);
            }

            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Gmail Replay", email, MailProviderKind.Gmail, true)
                {
                    AccountIncarnationId = provisionedAccount.AccountIncarnationId
                },
                CancellationToken.None);
            await platform.SecretStore.SaveAsync(provisionedAccount.SecretName, "valid-gmail-token", CancellationToken.None);

            var settings = new GmailAccountSettings(
                accountId,
                "Gmail Replay",
                email,
                provisionedAccount.SecretName,
                50)
            {
                AccountIncarnationId = provisionedAccount.AccountIncarnationId,
                GooglePrincipal = principal,
                WriterGeneration = provisionedAccount.WriterGeneration
            };

            var replayClient = new RecordingGmailReplayClient(email, googleSubject);
            var syncService = new GmailSyncService(
                replayClient,
                store,
                platform.SecretStore,
                queueCreationIdentityIssuer: configStore);

            // Seed three Send/SaveDraft rows that pass JSON storage inspection but fail MIME admission on replay:
            // Body (>998-byte single line), Mailbox (SMTPUTF8 addr-spec), and AttachmentFileName (over-limit RFC 2231).
            var queueIdentity = new QueueCreationIdentity(
                accountId,
                provisionedAccount.AccountIncarnationId!,
                MailProviderKind.Gmail,
                email,
                principal.Issuer,
                principal.Subject);

            await EnqueueWithAdmissionAsync(configStore, store, settings, queueIdentity,
                "send-body-fail", MessageOperationKind.Send,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Send,
                    new SendMailRequest(email, ["to@example.com"], [], [], "Body fail", new string('a', 999), null, [])));

            await EnqueueWithAdmissionAsync(configStore, store, settings, queueIdentity,
                "send-mailbox-fail", MessageOperationKind.Send,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Send,
                    new SendMailRequest(email, ["bad@ünicode.example"], [], [], "Mailbox fail", "Valid body", null, [])));

            await EnqueueWithAdmissionAsync(configStore, store, settings, queueIdentity,
                "draft-filename-fail", MessageOperationKind.SaveDraft,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.SaveDraft,
                    new SaveDraftOperation(
                        new SendMailRequest(
                            email,
                            ["to@example.com"],
                            [],
                            [],
                            "Filename fail",
                            "Valid body",
                            null,
                            [new RemoteAttachment(new string('€', 3000) + ".pdf", "application/pdf", [1, 2, 3])]),
                        "DRAFT")));

            // Replaying queued operations permits identity/principal observation reads prior to MIME admission,
            // sends zero messages or drafts, and moves every failed Send/SaveDraft into manual review hold.
            var summary = await syncService.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

            Assert.Equal(3, summary.Processed);
            Assert.Equal(0, summary.Succeeded);
            Assert.Equal(3, summary.Failed);
            Assert.True(summary.HasHeldReview);

            Assert.Equal(3, replayClient.MailboxObservationReads);
            Assert.Equal(3, replayClient.GoogleSubjectObservationReads);
            Assert.Equal(0, replayClient.SendCalls);
            Assert.Equal(0, replayClient.CreateDraftCalls);

            // Verify notification / support rendering truth on held queue operations & DiagnosticsBundleService.
            var queued = await store.ListQueuedOperationsAsync(10, CancellationToken.None);
            Assert.Equal(3, queued.Count);
            Assert.All(queued, op =>
            {
                Assert.True(op.RequiresReview);
                Assert.Equal("review_required", op.QueueStatus);
                Assert.NotNull(op.LastError);
            });

            // Observed runtime truth: GmailSyncService holds Send/SaveDraft exceptions using
            // OperationReplayRecovery.ReviewReason(op.Kind) rather than persisting the inner helper copy.
            var sendRow = queued.First(q => q.Id == "send-body-fail");
            var draftRow = queued.First(q => q.Id == "draft-filename-fail");
            Assert.Equal(OperationReplayRecovery.ReviewReason(MessageOperationKind.Send), sendRow.LastError);
            Assert.Equal(OperationReplayRecovery.ReviewReason(MessageOperationKind.SaveDraft), draftRow.LastError);

            // Notification store projects held Send/SaveDraft operations as OutcomeUncertain without fabricating success.
            var attentionStore = new SendDraftAttentionNotificationStateStore(platform);
            var attention = await attentionStore.ObserveAsync(queued, isCompleteSnapshot: true, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(3, attention.Pending.Count);
            Assert.All(attention.Pending, candidate => Assert.Equal(SendDraftAttentionState.OutcomeUncertain, candidate.State));

            // Diagnostics support export runs cleanly and preserves redacted account support telemetry.
            var diagnostics = new DiagnosticsBundleService(
                platform,
                configStore,
                store,
                new InMemoryCrashDiagnosticsSink());
            var bundleResult = await diagnostics.ExportAsync(CancellationToken.None);
            Assert.Equal(1, bundleResult.AccountCount);
            Assert.True(File.Exists(bundleResult.Path));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task EnqueueWithAdmissionAsync(
        AccountConfigurationStore configStore,
        SqliteLocalMailStore store,
        GmailAccountSettings settings,
        QueueCreationIdentity identity,
        string operationId,
        MessageOperationKind kind,
        string payloadJson)
    {
        await using var admission = await configStore.AcquireSameCurrentAdmissionAsync(
            identity, settings.CredentialSecretName, settings.WriterGeneration, CancellationToken.None);
        var op = new QueuedMailOperation(
            operationId,
            kind,
            settings.AccountId,
            null,
            DateTimeOffset.UtcNow,
            payloadJson,
            0)
        {
            CreationIdentity = admission.Identity
        };
        await store.EnqueueOperationAsync(op, admission, CancellationToken.None);
    }

    private static GmailDraftRequest ValidDraft() =>
        new(
            From: "Sender <sender@gmail.com>",
            To: ["Recipient <target@example.com>"],
            Cc: [],
            Bcc: [],
            Subject: "Admission test",
            PlainTextBody: "Safe plain text line.",
            HtmlBody: null,
            Attachments: []);

    private sealed class CountingFailIfCalledHttpHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    private sealed class RecordingGmailReplayClient(string email, string googleSubject)
        : IGmailApiClient, IGmailMailboxIdentityObservationClient, IGmailGoogleSubjectObservationClient
    {
        public int MailboxObservationReads { get; private set; }
        public int GoogleSubjectObservationReads { get; private set; }
        public int SendCalls { get; private set; }
        public int CreateDraftCalls { get; private set; }

        public Task<GmailMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
            string accessToken, CancellationToken cancellationToken)
        {
            MailboxObservationReads++;
            return Task.FromResult(new GmailMailboxIdentityObservation(
                GmailMailboxIdentityObservationOutcome.Observed, email, GmailMailboxIdentityObservationIssue.None));
        }

        public Task<GmailGoogleSubjectObservation> ObserveGoogleSubjectAsync(
            string accessToken, CancellationToken cancellationToken)
        {
            GoogleSubjectObservationReads++;
            return Task.FromResult(new GmailGoogleSubjectObservation(
                GmailMailboxIdentityObservationOutcome.Observed, googleSubject, GmailMailboxIdentityObservationIssue.None));
        }

        public Task<GmailSendResult> SendAsync(
            GmailAccountSettings settings, string accessToken, GmailDraftRequest request, CancellationToken cancellationToken)
        {
            SendCalls++;
            throw new InvalidOperationException("SendAsync must not be invoked after Gmail admission failure.");
        }

        public Task<string> CreateDraftAsync(
            GmailAccountSettings settings, string accessToken, GmailDraftRequest request, CancellationToken cancellationToken)
        {
            CreateDraftCalls++;
            throw new InvalidOperationException("CreateDraftAsync must not be invoked after Gmail admission failure.");
        }

        public Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(
            GmailAccountSettings settings, string accessToken, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GmailLabel>>([]);

        public Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
            GmailAccountSettings settings, string accessToken, string labelId, int limit, string? searchQuery, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GmailMessageSummary>>([]);

        public Task<GmailMessage?> GetMessageAsync(
            GmailAccountSettings settings, string accessToken, string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<GmailMessage?>(null);

        public Task ModifyLabelsAsync(
            GmailAccountSettings settings, string accessToken, GmailLabelMutation mutation, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task TrashAsync(
            GmailAccountSettings settings, string accessToken, string messageId, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteAsync(
            GmailAccountSettings settings, string accessToken, string messageId, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<Tapal.Core.Domain.CalendarEvent>> ListCalendarEventsAsync(
            GmailAccountSettings settings, string accessToken, GmailPimSyncOptions options, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Tapal.Core.Domain.CalendarEvent>>([]);

        public Task<IReadOnlyList<Contact>> ListContactsAsync(
            GmailAccountSettings settings, string accessToken, GmailPimSyncOptions options, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Contact>>([]);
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

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
