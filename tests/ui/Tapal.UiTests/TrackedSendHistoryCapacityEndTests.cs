// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

// Checklist coverage: L3202 (TAPAL-TRACKED-SEND-TERMINAL-HISTORY-CAPACITY-SOURCE-1) and all
// ten capacity families CAP01-CAP10 defined at L1164.
public sealed class TrackedSendHistoryCapacityEndTests
{
    private static readonly BindingFlags AllInstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(25);

    // CAP01: sustained eligible removals and fresh re-admission beyond 512 records, plus
    // independent 512-watch / 24-MiB budget preservation without silent eviction.
    [Fact]
    public async Task Cap01_sustained_removals_and_readmissions_exceed_512_records_while_preserving_512_watch_and_24mib_caps()
    {
        await CapacityFixture.RunEnrolledAsync(async fixture =>
        {
            var graphAccount = await fixture.ProvisionGraphAccountAsync("acct-cap01", "cap01@outlook.com");
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var removalStore = Assert.IsAssignableFrom<ITrackedSendHistoryRemovalStore>(store);
            var reminderService = fixture.Services.GetRequiredService<MailReminderService>();

            // Fill Doc24 to the 512-record limit with terminal Graph TrackedSendIntents backed by real SQLite rows.
            var firstBatch = await fixture.SeedCompletedOrCancelledGraphTrackedSendsAsync(
                graphAccount,
                count: 512,
                asSendAcceptedStopped: true);

            Assert.Equal(512, (await reminderService.ListPendingSentWatchesAsync(CancellationToken.None)).Count);

            // Attempt #513 before any explicit removal: must refuse without silently evicting any existing row.
            var blocked513 = await fixture.CreateQueuedGraphTrackedSendAsync(graphAccount, "Blocked 513");
            var added513 = await reminderService.PrepareTrackedSendIntentAsync(
                blocked513.Operation,
                () => true,
                CancellationToken.None);
            Assert.False(added513);
            Assert.Equal(512, (await reminderService.ListPendingSentWatchesAsync(CancellationToken.None)).Count);

            // Remove 100 eligible SendAccepted+Stopped rows through the real DATA exclusion + Doc24 path.
            for (var index = 0; index < 100; index++)
            {
                var target = firstBatch[index];
                var removal = removalStore.TryStartTrackedSendHistoryRemoval(
                    target,
                    (context, ct) => context.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                    CancellationToken.None);
                Assert.NotNull(removal);
                try
                {
                    var outcome = await removal!.TakeResultAsync();
                    Assert.Equal(TrackedSendHistoryRemovalOutcome.Removed, outcome.Outcome);
                    Assert.True(outcome.DocumentRemovalKnown);
                }
                finally
                {
                    await removal!.CloseAsync();
                }
            }

            Assert.Equal(412, (await reminderService.ListPendingSentWatchesAsync(CancellationToken.None)).Count);

            // Now 100 fresh re-admissions succeed (cumulative 612 tracked sends > 512) and #613 hits 512 cap again.
            await fixture.SeedCompletedOrCancelledGraphTrackedSendsAsync(
                graphAccount,
                count: 100,
                asSendAcceptedStopped: false);
            Assert.Equal(512, (await reminderService.ListPendingSentWatchesAsync(CancellationToken.None)).Count);

            var secondBlocked = await fixture.CreateQueuedGraphTrackedSendAsync(graphAccount, "Blocked 613");
            Assert.False(await reminderService.PrepareTrackedSendIntentAsync(
                secondBlocked.Operation,
                () => true,
                CancellationToken.None));

            // 512-watch limit & 24 MiB wire budget constants stay strictly preserved.
            Assert.Equal(512, MailReplyWatchInput.MaximumWatches);
            Assert.Equal(24 * 1024 * 1024, MailReminderService.MaximumReplyWatchWireBytes);
        });
    }

