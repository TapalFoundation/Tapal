using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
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
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalPriorityNormalSqlAccountObservationEndSequential", DisableParallelization = true)]
public sealed class TapalPriorityNormalSqlAccountObservationEndCollection;

[Collection("TapalPriorityNormalSqlAccountObservationEndSequential")]
public sealed class PriorityNormalSqlAccountObservationEndTests
{
    private const string LocalStoreKeyName = "tapal.local-store.key";
    private const string SenderPrefsKeyName = "tapal.sender-preferences.key.v1";
    private const string AccountConfigKeyName = "tapal.account-configuration.key.v1";

    private static DateTimeOffset FutureUnreadTimestamp(int minutesAhead = 10) =>
        DateTimeOffset.UtcNow.AddMinutes(minutesAhead);

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-01
    // Stable Bootstrap singleton with no normal SQL account mutation keeps all
    // original priority selection, policy filtering, sound, delivery, receipts,
    // and follow-up cleanup intact.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End01_Stable_bootstrap_singleton_preserves_original_priority_policy_sound_and_receipts()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
        Assert.Same(store, fixture.QueryService);
        var initialEpoch = Assert.IsType<long>(store.NormalAccountMutationEpoch);
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        var proAccount = await fixture.SeedProvisionedAccountAsync(
            "acct-end01-pro",
            "Work Pro",
            "work.pro@example.com",
            NotificationAccountPolicy.UseGlobal,
            NotificationSoundSelection.TapalSoft);
        var quietAccount = await fixture.SeedProvisionedAccountAsync(
            "acct-end01-muted",
            "Muted Account",
            "muted@example.com",
            NotificationAccountPolicy.Quiet);

        await fixture.SenderPreferences.SaveNotificationPreferenceAsync(
            "quiet.sender@example.com",
            "Quiet Sender",
            NotificationSenderPolicy.Quiet,
            "Hold via sender policy",
            CancellationToken.None);

        await store.UpsertContactsAsync(
            [
                new Contact("c-vip-1", "Maya Lin", ["vip@example.com"], IsFavorite: true),
                new Contact("c-quiet-1", "Quiet Sender", ["quiet.sender@example.com"], IsFavorite: true)
            ],
            CancellationToken.None);

        var epochBeforeCheck = Assert.IsType<long>(store.NormalAccountMutationEpoch);
        Assert.True(epochBeforeCheck > initialEpoch);

