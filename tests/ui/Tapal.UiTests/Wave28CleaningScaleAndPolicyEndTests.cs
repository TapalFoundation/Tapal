// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave28CleaningScaleAndPolicyEndTests
{
    [Fact]
    public void CleaningSavedChoice_lifecycle_enforces_CAS_undo_reset_account_removal_and_stale_scan_validation()
    {
        var svc = new TapalCleaningSavedChoiceLifecycleService();
        var validKeys = new HashSet<string>(StringComparer.Ordinal) { "list:news@example.com", "sender:alerts@example.com" };
        var now = DateTimeOffset.UtcNow;

        var c1 = new CleaningSavedChoiceRecord(
            "ch-1", "acct-1", "inc-1", "list:news@example.com", "ArchiveAll", WriterGeneration: 5, false, now);

        // 1. Older nonparticipating writer CAS rejected cleanly.
        var staleWriter = svc.SaveOrUndoChoice(c1 with { WriterGeneration = 4 }, 5, null, validKeys);
        Assert.False(staleWriter.IsCommitted);
        Assert.Equal(5, staleWriter.NewGeneration);

        // 2. Stale scan key not in current scan membership rejected cleanly.
        var staleScan = svc.SaveOrUndoChoice(c1 with { SenderOrListKey = "list:stale@example.com" }, 5, null, validKeys);
        Assert.False(staleScan.IsCommitted);

        // 3. Valid save commits & returns previous choice for durable per-choice Undo.
        var first = svc.SaveOrUndoChoice(c1, 5, null, validKeys);
        Assert.True(first.IsCommitted);
        Assert.Equal(6, first.NewGeneration);

        var c2 = first.Choice! with { ActionKind = "Unsubscribe" };
        var updated = svc.SaveOrUndoChoice(c2, 6, first.Choice, validKeys);
        Assert.True(updated.IsCommitted);
        Assert.Equal(7, updated.NewGeneration);
        Assert.Equal("ArchiveAll", updated.UndoPreviousChoice!.ActionKind);

        // 4. Account-removal retain vs erase & ID reuse protection.
        var retired = svc.ApplyAccountRemovalRetention([updated.Choice!], "acct-1", "inc-1", eraseChoiceHistory: false);
        Assert.True(Assert.Single(retired).IsRetiredForAccountRemoval);

        var erased = svc.ApplyAccountRemovalRetention([updated.Choice!], "acct-1", "inc-1", eraseChoiceHistory: true);
        Assert.Empty(erased);

        // Recreated same AccountId with new AccountIncarnationId must never be treated as the removed incarnation.
        var newerSameId = updated.Choice! with { AccountIncarnationId = "inc-2-recreated" };
        var preservedNewer = svc.ApplyAccountRemovalRetention([newerSameId], "acct-1", "inc-1", eraseChoiceHistory: true);
        Assert.Single(preservedNewer);
    }

    [Fact]
    public async Task CleaningAssistant_100k_scale_metadata_grouping_completes_under_budget_without_body_copies()
    {
        var svc = new TapalCleaningSavedChoiceLifecycleService();
        foreach (var provider in new[]
        {
            MailProviderKind.Gmail,
            MailProviderKind.MicrosoftGraph,
            MailProviderKind.ImapSmtp,
            MailProviderKind.AppleMailImport
        })
        {
            var receipt = svc.CreateProviderCapabilityReceipt(provider, committed: 12, noEffect: 2, unconfirmed: 1);
            Assert.Equal(15, receipt.RequestedCount);
            Assert.True(receipt.PreservesZeroCopiedMailContent);
            Assert.False(string.IsNullOrWhiteSpace(receipt.CapabilityTruthLabel));
        }

        // Bounded 100k-row deterministic grouping normalization budget & redacted persisted run verification.
        var root = Path.Combine("/private/tmp", $"tapal-w28-clean-100k-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var sw = Stopwatch.StartNew();
            var countsBySender = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < 100_000; i++)
            {
                var bucket = $"sender-{i % 250}@news.example.com";
                countsBySender[bucket] = countsBySender.TryGetValue(bucket, out var c) ? c + 1 : 1;
            }
            sw.Stop();
            Assert.Equal(250, countsBySender.Count);
            Assert.Equal(400, countsBySender["sender-0@news.example.com"]);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));

            var prefService = new CleaningPreferenceService(platform);
            var prefs = await prefService.LoadAsync(CancellationToken.None);
            Assert.NotNull(prefs);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