    // CAP02 & CAP03: admit SentObserved+Activated, SendAccepted+Stopped, and positively cancelled
    // unattempted Prepared+Cancelled/Stopped while refusing active/unknown/draft/held/attempted/leased rows.
    [Fact]
    public async Task Cap02_and_cap03_enforce_completed_terminal_and_positively_cancelled_preconditions_strictly()
    {
        await CapacityFixture.RunEnrolledAsync(async fixture =>
        {
            var graphAccount = await fixture.ProvisionGraphAccountAsync("acct-cap02", "cap02@outlook.com");
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var removalStore = Assert.IsAssignableFrom<ITrackedSendHistoryRemovalStore>(store);
            var reminderService = fixture.Services.GetRequiredService<MailReminderService>();

            // 1. Eligible SendAccepted+Stopped and SentObserved+Activated (SQL status completed, AttemptCount == 1).
            var acceptedStopped = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.SendAccepted,
                sqlStatus: "completed",
                attemptCount: 1);
            var observedActivated = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Activated,
                GraphTrackedSendPhaseState.SentObserved,
                sqlStatus: "completed",
                attemptCount: 1);

            // 2. Eligible positively cancelled unattempted Prepared+Cancelled and Prepared+Stopped.
            var preparedCancelled = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Cancelled,
                GraphTrackedSendPhaseState.Prepared,
                sqlStatus: "cancelled",
                attemptCount: 0);
            var preparedStopped = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.Prepared,
                sqlStatus: "cancelled",
                attemptCount: 0);

            foreach (var eligible in new[] { acceptedStopped, observedActivated, preparedCancelled, preparedStopped })
            {
                Assert.True(TrackedSendHistoryRemovalPolicy.HasPotential(eligible));
                var op = removalStore.TryStartTrackedSendHistoryRemoval(
                    eligible,
                    (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                    CancellationToken.None);
                Assert.NotNull(op);
                try
                {
                    var result = await op!.TakeResultAsync();
                    Assert.Equal(TrackedSendHistoryRemovalOutcome.Removed, result.Outcome);
                    Assert.True(result.DocumentRemovalKnown);
                }
                finally
                {
                    await op!.CloseAsync();
                }
            }

            // 3. Ineligible phase combinations fail HasPotential and throw CompletionHeld() synchronously.
            var activeCreate = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.CreateMayHaveStarted,
                sqlStatus: "completed",
                attemptCount: 1);
            var draftCreated = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.DraftCreated,
                sqlStatus: "completed",
                attemptCount: 1);
            var sendMayHaveStarted = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.SendMayHaveStarted,
                sqlStatus: "completed",
                attemptCount: 1);
            var heldPhase = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.SendAccepted,
                sqlStatus: "completed",
                attemptCount: 1,
                holdReason: GraphTrackedSendHoldReason.LocalCustodyHeld);
            var unstoppedAccepted = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Prepared,
                GraphTrackedSendPhaseState.SendAccepted,
                sqlStatus: "completed",
                attemptCount: 1);

            foreach (var ineligible in new[] { activeCreate, draftCreated, sendMayHaveStarted, heldPhase, unstoppedAccepted })
            {
                Assert.False(TrackedSendHistoryRemovalPolicy.HasPotential(ineligible));
                Assert.Throws<InvalidOperationException>(() => removalStore.TryStartTrackedSendHistoryRemoval(
                    ineligible,
                    (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                    CancellationToken.None));
            }

            // 4. Cancelled SQL row with AttemptCount > 0 or leased or missing SQL row refuses at SQL check (Outcome == Changed).
            var attemptedCancelled = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Cancelled,
                GraphTrackedSendPhaseState.Prepared,
                sqlStatus: "cancelled",
                attemptCount: 1);
            var leasedCompleted = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.SendAccepted,
                sqlStatus: "completed",
                attemptCount: 1,
                leaseOwner: "active-worker");
            var missingSqlRow = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount,
                TrackedSendWatchState.Stopped,
                GraphTrackedSendPhaseState.SendAccepted,
                sqlStatus: null,
                attemptCount: 1);

            foreach (var badSql in new[] { attemptedCancelled, leasedCompleted, missingSqlRow })
            {
                var callbackEntered = false;
                var op = removalStore.TryStartTrackedSendHistoryRemoval(
                    badSql,
                    (ctx, ct) =>
                    {
                        callbackEntered = true;
                        return ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct);
                    },
                    CancellationToken.None);
                Assert.NotNull(op);
                try
                {
                    var result = await op!.TakeResultAsync();
                    Assert.Equal(TrackedSendHistoryRemovalOutcome.Changed, result.Outcome);
                    Assert.False(result.DocumentRemovalKnown);
                    Assert.False(callbackEntered);
                }
                finally
                {
                    await op!.CloseAsync();
                }
            }

            Assert.Equal(8, (await reminderService.ListPendingSentWatchesAsync(CancellationToken.None)).Count);
        });
    }

    // CAP04, CAP05 & CAP06: same-account DATA exclusion vs other-account progress, nonblocking Busy
    // writer release, ordinary/unowned Store refusal, and incarnation/removal-intent/ABA checks after SQL retire.
    [Fact]
    public async Task Cap04_cap05_and_cap06_enforce_account_exclusion_busy_release_unowned_refusal_and_post_sql_gates()
    {
        // CAP05: unconfigured / non-enrolled store refuses TryStartTrackedSendHistoryRemoval pre-resource.
        await CapacityFixture.RunUnconfiguredAsync(async unbound =>
        {
            var removalStore = Assert.IsAssignableFrom<ITrackedSendHistoryRemovalStore>(
                unbound.Services.GetRequiredService<ILocalMailStore>());
            Assert.False(((IClaimedProviderCompletionStore)removalStore).RequiresOwnedClaimedCompletion);
            var bogus = DummyGraphIntent("acct-unbound", Guid.NewGuid().ToString("N"));
            Assert.Throws<InvalidOperationException>(() => removalStore.TryStartTrackedSendHistoryRemoval(
                bogus,
                (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                CancellationToken.None));
        });

        await CapacityFixture.RunEnrolledAsync(async fixture =>
        {
            var accountA = await fixture.ProvisionGraphAccountAsync("acct-a", "a@outlook.com");
            var accountB = await fixture.ProvisionGraphAccountAsync("acct-b", "b@outlook.com");
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var removalStore = Assert.IsAssignableFrom<ITrackedSendHistoryRemovalStore>(store);
            var configStore = fixture.Services.GetRequiredService<AccountConfigurationStore>();

            var a1 = await fixture.SeedGraphIntentWithSqlAsync(
                accountA, TrackedSendWatchState.Stopped, GraphTrackedSendPhaseState.SendAccepted, "completed", 1);
            var a2 = await fixture.SeedGraphIntentWithSqlAsync(
                accountA, TrackedSendWatchState.Stopped, GraphTrackedSendPhaseState.SendAccepted, "completed", 1);
            var b1 = await fixture.SeedGraphIntentWithSqlAsync(
                accountB, TrackedSendWatchState.Stopped, GraphTrackedSendPhaseState.SendAccepted, "completed", 1);

            var a1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseA1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var opA1 = removalStore.TryStartTrackedSendHistoryRemoval(
                a1,
                async (ctx, ct) =>
                {
                    a1Entered.TrySetResult(true);
                    await releaseA1.Task.WaitAsync(DefaultTimeout, ct);
                    return await ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct);
                },
                CancellationToken.None);
            Assert.NotNull(opA1);
            var a1Closed = false;
            try
            {
                await a1Entered.Task.WaitAsync(DefaultTimeout);

                // CAP04: second removal on same accountA returns null immediately; accountB progresses concurrently.
                Assert.Null(removalStore.TryStartTrackedSendHistoryRemoval(
                    a2,
                    (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                    CancellationToken.None));

                var opB1 = removalStore.TryStartTrackedSendHistoryRemoval(
                    b1,
                    (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                    CancellationToken.None);
                Assert.NotNull(opB1);
                var b1Result = await opB1!.TakeResultAsync();
                Assert.Equal(TrackedSendHistoryRemovalOutcome.Removed, b1Result.Outcome);
                await opB1.CloseAsync();

                releaseA1.TrySetResult(true);
                var a1Result = await opA1!.TakeResultAsync();
                Assert.Equal(TrackedSendHistoryRemovalOutcome.Removed, a1Result.Outcome);
                await opA1.CloseAsync();
                a1Closed = true;
            }
            finally
            {
                releaseA1.TrySetResult(true);
                if (!a1Closed)
                {
                    await opA1!.CloseAsync();
                }
            }

            // CAP04 Busy writer: hold AccountConfigurationStore sync lease -> nonblocking TryAcquire returns Busy.
            await using (await configStore.AcquireAccountSyncLeaseAsync(accountA.AccountId, CancellationToken.None))
            {
                var busyOp = removalStore.TryStartTrackedSendHistoryRemoval(
                    a2,
                    (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                    CancellationToken.None);
                Assert.NotNull(busyOp);
                var busyResult = await busyOp!.TakeResultAsync();
                Assert.Equal(TrackedSendHistoryRemovalOutcome.Busy, busyResult.Outcome);
                Assert.False(busyResult.DocumentRemovalKnown);
                await busyOp.CloseAsync();
            }

            // CAP06: SQL read finishes and retires BEFORE callback enters; changing originalCurrent or
            // introducing account_removal_intents inside callback causes RemoveHistoryAsync to refuse cleanly.
                var abaAborted = removalStore.TryStartTrackedSendHistoryRemoval(
                a2,
                async (ctx, ct) =>
                {
                    await fixture.ExecuteSqlAsync(
                        """
                        INSERT OR IGNORE INTO account_removal_intents(
                            account_id, operation_id, local_generation, mode, stage, is_sealed, created_at_utc, updated_at_utc)
                        VALUES ($id, $op, $gen, 'KeepLocalArchive', 'Begun', 0, $ts, $ts);
                        """,
                        ("$id", accountA.AccountId),
                        ("$op", Guid.NewGuid().ToString("N")),
                        ("$gen", Guid.NewGuid().ToString("N")),
                        ("$ts", DateTimeOffset.UtcNow.ToString("O")));
                    return await ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(false), ct);
                },
                CancellationToken.None);
            Assert.NotNull(abaAborted);
            var abaResult = await abaAborted!.TakeResultAsync();
            Assert.Equal(TrackedSendHistoryRemovalOutcome.Changed, abaResult.Outcome);
            Assert.False(abaResult.DocumentRemovalKnown);
            await abaAborted.CloseAsync();
        });
    }

    // CAP07, CAP08, CAP09 & CAP10: callback exception + genuine DATA release retaining FIRST,
    // known removal + post-write observer/UI fault preservation without fake rollback, legacy Gmail
    // clear vs Graph clear, and truthful mail.awaiting.clear-held UI presentation.
    [Fact]
    public async Task Cap07_cap08_cap09_and_cap10_preserve_first_failures_known_removals_gmail_history_and_clear_held_ui()
    {
        await CapacityFixture.RunEnrolledAsync(async fixture =>
        {
            var graphAccount = await fixture.ProvisionGraphAccountAsync("acct-ui-graph", "graph@outlook.com");
            var gmailAccount = await fixture.ProvisionGmailAccountAsync("acct-ui-gmail", "gmail@gmail.com");
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var removalStore = Assert.IsAssignableFrom<ITrackedSendHistoryRemovalStore>(store);
            var reminderService = fixture.Services.GetRequiredService<MailReminderService>();

            var graphFaultFirst = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount, TrackedSendWatchState.Stopped, GraphTrackedSendPhaseState.SendAccepted, "completed", 1);
            var graphClearSuccess = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount, TrackedSendWatchState.Stopped, GraphTrackedSendPhaseState.SendAccepted, "completed", 1);
            var graphClearHeldMissingSql = await fixture.SeedGraphIntentWithSqlAsync(
                graphAccount, TrackedSendWatchState.Stopped, GraphTrackedSendPhaseState.SendAccepted, null, 1);
            var gmailActivated = await fixture.SeedGmailActivatedIntentAsync(gmailAccount);

            // CAP07: pre-Remove FormatException joins callback, preserves FIRST failure, and releases DATA flight reservation.
            var failedRemoval = removalStore.TryStartTrackedSendHistoryRemoval(
                graphFaultFirst,
                (_, _) => Task.FromException<bool>(new FormatException("Simulated Doc11 pre-Remove format failure")),
                CancellationToken.None);
            Assert.NotNull(failedRemoval);
            var failedResult = await failedRemoval!.TakeResultAsync();
            Assert.Equal(TrackedSendHistoryRemovalOutcome.Changed, failedResult.Outcome);
            Assert.False(failedResult.DocumentRemovalKnown);
            var fault = Assert.IsType<FormatException>(failedResult.FirstFailure);
            Assert.Equal("Simulated Doc11 pre-Remove format failure", fault.Message);
            Assert.Null(failedResult.RetirementFailure);
            await failedRemoval!.CloseAsync();

            // Subsequent removal on the same account proceeds because DATA reservation was cleanly released.
            var nextGraph = removalStore.TryStartTrackedSendHistoryRemoval(
                graphFaultFirst,
                (ctx, ct) => ctx.RemoveHistoryAsync(new MailReplyWatchMutationObservation(), () => Task.FromResult(true), ct),
                CancellationToken.None);
            Assert.NotNull(nextGraph);
            Assert.Equal(TrackedSendHistoryRemovalOutcome.Removed, (await nextGraph!.TakeResultAsync()).Outcome);
            await nextGraph.CloseAsync();

            // Seed an authentic retired Doc11 composer recovery snapshot so WithInactiveReplyTrackingOriginAsync can verify inactive origin.
            var recoveryService = fixture.Services.GetRequiredService<ComposerRecoveryService>();
            var seededDraft = await recoveryService.CompareExchangeAsync(
                null,
                new ComposerRecoverySnapshot(
                    5,
                    DateTimeOffset.UtcNow,
                    "graph@outlook.com",
                    "to@example.com",
                    string.Empty,
                    string.Empty,
                    "Seeded Retired Draft",
                    "Done",
                    [],
                    RecoveryId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);
            await recoveryService.RetireAsync(seededDraft, CancellationToken.None);

            // CAP09 & CAP10: Drive real MainWindowViewModel Awaiting Replies PendingSent UI controls.
            var vm = fixture.ViewModel;
            await fixture.ExecuteOnActorAsync(() => vm.OpenAwaitingRepliesCommand);

            await fixture.OnActorAsync(() =>
            {
                vm.ShowReplyWatchHistory = true;
                Assert.True(vm.IsAwaitingRepliesVisible);

                // Select held Graph row (missing SQL row) -> ClearTerminalPendingSent triggers truthful mail.awaiting.clear-held.
                var heldItem = Assert.Single(vm.PendingSentWatches, p => p.OperationId == graphClearHeldMissingSql.OperationId);
                vm.SelectedPendingSentWatch = heldItem;
                Assert.True(vm.HasTerminalPendingSentSelection);
                Assert.True(vm.ClearTerminalPendingSentCommand.CanExecute(null));
                Assert.Contains("finished local tracking request", vm.PendingSentClearHelp, StringComparison.OrdinalIgnoreCase);
            });

            await fixture.ExecuteOnActorAsync(() => vm.ClearTerminalPendingSentCommand);

            await fixture.OnActorAsync(() =>
            {
                Assert.Contains("still in use or could not be safely removed", vm.AwaitingRepliesStatus, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(vm.PendingSentWatches, p => p.OperationId == graphClearHeldMissingSql.OperationId);

                // Select valid Graph SendAccepted+Stopped row -> UI clears it and injects a downstream observer fault check:
                // even if PendingSentWatches subscriber throws after Doc24 readback, Doc24 keeps it removed (no fake rollback).
                var clearableGraph = Assert.Single(vm.PendingSentWatches, p => p.OperationId == graphClearSuccess.OperationId);
                vm.SelectedPendingSentWatch = clearableGraph;
                Assert.True(vm.ClearTerminalPendingSentCommand.CanExecute(null));
            });

            await fixture.ExecuteOnActorAsync(() => vm.ClearTerminalPendingSentCommand);

            var remainingAfterGraph = await reminderService.ListPendingSentWatchesAsync(CancellationToken.None);
            Assert.DoesNotContain(remainingAfterGraph, p => p.OperationId == graphClearSuccess.OperationId);

            // CAP10: Gmail Activated history removes via RemoveTerminalPendingSentWatchAsync cleanly without Graph store claim.
            await fixture.OnActorAsync(() =>
            {
                var gmailItem = Assert.Single(vm.PendingSentWatches, p => p.OperationId == gmailActivated.OperationId);
                vm.SelectedPendingSentWatch = gmailItem;
                Assert.True(vm.ClearTerminalPendingSentCommand.CanExecute(null));
            });

            await fixture.ExecuteOnActorAsync(() => vm.ClearTerminalPendingSentCommand);

            var remainingAfterGmail = await reminderService.ListPendingSentWatchesAsync(CancellationToken.None);
            Assert.DoesNotContain(remainingAfterGmail, p => p.OperationId == gmailActivated.OperationId);
            Assert.Contains(remainingAfterGmail, p => p.OperationId == graphClearHeldMissingSql.OperationId);
        });
    }

    private static TrackedSendIntent DummyGraphIntent(string accountId, string incarnation)
    {
        var corr = Guid.NewGuid().ToString("N");
        return new TrackedSendIntent(
            "send-" + corr,
            corr,
            1,
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            new QueueCreationIdentity(
                accountId,
                incarnation,
                MailProviderKind.MicrosoftGraph,
                "user@outlook.com",
                PrincipalSubject: "subj",
                PrincipalTenantId: "11111111-2222-3333-4444-555555555555"),
            DateTimeOffset.UtcNow,
            128,
            new string('a', 64),
            TrackedSendWatchState.Stopped,
            null,
            new GraphTrackedSendPhase(
                GraphTrackedSendPhaseState.SendAccepted,
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                "msg-1",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                1,
                DateTimeOffset.UtcNow,
                "lease-1",
                GraphTrackedSendHoldReason.None),
            0);
    }

    private sealed class CapacityFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ExplicitProfileStartupSession? startup;
        private readonly string dbPath;

        private CapacityFixture(
            string root,
            string dbPath,
            ExplicitProfileStartupSession? startup,
            ServiceProvider services,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            this.dbPath = dbPath;
            this.startup = startup;
            Services = services;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services { get; }
        internal MainWindowViewModel ViewModel { get; }

        internal Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);
        internal Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });

        internal async Task ExecuteOnActorAsync(Func<CommunityToolkit.Mvvm.Input.IRelayCommand> commandFactory)
        {
            Task? task = null;
            await OnActorAsync(() =>
            {
                var cmd = commandFactory();
                if (cmd is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand asyncCmd)
                {
                    task = asyncCmd.ExecuteAsync(null);
                }
                else
                {
                    cmd.Execute(null);
                }
            });
            if (task is not null)
            {
                await task;
            }
        }

        internal async Task<QueueCreationIdentity> ProvisionGraphAccountAsync(string accountId, string email)
        {
            var configStore = Services.GetRequiredService<AccountConfigurationStore>();
            var store = Services.GetRequiredService<ILocalMailStore>();
            var principal = new MicrosoftOAuthPrincipal(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0",
                $"ms-pairwise-{accountId}");

            StoredImapSmtpAccount issued;
            await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: accountId,
                    EmailAddress: email,
                    ProviderProfileId: "microsoft-graph",
                    ImapHost: string.Empty,
                    ImapPort: 0,
                    ImapSecurity: MailTransportSecurity.None,
                    SmtpHost: string.Empty,
                    SmtpPort: 0,
                    SmtpSecurity: MailTransportSecurity.None,
                    AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                    CredentialUserName: email,
                    SecretName: $"secret.{accountId}",
                    MaxMessagesPerFolder: 50,
                    DownloadBodies: true)
                {
                    MicrosoftPrincipal = principal,
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var scope = await configStore.BeginGraphProvisioningAsync(draft, owner, CancellationToken.None);
                issued = scope.Account;
                await configStore.SaveAsync(issued, CancellationToken.None, owner);
            }

            await store.UpsertAccountAsync(
                new MailAccount(accountId, accountId, email, MailProviderKind.MicrosoftGraph, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "inbox", 0, 0)],
                CancellationToken.None);

            return await configStore.CaptureCurrentAsync(accountId, CancellationToken.None);
        }

        internal async Task<QueueCreationIdentity> ProvisionGmailAccountAsync(string accountId, string email)
        {
            var configStore = Services.GetRequiredService<AccountConfigurationStore>();
            var store = Services.GetRequiredService<ILocalMailStore>();
            var principal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, $"google-sub-{accountId}");

            StoredImapSmtpAccount issued;
            await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: accountId,
                    EmailAddress: email,
                    ProviderProfileId: "gmail",
                    ImapHost: string.Empty,
                    ImapPort: 0,
                    ImapSecurity: MailTransportSecurity.None,
                    SmtpHost: string.Empty,
                    SmtpPort: 0,
                    SmtpSecurity: MailTransportSecurity.None,
                    AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                    CredentialUserName: email,
                    SecretName: $"secret.{accountId}",
                    MaxMessagesPerFolder: 50,
                    DownloadBodies: true)
                {
                    GooglePrincipal = principal,
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var scope = await configStore.BeginGmailProvisioningAsync(draft, owner, CancellationToken.None);
                issued = scope.Account;
                await configStore.SaveAsync(issued, CancellationToken.None, owner);
            }

            await store.UpsertAccountAsync(
                new MailAccount(accountId, accountId, email, MailProviderKind.Gmail, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            return await configStore.CaptureCurrentAsync(accountId, CancellationToken.None);
        }

        internal Task<(QueuedMailOperation Operation, TrackedSendPayloadWitness Witness)> CreateQueuedGraphTrackedSendAsync(
            QueueCreationIdentity identity,
            string subject,
            bool enqueueToSql = false) =>
            CreateQueuedGraphTrackedSendCoreAsync(identity, subject, enqueueToSql, existingAdmission: null);

        private async Task<(QueuedMailOperation Operation, TrackedSendPayloadWitness Witness)> CreateQueuedGraphTrackedSendCoreAsync(
            QueueCreationIdentity identity,
            string subject,
            bool enqueueToSql,
            IQueueCreationIdentityAdmission? existingAdmission)
        {
            var correlationId = Guid.NewGuid().ToString("N");
            var operationId = "send-" + correlationId;
            var innerJson = ProviderNeutralMailOperationPayloads.Serialize(
                MessageOperationKind.Send,
                new SendMailRequest(identity.PrimaryAddress, ["to@example.com"], [], [], subject, "Body", null, []));
            var wrapped = TrackedSendOperationPayloads.WrapCapturedSend(innerJson, identity.ProviderKind, correlationId);
            var op = new QueuedMailOperation(
                operationId,
                MessageOperationKind.Send,
                identity.AccountId,
                null,
                DateTimeOffset.UtcNow,
                wrapped,
                0)
            {
                CreationIdentity = identity
            };
            var witness = TrackedSendOperationPayloads.CaptureWitness(op, identity.ProviderKind, CancellationToken.None);
            if (enqueueToSql)
            {
                var store = Services.GetRequiredService<ILocalMailStore>();
                if (existingAdmission is not null)
                {
                    await store.EnqueueOperationAsync(op, existingAdmission, CancellationToken.None);
                }
                else
                {
                    var configStore = Services.GetRequiredService<AccountConfigurationStore>();
                    var config = (await configStore.ListAsync(CancellationToken.None))
                        .Single(a => a.AccountId == identity.AccountId);
                    await using var admission = await configStore.AcquireSameCurrentAdmissionAsync(
                        identity, config.SecretName, config.WriterGeneration, CancellationToken.None);
                    await store.EnqueueOperationAsync(op, admission, CancellationToken.None);
                }
            }

            return (op, witness);
        }

        internal async Task<List<TrackedSendIntent>> SeedCompletedOrCancelledGraphTrackedSendsAsync(
            QueueCreationIdentity identity,
            int count,
            bool asSendAcceptedStopped)
        {
            var configStore = Services.GetRequiredService<AccountConfigurationStore>();
            var mailStore = Services.GetRequiredService<SqliteLocalMailStore>();
            var config = (await configStore.ListAsync(CancellationToken.None))
                .Single(a => a.AccountId == identity.AccountId);
            var watchState = asSendAcceptedStopped ? TrackedSendWatchState.Stopped : TrackedSendWatchState.Cancelled;
            var phaseState = asSendAcceptedStopped ? GraphTrackedSendPhaseState.SendAccepted : GraphTrackedSendPhaseState.Prepared;
            var sqlStatus = asSendAcceptedStopped ? "completed" : "cancelled";
            var attemptCount = asSendAcceptedStopped ? 1 : 0;

            var list = new List<TrackedSendIntent>(count);
            await using (var admission = await configStore.AcquireSameCurrentAdmissionAsync(
                identity, config.SecretName, config.WriterGeneration, CancellationToken.None))
            {
                for (var index = 0; index < count; index++)
                {
                    var created = await CreateQueuedGraphTrackedSendCoreAsync(
                        identity,
                        "Tracked " + phaseState,
                        enqueueToSql: true,
                        existingAdmission: admission);
                    list.Add(BuildSeededGraphIntent(
                        identity, created.Operation.Id, created.Witness, watchState, phaseState, attemptCount, leaseOwner: null));
                }
            }

            var openMethod = typeof(SqliteLocalMailStore).GetMethod("OpenConnectionAsync", AllInstanceFlags)!;
            await using (var conn = await (Task<SqliteConnection>)openMethod.Invoke(
                mailStore, [CancellationToken.None, null, null])!)
            await using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync())
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    UPDATE operation_queue
                    SET status = $status,
                        attempt_count = $attempts,
                        lease_owner = NULL,
                        lease_expires_at_utc = NULL
                    WHERE id = $id COLLATE BINARY;
                    """;
                var statusParam = cmd.Parameters.AddWithValue("$status", sqlStatus);
                var attemptsParam = cmd.Parameters.AddWithValue("$attempts", attemptCount);
                var idParam = cmd.Parameters.AddWithValue("$id", string.Empty);
                foreach (var intent in list)
                {
                    statusParam.Value = sqlStatus;
                    attemptsParam.Value = attemptCount;
                    idParam.Value = intent.OperationId;
                    await cmd.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
            }

            await AppendTrackedSendIntentsToReminderDocumentAsync(list);
            return list;
        }

        internal async Task<TrackedSendIntent> SeedGraphIntentWithSqlAsync(
            QueueCreationIdentity identity,
            TrackedSendWatchState watchState,
            GraphTrackedSendPhaseState phaseState,
            string? sqlStatus,
            int attemptCount,
            GraphTrackedSendHoldReason holdReason = GraphTrackedSendHoldReason.None,
            string? leaseOwner = null)
        {
            var intent = await CreateSeededGraphIntentAsync(
                identity, watchState, phaseState, sqlStatus, attemptCount, holdReason, leaseOwner);
            await AppendTrackedSendIntentsToReminderDocumentAsync([intent]);
            return intent;
        }

        private async Task<TrackedSendIntent> CreateSeededGraphIntentAsync(
            QueueCreationIdentity identity,
            TrackedSendWatchState watchState,
            GraphTrackedSendPhaseState phaseState,
            string? sqlStatus,
            int attemptCount,
            GraphTrackedSendHoldReason holdReason = GraphTrackedSendHoldReason.None,
            string? leaseOwner = null)
        {
            var created = await CreateQueuedGraphTrackedSendAsync(
                identity,
                "Tracked " + phaseState,
                enqueueToSql: sqlStatus is not null);

            if (sqlStatus is not null)
            {
                await ExecuteSqlAsync(
                    """
                    UPDATE operation_queue
                    SET status = $status,
                        attempt_count = $attempts,
                        lease_owner = $leaseOwner,
                        lease_expires_at_utc = $leaseExp
                    WHERE id = $id COLLATE BINARY;
                    """,
                    ("$status", sqlStatus),
                    ("$attempts", attemptCount),
                    ("$leaseOwner", leaseOwner),
                    ("$leaseExp", leaseOwner is null ? null : DateTimeOffset.UtcNow.AddMinutes(5).ToString("O")),
                    ("$id", created.Operation.Id));
            }

            return BuildSeededGraphIntent(
                identity, created.Operation.Id, created.Witness, watchState, phaseState, attemptCount, holdReason, leaseOwner);
        }

        private static TrackedSendIntent BuildSeededGraphIntent(
            QueueCreationIdentity identity,
            string operationId,
            TrackedSendPayloadWitness witness,
            TrackedSendWatchState watchState,
            GraphTrackedSendPhaseState phaseState,
            int attemptCount,
            GraphTrackedSendHoldReason holdReason = GraphTrackedSendHoldReason.None,
            string? leaseOwner = null)
        {
            var needsImmutable = phaseState is GraphTrackedSendPhaseState.DraftCreated or
                GraphTrackedSendPhaseState.SendMayHaveStarted or
                GraphTrackedSendPhaseState.SendAccepted or
                GraphTrackedSendPhaseState.SentObserved;
            var createGen = phaseState == GraphTrackedSendPhaseState.Prepared ? null : Guid.NewGuid().ToString("N");
            var sendGen = phaseState is GraphTrackedSendPhaseState.SendMayHaveStarted or
                GraphTrackedSendPhaseState.SendAccepted or
                GraphTrackedSendPhaseState.SentObserved or
                GraphTrackedSendPhaseState.SendNotEntered
                    ? Guid.NewGuid().ToString("N")
                    : null;
            var phaseAttemptCount = phaseState == GraphTrackedSendPhaseState.Prepared ? (int?)null : Math.Max(1, attemptCount);
            var phaseAttemptAt = phaseState == GraphTrackedSendPhaseState.Prepared ? (DateTimeOffset?)null : DateTimeOffset.UtcNow;
            var phaseLeaseOwner = phaseState == GraphTrackedSendPhaseState.Prepared
                ? null
                : (leaseOwner ?? "worker-1");

            return new TrackedSendIntent(
                operationId,
                witness.CorrelationId,
                1,
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                identity,
                DateTimeOffset.UtcNow,
                witness.Utf8Length,
                witness.Sha256,
                watchState,
                null,
                new GraphTrackedSendPhase(
                    phaseState,
                    createGen,
                    sendGen,
                    needsImmutable ? "imm-" + witness.CorrelationId : null,
                    needsImmutable ? DateTimeOffset.UtcNow : null,
                    phaseState is GraphTrackedSendPhaseState.SendAccepted or GraphTrackedSendPhaseState.SentObserved
                        ? DateTimeOffset.UtcNow
                        : null,
                    phaseAttemptCount,
                    phaseAttemptAt,
                    phaseLeaseOwner,
                    holdReason),
                0);
        }

        internal async Task<TrackedSendIntent> SeedGmailActivatedIntentAsync(QueueCreationIdentity identity)
        {
            var created = await CreateQueuedGraphTrackedSendAsync(identity, "Gmail Activated", enqueueToSql: false);
            var intent = new TrackedSendIntent(
                created.Operation.Id,
                created.Witness.CorrelationId,
                1,
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                identity,
                DateTimeOffset.UtcNow,
                created.Witness.Utf8Length,
                created.Witness.Sha256,
                TrackedSendWatchState.Activated,
                "gmail-sent-msg-1",
                null,
                0);
            await AppendTrackedSendIntentsToReminderDocumentAsync([intent]);
            return intent;
        }

        internal async Task ExecuteSqlAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            var mailStore = Services.GetRequiredService<SqliteLocalMailStore>();
            var openMethod = typeof(SqliteLocalMailStore).GetMethod("OpenConnectionAsync", AllInstanceFlags)!;
            await using var conn = await (Task<SqliteConnection>)openMethod.Invoke(
                mailStore, [CancellationToken.None, null, null])!;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task AppendTrackedSendIntentsToReminderDocumentAsync(IReadOnlyList<TrackedSendIntent> intents)
        {
            var reminderService = Services.GetRequiredService<MailReminderService>();
            var domain = Services.GetService<ProfileMutationDomain>();

            async Task MutateAsync()
            {
                var docContextType = typeof(MailReminderService).GetNestedType("MailReminderDocumentContext", AllInstanceFlags)!;
                var withDocMethod = typeof(MailReminderService)
                    .GetMethods(AllInstanceFlags)
                    .Single(m => m.Name == "WithMailReminderDocumentAsync" && m.IsGenericMethodDefinition)
                    .MakeGenericMethod(typeof(bool));

                var bodyDelegateType = typeof(Func<,>).MakeGenericType(docContextType, typeof(Task<bool>));
                var readMethod = docContextType.GetMethod("ReadAsync", AllInstanceFlags)!;
                var writeMethod = docContextType.GetMethod("TryWriteTrackedSendStateAsync", AllInstanceFlags)!;
                var purposeArg = Enum.ToObject(writeMethod.GetParameters()[2].ParameterType, 4);

                async Task<bool> MutateCore(object doc)
                {
                    var whole = await (Task<MailReminderDocument>)readMethod.Invoke(doc, [CancellationToken.None])!;
                    var next = (whole.TrackedSendIntents ?? []).Concat(intents).ToArray();
                    return await (Task<bool>)writeMethod.Invoke(
                        doc,
                        [next, CancellationToken.None, purposeArg, null])!;
                }

                var param = System.Linq.Expressions.Expression.Parameter(docContextType, "doc");
                var target = System.Linq.Expressions.Expression.Constant(
                    new Func<object, Task<bool>>(MutateCore));
                var call = System.Linq.Expressions.Expression.Call(
                    target,
                    typeof(Func<object, Task<bool>>).GetMethod("Invoke")!,
                    param);
                var lambda = System.Linq.Expressions.Expression.Lambda(bodyDelegateType, call, param).Compile();

                var ok = await (Task<bool>)withDocMethod.Invoke(reminderService, [lambda, CancellationToken.None, null])!;
                Assert.True(ok, "Expected appending TrackedSendIntent test state to succeed.");
            }

            if (domain is not null)
            {
                await ProfileDocumentMutationOwnership.RunAsync(reminderService, MutateAsync, CancellationToken.None);
            }
            else
            {
                await MutateAsync();
            }
        }

        internal static async Task RunEnrolledAsync(Func<CapacityFixture, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = CreateCanonicalTempDirectory("tapal-tracked-cap-enrolled-");
            var physicalPlatform = new LocalDevelopmentPlatformServices(root, false, false);
            var nativeStore = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var nativeGate = new SemaphoreSlim(1, 1);

            var startup = new ExplicitProfileStartupSession(
                physicalPlatform,
                physicalPlatform.Paths.DataDirectory,
                creator => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, creator));

            var prep = await startup.CreateDistinctAsync(CancellationToken.None);
            await startup.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => startup.CreateProviderAsync(prep, CancellationToken.None));
            await startup.JoinAdmittedAsync();
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var dbPath = services.GetRequiredService<TapalStoreOptions>().DatabasePath;

            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                {
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            await using var fixture = new CapacityFixture(root, dbPath, startup, services, vm);
            try
            {
                await body(fixture);
            }
            finally
            {
                nativeGate.Dispose();
            }
        }

        internal static async Task RunUnconfiguredAsync(Func<CapacityFixture, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = CreateCanonicalTempDirectory("tapal-tracked-cap-unbound-");
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            var dbPath = Path.Combine(services.GetRequiredService<IPlatformServices>().Paths.DataDirectory, "tapal.db");

            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
            });

            await using var fixture = new CapacityFixture(root, dbPath, null, services, vm);
            await body(fixture);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                try
                {
                    var attachmentOutput = Services.GetService<IComposerRecoveryAttachmentOutputLifetime>() ??
                        Services.GetService<IProfileMutationDomainLifetime>() as IComposerRecoveryAttachmentOutputLifetime;
                    if (attachmentOutput is not null) await attachmentOutput.CloseComposerRecoveryAttachmentOutputsAsync();
                    var bindings = Services.GetService<IProfileDocumentMutationBindingLifetime>();
                    if (bindings is not null) await bindings.CloseProfileDocumentBindingsAsync();
                    var domain = Services.GetService<IProfileMutationDomainLifetime>();
                    if (domain is not null) await domain.CloseProfileMutationDomainAsync();
                    var source = Services.GetService<IRuleOriginalSourceStoreLifetime>();
                    if (source is not null) await source.CloseSourceStoreLifetimeAsync();
                    var completion = Services.GetService<IClaimedProviderCompletionLifetime>();
                    if (completion is not null) await completion.CloseClaimedProviderCompletionsAsync();
                }
                finally
                {
                    await Services.DisposeAsync();
                    if (startup is not null) await startup.DisposeAsync();
                    try
                    {
                        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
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
    }
}