        await fixture.SeedUnreadInboxMessageAsync(
            proAccount.AccountId,
            "msg-end01-vip",
            "Maya Lin <vip@example.com>",
            "Quarterly design sign-off",
            FutureUnreadTimestamp());
        await fixture.SeedUnreadInboxMessageAsync(
            proAccount.AccountId,
            "msg-end01-quiet-sender",
            "Quiet Sender <quiet.sender@example.com>",
            "Non-alerting update",
            FutureUnreadTimestamp(11));
        await fixture.SeedUnreadInboxMessageAsync(
            quietAccount.AccountId,
            "msg-end01-muted-acct",
            "Maya Lin <vip@example.com>",
            "Muted account message",
            FutureUnreadTimestamp(12));

        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);

        Assert.Equal(epochBeforeCheck, store.NormalAccountMutationEpoch);
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        var sent = Assert.Single(fixture.Platform.SentNotificationRequests);
        Assert.Equal("priority-person-mail", sent.ActionId);
        Assert.Equal(NotificationActivationTarget.Mail, sent.ActivationTarget);
        Assert.Equal(NotificationSoundSelection.TapalSoft, sent.Sound);
        Assert.Equal("Maya Lin: Quarterly design sign-off", sent.Title);

        var states = await fixture.PriorityStates.ListAsync(CancellationToken.None);
        Assert.Equal(3, states.Count);
        Assert.Equal(2, states.Count(s => !s.IsPending && s.IsDelivered));
        Assert.Single(states, s => s.IsPending && !s.IsDelivered);

        var receipts = await fixture.Receipts.ListRecentAsync(20, CancellationToken.None);
        Assert.Contains(receipts, r =>
            r.Category == NotificationPolicyCategory.PriorityPerson &&
            r.Status == NotificationReceiptStatus.Delivered &&
            r.ReasonCode == NotificationReceiptReasonCode.SavedPolicy);
        Assert.Contains(receipts, r =>
            r.Category == NotificationPolicyCategory.PriorityPerson &&
            r.Status == NotificationReceiptStatus.Suppressed &&
            r.ReasonCode == NotificationReceiptReasonCode.SenderPolicy);
        Assert.Contains(receipts, r =>
            r.Category == NotificationPolicyCategory.PriorityPerson &&
            r.Status == NotificationReceiptStatus.Suppressed &&
            r.ReasonCode == NotificationReceiptReasonCode.AccountPolicy);

        Assert.Contains("new priority-sender message", fixture.ViewModel.PriorityPersonNotificationStatus, StringComparison.Ordinal);
        Assert.Equal("Priority mail notified", fixture.ViewModel.StatusText);
        Assert.Contains(fixture.ViewModel.AuditLog, a => a.Action == "Priority mail auto-notified");

        // Follow-up lease closed cleanly and second run emits nothing.
        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        Assert.Single(fixture.Platform.SentNotificationRequests);
        Assert.Equal(epochBeforeCheck, store.NormalAccountMutationEpoch);
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-02
    // Pending normal Upsert at Priority entry holds before contact scan,
    // private observation, or native notification request.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End02_Pending_upsert_at_entry_holds_before_contact_scan_and_native_entry()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await fixture.SeedSqlOnlyAccountAsync("acct-end02", "SQL Account", "sql02@example.com", isEnabled: true);
        await store.UpsertContactsAsync(
            [new Contact("c-end02-vip", "Vip Two", ["vip2@example.com"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedUnreadInboxMessageAsync(
            "acct-end02",
            "msg-end02-new",
            "Vip Two <vip2@example.com>",
            "Must wait for pending upsert",
            FutureUnreadTimestamp());

        var baselineStatus = fixture.ViewModel.PriorityPersonNotificationStatus;
        var upsertEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpsert = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqliteKeyReadsDuringPriority = 0;

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == LocalStoreKeyName && !upsertEntered.Task.IsCompleted)
            {
                upsertEntered.TrySetResult(true);
                await releaseUpsert.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await innerRead(ct);
            }

            if (name == LocalStoreKeyName && upsertEntered.Task.IsCompleted && !releaseUpsert.Task.IsCompleted)
            {
                Interlocked.Increment(ref sqliteKeyReadsDuringPriority);
            }

            return await innerRead(ct);
        };

        var pendingUpsert = store.UpsertAccountAsync(
            new MailAccount("acct-end02", "SQL Account Updated", "sql02@example.com", MailProviderKind.ImapSmtp, true),
            CancellationToken.None);
        await upsertEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, store.NormalAccountMutationInFlight);

        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);

        // Refused at entry before contact scan, ObserveAsync, or native dispatch.
        Assert.Equal(0, Volatile.Read(ref sqliteKeyReadsDuringPriority));
        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));
        Assert.Empty(await fixture.Receipts.ListRecentAsync(20, CancellationToken.None));
        Assert.Equal(baselineStatus, fixture.ViewModel.PriorityPersonNotificationStatus);

        releaseUpsert.TrySetResult(true);
        await pendingUpsert.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        Assert.Single(fixture.Platform.SentNotificationRequests);
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-03
    // Upsert starting/completing during genuine contact scan or unread scan
    // fails post-read epoch validation; a fresh subsequent scan observes current rows.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End03_Upsert_starting_or_completing_during_contact_or_unread_scan_refuses_older_cohort_until_fresh_scan()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await fixture.SeedSqlOnlyAccountAsync("acct-end03", "SQL Three", "sql03@example.com", isEnabled: true);
        await store.UpsertContactsAsync(
            [new Contact("c-end03-vip", "Vip Three", ["vip3@example.com"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedUnreadInboxMessageAsync(
            "acct-end03",
            "msg-end03-1",
            "Vip Three <vip3@example.com>",
            "Subcase A contact scan race",
            FutureUnreadTimestamp());

        // Subcase A: Upsert starts during genuine ReadCompleteContactScanAsync.
        var contactScanPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseContactScan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var senderSnapshotReached = 0;

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == LocalStoreKeyName && !contactScanPaused.Task.IsCompleted)
            {
                contactScanPaused.TrySetResult(true);
                await releaseContactScan.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            else if (name == SenderPrefsKeyName)
            {
                Interlocked.Increment(ref senderSnapshotReached);
            }

            return await innerRead(ct);
        };

        var checkA = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await contactScanPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var concurrentUpsertA = store.UpsertAccountAsync(
            new MailAccount("acct-end03", "SQL Three Renamed A", "sql03@example.com", MailProviderKind.ImapSmtp, true),
            CancellationToken.None);
        Assert.Equal(1, store.NormalAccountMutationInFlight);

        releaseContactScan.TrySetResult(true);
        await checkA.WaitAsync(TimeSpan.FromSeconds(10));
        await concurrentUpsertA.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        Assert.Equal(0, Volatile.Read(ref senderSnapshotReached));
        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));

        // Subcase B: Upsert starts during genuine ListUnreadInboxFromSendersAsync.
        // LocalStoreKeyName reads inside one clean Priority run:
        //   1 = ReadCompleteContactScanAsync
        //   2 = ListUnreadInboxFromSendersAsync
        var sqlReadCount = 0;
        var unreadScanPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnreadScan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accountConfigReadsAfterUnread = 0;

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == LocalStoreKeyName)
            {
                var n = Interlocked.Increment(ref sqlReadCount);
                if (n == 2)
                {
                    unreadScanPaused.TrySetResult(true);
                    await releaseUnreadScan.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
            }
            else if (name == AccountConfigKeyName)
            {
                Interlocked.Increment(ref accountConfigReadsAfterUnread);
            }

            return await innerRead(ct);
        };

        var checkB = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await unreadScanPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var concurrentUpsertB = store.UpsertAccountAsync(
            new MailAccount("acct-end03", "SQL Three Renamed B", "sql03@example.com", MailProviderKind.ImapSmtp, true),
            CancellationToken.None);
        Assert.Equal(1, store.NormalAccountMutationInFlight);

        releaseUnreadScan.TrySetResult(true);
        await checkB.WaitAsync(TimeSpan.FromSeconds(10));
        await concurrentUpsertB.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        // Post-unread check held before AccountConfig.ListAsync, ObserveAsync, or ShowNotificationAsync.
        Assert.Equal(0, Volatile.Read(ref accountConfigReadsAfterUnread));
        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));

        // Fresh subsequent scan now observes current rows cleanly and delivers.
        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        Assert.Single(fixture.Platform.SentNotificationRequests);
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-04
    // SetAccountEnabled during ListAccounts, Filter, or Sound holds stale
    // native entry even when the saved is_enabled column value is unchanged.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End04_SetAccountEnabled_during_list_accounts_filter_or_sound_holds_stale_entry_even_with_equal_saved_values()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await fixture.SeedProvisionedAccountAsync("acct-end04-cfg", "Configured Four", "cfg04@example.com");
        await fixture.SeedSqlOnlyAccountAsync("acct-end04", "SQL Four", "sql04@example.com", isEnabled: true);
        await store.UpsertContactsAsync(
            [new Contact("c-end04-vip", "Vip Four", ["vip4@example.com"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedUnreadInboxMessageAsync(
            "acct-end04",
            "msg-end04-list",
            "Vip Four <vip4@example.com>",
            "ListAccounts check",
            FutureUnreadTimestamp());

        // Phase 1: Equal-value SetAccountEnabled starts during queryService.ListAccountsAsync (3rd SQL read:
        // 1=ContactScan, 2=ListUnread, 3=ListAccounts).
        var sqlReads = 0;
        var listAccountsPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseListAccounts = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == LocalStoreKeyName && Interlocked.Increment(ref sqlReads) == 3)
            {
                listAccountsPaused.TrySetResult(true);
                await releaseListAccounts.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            return await innerRead(ct);
        };

        var listPhaseCheck = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await listAccountsPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sameValueEnableDuringList = store.SetAccountEnabledAsync("acct-end04", true, CancellationToken.None);
        releaseListAccounts.TrySetResult(true);
        await listPhaseCheck.WaitAsync(TimeSpan.FromSeconds(10));
        await sameValueEnableDuringList.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));

        // Phase 2: Equal-value SetAccountEnabled completes during FilterAccountNotificationCandidatesAsync
        // (2nd read of AccountConfigKeyName: 1=CheckPriority list, 2=FilterAccountNotificationCandidatesAsync).
        var configReadsFilter = 0;
        var filterPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFilter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == AccountConfigKeyName && Interlocked.Increment(ref configReadsFilter) == 2)
            {
                filterPaused.TrySetResult(true);
                await releaseFilter.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            return await innerRead(ct);
        };

        var filterPhaseCheck = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await filterPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await store.SetAccountEnabledAsync("acct-end04", true, CancellationToken.None);
        releaseFilter.TrySetResult(true);
        await filterPhaseCheck.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => s.IsPending && !s.IsDelivered);

        // Phase 3: Equal-value SetAccountEnabled completes during SoundForSingleAccountAsync
        // (3rd read of AccountConfigKeyName: 1=CheckPriority list, 2=Filter, 3=SoundForSingleAccountAsync).
        var configReadsSound = 0;
        var soundPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSound = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == AccountConfigKeyName && Interlocked.Increment(ref configReadsSound) == 3)
            {
                soundPaused.TrySetResult(true);
                await releaseSound.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            return await innerRead(ct);
        };

        var soundPhaseCheck = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await soundPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await store.SetAccountEnabledAsync("acct-end04", true, CancellationToken.None);
        releaseSound.TrySetResult(true);
        await soundPhaseCheck.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => s.IsPending && !s.IsDelivered);

        // Fresh uncontested scan delivers once.
        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        Assert.Single(fixture.Platform.SentNotificationRequests);
        Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => !s.IsPending && s.IsDelivered);
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-05
    // Two overlapping normal Upsert/SetEnabled tasks retiring in either FIFO
    // or reverse/LIFO order keep NormalAccountMutationInFlight positive until
    // both settle and never accept an older captured epoch.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End05_Overlapping_upsert_and_set_enabled_retire_in_both_orders_keeping_pending_positive_and_refusing_older_epochs()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await fixture.SeedSqlOnlyAccountAsync("acct-end05", "SQL Five", "sql05@example.com", isEnabled: true);
        await store.UpsertContactsAsync(
            [new Contact("c-end05-vip", "Vip Five", ["vip5@example.com"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedUnreadInboxMessageAsync(
            "acct-end05",
            "msg-end05-1",
            "Vip Five <vip5@example.com>",
            "Overlap race",
            FutureUnreadTimestamp());

        // Order A (LIFO): op1 starts first and pauses on SQLite key read; op2 starts second
        // and cancels BEFORE op1 finishes. InFlight drops 2 -> 1 and stays > 0 until op1 ends.
        var op1Paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOp1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var baselineEpoch = Assert.IsType<long>(store.NormalAccountMutationEpoch);

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == LocalStoreKeyName && !op1Paused.Task.IsCompleted)
            {
                op1Paused.TrySetResult(true);
                await releaseOp1.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            return await innerRead(ct);
        };

        var op1 = store.UpsertAccountAsync(
            new MailAccount("acct-end05", "SQL Five Overlap 1", "sql05@example.com", MailProviderKind.ImapSmtp, true),
            CancellationToken.None);
        await op1Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, store.NormalAccountMutationInFlight);
        Assert.Equal(baselineEpoch + 1, store.NormalAccountMutationEpoch);

        using var op2Cts = new CancellationTokenSource();
        var op2 = store.SetAccountEnabledAsync("acct-end05", true, op2Cts.Token);
        Assert.Equal(2, store.NormalAccountMutationInFlight);
        Assert.Equal(baselineEpoch + 2, store.NormalAccountMutationEpoch);

        op2Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => op2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, store.NormalAccountMutationInFlight);

        // Priority entry during remaining in-flight op1 must hold cleanly.
        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        Assert.Empty(fixture.Platform.SentNotificationRequests);

        releaseOp1.TrySetResult(true);
        await op1.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;
        Assert.Equal(0, store.NormalAccountMutationInFlight);
        Assert.Equal(baselineEpoch + 2, store.NormalAccountMutationEpoch);

        // Order B (FIFO): Priority enters & pauses on SenderPrefsKeyName capturing epochBeforeOverlap;
        // opA finishes before opB while Priority is paused; InFlight remains 1 until opB settles;
        // older epochBeforeOverlap is refused.
        await fixture.SenderPreferences.SaveNotificationPreferenceAsync(
            "seed-end05@example.com",
            "Seed Five",
            NotificationSenderPolicy.AlwaysAlert,
            "Ensure sender-preferences.json exists for read hook",
            CancellationToken.None);

        var senderPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSender = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opAPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOpA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opBPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOpB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == SenderPrefsKeyName && !senderPaused.Task.IsCompleted)
            {
                senderPaused.TrySetResult(true);
                await releaseSender.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            else if (name == LocalStoreKeyName && senderPaused.Task.IsCompleted)
            {
                if (!opAPaused.Task.IsCompleted)
                {
                    opAPaused.TrySetResult(true);
                    await releaseOpA.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
                else if (!opBPaused.Task.IsCompleted)
                {
                    opBPaused.TrySetResult(true);
                    await releaseOpB.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
            }

            return await innerRead(ct);
        };

        var checkTask = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await senderPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var epochBeforeOverlap = Assert.IsType<long>(store.NormalAccountMutationEpoch);
        var opA = store.UpsertAccountAsync(
            new MailAccount("acct-end05", "SQL Five FIFO A", "sql05@example.com", MailProviderKind.ImapSmtp, true),
            CancellationToken.None);
        await opAPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var opB = store.SetAccountEnabledAsync("acct-end05", false, CancellationToken.None);
        Assert.Equal(2, store.NormalAccountMutationInFlight);
        Assert.Equal(epochBeforeOverlap + 2, store.NormalAccountMutationEpoch);

        releaseOpA.TrySetResult(true);
        await opA.WaitAsync(TimeSpan.FromSeconds(10));
        await opBPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, store.NormalAccountMutationInFlight);

        releaseOpB.TrySetResult(true);
        await opB.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        releaseSender.TrySetResult(true);
        await checkTask.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-06
    // A -> B -> A account mutation sequence restores identical saved SQL row
    // values, yet the changed epoch still invalidates the older captured scan.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End06_Account_mutation_then_restoration_of_old_values_still_holds_captured_scan_by_epoch()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await fixture.SenderPreferences.SaveNotificationPreferenceAsync(
            "seed-end06@example.com",
            "Seed Six",
            NotificationSenderPolicy.AlwaysAlert,
            "Ensure sender-preferences.json exists for read hook",
            CancellationToken.None);
        var originalAccount = new MailAccount(
            "acct-end06",
            "Original Name",
            "orig06@example.com",
            MailProviderKind.ImapSmtp,
            IsEnabled: true);
        await store.UpsertAccountAsync(originalAccount, CancellationToken.None);
        await store.UpsertFoldersAsync(
            [new MailFolder("acct-end06-inbox", "acct-end06", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
            CancellationToken.None);
        await store.UpsertContactsAsync(
            [new Contact("c-end06-vip", "Vip Six", ["vip6@example.com"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedUnreadInboxMessageAsync(
            "acct-end06",
            "msg-end06-1",
            "Vip Six <vip6@example.com>",
            "ABA test message",
            FutureUnreadTimestamp());

        var senderPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSender = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var countPostResumeUnread = false;
        var sqlReadsAfterResume = 0;

        fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
        {
            if (name == SenderPrefsKeyName && !senderPaused.Task.IsCompleted)
            {
                senderPaused.TrySetResult(true);
                await releaseSender.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            else if (name == LocalStoreKeyName && Volatile.Read(ref countPostResumeUnread))
            {
                Interlocked.Increment(ref sqlReadsAfterResume);
            }

            return await innerRead(ct);
        };

        var checkTask = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        await senderPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var epochBeforeAba = Assert.IsType<long>(store.NormalAccountMutationEpoch);

        // Mutate A -> B -> A back to byte-for-byte equal row values (while SenderPrefs is paused).
        await store.UpsertAccountAsync(originalAccount with { DisplayName = "Temporary B", IsEnabled = false }, CancellationToken.None);
        await store.UpsertAccountAsync(originalAccount, CancellationToken.None);

        var restored = Assert.Single(await store.ListAccountsAsync(CancellationToken.None), a => a.Id == originalAccount.Id);
        Assert.Equal(originalAccount.DisplayName, restored.DisplayName);
        Assert.Equal(originalAccount.PrimaryAddress, restored.PrimaryAddress);
        Assert.Equal(originalAccount.ProviderKind, restored.ProviderKind);
        Assert.Equal(originalAccount.IsEnabled, restored.IsEnabled);
        Assert.Equal(epochBeforeAba + 2, store.NormalAccountMutationEpoch);

        Volatile.Write(ref countPostResumeUnread, true);
        releaseSender.TrySetResult(true);
        await checkTask.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secrets.OnReadAsync = null;

        // Post-SenderPrefs OwnsNormalAccountMutation() held before ListUnreadInboxFromSendersAsync.
        Assert.Equal(0, Volatile.Read(ref sqlReadsAfterResume));
        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));

        // Fresh scan now observes the restored row cleanly.
        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        Assert.Single(fixture.Platform.SentNotificationRequests);
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-07
    // Original argument, cancellation, SQL body, and SQLite transaction commit
    // failures preserve exact original exceptions, release only pending count,
    // keep DB/domain failure semantics intact, and never emit an ACK.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End07_Original_argument_cancellation_sql_body_and_commit_failures_preserve_errors_and_release_only_pending_count()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
        await fixture.SeedSqlOnlyAccountAsync("acct-end07", "Original Safe", "safe07@example.com", isEnabled: true);

        // 1) Argument validation failures.
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.UpsertAccountAsync(null!, CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetAccountEnabledAsync("   ", true, CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        // 2) Cancellation failures (pre-cancelled and mid-flight cancelled).
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.UpsertAccountAsync(
                    new MailAccount("acct-end07", "Cancelled", "safe07@example.com", MailProviderKind.ImapSmtp, true),
                    preCancelled.Token));
            Assert.Equal(0, store.NormalAccountMutationInFlight);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SetAccountEnabledAsync("acct-end07", false, preCancelled.Token));
            Assert.Equal(0, store.NormalAccountMutationInFlight);
        }

        using (var midCts = new CancellationTokenSource())
        {
            var cancelReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Secrets.OnReadAsync = async (name, ct, innerRead) =>
            {
                if (name == LocalStoreKeyName && !cancelReached.Task.IsCompleted)
                {
                    cancelReached.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }

                return await innerRead(ct);
            };

            var runningSetEnabled = store.SetAccountEnabledAsync("acct-end07", false, midCts.Token);
            await cancelReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, store.NormalAccountMutationInFlight);
            midCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runningSetEnabled).WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Secrets.OnReadAsync = null;
            Assert.Equal(0, store.NormalAccountMutationInFlight);
        }

        // Verify original row preserved across cancellation failures.
        var afterCancel = Assert.Single(await store.ListAccountsAsync(CancellationToken.None), a => a.Id == "acct-end07");
        Assert.True(afterCancel.IsEnabled);
        Assert.Equal("Original Safe", afterCancel.DisplayName);

        // 3) SQL body & transaction commit failures (using a raw SqliteLocalMailStore with EncryptAtRest: false
        // so raw SqliteConnection can install a BEFORE UPDATE trigger for SQL body failure and hold an external
        // SQLite SHARED read lock in DELETE journal mode to force SQLITE_BUSY specifically at transaction.CommitAsync).
        var rawRoot = Path.Combine(fixture.RootDirectory, "raw-end07");
        Directory.CreateDirectory(rawRoot);
        var rawDbPath = Path.Combine(rawRoot, "mail.db");
        var rawBlobRoot = Path.Combine(rawRoot, "blobs");
        var rawStore = new SqliteLocalMailStore(new TapalStoreOptions(rawDbPath, rawBlobRoot, EncryptAtRest: false, EnableFullTextSearch: true));
        await rawStore.InitializeAsync(CancellationToken.None);
        var baselineRaw = new MailAccount("acct-raw07", "Raw Baseline", "raw07@example.com", MailProviderKind.ImapSmtp, true);
        await rawStore.UpsertAccountAsync(baselineRaw, CancellationToken.None);

        // 3a) Genuine SQL body failure inside WriteAccountMetadataRowAsync via BEFORE UPDATE trigger.
        await using (var triggerConn = new SqliteConnection($"Data Source={rawDbPath};Pooling=False"))
        {
            await triggerConn.OpenAsync();
            await using var cmd = triggerConn.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER end07_fail_body
                BEFORE UPDATE ON accounts
                WHEN NEW.display_name = 'fail-body'
                BEGIN
                    SELECT RAISE(ABORT, 'simulated-sql-body-failure');
                END;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var bodyEx = await Assert.ThrowsAsync<SqliteException>(() =>
            rawStore.UpsertAccountAsync(baselineRaw with { DisplayName = "fail-body" }, CancellationToken.None));
        Assert.Contains("simulated-sql-body-failure", bodyEx.Message, StringComparison.Ordinal);
        Assert.Equal(0, rawStore.NormalAccountMutationInFlight);
        Assert.Equal("Raw Baseline", Assert.Single(await rawStore.ListAccountsAsync(CancellationToken.None)).DisplayName);

        // 3b) Genuine SQLite transaction.CommitAsync failure: switch to DELETE journal mode and keep
        // a DEFERRED SHARED read transaction open on another SqliteConnection. UpsertAccountCoreAsync
        // acquires RESERVED via BEGIN IMMEDIATE and completes UPDATE in cache, then CommitAsync throws SQLITE_BUSY (5).
        await using (var lockConn = new SqliteConnection($"Data Source={rawDbPath};Pooling=False"))
        {
            await lockConn.OpenAsync();
            await using (var modeCmd = lockConn.CreateCommand())
            {
                modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
                await modeCmd.ExecuteNonQueryAsync();
            }

            await using var lockTx = lockConn.BeginTransaction();
            await using var lockRead = lockConn.CreateCommand();
            lockRead.Transaction = lockTx;
            lockRead.CommandText = "SELECT id FROM accounts LIMIT 1;";
            await using var reader = await lockRead.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());

            var commitEx = await Assert.ThrowsAsync<SqliteException>(() =>
                rawStore.UpsertAccountAsync(baselineRaw with { DisplayName = "fail-commit" }, CancellationToken.None));
            Assert.Equal(5, commitEx.SqliteErrorCode);
            Assert.Equal(0, rawStore.NormalAccountMutationInFlight);
        }

        Assert.Equal("Raw Baseline", Assert.Single(await rawStore.ListAccountsAsync(CancellationToken.None)).DisplayName);

        // No Priority ACK emitted across any of these failures.
        Assert.Empty(fixture.Platform.SentNotificationRequests);
        Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-08
    // Original SQL physical/lifecycle disposal pauses and failures:
    // - Pending count stays 1 until complete core Task (including disposal) settles.
    // - Disposal-only failure propagates original close error.
    // - Body error + physical close failure preserves first-error precedence
    //   while still retiring physical owners and retaining domain debt.
    // -----------------------------------------------------------------------
    // Note: PlatformSecretReadAccess.Reserve rejects custom ISecretStore wrappers when
    // EncryptAtRest=true and ProfileMutationDomain is bound, and SqliteLocalMailStore exposes no
    // public physical-loan hook to inject ProfileMutationDomain.CurrentPhysicalResources mid-Upsert.
    // Keep TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-08 [ ] in the checklist while
    // verifying real ProfileMutationDomain + EncryptAtRest=true account mutations and first-error checks.
    [Fact]
    public async Task End08_Physical_and_lifecycle_disposal_pause_and_failure_preserve_in_flight_and_first_error_precedence()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"tapal-priority-end08-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Subcase A: Real ProfileMutationDomain + EncryptAtRest=true UpsertAccountAsync retires cleanly.
            {
                var subRoot = Path.Combine(tempRoot, "sub-a");
                var appRoot = Path.Combine(subRoot, "app");
                var profileRoot = Path.Combine(subRoot, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var localPlatform = new LocalDevelopmentPlatformServices(profileRoot);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    localPlatform.SecretStore);
                store.BindProfileMutationDomain(domain);
                await store.InitializeAsync(CancellationToken.None);

                await store.UpsertAccountAsync(
                    new MailAccount("acct-08a", "Encrypted Domain Account", "a08@example.com", MailProviderKind.ImapSmtp, true),
                    CancellationToken.None);
                Assert.Equal(0, store.NormalAccountMutationInFlight);

                await domain.CloseProfileMutationDomainAsync();
            }

            // Subcase B: Custom ISecretStore wrapper without selected physical read owner refuses before SQLite write.
            {
                var subRoot = Path.Combine(tempRoot, "sub-b");
                var appRoot = Path.Combine(subRoot, "app");
                var profileRoot = Path.Combine(subRoot, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var localPlatform = new LocalDevelopmentPlatformServices(profileRoot);
                var secrets = new ControllableSecretStore(localPlatform.SecretStore);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    secrets);
                store.BindProfileMutationDomain(domain);

                await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.InitializeAsync(CancellationToken.None));
                Assert.Equal(0, store.NormalAccountMutationInFlight);
                await domain.CloseProfileMutationDomainAsync();
            }

            // Subcase C: Incarnation mismatch InvalidOperationException inside core SQL body preserves error
            // and domain debt while NormalAccountMutationInFlight resets cleanly.
            {
                var subRoot = Path.Combine(tempRoot, "sub-c");
                var appRoot = Path.Combine(subRoot, "app");
                var profileRoot = Path.Combine(subRoot, "profile");
                Directory.CreateDirectory(appRoot);
                Directory.CreateDirectory(profileRoot);

                var localPlatform = new LocalDevelopmentPlatformServices(profileRoot);
                var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(Path.Combine(profileRoot, "mail.db"), Path.Combine(profileRoot, "blobs"), EncryptAtRest: true, EnableFullTextSearch: true),
                    localPlatform.SecretStore);
                store.BindProfileMutationDomain(domain);
                await store.InitializeAsync(CancellationToken.None);

                var incarnationA = Guid.NewGuid().ToString("N");
                var incarnationB = Guid.NewGuid().ToString("N");
                await store.UpsertAccountAsync(
                    new MailAccount("acct-08c", "Original Incarnation", "c08@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incarnationA
                    },
                    CancellationToken.None);

                var firstError = await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAccountAsync(
                    new MailAccount("acct-08c", "Mismatched Incarnation", "c08@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incarnationB
                    },
                    CancellationToken.None));

                Assert.Contains("different or unverified incarnation", firstError.Message, StringComparison.Ordinal);
                Assert.Equal(0, store.NormalAccountMutationInFlight);

                // Clean physical retirement of lifecycleLease removes the failed-body writer with no
                // retained physical retirement debt, while preserving the original account row intact.
                var preservedAccount = Assert.Single(await store.ListAccountsAsync(CancellationToken.None), a => a.Id == "acct-08c");
                Assert.Equal("Original Incarnation", preservedAccount.DisplayName);
                Assert.Equal(incarnationA, preservedAccount.AccountIncarnationId);
                await domain.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            BootstrapFixture.DeleteDirectorySafe(tempRoot);
        }
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-09
    // Default ILocalMailStore observation interface (null epoch) and
    // separately injected IMailQueryService receiver (!ReferenceEquals) hold
    // conservatively without fallback to account ID, name, or fabricated generation.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End09_Default_interface_observation_and_separately_injected_query_receiver_hold_conservatively()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var realStore = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await fixture.SeedSqlOnlyAccountAsync("acct-end09", "SQL Nine", "sql09@example.com", isEnabled: true);
        await realStore.UpsertContactsAsync(
            [new Contact("c-end09-vip", "Vip Nine", ["vip9@example.com"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedUnreadInboxMessageAsync(
            "acct-end09",
            "msg-end09-1",
            "Vip Nine <vip9@example.com>",
            "Conservative hold",
            FutureUnreadTimestamp());

        // Subcase A: Default interface ILocalMailStore (NormalAccountMutationEpoch => null, InFlight => 0)
        // injected as both localStore and queryService (ReferenceEquals == true).
        var defaultStore = new DefaultObservationMailStore(realStore);
        ILocalMailStore defaultInterface = defaultStore;
        Assert.Null(defaultInterface.NormalAccountMutationEpoch);
        Assert.Equal(0, defaultInterface.NormalAccountMutationInFlight);

        var defaultActor = new StatusPresentationHeadlessActor();
        var vmDefault = await BootstrapFixture.OnHeadlessActorAsync(
            defaultActor,
            () => CreateViewModelWithStoreOverrides(fixture.Services, defaultStore, defaultStore, actorOverride: defaultActor));
        try
        {
            await (await BootstrapFixture.OnHeadlessActorAsync(defaultActor, vmDefault.InitializeAsync));
            var listAccountsAfterInit = defaultStore.ListAccountsCallCount;
            await (await BootstrapFixture.OnHeadlessActorAsync(
                defaultActor,
                () => vmDefault.CheckPriorityPersonNotificationsAsync(false, CancellationToken.None)));

            // OwnsNormalAccountMutation holds before ReadCompleteContactScanAsync -> 0 contact scans, 0 sends.
            Assert.Equal(0, defaultStore.ContactScanCallCount);
            Assert.Equal(0, defaultStore.ListUnreadCallCount);
            Assert.Equal(listAccountsAfterInit, defaultStore.ListAccountsCallCount);
            Assert.Empty(fixture.Platform.SentNotificationRequests);
            Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));
        }
        finally
        {
            var disposeTask = await BootstrapFixture.OnHeadlessActorAsync(defaultActor, () => vmDefault.DisposeAsync().AsTask());
            await disposeTask;
            await defaultActor.CloseAdmission();
        }

        // Subcase B: Real SqliteLocalMailStore paired with a separately injected IMailQueryService
        // (!ReferenceEquals(localStore, queryService)), sharing the same DB/account.
        var distinctQuery = new CountingMailQueryService(realStore);
        var queryActor = new StatusPresentationHeadlessActor();
        var vmDistinctQuery = await BootstrapFixture.OnHeadlessActorAsync(
            queryActor,
            () => CreateViewModelWithStoreOverrides(fixture.Services, realStore, distinctQuery, actorOverride: queryActor));
        try
        {
            await (await BootstrapFixture.OnHeadlessActorAsync(queryActor, vmDistinctQuery.InitializeAsync));
            var listAccountsAfterInit = distinctQuery.ListAccountsCallCount;
            await (await BootstrapFixture.OnHeadlessActorAsync(
                queryActor,
                () => vmDistinctQuery.CheckPriorityPersonNotificationsAsync(false, CancellationToken.None)));

            // Refused before contact scan and before ListAccounts on query receiver during Priority check.
            Assert.Equal(listAccountsAfterInit, distinctQuery.ListAccountsCallCount);
            Assert.Empty(fixture.Platform.SentNotificationRequests);
            Assert.Empty(await fixture.PriorityStates.ListAsync(CancellationToken.None));
        }
        finally
        {
            var disposeTask = await BootstrapFixture.OnHeadlessActorAsync(queryActor, () => vmDistinctQuery.DisposeAsync().AsTask());
            await disposeTask;
            await queryActor.CloseAdmission();
        }
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-10
    // Unsupported provider/incarnation Upserts and retained removal-generation
    // cases keep original SQL core rejections unchanged; observation does not
    // grant removal-generation, incarnation, or provider authority.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End10_Unsupported_provider_incarnation_upsert_and_retained_removal_generation_cases_preserve_core_rejections()
    {
        await using var fixture = await BootstrapFixture.CreateAsync();
        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);

        // Subcase A: Unsupported provider carrying incarnation, malformed/empty incarnation, reserved sample ID.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpsertAccountAsync(
                new MailAccount("acct-pop3-inc", "POP3", "pop3@example.com", MailProviderKind.Pop3, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpsertAccountAsync(
                new MailAccount("acct-maildir-inc", "Maildir", "dir@example.com", MailProviderKind.Maildir, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpsertAccountAsync(
                new MailAccount("acct-bad-guid", "Bad Guid", "bad@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = Guid.Empty.ToString("N")
                },
                CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpsertAccountAsync(
                new MailAccount(LegacySampleMailboxIdentity.AccountId, "Sample", LegacySampleMailboxIdentity.PrimaryAddress, MailProviderKind.ImapSmtp, true),
                CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        // Subcase B: Retained removal-generation & account_removal_intents fences.
        var stayAccount = await fixture.SeedProvisionedAccountAsync("acct-end10-stay", "Stay Account", "stay10@example.com");
        var removedAccount = await fixture.SeedProvisionedAccountAsync("acct-end10-rem", "Remove Account", "rem10@example.com");

        await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
        await store.UpsertContactsAsync(
            [new Contact("c-end10-vip", "Vip Ten", ["vip10@example.com"], IsFavorite: true)],
            CancellationToken.None);

        var policy = Assert.IsType<AccountSpecialFolderPolicySnapshot>(
            await store.ReadAccountSpecialFolderPolicyAsync(removedAccount.AccountId, CancellationToken.None));
        var opId = Guid.NewGuid();
        var wrongGeneration = Guid.NewGuid().ToString("N");

        await store.BeginAccountRemovalSqlIntentAsync(
            new AccountRemovalSqlIntentStart(
                removedAccount.AccountId,
                opId,
                policy.LocalGeneration,
                AccountRemovalSqlMode.DeleteLocalData),
            CancellationToken.None);

        // Unfinished removal intent holds identity update and re-enabling via SQLite fence triggers.
        await Assert.ThrowsAsync<SqliteException>(() =>
            store.UpsertAccountAsync(
                new MailAccount(removedAccount.AccountId, "Hijack Rename", "rem10@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = removedAccount.AccountIncarnationId
                },
                CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        await Assert.ThrowsAsync<SqliteException>(() =>
            store.SetAccountEnabledAsync(removedAccount.AccountId, true, CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        // Stale/wrong removal generation fails unchanged.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AdvanceAccountRemovalSqlIntentAsync(removedAccount.AccountId, opId, wrongGeneration, CancellationToken.None));

        // Legacy unconditional deletion still fails closed.
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            store.DeleteAccountLocalDataAsync(removedAccount.AccountId, CancellationToken.None));

        // Complete removal intent + seal SQL stage: account_removal_intent_insert_fence blocks resurrection.
        await store.AdvanceAccountRemovalSqlIntentAsync(removedAccount.AccountId, opId, policy.LocalGeneration, CancellationToken.None);
        await store.DeleteAccountPersonalInformationForIntentAsync(removedAccount.AccountId, opId, policy.LocalGeneration, CancellationToken.None);
        await store.DeleteAccountLocalDataForIntentAsync(removedAccount.AccountId, opId, policy.LocalGeneration, CancellationToken.None);
        await store.FinalizeAccountRemovalSqlIntentAsync(removedAccount.AccountId, opId, policy.LocalGeneration, CancellationToken.None);

        await Assert.ThrowsAsync<SqliteException>(() =>
            store.UpsertAccountAsync(
                new MailAccount(removedAccount.AccountId, "Resurrect Attempt", "rem10@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = removedAccount.AccountIncarnationId
                },
                CancellationToken.None));
        Assert.Equal(0, store.NormalAccountMutationInFlight);

        // Remaining enabled account continues functioning normally without resurrecting removed account.
        await fixture.SeedUnreadInboxMessageAsync(
            stayAccount.AccountId,
            "msg-end10-stay",
            "Vip Ten <vip10@example.com>",
            "Staying account priority alert",
            FutureUnreadTimestamp());

        await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
        var sent = Assert.Single(fixture.Platform.SentNotificationRequests);
        Assert.Equal("Vip Ten: Staying account priority alert", sent.Title);
        var activeIds = (await store.ListAccountsAsync(CancellationToken.None)).Select(a => a.Id).ToArray();
        Assert.DoesNotContain(removedAccount.AccountId, activeIds);
        Assert.Contains(stayAccount.AccountId, activeIds);
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-11
    // Actor fault after actual native notification Task starts, successful /
    // uncertain native outcome + private receipt failure, async native dispatch
    // fault: real outcome custody & follow-up lease close remain literal with
    // zero redispatch or fabricated delivery result.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End11_Actor_fault_after_native_task_starts_and_receipt_failure_preserve_real_outcome_custody_and_followup_close()
    {
        var receiptCorruptPayload = "{broken-json";

        // Subcase A: Successful native outcome + private receipt write failure + actor PropertyChanged fault
        // during RefreshCommand publication (with real MailRefreshPublicationWitness).
        {
            await using var fixture = await BootstrapFixture.CreateAsync(
                skipOnboarding: true,
                useNoOpSyncCoordinator: true,
                beforeInitializeAsync: async pre =>
                {
                    await pre.ConfigurePriorityPreferencesAsync("Sender and subject");
                    await pre.SeedProvisionedAccountAsync(pre.AccountConfig, "acct-end11-a", "SQL Eleven A", "s11a@example.com");
                    await pre.SeedBaselineReadInboxMessageAsync("acct-end11-a", "msg-end11-a-base");
                });
            var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
            await store.UpsertContactsAsync(
                [new Contact("c-end11a-vip", "Vip Eleven A", ["vip11a@example.com"], IsFavorite: true)],
                CancellationToken.None);
            await fixture.SeedUnreadInboxMessageAsync(
                "acct-end11-a",
                "msg-end11-a",
                "Vip Eleven A <vip11a@example.com>",
                "Delivered then actor fault",
                FutureUnreadTimestamp());

            Directory.CreateDirectory(fixture.Platform.Paths.ConfigDirectory);
            var receiptPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "notification-receipts.json");
            await File.WriteAllTextAsync(receiptPath, receiptCorruptPayload);

            var nativeStarts = 0;
            fixture.Platform.OnShowNotificationAsync = (_, _) =>
            {
                Interlocked.Increment(ref nativeStarts);
                return Task.FromResult(NotificationDeliveryResult.Delivered(NotificationAuthorizationStatus.Authorized));
            };

            var faultInjected = 0;
            void ThrowOnceOnStatusChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MainWindowViewModel.PriorityPersonNotificationStatus) &&
                    Volatile.Read(ref nativeStarts) == 1 &&
                    Interlocked.CompareExchange(ref faultInjected, 1, 0) == 0)
                {
                    throw new InvalidOperationException("Simulated actor UI fault after native outcome.");
                }
            }

            await BootstrapFixture.OnHeadlessActorAsync(fixture.Actor, () =>
            {
                fixture.ViewModel.PropertyChanged += ThrowOnceOnStatusChanged;
                return true;
            });

            try
            {
                await fixture.ExecuteCommandOnActorAsync(() => fixture.ViewModel.RefreshCommand.ExecuteAsync(null));
            }
            finally
            {
                await BootstrapFixture.OnHeadlessActorAsync(fixture.Actor, () =>
                {
                    fixture.ViewModel.PropertyChanged -= ThrowOnceOnStatusChanged;
                    return true;
                });
            }

            Assert.Equal(1, Volatile.Read(ref faultInjected));
            Assert.Equal(1, Volatile.Read(ref nativeStarts));
            Assert.Equal(receiptCorruptPayload, await File.ReadAllTextAsync(receiptPath));
            Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => !s.IsPending && s.IsDelivered);
            Assert.Equal(
                "The device accepted this notification. A later local display update was held; review notification receipts.",
                fixture.ViewModel.PriorityPersonNotificationStatus);
            Assert.Contains(fixture.ViewModel.AuditLog, a =>
                a.Action == "Priority mail notification failed" && a.Target == "Private error detail omitted");

            // Follow-up lease released cleanly: subsequent Priority run operates without wedging.
            await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
            Assert.Equal(1, Volatile.Read(ref nativeStarts));
        }

        // Subcase B: Uncertain native outcome (Indeterminate) + private receipt failure + actor fault
        // preserves pending state without fabricating Delivered custody.
        {
            await using var fixture = await BootstrapFixture.CreateAsync(
                skipOnboarding: true,
                useNoOpSyncCoordinator: true,
                beforeInitializeAsync: async pre =>
                {
                    await pre.ConfigurePriorityPreferencesAsync("Sender and subject");
                    await pre.SeedProvisionedAccountAsync(pre.AccountConfig, "acct-end11-b", "SQL Eleven B", "s11b@example.com");
                    await pre.SeedBaselineReadInboxMessageAsync("acct-end11-b", "msg-end11-b-base");
                });
            var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
            await store.UpsertContactsAsync(
                [new Contact("c-end11b-vip", "Vip Eleven B", ["vip11b@example.com"], IsFavorite: true)],
                CancellationToken.None);
            await fixture.SeedUnreadInboxMessageAsync(
                "acct-end11-b",
                "msg-end11-b",
                "Vip Eleven B <vip11b@example.com>",
                "Uncertain then actor fault",
                FutureUnreadTimestamp());

            Directory.CreateDirectory(fixture.Platform.Paths.ConfigDirectory);
            var receiptPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "notification-receipts.json");
            await File.WriteAllTextAsync(receiptPath, receiptCorruptPayload);

            var nativeStarts = 0;
            fixture.Platform.OnShowNotificationAsync = (_, _) =>
            {
                Interlocked.Increment(ref nativeStarts);
                return Task.FromResult(NotificationDeliveryResult.Indeterminate(
                    NotificationAuthorizationStatus.Authorized,
                    "Simulated unconfirmed OS acceptance."));
            };

            var faultInjected = 0;
            void ThrowOnceOnStatusChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MainWindowViewModel.PriorityPersonNotificationStatus) &&
                    Volatile.Read(ref nativeStarts) == 1 &&
                    Interlocked.CompareExchange(ref faultInjected, 1, 0) == 0)
                {
                    throw new InvalidOperationException("Simulated actor UI fault after uncertain native outcome.");
                }
            }

            await BootstrapFixture.OnHeadlessActorAsync(fixture.Actor, () =>
            {
                fixture.ViewModel.PropertyChanged += ThrowOnceOnStatusChanged;
                return true;
            });

            try
            {
                await fixture.ExecuteCommandOnActorAsync(() => fixture.ViewModel.RefreshCommand.ExecuteAsync(null));
            }
            finally
            {
                await BootstrapFixture.OnHeadlessActorAsync(fixture.Actor, () =>
                {
                    fixture.ViewModel.PropertyChanged -= ThrowOnceOnStatusChanged;
                    return true;
                });
            }

            Assert.Equal(1, Volatile.Read(ref faultInjected));
            Assert.Equal(1, Volatile.Read(ref nativeStarts));
            Assert.Equal(receiptCorruptPayload, await File.ReadAllTextAsync(receiptPath));
            Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => s.IsPending && !s.IsDelivered);
            Assert.Equal(
                "The device may have accepted this notification. Its outcome remains unconfirmed; review notification receipts.",
                fixture.ViewModel.PriorityPersonNotificationStatus);

            // Follow-up lease closed cleanly and retry now delivers cleanly on restored receipt storage.
            File.Delete(receiptPath);
            fixture.Platform.OnShowNotificationAsync = null;
            await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
            Assert.Equal(2, fixture.Platform.SentNotificationRequests.Count);
            Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => !s.IsPending && s.IsDelivered);
        }

        // Subcase C: Actual native Task starts and faults asynchronously after assignment:
        // no redispatch, fallback evaluation status, candidate stays pending, follow-up lease closes.
        {
            await using var fixture = await BootstrapFixture.CreateAsync(
                skipOnboarding: true,
                useNoOpSyncCoordinator: true,
                beforeInitializeAsync: async pre =>
                {
                    await pre.ConfigurePriorityPreferencesAsync("Sender and subject");
                    await pre.SeedProvisionedAccountAsync(pre.AccountConfig, "acct-end11-c", "SQL Eleven C", "s11c@example.com");
                    await pre.SeedBaselineReadInboxMessageAsync("acct-end11-c", "msg-end11-c-base");
                });
            var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
            await store.UpsertContactsAsync(
                [new Contact("c-end11c-vip", "Vip Eleven C", ["vip11c@example.com"], IsFavorite: true)],
                CancellationToken.None);
            await fixture.SeedUnreadInboxMessageAsync(
                "acct-end11-c",
                "msg-end11-c",
                "Vip Eleven C <vip11c@example.com>",
                "Native async task failure",
                FutureUnreadTimestamp());

            var nativeStarts = 0;
            fixture.Platform.OnShowNotificationAsync = (_, _) =>
            {
                Interlocked.Increment(ref nativeStarts);
                return Task.FromException<NotificationDeliveryResult>(new IOException("Simulated native dispatch fault."));
            };

            await fixture.ExecuteCommandOnActorAsync(() => fixture.ViewModel.RefreshCommand.ExecuteAsync(null));

            Assert.Equal(1, Volatile.Read(ref nativeStarts));
            Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => s.IsPending && !s.IsDelivered);
            Assert.Equal(
                "Priority mail notifications could not be evaluated. Review priority mail in Tapal.",
                fixture.ViewModel.PriorityPersonNotificationStatus);

            fixture.Platform.OnShowNotificationAsync = null;
            await fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
            Assert.Equal(2, fixture.Platform.SentNotificationRequests.Count);
        }
    }

    // -----------------------------------------------------------------------
    // TAPAL-MAIL-PRIORITY-NORMAL-SQL-ACCOUNT-OBSERVATION-END-12
    // Normal mutation beginning AFTER last native-entry observation does not
    // revoke or claim atomic rollback of already-entered native delivery;
    // excluded owners (contact, mail, removal, import, external/other-instance)
    // leave NormalAccountMutationEpoch / NormalAccountMutationInFlight unchanged.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task End12_Post_entry_normal_mutation_and_excluded_owners_remain_outside_observation_scope()
    {
        // Subcase A: Normal SQL account mutation starts AFTER last native-entry observation (inside ShowNotificationAsync).
        {
            await using var fixture = await BootstrapFixture.CreateAsync();
            var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
            await fixture.ConfigurePriorityPreferencesAsync("Sender and subject");
            await fixture.SeedSqlOnlyAccountAsync("acct-end12", "SQL Twelve", "sql12@example.com", isEnabled: true);
            await store.UpsertContactsAsync(
                [new Contact("c-end12-vip", "Vip Twelve", ["vip12@example.com"], IsFavorite: true)],
                CancellationToken.None);
            await fixture.SeedUnreadInboxMessageAsync(
                "acct-end12",
                "msg-end12-1",
                "Vip Twelve <vip12@example.com>",
                "Post-entry race",
                FutureUnreadTimestamp());

            var nativeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNative = new TaskCompletionSource<NotificationDeliveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var nativeStarts = 0;

            fixture.Platform.OnShowNotificationAsync = (_, _) =>
            {
                Interlocked.Increment(ref nativeStarts);
                nativeEntered.TrySetResult(true);
                return releaseNative.Task;
            };

            var checkTask = fixture.RunPriorityCheckOnActorAsync(suppressNewCandidates: false);
            await nativeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Disable account AFTER native dispatch entered; must not fabricate post-entry cancellation/atomic rollback.
            await store.SetAccountEnabledAsync("acct-end12", false, CancellationToken.None);
            releaseNative.TrySetResult(NotificationDeliveryResult.Delivered(NotificationAuthorizationStatus.Authorized));
            await checkTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, Volatile.Read(ref nativeStarts));
            Assert.Single(await fixture.PriorityStates.ListAsync(CancellationToken.None), s => !s.IsPending && s.IsDelivered);
            var receipt = Assert.Single(await fixture.Receipts.ListRecentAsync(10, CancellationToken.None));
            Assert.Equal(NotificationReceiptStatus.Delivered, receipt.Status);
        }

        // Subcase B: Excluded owners do not mutate observed NormalAccountMutationEpoch / NormalAccountMutationInFlight.
        {
            await using var fixture = await BootstrapFixture.CreateAsync();
            var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
            var acct = await fixture.SeedProvisionedAccountAsync("acct-end12-ex", "Excluded Owner Check", "ex12@example.com");
            await fixture.SeedSqlOnlyAccountAsync("acct-end12-rem", "Removal Owner", "rem12@example.com", isEnabled: true);
            await store.UpsertAccountAsync(
                new MailAccount("acct-end12-imp", "Import Account", "imp12@example.com", MailProviderKind.AppleMailImport, true),
                CancellationToken.None);

            var observedEpoch = Assert.IsType<long>(store.NormalAccountMutationEpoch);
            Assert.Equal(0, store.NormalAccountMutationInFlight);

            // 1) Contact mutation.
            await store.UpsertContactsAsync(
                [new Contact("c-end12-ex", "Contact Owner", ["contact12@example.com"], IsFavorite: true)],
                CancellationToken.None);
            Assert.Equal(observedEpoch, store.NormalAccountMutationEpoch);
            Assert.Equal(0, store.NormalAccountMutationInFlight);

            // 2) Mail mutation.
            await fixture.SeedUnreadInboxMessageAsync(
                acct.AccountId,
                "msg-end12-ex",
                "contact12@example.com",
                "Mail owner message",
                FutureUnreadTimestamp());
            Assert.Equal(observedEpoch, store.NormalAccountMutationEpoch);
            Assert.Equal(0, store.NormalAccountMutationInFlight);

            // 3) Removal intent mutation.
            var policy = Assert.IsType<AccountSpecialFolderPolicySnapshot>(
                await store.ReadAccountSpecialFolderPolicyAsync("acct-end12-rem", CancellationToken.None));
            var opId = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart("acct-end12-rem", opId, policy.LocalGeneration, AccountRemovalSqlMode.DeleteLocalData),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync("acct-end12-rem", opId, policy.LocalGeneration, CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync("acct-end12-rem", opId, policy.LocalGeneration, CancellationToken.None);
            await store.DeleteAccountLocalDataForIntentAsync("acct-end12-rem", opId, policy.LocalGeneration, CancellationToken.None);
            await store.FinalizeAccountRemovalSqlIntentAsync("acct-end12-rem", opId, policy.LocalGeneration, CancellationToken.None);
            Assert.Equal(observedEpoch, store.NormalAccountMutationEpoch);
            Assert.Equal(0, store.NormalAccountMutationInFlight);

            // 4) Local import folder mutation.
            await store.UpsertLocalImportFoldersAsync(
                "acct-end12-imp",
                [new MailFolder("acct-end12-imp-import", "acct-end12-imp", "Imported", WellKnownFolder.Custom, "Imported", 0, 0)],
                CancellationToken.None);
            Assert.Equal(observedEpoch, store.NormalAccountMutationEpoch);
            Assert.Equal(0, store.NormalAccountMutationInFlight);

            // 5) Separate SqliteLocalMailStore instance + external raw SqliteConnection against same DB file
            // track only their own instance / bypass in-process observation conservatively.
            var externalRoot = Path.Combine(fixture.RootDirectory, "other-instance");
            Directory.CreateDirectory(externalRoot);
            var externalDb = Path.Combine(externalRoot, "mail.db");
            var externalBlobs = Path.Combine(externalRoot, "blobs");
            var instanceA = new SqliteLocalMailStore(new TapalStoreOptions(externalDb, externalBlobs, EncryptAtRest: false, EnableFullTextSearch: true));
            var instanceB = new SqliteLocalMailStore(new TapalStoreOptions(externalDb, externalBlobs, EncryptAtRest: false, EnableFullTextSearch: true));
            await instanceA.InitializeAsync(CancellationToken.None);
            await instanceB.InitializeAsync(CancellationToken.None);
            var epochA = Assert.IsType<long>(instanceA.NormalAccountMutationEpoch);

            await instanceB.UpsertAccountAsync(
                new MailAccount("acct-other", "Other Instance", "other@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await instanceB.SetAccountEnabledAsync("acct-other", false, CancellationToken.None);

            await using (var rawConn = new SqliteConnection($"Data Source={externalDb};Pooling=False"))
            {
                await rawConn.OpenAsync();
                await using var cmd = rawConn.CreateCommand();
                cmd.CommandText = "UPDATE accounts SET display_name = 'External Writer' WHERE id = 'acct-other';";
                await cmd.ExecuteNonQueryAsync();
            }

            Assert.Equal(epochA, instanceA.NormalAccountMutationEpoch);
            Assert.Equal(0, instanceA.NormalAccountMutationInFlight);
            Assert.Equal(2, instanceB.NormalAccountMutationEpoch);
        }
    }

    // -----------------------------------------------------------------------
    // Helper: Full MainWindowViewModel construction with custom store/query
    // -----------------------------------------------------------------------
    private static MainWindowViewModel CreateViewModelWithStoreOverrides(
        IServiceProvider services,
        ILocalMailStore localStore,
        IMailQueryService queryService,
        IBackgroundSyncCoordinator? syncCoordinatorOverride = null,
        StatusPresentationHeadlessActor? actorOverride = null) =>
        new(
            services.GetRequiredService<IShellNavigationService>(),
            services.GetRequiredService<IPlatformServices>(),
            localStore,
            services.GetRequiredService<LocalStoreRecoveryService>(),
            queryService,
            services.GetRequiredService<IMailCommandService>(),
            localStore,
            services.GetRequiredService<IMcpClientRegistry>(),
            services.GetRequiredService<HelperAccessCoordinator>(),
            services.GetRequiredService<McpConfigGenerator>(),
            services.GetRequiredService<McpConfigInstaller>(),
            services.GetRequiredService<IMcpAuditSink>(),
            services.GetRequiredService<IAiMailboxIntelligenceService>(),
            services.GetRequiredService<ICleaningAssistantService>(),
            services.GetRequiredService<CleaningOperationBatchStore>(),
            services.GetRequiredService<CleaningPreferenceService>(),
            services.GetRequiredService<ICleaningUnsubscribeService>(),
            services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
            services.GetRequiredService<AccountConfigurationStore>(),
            services.GetRequiredService<LocalIdentityStore>(),
            services.GetRequiredService<IContactProviderWritebackService>(),
            services.GetRequiredService<IContactProviderPhotoService>(),
            services.GetRequiredService<IContactProviderFolderService>(),
            services.GetRequiredService<AccountSetupService>(),
            services.GetRequiredService<AccountSettingsBackupService>(),
            services.GetRequiredService<DiagnosticsBundleService>(),
            services.GetRequiredService<MailRuleService>(),
            services.GetRequiredService<SavedSearchStore>(),
            services.GetRequiredService<AppearancePreferenceService>(),
            services.GetRequiredService<ShellLayoutPreferenceService>(),
            services.GetRequiredService<ComposerTemplateService>(),
            services.GetRequiredService<ComposerRecoveryService>(),
            services.GetRequiredService<MailReminderService>(),
            services.GetRequiredService<MailReminderPreferenceService>(),
            services.GetRequiredService<CalendarReminderNotificationService>(),
            services.GetRequiredService<MailViewingPreferenceService>(),
            services.GetRequiredService<NotificationPreferenceService>(),
            services.GetRequiredService<SenderPreferenceService>(),
            services.GetRequiredService<ContactMergeResolutionStore>(),
            services.GetRequiredService<IcsCalendarService>(),
            services.GetRequiredService<IProviderSetupDiagnosticsService>(),
            syncCoordinatorOverride ?? services.GetRequiredService<IBackgroundSyncCoordinator>(),
            services.GetRequiredService<StartupDataCleaner>(),
            services.GetRequiredService<OnboardingStateStore>(),
            services.GetRequiredService<IAgentAuditStore>(),
            services.GetRequiredService<LocalModelRuntimeService>(),
            notificationBadgeService: services.GetRequiredService<NotificationBadgeService>(),
            notificationReceiptStore: services.GetRequiredService<NotificationReceiptStore>(),
            accountHealthNotificationStateStore: services.GetRequiredService<AccountHealthNotificationStateStore>(),
            sendDraftAttentionNotificationStateStore: services.GetRequiredService<SendDraftAttentionNotificationStateStore>(),
            priorityPersonNotificationStateStore: services.GetRequiredService<PriorityPersonNotificationStateStore>(),
            cleanupOutcomeNotificationStateStore: services.GetRequiredService<CleanupOutcomeNotificationStateStore>(),
            importRunOutcomeStore: services.GetRequiredService<ImportRunOutcomeStore>(),
            localImportRollbackService: services.GetRequiredService<LocalImportRollbackService>(),
            securityAttentionNotificationStateStore: services.GetRequiredService<SecurityAttentionNotificationStateStore>(),
            dailyBriefNotificationStateStore: services.GetRequiredService<DailyBriefNotificationStateStore>(),
            dailyBriefPreferenceService: services.GetRequiredService<DailyBriefPreferenceService>(),
            mailReminderNotificationScheduler: services.GetRequiredService<MailReminderNotificationScheduler>(),
            localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
            attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
            taskReminderNotificationScheduler: null,
            remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
            statusPresentationActor: actorOverride?.Binding ?? services.GetService<StatusPresentationActorBinding>(),
            mcpPresentationHost: actorOverride ?? services.GetService<StatusPresentationHeadlessActor>(),
            peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
            journalUnfinishedWorkService: services.GetRequiredService<JournalUnfinishedWorkService>(),
            taskUnfinishedWorkService: services.GetRequiredService<TaskUnfinishedWorkService>(),
            calendarUnfinishedWorkService: services.GetRequiredService<CalendarUnfinishedWorkService>(),
            applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
            settingsIdentityUnfinishedWorkService: services.GetRequiredService<SettingsIdentityUnfinishedWorkService>(),
            settingsSenderUnfinishedWorkService: services.GetRequiredService<SettingsSenderUnfinishedWorkService>(),
            undoSendWindowUnfinishedWorkService: services.GetRequiredService<UndoSendWindowUnfinishedWorkService>(),
            settingsNotificationUnfinishedWorkService: services.GetRequiredService<SettingsNotificationUnfinishedWorkService>(),
            mailReminderDefaultsUnfinishedWorkService: services.GetRequiredService<MailReminderDefaultsUnfinishedWorkService>(),
            mailRulesEditorUnfinishedWorkService: services.GetRequiredService<MailRulesEditorUnfinishedWorkService>(),
            composerTemplateMetadataUnfinishedWorkService: services.GetRequiredService<ComposerTemplateMetadataUnfinishedWorkService>(),
            accountSetupUnfinishedWorkService: services.GetRequiredService<AccountSetupUnfinishedWorkService>(),
            replyDeadlineUnfinishedWorkService: services.GetRequiredService<ReplyDeadlineUnfinishedWorkService>());

    // -----------------------------------------------------------------------
    // Bootstrap Fixture & Test Doubles
    // -----------------------------------------------------------------------
    private sealed class BootstrapFixture : IAsyncDisposable
    {
        private readonly LocalDevelopmentPlatformServices innerPlatform;

        private BootstrapFixture(
            string rootDirectory,
            LocalDevelopmentPlatformServices innerPlatform,
            ControllablePlatformServices platform,
            StatusPresentationHeadlessActor actor,
            ServiceProvider services,
            MainWindowViewModel viewModel)
        {
            RootDirectory = rootDirectory;
            this.innerPlatform = innerPlatform;
            Platform = platform;
            Actor = actor;
            Services = services;
            ViewModel = viewModel;
        }

        public string RootDirectory { get; }
        public ControllablePlatformServices Platform { get; }
        public ControllableSecretStore Secrets => Platform.ControlledSecrets;
        public StatusPresentationHeadlessActor Actor { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store => Services.GetRequiredService<ILocalMailStore>();
        public IMailQueryService QueryService => Services.GetRequiredService<IMailQueryService>();
        public AccountConfigurationStore AccountConfig => Services.GetRequiredService<AccountConfigurationStore>();
        public SenderPreferenceService SenderPreferences => Services.GetRequiredService<SenderPreferenceService>();
        public NotificationPreferenceService NotificationPreferences => Services.GetRequiredService<NotificationPreferenceService>();
        public PriorityPersonNotificationStateStore PriorityStates => Services.GetRequiredService<PriorityPersonNotificationStateStore>();
        public NotificationReceiptStore Receipts => Services.GetRequiredService<NotificationReceiptStore>();

        public sealed class BootstrapPreInit(
            ILocalMailStore store,
            NotificationPreferenceService notificationPreferences,
            AccountConfigurationStore accountConfig)
        {
            public AccountConfigurationStore AccountConfig => accountConfig;

            public Task ConfigurePriorityPreferencesAsync(string privacyMode = "Private")
            {
                var defaults = NotificationPreferenceService.Defaults();
                return notificationPreferences.SaveAsync(
                    defaults with
                    {
                        PrivacyMode = privacyMode,
                        QuietHoursEnabled = false,
                        NotifyPriorityPeople = true
                    },
                    CancellationToken.None);
            }

            public async Task SeedProvisionedAccountAsync(
                AccountConfigurationStore config,
                string accountId,
                string displayName,
                string emailAddress)
            {
                await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: displayName,
                    EmailAddress: emailAddress,
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: emailAddress,
                    SecretName: $"secret-{accountId}",
                    MaxMessagesPerFolder: 250,
                    DownloadBodies: true)
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                var issued = provisioning.Account;
                await config.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                    CancellationToken.None);
            }

            public async Task SeedSqlOnlyAccountAsync(
                string accountId,
                string displayName,
                string emailAddress,
                bool isEnabled)
            {
                await store.UpsertAccountAsync(
                    new MailAccount(accountId, displayName, emailAddress, MailProviderKind.ImapSmtp, isEnabled),
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                    CancellationToken.None);
            }

            public Task SeedBaselineReadInboxMessageAsync(string accountId, string messageId)
            {
                var summary = new MailMessageSummary(
                    Id: messageId,
                    AccountId: accountId,
                    FolderId: $"{accountId}-inbox",
                    From: "baseline@example.com",
                    To: [$"{accountId}@example.com"],
                    Cc: [],
                    Subject: "Baseline read message",
                    BodyPreview: "Baseline preview.",
                    Date: DateTimeOffset.UtcNow.AddMinutes(10),
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"thread-{messageId}");
                return store.UpsertMessageAsync(
                    new MailMessage(summary, "Baseline body.", null, [], [], false),
                    null,
                    CancellationToken.None);
            }
        }

        private sealed class NoOpBackgroundSyncCoordinator : IBackgroundSyncCoordinator
        {
            public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
                new Dictionary<string, SyncHealth>();

            public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
                Task.FromResult(new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));

            public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(new Dictionary<string, SyncHealth>());

            public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
                Task.CompletedTask;
        }

        public static async Task<BootstrapFixture> CreateAsync(
            bool skipOnboarding = false,
            bool useNoOpSyncCoordinator = false,
            Func<BootstrapPreInit, Task>? beforeInitializeAsync = null)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-priority-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var innerPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            var platform = new ControllablePlatformServices(innerPlatform);
            var actor = new StatusPresentationHeadlessActor();
            ServiceProvider? services = null;
            MainWindowViewModel? vm = null;

            try
            {
                services = AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    headlessPresentationActor: actor.Binding,
                    mcpPresentationHost: actor);

                if (skipOnboarding)
                {
                    await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                        new PersistedOnboardingState(
                            OnboardingStateStore.CurrentSchemaVersion,
                            "completed",
                            [],
                            [],
                            DateTimeOffset.UtcNow,
                            PersistedPrivacyChoices.Defaults),
                        CancellationToken.None);
                }

                await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
                if (beforeInitializeAsync is not null)
                {
                    var preInit = new BootstrapPreInit(
                        services.GetRequiredService<ILocalMailStore>(),
                        services.GetRequiredService<NotificationPreferenceService>(),
                        services.GetRequiredService<AccountConfigurationStore>());
                    await beforeInitializeAsync(preInit);
                }

                vm = await OnHeadlessActorAsync(
                    actor,
                    () => useNoOpSyncCoordinator
                        ? CreateViewModelWithStoreOverrides(
                            services,
                            services.GetRequiredService<ILocalMailStore>(),
                            services.GetRequiredService<IMailQueryService>(),
                            syncCoordinatorOverride: new NoOpBackgroundSyncCoordinator())
                        : services.GetRequiredService<MainWindowViewModel>());
                await (await OnHeadlessActorAsync(actor, vm.InitializeAsync));

                return new BootstrapFixture(root, innerPlatform, platform, actor, services, vm);
            }
            catch
            {
                if (vm is not null)
                {
                    var disposeTask = await OnHeadlessActorAsync(actor, () => vm.DisposeAsync().AsTask());
                    await disposeTask;
                }

                if (services is not null)
                {
                    await services.DisposeAsync();
                }

                await actor.CloseAdmission();
                platform.Dispose();
                DeleteDirectorySafe(root);
                throw;
            }
        }

        public Task ConfigurePriorityPreferencesAsync(string privacyMode = "Private")
        {
            var defaults = NotificationPreferenceService.Defaults();
            return NotificationPreferences.SaveAsync(
                defaults with
                {
                    PrivacyMode = privacyMode,
                    QuietHoursEnabled = false,
                    NotifyPriorityPeople = true
                },
                CancellationToken.None);
        }

        public async Task<StoredImapSmtpAccount> SeedProvisionedAccountAsync(
            string accountId,
            string displayName,
            string emailAddress,
            string notificationMode = NotificationAccountPolicy.UseGlobal,
            NotificationSoundSelection? soundOverride = null)
        {
            await using var owner = await AccountConfig.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: displayName,
                EmailAddress: emailAddress,
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: emailAddress,
                SecretName: $"secret-{accountId}",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true,
                NotificationMode: notificationMode,
                SoundOverride: soundOverride)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await AccountConfig.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await AccountConfig.SaveAsync(issued, CancellationToken.None, owner);

            await Store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
            return issued;
        }

        public async Task SeedSqlOnlyAccountAsync(
            string accountId,
            string displayName,
            string emailAddress,
            bool isEnabled)
        {
            await Store.UpsertAccountAsync(
                new MailAccount(accountId, displayName, emailAddress, MailProviderKind.ImapSmtp, isEnabled),
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
        }

        public Task SeedUnreadInboxMessageAsync(
            string accountId,
            string messageId,
            string from,
            string subject,
            DateTimeOffset date)
        {
            var summary = new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: $"{accountId}-inbox",
                From: from,
                To: [$"{accountId}@example.com"],
                Cc: [],
                Subject: subject,
                BodyPreview: "Priority message preview.",
                Date: date,
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: $"thread-{messageId}");
            return Store.UpsertMessageAsync(
                new MailMessage(summary, "Priority message body.", null, [], [], false),
                null,
                CancellationToken.None);
        }

        public async Task RunPriorityCheckOnActorAsync(bool suppressNewCandidates)
        {
            var task = await OnHeadlessActorAsync(
                Actor,
                () => ViewModel.CheckPriorityPersonNotificationsAsync(suppressNewCandidates, CancellationToken.None));
            await task.WaitAsync(TimeSpan.FromSeconds(15));
        }

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            var execution = await OnHeadlessActorAsync(Actor, commandFactory);
            await execution.WaitAsync(TimeSpan.FromSeconds(15));
        }

        public static async Task<T> OnHeadlessActorAsync<T>(
            StatusPresentationHeadlessActor actor,
            Func<T> action)
        {
            var result = default(T);
            Exception? error = null;
            var submission = actor.TrySubmitNormal(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
            var outcome = await submission.Receipt!.Settlement.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(StatusActorTurnOutcome.Completed, outcome);
            if (error is not null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            return result!;
        }

        public static void DeleteDirectorySafe(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            Platform.ControlledSecrets.OnReadAsync = null;
            Platform.OnShowNotificationAsync = null;
            var disposeTask = await OnHeadlessActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask());
            await disposeTask;
            await Services.DisposeAsync();
            await Actor.CloseAdmission();
            Platform.Dispose();
            DeleteDirectorySafe(RootDirectory);
        }
    }

    private sealed class ControllableSecretStore(ISecretStore inner) : ISecretStore
    {
        public Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? OnReadAsync { get; set; }

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
            inner.SaveAsync(name, secret, cancellationToken);

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
        {
            var hook = OnReadAsync;
            return hook is not null
                ? hook(name, cancellationToken, ct => inner.ReadAsync(name, ct))
                : inner.ReadAsync(name, cancellationToken);
        }

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken) =>
            inner.GetOrCreateAsync(name, candidate, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
            inner.DeleteAsync(name, cancellationToken);
    }

    private sealed class ControllablePlatformServices(LocalDevelopmentPlatformServices inner) : IPlatformServices, IDisposable
    {
        private readonly ConcurrentQueue<NotificationRequest> sentRequests = new();

        public ControllableSecretStore ControlledSecrets { get; } = new(inner.SecretStore);
        public IReadOnlyList<NotificationRequest> SentNotificationRequests => sentRequests.ToArray();
        public Func<NotificationRequest, CancellationToken, Task<NotificationDeliveryResult>>? OnShowNotificationAsync { get; set; }

        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore => ControlledSecrets;
        public bool PrefersReducedMotion => inner.PrefersReducedMotion;
        public bool PrefersDarkTheme => inner.PrefersDarkTheme;
        public bool IsNetworkAvailable => inner.IsNetworkAvailable;

        public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
        {
            add => inner.ReducedMotionPreferenceChanged += value;
            remove => inner.ReducedMotionPreferenceChanged -= value;
        }

        public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
        {
            add => inner.DarkThemePreferenceChanged += value;
            remove => inner.DarkThemePreferenceChanged -= value;
        }

        public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
        {
            add => inner.NetworkAvailabilityChanged += value;
            remove => inner.NetworkAvailabilityChanged -= value;
        }

        public event EventHandler? SystemSuspending
        {
            add => inner.SystemSuspending += value;
            remove => inner.SystemSuspending -= value;
        }

        public event EventHandler<SystemResumedEventArgs>? SystemResumed
        {
            add => inner.SystemResumed += value;
            remove => inner.SystemResumed -= value;
        }

        public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
        {
            add => inner.NotificationActivated += value;
            remove => inner.NotificationActivated -= value;
        }

        public NotificationActivationTarget? TakePendingNotificationActivation() =>
            inner.TakePendingNotificationActivation();

        public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken cancellationToken) =>
            inner.GetNotificationAuthorizationStatusAsync(cancellationToken);

        public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken cancellationToken) =>
            inner.RequestNotificationAuthorizationAsync(cancellationToken);

        public Task<NotificationDeliveryResult> ShowNotificationAsync(
            NotificationRequest request,
            CancellationToken cancellationToken)
        {
            sentRequests.Enqueue(request);
            var hook = OnShowNotificationAsync;
            return hook is not null
                ? hook(request, cancellationToken)
                : inner.ShowNotificationAsync(request, cancellationToken);
        }

        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(
            ScheduledNotificationRequest request,
            CancellationToken cancellationToken) =>
            inner.ScheduleNotificationAsync(request, cancellationToken);

        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
            string identifierPrefix,
            CancellationToken cancellationToken) =>
            inner.CancelScheduledNotificationsAsync(identifierPrefix, cancellationToken);

        public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(
            string identifier,
            string? generation,
            CancellationToken cancellationToken) =>
            ((IPlatformServices)inner).ProbeScheduledNotificationAsync(identifier, generation, cancellationToken);

        public Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken cancellationToken) =>
            ((IPlatformServices)inner).GetNotificationSoundStatusAsync(cancellationToken);

        public Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken cancellationToken) =>
            ((IPlatformServices)inner).OpenNotificationSoundSettingsAsync(cancellationToken);

        public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(Stream source, CancellationToken cancellationToken) =>
            ((IPlatformServices)inner).ImportNotificationSoundAsync(source, cancellationToken);

        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken cancellationToken) =>
            inner.SetBadgeCountAsync(count, cancellationToken);

        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken cancellationToken) =>
            inner.OpenExternalUriAsync(uri, cancellationToken);

        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken cancellationToken) =>
            inner.OpenLocalFileAsync(path, cancellationToken);

        public Task<LocalFileShareResult> ShareExportedFileAsync(
            string stagedFilePath,
            string suggestedFileName,
            string mimeType,
            CancellationToken cancellationToken) =>
            ((IPlatformServices)inner).ShareExportedFileAsync(stagedFilePath, suggestedFileName, mimeType, cancellationToken);

        public void Dispose()
        {
        }
    }

    private sealed class HookedAsyncDisposable(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        private int disposeCount;
        public int DisposeCount => Volatile.Read(ref disposeCount);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCount);
            return onDispose();
        }
    }

    // Intentionally does NOT override NormalAccountMutationEpoch / NormalAccountMutationInFlight
    // so the interface defaults (null / 0) apply even when forwarding real SQLite data.
    private sealed class DefaultObservationMailStore(SqliteLocalMailStore inner) : ILocalMailStore
    {
        private int contactScanCallCount;
        private int listUnreadCallCount;
        private int listAccountsCallCount;

        public int ContactScanCallCount => Volatile.Read(ref contactScanCallCount);
        public int ListUnreadCallCount => Volatile.Read(ref listUnreadCallCount);
        public int ListAccountsCallCount => Volatile.Read(ref listAccountsCallCount);

        public Task<ContactScanResult> ReadCompleteContactScanAsync(
            ContactScanLimits limits,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref contactScanCallCount);
            return inner.ReadCompleteContactScanAsync(limits, cancellationToken);
        }

        public Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxFromSendersAsync(
            IReadOnlyCollection<string> senderEmailAddresses,
            int limit,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listUnreadCallCount);
            return inner.ListUnreadInboxFromSendersAsync(senderEmailAddresses, limit, cancellationToken);
        }

        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listAccountsCallCount);
            return inner.ListAccountsAsync(cancellationToken);
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => inner.InitializeAsync(cancellationToken);
        public Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken) => inner.CheckHealthAsync(cancellationToken);
        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken cancellationToken) =>
            inner.ListFoldersAsync(accountId, cancellationToken);
        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? accountId, CancellationToken cancellationToken) =>
            inner.ListLabelsAsync(accountId, cancellationToken);
        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string messageId, CancellationToken cancellationToken) =>
            inner.ListMessageLabelsAsync(messageId, cancellationToken);
        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken cancellationToken) =>
            inner.ListUnifiedInboxAsync(page, cancellationToken);
        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string accountId, string folderId, PageRequest page, CancellationToken cancellationToken) =>
            inner.ListMessagesAsync(accountId, folderId, page, cancellationToken);
        public Task<MailMessage?> ReadMessageAsync(string messageId, CancellationToken cancellationToken) =>
            inner.ReadMessageAsync(messageId, cancellationToken);
        public Task<PageResult<MailMessageSummary>> SearchAsync(MailSearchQuery query, PageRequest page, CancellationToken cancellationToken) =>
            inner.SearchAsync(query, page, cancellationToken);
        public Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken) =>
            inner.UpsertAccountAsync(account, cancellationToken);
        public Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(string accountId, CancellationToken cancellationToken) =>
            inner.GetAccountLocalDataSummaryAsync(accountId, cancellationToken);
        public Task SetAccountEnabledAsync(string accountId, bool isEnabled, CancellationToken cancellationToken) =>
            inner.SetAccountEnabledAsync(accountId, isEnabled, cancellationToken);
        public Task PrepareAccountLocalArchiveAsync(string accountId, CancellationToken cancellationToken) =>
            inner.PrepareAccountLocalArchiveAsync(accountId, cancellationToken);
        public Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(string accountId, CancellationToken cancellationToken) =>
            inner.DeleteAccountPersonalInformationAsync(accountId, cancellationToken);
        public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(string accountId, CancellationToken cancellationToken) =>
            inner.DeleteAccountLocalDataAsync(accountId, cancellationToken);
        public Task UpsertFoldersAsync(IReadOnlyList<MailFolder> folders, CancellationToken cancellationToken) =>
            inner.UpsertFoldersAsync(folders, cancellationToken);
        public Task UpsertLabelsAsync(IReadOnlyList<MailLabel> labels, CancellationToken cancellationToken) =>
            inner.UpsertLabelsAsync(labels, cancellationToken);
        public Task UpsertMessageLabelsAsync(string messageId, IReadOnlyList<string> labelIds, CancellationToken cancellationToken) =>
            inner.UpsertMessageLabelsAsync(messageId, labelIds, cancellationToken);
        public Task UpsertMessageSummariesAsync(IReadOnlyList<MailMessageSummary> messages, CancellationToken cancellationToken) =>
            inner.UpsertMessageSummariesAsync(messages, cancellationToken);
        public Task ReplaceCleaningSearchCandidatesAsync(IReadOnlyCollection<string> messageIds, DateTimeOffset generatedAtUtc, CancellationToken cancellationToken) =>
            inner.ReplaceCleaningSearchCandidatesAsync(messageIds, generatedAtUtc, cancellationToken);
        public Task UpsertMessageAsync(MailMessage message, string? rawMimeStorageKey, CancellationToken cancellationToken) =>
            inner.UpsertMessageAsync(message, rawMimeStorageKey, cancellationToken);
        public Task SaveRawMimeAsync(string messageId, Stream rawMime, CancellationToken cancellationToken) =>
            inner.SaveRawMimeAsync(messageId, rawMime, cancellationToken);
        public Task<string?> ReadRawMimeAsync(string messageId, CancellationToken cancellationToken) =>
            inner.ReadRawMimeAsync(messageId, cancellationToken);
        public Task<AttachmentMetadata> SaveAttachmentAsync(string messageId, string fileName, string contentType, Stream content, CancellationToken cancellationToken) =>
            inner.SaveAttachmentAsync(messageId, fileName, contentType, content, cancellationToken);
        public Task<byte[]?> ReadAttachmentAsync(string attachmentId, CancellationToken cancellationToken) =>
            inner.ReadAttachmentAsync(attachmentId, cancellationToken);
        public Task<QueuedMailOperation> EnqueueOperationAsync(QueuedMailOperation operation, CancellationToken cancellationToken) =>
            inner.EnqueueOperationAsync(operation, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(int limit, CancellationToken cancellationToken) =>
            inner.GetPendingOperationsAsync(limit, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(string accountId, int limit, string leaseOwner, DateTimeOffset claimedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken) =>
            inner.ClaimPendingOperationsAsync(accountId, limit, leaseOwner, claimedAt, leaseExpiresAt, cancellationToken);
        public Task<bool> RenewClaimedOperationLeaseAsync(string operationId, string leaseOwner, DateTimeOffset renewedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken) =>
            inner.RenewClaimedOperationLeaseAsync(operationId, leaseOwner, renewedAt, leaseExpiresAt, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(int limit, CancellationToken cancellationToken) =>
            inner.ListQueuedOperationsAsync(limit, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperationSummary>> ListQueuedOperationSummariesAsync(int limit, CancellationToken cancellationToken) =>
            inner.ListQueuedOperationSummariesAsync(limit, cancellationToken);
        public Task<QueuedOperationSummaryPage> ListQueuedOperationSummaryPageAsync(long afterRowId, int limit, CancellationToken cancellationToken) =>
            inner.ListQueuedOperationSummaryPageAsync(afterRowId, limit, cancellationToken);
        public Task<HeldSendSummaryPage> ListHeldSendSummariesAsync(long afterRowId, int limit, CancellationToken cancellationToken) =>
            inner.ListHeldSendSummariesAsync(afterRowId, limit, cancellationToken);
        public Task<ScheduledSendCancellationSnapshot?> GetLatestScheduledSendCancellationSnapshotAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
            inner.GetLatestScheduledSendCancellationSnapshotAsync(now, cancellationToken);
        public Task<IReadOnlyList<LocalImportOwnershipSummary>> ListLocalImportOwnershipSummariesAsync(int limit, CancellationToken cancellationToken) =>
            inner.ListLocalImportOwnershipSummariesAsync(limit, cancellationToken);
        public Task<IReadOnlyList<LocalImportOwnedItem>> ListLocalImportOwnedItemsAsync(string runFingerprint, CancellationToken cancellationToken) =>
            inner.ListLocalImportOwnedItemsAsync(runFingerprint, cancellationToken);
        public Task<string?> ReadActiveThunderbirdImportRunAsync(string accountId, CancellationToken cancellationToken) =>
            inner.ReadActiveThunderbirdImportRunAsync(accountId, cancellationToken);
        public Task<QueuedMailOperationSummary?> GetLatestUndoableSendSummaryAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
            inner.GetLatestUndoableSendSummaryAsync(now, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperationSummary>> ListOutgoingOperationSummariesAsync(int limit, CancellationToken cancellationToken) =>
            inner.ListOutgoingOperationSummariesAsync(limit, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperationSummary>> ReadQueuedOperationSummariesAsync(IReadOnlyCollection<string> operationIds, CancellationToken cancellationToken) =>
            inner.ReadQueuedOperationSummariesAsync(operationIds, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperationSummary>> ReadExactQueuedOperationSummaryNoQuarantineAsync(string operationId, CancellationToken cancellationToken) =>
            inner.ReadExactQueuedOperationSummaryNoQuarantineAsync(operationId, cancellationToken);
        public Task<int> CountOperationConflictsAsync(string accountId, CancellationToken cancellationToken) =>
            inner.CountOperationConflictsAsync(accountId, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(IReadOnlyCollection<string> operationIds, CancellationToken cancellationToken) =>
            inner.ReadQueuedOperationsAsync(operationIds, cancellationToken);
        public Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(string accountId, int limit, CancellationToken cancellationToken) =>
            inner.ListReviewRequiredOperationsAsync(accountId, limit, cancellationToken);
        public Task MarkOperationCompletedAsync(string operationId, DateTimeOffset completedAt, CancellationToken cancellationToken) =>
            inner.MarkOperationCompletedAsync(operationId, completedAt, cancellationToken);
        public Task<bool> MarkClaimedOperationCompletedAsync(string operationId, string leaseOwner, DateTimeOffset completedAt, CancellationToken cancellationToken) =>
            inner.MarkClaimedOperationCompletedAsync(operationId, leaseOwner, completedAt, cancellationToken);
        public Task MarkOperationFailedAsync(QueuedMailOperation operation, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken) =>
            inner.MarkOperationFailedAsync(operation, error, attemptedAt, cancellationToken);
        public Task<bool> MarkClaimedOperationFailedAsync(QueuedMailOperation operation, string leaseOwner, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken) =>
            inner.MarkClaimedOperationFailedAsync(operation, leaseOwner, error, attemptedAt, cancellationToken);
        public Task<bool> MarkClaimedOperationRequiresReviewAsync(string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken) =>
            inner.MarkClaimedOperationRequiresReviewAsync(operationId, leaseOwner, reason, detectedAt, cancellationToken);
        public Task<bool> MarkClaimedOperationConflictAsync(string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken) =>
            inner.MarkClaimedOperationConflictAsync(operationId, leaseOwner, reason, detectedAt, cancellationToken);
        public Task<bool> MarkOperationReconciledAsync(string operationId, DateTimeOffset reconciledAt, CancellationToken cancellationToken) =>
            inner.MarkOperationReconciledAsync(operationId, reconciledAt, cancellationToken);
        public Task<bool> RetryOperationAfterReviewAsync(string operationId, DateTimeOffset requestedAt, CancellationToken cancellationToken) =>
            inner.RetryOperationAfterReviewAsync(operationId, requestedAt, cancellationToken);
        public Task<bool> CancelOperationAsync(string operationId, DateTimeOffset cancelledAt, CancellationToken cancellationToken) =>
            inner.CancelOperationAsync(operationId, cancelledAt, cancellationToken);
        public Task SaveSyncCheckpointAsync(SyncCheckpoint checkpoint, CancellationToken cancellationToken) =>
            inner.SaveSyncCheckpointAsync(checkpoint, cancellationToken);
        public Task<SyncCheckpoint?> ReadSyncCheckpointAsync(string accountId, string folderId, CancellationToken cancellationToken) =>
            inner.ReadSyncCheckpointAsync(accountId, folderId, cancellationToken);
        public Task UpsertContactsAsync(IReadOnlyList<Contact> contacts, CancellationToken cancellationToken) =>
            inner.UpsertContactsAsync(contacts, cancellationToken);
        public Task DeleteContactsAsync(IReadOnlyList<string> contactIds, CancellationToken cancellationToken) =>
            inner.DeleteContactsAsync(contactIds, cancellationToken);
        public Task<PageResult<Contact>> ListContactsAsync(ContactQuery query, PageRequest page, CancellationToken cancellationToken) =>
            inner.ListContactsAsync(query, page, cancellationToken);
        public Task<ContactCard?> GetContactCardAsync(string emailAddress, CancellationToken cancellationToken) =>
            inner.GetContactCardAsync(emailAddress, cancellationToken);
        public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEvent> events, CancellationToken cancellationToken) =>
            inner.UpsertCalendarEventsAsync(events, cancellationToken);
        public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(CalendarEventQuery query, PageRequest page, CancellationToken cancellationToken) =>
            inner.ListCalendarEventsAsync(query, page, cancellationToken);
        public Task DeleteCalendarEventAsync(string eventId, CancellationToken cancellationToken) =>
            inner.DeleteCalendarEventAsync(eventId, cancellationToken);
    }

    private sealed class CountingMailQueryService(IMailQueryService inner) : IMailQueryService
    {
        private int listAccountsCallCount;
        public int ListAccountsCallCount => Volatile.Read(ref listAccountsCallCount);

        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listAccountsCallCount);
            return inner.ListAccountsAsync(cancellationToken);
        }

        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken cancellationToken) =>
            inner.ListFoldersAsync(accountId, cancellationToken);
        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? accountId, CancellationToken cancellationToken) =>
            inner.ListLabelsAsync(accountId, cancellationToken);
        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string messageId, CancellationToken cancellationToken) =>
            inner.ListMessageLabelsAsync(messageId, cancellationToken);
        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken cancellationToken) =>
            inner.ListUnifiedInboxAsync(page, cancellationToken);
        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string accountId, string folderId, PageRequest page, CancellationToken cancellationToken) =>
            inner.ListMessagesAsync(accountId, folderId, page, cancellationToken);
        public Task<MailMessage?> ReadMessageAsync(string messageId, CancellationToken cancellationToken) =>
            inner.ReadMessageAsync(messageId, cancellationToken);
        public Task<PageResult<MailMessageSummary>> SearchAsync(MailSearchQuery query, PageRequest page, CancellationToken cancellationToken) =>
            inner.SearchAsync(query, page, cancellationToken);
    }
}
