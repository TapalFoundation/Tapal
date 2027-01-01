// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal contributors.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Security;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave61PackagingCalendarAndFrameworkPrepUnitTests
{
    [Fact]
    public void Build_patched_avalonia_native_script_prefers_relocated_framework_notargets_and_owned_workdir_without_weakening_custody()
    {
        var root = RepositoryRoot();
        var scriptPath = Path.Combine(root, "scripts", "native", "build-patched-avalonia-native.sh");
        var script = File.ReadAllText(scriptPath);

        Assert.Contains("artifacts/native/source-inputs/microsoft.build.notargets", script, StringComparison.Ordinal);
        Assert.Contains("artifacts/native-source", script, StringComparison.Ordinal);
        Assert.Contains("admit_native_source_receipt", script, StringComparison.Ordinal);
        Assert.Contains("source_sdk_preflight", script, StringComparison.Ordinal);
        Assert.Contains("publish_native_source_pair", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/" + "Users/", script, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameworkWave31_lockstep_public_source_tokens_and_app_display_name_match_frozen_hashes()
    {
        const string expectedWave31PublicSourceSha256 =
            "182d5f87571302bc060bff151bfcd5660281f3716d98b53c1e1db70d55eff795";
        const string expectedWave31TokensSha256 =
            "75f6e6a4ae973c4622d500d299fe78c7809448becfc717072b198aa8029176dd";

        var root = RepositoryRoot();
        var publicSourcePath = Path.Combine(root, "scripts", "public-source.json");
        var publicSourceText = File.ReadAllText(publicSourcePath);
        Assert.DoesNotContain("/" + "Users/", publicSourceText, StringComparison.Ordinal);
        using var publicSourceDoc = JsonDocument.Parse(publicSourceText);
        Assert.Equal(
            expectedWave31PublicSourceSha256,
            publicSourceDoc.RootElement.GetProperty("frameworkControlSha256").GetString());

        var siblingFramework = Path.GetFullPath(Path.Combine(root, "..", "..", "..", "Framework"));
        var fwPublicSourcePath = Path.Combine(siblingFramework, "eng", "PublicSource.json");
        if (File.Exists(fwPublicSourcePath))
        {
            var fwPublicSourceSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fwPublicSourcePath)))
                .ToLowerInvariant();
            Assert.Equal(expectedWave31PublicSourceSha256, fwPublicSourceSha);
        }

        var fwTokensPath = Path.Combine(siblingFramework, "design", "tokens.json");
        if (File.Exists(fwTokensPath))
        {
            var fwTokensSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fwTokensPath)))
                .ToLowerInvariant();
            Assert.Equal(expectedWave31TokensSha256, fwTokensSha);
        }

        var frameworkPropsPath = Path.Combine(root, "build", "Tapal.Framework.props");
        var frameworkPropsText = File.ReadAllText(frameworkPropsPath);
        Assert.DoesNotContain("/" + "Users/", frameworkPropsText, StringComparison.Ordinal);
        var displayIndex = frameworkPropsText.IndexOf("<InnvtApplicationDisplayName", StringComparison.Ordinal);
        var enforceIndex = frameworkPropsText.IndexOf("<InnvtEnforceAppIdentity", StringComparison.Ordinal);
        var consumerImportIndex = frameworkPropsText.IndexOf("eng/Consumer.props", StringComparison.Ordinal);
        Assert.True(displayIndex >= 0 && enforceIndex >= 0 && consumerImportIndex > displayIndex && consumerImportIndex > enforceIndex);

        var frameworkPropsDoc = XDocument.Parse(frameworkPropsText);
        var displayElem = frameworkPropsDoc.Root!.Descendants("InnvtApplicationDisplayName").Single();
        var enforceElem = frameworkPropsDoc.Root!.Descendants("InnvtEnforceAppIdentity").Single();
        Assert.Equal("Tapal", displayElem.Value);
        Assert.Equal("true", enforceElem.Value);

        var desktopCsprojPath = Path.Combine(root, "src", "Tapal.Platform.Desktop", "Tapal.Platform.Desktop.csproj");
        var desktopCsprojText = File.ReadAllText(desktopCsprojPath);
        Assert.DoesNotContain("/" + "Users/", desktopCsprojText, StringComparison.Ordinal);
        var desktopDoc = XDocument.Parse(desktopCsprojText);
        Assert.Equal("Tapal", desktopDoc.Root!.Descendants("InnvtApplicationDisplayName").Single().Value);
    }

    [Fact]
    public void CalendarRsvpStateClassifier_maps_partstat_and_enforces_truthful_local_only_rsvp_receipts()
    {
        Assert.Equal("ACCEPTED", CalendarRsvpStateClassifier.ToPartStat(CalendarInviteResponse.Accept));
        Assert.Equal("TENTATIVE", CalendarRsvpStateClassifier.ToPartStat(CalendarInviteResponse.Tentative));
        Assert.Equal("DECLINED", CalendarRsvpStateClassifier.ToPartStat(CalendarInviteResponse.Decline));

        var now = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
        var exported = CalendarRsvpStateClassifier.CreateLocalReceipt(
            "evt-1", "  alice@example.test ", CalendarInviteResponse.Accept,
            CalendarRsvpDeliveryScope.LocalIcsExported, now);
        Assert.Equal("evt-1", exported.EventId);
        Assert.Equal("alice@example.test", exported.AttendeeEmail);
        Assert.Equal("ACCEPTED", exported.PartStat);
        Assert.False(exported.IsProviderAcknowledged);
        Assert.Contains("Local iMIP reply file exported", exported.Summary, StringComparison.Ordinal);

        var draft = CalendarRsvpStateClassifier.CreateLocalReceipt(
            "evt-2", "bob@example.test", CalendarInviteResponse.Tentative,
            CalendarRsvpDeliveryScope.LocalDraftPrepared, now);
        Assert.False(draft.IsProviderAcknowledged);
        Assert.Equal("TENTATIVE", draft.PartStat);
        Assert.Contains("draft prepared", draft.Summary, StringComparison.Ordinal);

        var recorded = CalendarRsvpStateClassifier.CreateLocalReceipt(
            "evt-3", "carol@example.test", CalendarInviteResponse.Decline,
            CalendarRsvpDeliveryScope.LocalOnlyNotSent, now);
        Assert.False(recorded.IsProviderAcknowledged);
        Assert.Equal("DECLINED", recorded.PartStat);

        Assert.Throws<ArgumentException>(() => CalendarRsvpStateClassifier.CreateLocalReceipt(
            "evt-1", "alice@example.test", CalendarInviteResponse.Accept,
            CalendarRsvpDeliveryScope.ProviderAcknowledged, now));
        Assert.Throws<ArgumentException>(() => CalendarRsvpStateClassifier.CreateLocalReceipt(
            "evt-1", "not-an-email", CalendarInviteResponse.Accept,
            CalendarRsvpDeliveryScope.LocalOnlyNotSent, now));
        Assert.Throws<ArgumentException>(() => CalendarRsvpStateClassifier.CreateLocalReceipt(
            "evt-1", new string('a', 4090) + "@example.test", CalendarInviteResponse.Accept,
            CalendarRsvpDeliveryScope.LocalOnlyNotSent, now));
    }

    [Fact]
    public void CalendarFreeBusyAggregator_merges_cross_account_busy_blocks_excludes_cancelled_and_free_and_computes_free_slots()
    {
        var dayStart = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
        var dayMidnight = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = new DateTimeOffset(2026, 12, 30, 18, 0, 0, TimeSpan.Zero);

        CalendarEvent MakeEvent(
            string id, int startHour, int endHour, string? availability = "Busy",
            string? exceptionKind = null, string? sourceAccountId = null) =>
            new(
                id,
                null,
                id,
                dayMidnight.AddHours(startHour),
                dayMidnight.AddHours(endHour),
                null,
                null,
                [],
                AvailabilityStatus: availability,
                RecurrenceExceptionKind: exceptionKind,
                SourceAccountId: sourceAccountId);

        var entries = new (CalendarEvent Event, string AccountScope, bool IsRecurrenceCancellation)[]
        {
            (MakeEvent("work-1", 9, 11), "acct-work", false),
            (MakeEvent("personal-overlap", 10, 12), "acct-personal", false),
            (MakeEvent("back-to-back", 14, 15), "acct-work", false),
            (MakeEvent("back-to-back-2", 15, 16), "acct-personal", false),
            (MakeEvent("cancelled-flag", 12, 13), "acct-work", true),
            (MakeEvent("cancelled-kind", 13, 14, exceptionKind: "Cancelled"), "acct-personal", false),
            (MakeEvent("free-event", 16, 17, availability: "Free"), "acct-work", false),
        };

        var summary = CalendarFreeBusyAggregator.Aggregate(entries, dayStart, dayEnd);

        Assert.Equal(4, summary.TotalBusyEvents);
        Assert.Equal(3, summary.ExcludedCancelledOrFreeCount);
        Assert.Equal(1, summary.CrossAccountOverlapCount);
        Assert.Equal(2, summary.BusyBlocks.Count);

        Assert.Equal(dayMidnight.AddHours(9), summary.BusyBlocks[0].StartsAt);
        Assert.Equal(dayMidnight.AddHours(12), summary.BusyBlocks[0].EndsAt);
        Assert.Equal(2, summary.BusyBlocks[0].OverlappingEventCount);
        Assert.Equal(["acct-personal", "acct-work"], summary.BusyBlocks[0].AccountScopes);

        Assert.Equal(dayMidnight.AddHours(14), summary.BusyBlocks[1].StartsAt);
        Assert.Equal(dayMidnight.AddHours(16), summary.BusyBlocks[1].EndsAt);

        Assert.Equal(3, summary.FreeSlots.Count);
        Assert.Equal(dayStart, summary.FreeSlots[0].StartsAt);
        Assert.Equal(dayMidnight.AddHours(9), summary.FreeSlots[0].EndsAt);
        Assert.Equal(dayMidnight.AddHours(12), summary.FreeSlots[1].StartsAt);
        Assert.Equal(dayMidnight.AddHours(14), summary.FreeSlots[1].EndsAt);
        Assert.Equal(dayMidnight.AddHours(16), summary.FreeSlots[2].StartsAt);
        Assert.Equal(dayEnd, summary.FreeSlots[2].EndsAt);
    }

    [Fact]
    public async Task FrameworkSecureStorageSecretStoreAdapter_roundtrips_secrets_honors_deny_latch_and_cancels_under_200ms_on_shutdown()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w61-fw-secrets-");
        try
        {
            var identity = new InnvtAppIdentity("tapal", "Tapal", "com.innvt.tapal", "Tapal");
            var masterKeyProvider = new InMemoryTestMasterKeyProvider();

            using (var adapter = FrameworkSecureStorageSecretStoreAdapter.CreateDesktop(
                identity, Path.Combine(tempRoot.FullName, "vault-ok"), masterKeyProvider, allowPosixFallback: false))
            {
                Assert.Equal(InnvtSecureStorageCustodyMode.CustomMasterKey, adapter.CustodyMode);
                Assert.Null(await adapter.ReadAsync("tapal.local-store.key", CancellationToken.None));

                var winner = await adapter.GetOrCreateAsync("tapal.local-store.key", "first-secret", CancellationToken.None);
                Assert.Equal("first-secret", winner);

                var second = await adapter.GetOrCreateAsync("tapal.local-store.key", "second-secret", CancellationToken.None);
                Assert.Equal("first-secret", second);

                await adapter.SaveAsync("tapal.oauth.token", "token-value", CancellationToken.None);
                Assert.Equal("token-value", await adapter.ReadAsync("tapal.oauth.token", CancellationToken.None));

                await adapter.DeleteAsync("tapal.oauth.token", CancellationToken.None);
                Assert.Null(await adapter.ReadAsync("tapal.oauth.token", CancellationToken.None));

                using var canceledCts = new CancellationTokenSource();
                canceledCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => adapter.ReadAsync("tapal.local-store.key", canceledCts.Token));

                var sw = Stopwatch.StartNew();
                adapter.BeginShutdown();
                Assert.True(adapter.IsShuttingDown);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => adapter.ReadAsync("tapal.local-store.key", CancellationToken.None));
                sw.Stop();
                Assert.True(sw.ElapsedMilliseconds < 200, $"Shutdown secret read rejection took {sw.ElapsedMilliseconds} ms.");
            }

            var denyKeyProvider = new InMemoryTestMasterKeyProvider { DenyAllOperations = true };
            using var deniedAdapter = FrameworkSecureStorageSecretStoreAdapter.CreateDesktop(
                identity, Path.Combine(tempRoot.FullName, "vault-denied"), denyKeyProvider, allowPosixFallback: false);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                () => deniedAdapter.SaveAsync("tapal.oauth.token", "secret", CancellationToken.None));
            Assert.True(deniedAdapter.IsKeychainAccessDenied);

            deniedAdapter.ResetDenyLatchForExplicitRetry();
            Assert.False(deniedAdapter.IsKeychainAccessDenied);
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
            {
                Directory.Delete(tempRoot.FullName, recursive: true);
            }
        }
    }

    private sealed class InMemoryTestMasterKeyProvider : IMasterKeyProvider
    {
        private readonly byte[] keyBytes = RandomNumberGenerator.GetBytes(MasterKeyOutcome.ExpectedMasterKeyBytes);
        private bool created;

        public bool DenyAllOperations { get; set; }
        public InnvtSecureStorageCustodyMode CustodyMode => InnvtSecureStorageCustodyMode.CustomMasterKey;

        public MasterKeyOutcome GetOrCreateMasterKey(InnvtAppIdentity identity, string accountName)
        {
            if (DenyAllOperations)
            {
                return MasterKeyOutcome.Denied(CustodyMode, MasterKeyCustodyStatus.UserDenied, -128, "Denied in test.");
            }

            created = true;
            return MasterKeyOutcome.Success(keyBytes, CustodyMode);
        }

        public MasterKeyOutcome TryReadMasterKey(InnvtAppIdentity identity, string accountName)
        {
            if (DenyAllOperations)
            {
                return MasterKeyOutcome.Denied(CustodyMode, MasterKeyCustodyStatus.UserDenied, -128, "Denied in test.");
            }

            return created
                ? MasterKeyOutcome.Success(keyBytes, CustodyMode)
                : MasterKeyOutcome.NotFound(CustodyMode);
        }

        public bool TryDeleteMasterKey(
            InnvtAppIdentity identity, string accountName, out MasterKeyCustodyStatus status, out int osStatus)
        {
            created = false;
            status = MasterKeyCustodyStatus.Success;
            osStatus = 0;
            return true;
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Tapal repository root.");
    }
}
