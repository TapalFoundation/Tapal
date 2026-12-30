// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave45CleaningReplayAndSubscriptionsTests
{
    static Wave45CleaningReplayAndSubscriptionsTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1589 (CA-CURRENT-09): durable Cleaning batch persistence across restart,
    // exact-scope admission fences, finalized readback without control, and same-ID rewrite refusal.
    [Fact]
    public async Task Cleaning_operation_batch_store_preserves_restart_identity_and_refuses_rewrite_L1589()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-clean-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var batchStore = new CleaningOperationBatchStore(platform);
            var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
            var batchId = Guid.NewGuid().ToString("N");
            var writer = new QueueCreationIdentity("acct-w45-clean", "inc-w45-clean", MailProviderKind.ImapSmtp, "clean@example.com");
            var route = new MessageMoveExpectedRoute(
                "acct-w45-clean-inbox",
                WellKnownFolder.Inbox,
                "INBOX",
                "101",
                1u,
                WellKnownFolder.Archive,
                "Archive");

            var intent = new CleaningOperationBatchActiveIntent(
                Id: batchId,
                AdmittedAtUtc: now,
                GroupId: "group-w45-1",
                GroupTitle: "Weekly Updates",
                ActionKey: "move",
                ActionLabel: "Move to Archive",
                Items:
                [
                    new CleaningOperationBatchIntentItem(
                        "acct-w45-clean",
                        "msg-w45-c1",
                        nameof(MessageOperationKind.Archive),
                        "acct-w45-clean-archive",
                        null,
                        "Archive",
                        "Archive")
                    {
                        ExactMoveScopeVersion = 2,
                        ExpectedLocalIncarnationToken = "tok-w45-c1",
                        ExpectedMoveRoute = route,
                        ExpectsProviderReplay = true,
                        SelectedQueueWriterIdentity = writer
                    }
                ],
                SenderAddresses: [])
            {
                ApprovedAccountIds = ["acct-w45-clean"]
            };

            var admitted = await batchStore.AdmitNewExactMoveAsync(intent, CancellationToken.None);
            Assert.Equal(batchId, admitted.Id);

            // Re-open with a fresh store instance (simulated restart): active intent survives intact.
            var restartedStore = new CleaningOperationBatchStore(platform);
            var activeBeforeRestart = await restartedStore.ReadActiveIntentAsync(batchId, CancellationToken.None);
            Assert.NotNull(activeBeforeRestart);
            Assert.Equal(batchId, activeBeforeRestart!.Id);

            // Overlapping new batch ID for the same scope is refused while unresolved active intent exists.
            var overlappingId = intent with { Id = Guid.NewGuid().ToString("N") };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restartedStore.AdmitNewExactMoveAsync(overlappingId, CancellationToken.None));

            // Finalizing persists terminal batch receipt with Unconfirmed/CleanupHeld preserved and refuses rewrite.
            var finalized = await restartedStore.FinalizeAdmittedAsync(
                new CleaningOperationBatchRecord(
                    batchId,
                    now,
                    now.AddMinutes(1),
                    intent.GroupId,
                    intent.GroupTitle,
                    intent.ActionKey,
                    intent.ActionLabel,
                    CleaningOperationBatchState.Partial,
                    RequestedCount: 1,
                    CompletedCount: 0,
                    SkippedCount: 0,
                    FailedCount: 0,
                    Items:
                    [
                        new CleaningOperationBatchItem(
                            "msg-w45-c1",
                            "acct-w45-clean",
                            nameof(MessageOperationKind.Archive),
                            CleaningOperationItemState.EffectUnconfirmed,
                            "Local move effect unconfirmed while issuer cleanup held.",
                            null)
                    ])
                {
                    SourceAccountIds = ["acct-w45-clean"],
                    UnconfirmedCount = 1,
                    CleanupHeld = true
                },
                CancellationToken.None);

            Assert.True(finalized.CleanupHeld);
            Assert.Equal(1, finalized.UnconfirmedCount);
            // Unknown/CleanupHeld effects deliberately retain the overlap active-intent hold even after finalize.
            Assert.NotNull(await restartedStore.ReadActiveIntentAsync(batchId, CancellationToken.None));

            // Even after finalize, overlapping new batch ID on held scope refuses cleanly.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restartedStore.AdmitNewExactMoveAsync(overlappingId, CancellationToken.None));

            // Same-ID admission after terminal receipt refuses cleanly without rewriting history.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restartedStore.AdmitNewExactMoveAsync(intent, CancellationToken.None));

            var history = await restartedStore.ListRecentAsync(CancellationToken.None);
            Assert.Single(history, r => r.Id == batchId && r.CleanupHeld && r.UnconfirmedCount == 1);

            // A cleanly settled batch (UnconfirmedCount == 0, CleanupHeld == false) retires active intent while still refusing same-ID rewrite.
            var cleanBatchId = Guid.NewGuid().ToString("N");
            var cleanWriter = new QueueCreationIdentity("acct-w45-clean-2", "inc-w45-clean-2", MailProviderKind.ImapSmtp, "clean2@example.com");
            var cleanRoute = new MessageMoveExpectedRoute(
                "acct-w45-clean-2-inbox", WellKnownFolder.Inbox, "INBOX", "202", 1u, WellKnownFolder.Archive, "Archive");
            var cleanIntent = new CleaningOperationBatchActiveIntent(
                Id: cleanBatchId,
                AdmittedAtUtc: now,
                GroupId: "group-w45-2",
                GroupTitle: "Resolved Digest",
                ActionKey: "move",
                ActionLabel: "Move to Archive",
                Items:
                [
                    new CleaningOperationBatchIntentItem(
                        "acct-w45-clean-2", "msg-w45-c2", nameof(MessageOperationKind.Archive),
                        "acct-w45-clean-2-archive", null, "Archive", "Archive")
                    {
                        ExactMoveScopeVersion = 2,
                        ExpectedLocalIncarnationToken = "tok-w45-c2",
                        ExpectedMoveRoute = cleanRoute,
                        ExpectsProviderReplay = true,
                        SelectedQueueWriterIdentity = cleanWriter
                    }
                ],
                SenderAddresses: [])
            {
                ApprovedAccountIds = ["acct-w45-clean-2"]
            };
            await restartedStore.AdmitNewExactMoveAsync(cleanIntent, CancellationToken.None);
            await restartedStore.FinalizeAdmittedAsync(
                new CleaningOperationBatchRecord(
                    cleanBatchId, now, now.AddMinutes(1), cleanIntent.GroupId, cleanIntent.GroupTitle,
                    cleanIntent.ActionKey, cleanIntent.ActionLabel, CleaningOperationBatchState.Completed,
                    RequestedCount: 1, CompletedCount: 1, SkippedCount: 0, FailedCount: 0,
                    Items:
                    [
                        new CleaningOperationBatchItem(
                            "msg-w45-c2", "acct-w45-clean-2", nameof(MessageOperationKind.Archive),
                            CleaningOperationItemState.CompletedLocalOnly, "Local move committed.", null)
                    ])
                {
                    SourceAccountIds = ["acct-w45-clean-2"],
                    UnconfirmedCount = 0,
                    CleanupHeld = false
                },
                CancellationToken.None);
            Assert.Null(await restartedStore.ReadActiveIntentAsync(cleanBatchId, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restartedStore.AdmitNewExactMoveAsync(cleanIntent, CancellationToken.None));
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Requirement L3331 & L3405: unproven rows remain Unknown in Grouped MailingList view (never inferred
    // from filename, sender, or provider label), and over-64 KiB header observations remain Unknown.
    [Fact]
    public async Task Unproven_local_rows_remain_unknown_in_grouped_list_mode_L3331_and_L3405()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-unknown-rows-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w45-unproven";
            const string inboxId = "acct-w45-unproven-inbox";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Unknown Custody", "user@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            // Seed a plain row whose sender looks like a newsletter, but with NO published List-Id MIME header.
            var msg = new MailMessage(
                new MailMessageSummary(
                    "msg-no-list-header",
                    accountId,
                    inboxId,
                    "newsletter-list-digest@lists.example.org",
                    ["user@example.com"],
                    [],
                    "List-Id: fake-in-subject.example.org",
                    "Plain body without MIME List-Id",
                    DateTimeOffset.UtcNow.AddMinutes(-5),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: "thread-no-list",
                    ProviderMessageId: "201"),
                "Plain body without MIME List-Id",
                "<p>Plain body without MIME List-Id</p>",
                [],
                [],
                false);
            await store.UpsertMessageAsync(msg, null, CancellationToken.None);

            var listWindow = await ((IMailQueryWindowService)store).ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new FolderMailQueryWindowScope(accountId, inboxId)
                    {
                        InboxMode = InboxPresentationMode.Grouped,
                        GroupedDimension = InboxGroupingDimension.MailingList
                    },
                    TargetRawDepth: 50),
                CancellationToken.None);

            var item = Assert.Single(listWindow.Items);
            Assert.Equal(InboxClassificationSource.Unknown, item.MailingListEvidence.Source);
            Assert.Null(item.MailingListEvidence.ObservedListId);

            // Over-64 KiB synthetic header observation must not classify as verified list/one-click.
            var oversizedComment = new string('x', 70 * 1024);
            var oversizedMime =
                $"From: sender@lists.example.org\r\n" +
                $"List-Id: <news.example.org>\r\n" +
                $"X-Oversized: {oversizedComment}\r\n" +
                $"Subject: Oversized Header\r\n\r\nBody";
            var verdict = CleaningAssistantService.EvaluateAuthenticatedOneClickEligibility(
                oversizedMime,
                hasExplicitConsent: true);
            Assert.False(verdict.IsEligible);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Offline unit witness for L3430 (note-only: legacy CleaningMessageHeaders.HasOneClickUnsubscribe preserved).
    [Fact]
    public void EvaluateAuthenticatedOneClickEligibility_requires_dkim_h_coverage_and_explicit_consent()
    {
        const string signedRfc8058Mime =
            "From: newsletter@example.org\r\n" +
            "To: user@example.com\r\n" +
            "Subject: Weekly Update\r\n" +
            "List-Unsubscribe: <https://unsub.example.org/u?id=SECRET_TOK_99>, <mailto:unsub@example.org>\r\n" +
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
            "DKIM-Signature: v=1; a=rsa-sha256; c=relaxed/relaxed; d=example.org; s=sel1; h=from:subject:list-unsubscribe:list-unsubscribe-post; bh=AAAA; b=BBBB\r\n" +
            "\r\nHello world\r\n";

        // 1. Authentication-Results alone WITHOUT DKIM-Signature must fail closed.
        const string authResultsOnlyMime =
            "From: newsletter@example.org\r\n" +
            "To: user@example.com\r\n" +
            "Subject: Spoofed Auth Results\r\n" +
            "Authentication-Results: mx.example.com; dkim=pass header.d=example.org\r\n" +
            "List-Unsubscribe: <https://unsub.example.org/u?id=SECRET_TOK_99>\r\n" +
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
            "\r\nHello world\r\n";

        var noDkimSig = CleaningAssistantService.EvaluateAuthenticatedOneClickEligibility(
            authResultsOnlyMime,
            hasExplicitConsent: true,
            cryptographicSignatureAlreadyVerified: true);
        Assert.False(noDkimSig.IsEligible);
        Assert.False(noDkimSig.HasDkimHeaderCoverage);
        Assert.Equal("missing_dkim_signature", noDkimSig.RefusalReason);
        Assert.True(noDkimSig.PreservesManualWebFallback);
        Assert.DoesNotContain("SECRET_TOK_99", noDkimSig.RedactedTargetSummary, StringComparison.Ordinal);

        // 2. DKIM-Signature missing list-unsubscribe-post from h= tag must fail closed.
        const string incompleteHCoverageMime =
            "From: newsletter@example.org\r\n" +
            "To: user@example.com\r\n" +
            "Subject: Incomplete h tag\r\n" +
            "List-Unsubscribe: <https://unsub.example.org/u?id=SECRET_TOK_99>, <mailto:unsub@example.org>\r\n" +
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
            "DKIM-Signature: v=1; a=rsa-sha256; c=relaxed/relaxed; d=example.org; s=sel1; h=from:subject:list-unsubscribe; bh=AAAA; b=BBBB\r\n" +
            "\r\nHello world\r\n";

        var partialCoverage = CleaningAssistantService.EvaluateAuthenticatedOneClickEligibility(
            incompleteHCoverageMime,
            hasExplicitConsent: true,
            cryptographicSignatureAlreadyVerified: true);
        Assert.False(partialCoverage.IsEligible);
        Assert.False(partialCoverage.HasDkimHeaderCoverage);
        Assert.Equal("dkim_h_tag_missing_list_unsubscribe_coverage", partialCoverage.RefusalReason);
        Assert.True(partialCoverage.PreservesEditableMailtoFallback);

        // 3. Explicit user consent missing holds one-click while preserving L2/L3 fallbacks and redacting URLs.
        var noConsent = CleaningAssistantService.EvaluateAuthenticatedOneClickEligibility(
            signedRfc8058Mime,
            hasExplicitConsent: false,
            cryptographicSignatureAlreadyVerified: true);
        Assert.False(noConsent.IsEligible);
        Assert.True(noConsent.HasDkimHeaderCoverage);
        Assert.Equal("explicit_user_consent_required", noConsent.RefusalReason);
        Assert.True(noConsent.PreservesManualWebFallback);
        Assert.True(noConsent.PreservesEditableMailtoFallback);
        Assert.DoesNotContain("SECRET_TOK_99", noConsent.RedactedTargetSummary, StringComparison.Ordinal);

        // 4. Pre-verified cryptographic witness + explicit consent admits exact public HTTPS target.
        var verified = CleaningAssistantService.EvaluateAuthenticatedOneClickEligibility(
            signedRfc8058Mime,
            hasExplicitConsent: true,
            cryptographicSignatureAlreadyVerified: true);
        Assert.True(verified.IsEligible);
        Assert.True(verified.HasDkimHeaderCoverage);
        Assert.Equal("https://unsub.example.org/u?id=SECRET_TOK_99", verified.AdmittedTarget);
        Assert.DoesNotContain("SECRET_TOK_99", verified.RedactedTargetSummary, StringComparison.Ordinal);

        // 5. Missing DKIM public-key verifier when not pre-verified fails closed without assuming pass.
        var unverified = CleaningAssistantService.EvaluateAuthenticatedOneClickEligibility(
            signedRfc8058Mime,
            hasExplicitConsent: true,
            publicKeyLocator: null,
            cryptographicSignatureAlreadyVerified: false);
        Assert.False(unverified.IsEligible);
        Assert.Equal("offline_header_coverage_only_live_dkim_key_lookup_pending", unverified.RefusalReason);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}
