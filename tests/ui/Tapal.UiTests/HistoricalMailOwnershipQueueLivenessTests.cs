// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

// Checklist coverage: L941 (A2-Q1 deferred test child: synchronous reentry, repeated
// posted turns, cancellation/faults, headless & off-actor entry, disposal on installed
// Historical V4) and direct roll-up parent L935.
public sealed class HistoricalMailOwnershipQueueLivenessTests
{
    private static readonly BindingFlags AllInstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Synchronous_reentry_and_property_feedback_coalesce_without_runaway_loops()
    {
        var observationCount = 0;
        var reentrantAccountSwitchTriggered = false;
        await HistoricalOwnershipFixture.RunHeadlessAsync(
            onObserveAsync: async (inner, accountId, cursor, ct) =>
            {
                Interlocked.Increment(ref observationCount);
                return await inner.ObserveHistoricalMailOwnershipAsync(accountId, cursor, ct);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    var firstAccount = viewModel.Accounts.First(a => a.Id == "acct-one");
                    viewModel.OpenSettingsCompanionCommand.Execute(null);
                    viewModel.ShowSettingsSectionCommand.Execute("accounts");

                    viewModel.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(MainWindowViewModel.GlobalUnassignedMailOwnershipSummary) &&
                            !reentrantAccountSwitchTriggered)
                        {
                            reentrantAccountSwitchTriggered = true;
                            var secondAccount = viewModel.Accounts.FirstOrDefault(a => a.Id == "acct-two");
                            if (secondAccount is not null)
                            {
                                // Reentrant command/setter inside global notification callback must coalesce safely.
                                InvokePrivate(viewModel, "SelectAccountForSettings", secondAccount);
                                InvokePrivate(viewModel, "QueueHistoricalMailOwnershipRefresh");
                            }
                        }
                    };

                    InvokePrivate(viewModel, "SelectAccountForSettings", firstAccount);
                });

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                {
                    var second = viewModel.Accounts.FirstOrDefault(a => a.Id == "acct-two");
                    return reentrantAccountSwitchTriggered &&
                        viewModel.SelectedAccount?.Id == "acct-two" &&
                        second is not null &&
                        second.LocalMailOwnershipSummary.Contains("no retained", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(viewModel.GlobalUnassignedMailOwnershipSummary) &&
                        !viewModel.GlobalUnassignedMailOwnershipSummary.Contains("Checking", StringComparison.OrdinalIgnoreCase) &&
                        !viewModel.GlobalUnassignedMailOwnershipSummary.Contains("pending", StringComparison.OrdinalIgnoreCase);
                }));

                // Allow any queued coalesced follow-up turn to settle and verify bounded observation count.
                await Task.Delay(120);
                var count = Volatile.Read(ref observationCount);
                Assert.InRange(count, 2, 16);
                Assert.True(reentrantAccountSwitchTriggered);

                await fixture.OnActorAsync(() =>
                {
                    var second = viewModel.Accounts.First(a => a.Id == "acct-two");
                    Assert.Equal(second.Id, viewModel.SelectedAccount?.Id);
                    Assert.Contains("no retained", second.LocalMailOwnershipSummary, StringComparison.OrdinalIgnoreCase);

                    // Equal-value nested SetLocalMailOwnership keeps latest intent cleanly.
                    var observation = new HistoricalMailOwnershipObservation(
                        second.Id,
                        DateTimeOffset.UtcNow,
                        HistoricalMailOwnershipStatus.Complete,
                        AccountExists: true,
                        FolderLinkCount: 0,
                        LabelLinkCount: 0,
                        UnassignedLinkCount: 0,
                        Facts: [],
                        HasMore: false,
                        NextCursor: null);
                    var nestedUpdated = false;
                    void ReentrantNodeHandler(object? s, PropertyChangingEventArgs e)
                    {
                        if (!nestedUpdated)
                        {
                            nestedUpdated = true;
                            second.SetLocalMailOwnership(observation);
                        }
                    }

                    second.PropertyChanging += ReentrantNodeHandler;
                    try
                    {
                        second.SetLocalMailOwnership(observation);
                    }
                    finally
                    {
                        second.PropertyChanging -= ReentrantNodeHandler;
                    }

                    Assert.Contains("no retained", second.LocalMailOwnershipSummary, StringComparison.OrdinalIgnoreCase);
                });
            });
    }

    [Fact]
    public async Task Repeated_posted_turns_supersede_older_flights_and_enforce_single_recovery_budget()
    {
        var firstFlightStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedAccounts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var callSequence = 0;

        await HistoricalOwnershipFixture.RunHeadlessAsync(
            onObserveAsync: async (inner, accountId, cursor, ct) =>
            {
                var seq = Interlocked.Increment(ref callSequence);
                observedAccounts.Enqueue(accountId);
                if (seq == 1)
                {
                    firstFlightStarted.TrySetResult(true);
                    using var reg = ct.Register(() => releaseFirstFlight.TrySetCanceled(ct));
                    await releaseFirstFlight.Task.WaitAsync(DefaultTimeout, ct);
                }

                return await inner.ObserveHistoricalMailOwnershipAsync(accountId, cursor, ct);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    viewModel.OpenSettingsCompanionCommand.Execute(null);
                    viewModel.ShowSettingsSectionCommand.Execute("accounts");
                    var acct1 = viewModel.Accounts.First(a => a.Id == "acct-one");
                    InvokePrivate(viewModel, "SelectAccountForSettings", acct1);
                });

                await firstFlightStarted.Task.WaitAsync(DefaultTimeout);

                // Post repeated superseding selection turns while the first observation is still pending.
                await fixture.OnActorAsync(() =>
                {
                    var acct2 = viewModel.Accounts.First(a => a.Id == "acct-two");
                    InvokePrivate(viewModel, "SelectAccountForSettings", acct2);
                    InvokePrivate(viewModel, "QueueHistoricalMailOwnershipRefresh");
                });

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                {
                    var acct2 = viewModel.Accounts.First(a => a.Id == "acct-two");
                    return acct2.LocalMailOwnershipSummary.Contains("no retained", StringComparison.OrdinalIgnoreCase);
                }));

                // Trigger an interrupted global notification callback and verify the recovery budget is capped at 1.
                var injectFaultOnGlobalNotice = true;
                await fixture.OnActorAsync(() =>
                {
                    void FaultOnce(object? sender, PropertyChangedEventArgs args)
                    {
                        if (args.PropertyName == nameof(MainWindowViewModel.GlobalUnassignedMailOwnershipSummary) &&
                            injectFaultOnGlobalNotice)
                        {
                            injectFaultOnGlobalNotice = false;
                            throw new InvalidOperationException("Simulated UI binding observer fault");
                        }
                    }

                    viewModel.PropertyChanged += FaultOnce;
                    try
                    {
                        InvokePrivate(viewModel, "QueueHistoricalMailOwnershipAfterUserSelection");
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= FaultOnce;
                    }
                });

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                {
                    var recoveryBudget = GetPrivateField<int>(viewModel, "historicalOwnershipGlobalRecoveryBudget");
                    return recoveryBudget <= 1 && !string.IsNullOrWhiteSpace(viewModel.GlobalUnassignedMailOwnershipSummary);
                }));

                Assert.Contains("acct-two", observedAccounts);
            });
    }

    [Fact]
    public async Task Observer_cancellation_and_faults_fail_closed_without_preserving_unverified_clean_claims()
    {
        var mode = 0; // 0 = clean, 1 = OperationCanceledException, 2 = IOException fault, 3 = recover clean

        await HistoricalOwnershipFixture.RunHeadlessAsync(
            onObserveAsync: async (inner, accountId, cursor, ct) =>
            {
                var currentMode = Volatile.Read(ref mode);
                if (currentMode == 1)
                {
                    throw new OperationCanceledException("Simulated observer cancellation");
                }
                if (currentMode == 2)
                {
                    throw new IOException("Simulated SQLite read failure");
                }
                return await inner.ObserveHistoricalMailOwnershipAsync(accountId, cursor, ct);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    viewModel.OpenSettingsCompanionCommand.Execute(null);
                    viewModel.ShowSettingsSectionCommand.Execute("accounts");
                    var acct = viewModel.Accounts.First(a => a.Id == "acct-one");
                    InvokePrivate(viewModel, "SelectAccountForSettings", acct);
                });

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    GetPrivateField<object?>(viewModel, "historicalOwnershipCurrent") is null &&
                    viewModel.Accounts.First(a => a.Id == "acct-one")
                        .LocalMailOwnershipSummary.Contains("no retained", StringComparison.OrdinalIgnoreCase)));

                // Transition to observer cancellation -> must drop clean claim / mark unavailable or held.
                Volatile.Write(ref mode, 1);
                await fixture.OnActorAsync(() =>
                    InvokePrivate(viewModel, "QueueHistoricalMailOwnershipAfterUserSelection"));

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                {
                    var acct = viewModel.Accounts.First(a => a.Id == "acct-one");
                    return GetPrivateField<object?>(viewModel, "historicalOwnershipCurrent") is null &&
                           (!acct.LocalMailOwnershipSummary.Contains("no retained", StringComparison.OrdinalIgnoreCase) ||
                            GetPrivateProperty<string?>(viewModel, "CurrentHistoricalOwnershipHeldReason") is not null);
                }));

                // Transition to observer fault -> stays fail-closed.
                Volatile.Write(ref mode, 2);
                await fixture.OnActorAsync(() =>
                    InvokePrivate(viewModel, "QueueHistoricalMailOwnershipAfterUserSelection"));

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                {
                    var acct = viewModel.Accounts.First(a => a.Id == "acct-one");
                    var held = GetPrivateProperty<string?>(viewModel, "CurrentHistoricalOwnershipHeldReason");
                    return GetPrivateField<object?>(viewModel, "historicalOwnershipCurrent") is null &&
                           (held is not null ||
                            acct.LocalMailOwnershipSummary.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
                            acct.LocalMailOwnershipSummary.Contains("stale", StringComparison.OrdinalIgnoreCase));
                }));

                // Recover cleanly once store succeeds again and user selects explicitly.
                Volatile.Write(ref mode, 3);
                await fixture.OnActorAsync(() =>
                    InvokePrivate(viewModel, "QueueHistoricalMailOwnershipAfterUserSelection"));

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    GetPrivateField<object?>(viewModel, "historicalOwnershipCurrent") is null &&
                    viewModel.Accounts.First(a => a.Id == "acct-one")
                        .LocalMailOwnershipSummary.Contains("no retained", StringComparison.OrdinalIgnoreCase)));
            });
    }

    [Fact]
    public async Task Off_actor_local_change_routes_through_ingress_while_unbound_and_wrong_actor_entries_fail_closed()
    {
        var observeCount = 0;
        await HistoricalOwnershipFixture.RunHeadlessAsync(
            onObserveAsync: async (inner, accountId, cursor, ct) =>
            {
                Interlocked.Increment(ref observeCount);
                return await inner.ObserveHistoricalMailOwnershipAsync(accountId, cursor, ct);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    viewModel.OpenSettingsCompanionCommand.Execute(null);
                    viewModel.ShowSettingsSectionCommand.Execute("accounts");
                });

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    Volatile.Read(ref observeCount) >= 1));

                var beforeOffActor = Volatile.Read(ref observeCount);

                // Off-actor QueueHistoricalMailOwnershipAfterLocalChange must safely route through
                // ActorResultPublicationHandoff back onto the headless actor instead of mutating off-actor.
                await Task.Run(() => InvokePrivate(viewModel, "QueueHistoricalMailOwnershipAfterLocalChange"));

                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    Volatile.Read(ref observeCount) > beforeOffActor));

                // Direct actor-bound UI selection from an off-actor thread must throw StatusPresentationAffinityException.
                var acct = await fixture.OnActorAsync(() => viewModel.Accounts.First(a => a.Id == "acct-two"));
                await Assert.ThrowsAsync<StatusPresentationAffinityException>(() =>
                    Task.Run(() => InvokePrivate(viewModel, "SelectAccountForSettings", acct)));
            });

        // Unbound ViewModel (null presentation actor): historicalOwnershipIngress stays null and does not spin workers.
        await HistoricalOwnershipFixture.RunUnboundAsync(async unboundFixture =>
        {
            Assert.Null(GetPrivateField<object?>(unboundFixture.ViewModel, "historicalOwnershipIngress"));
            unboundFixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
            unboundFixture.ViewModel.ShowSettingsSectionCommand.Execute("accounts");
            InvokePrivate(unboundFixture.ViewModel, "QueueHistoricalMailOwnershipRefresh");
            Assert.Null(GetPrivateField<object?>(unboundFixture.ViewModel, "historicalOwnershipIngressTask"));
        });
    }

    [Fact]
    public async Task Disposal_cancels_and_joins_inflight_observation_without_post_disposal_publication()
    {
        var observeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observeCanceledOrReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var propertyChangesAfterClose = 0;
        var closedFlag = 0;

        await HistoricalOwnershipFixture.RunHeadlessAsync(
            onObserveAsync: async (inner, accountId, cursor, ct) =>
            {
                observeEntered.TrySetResult(true);
                using var reg = ct.Register(() => observeCanceledOrReleased.TrySetResult(true));
                await observeCanceledOrReleased.Task.WaitAsync(DefaultTimeout, CancellationToken.None);
                ct.ThrowIfCancellationRequested();
                return await inner.ObserveHistoricalMailOwnershipAsync(accountId, cursor, ct);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    viewModel.PropertyChanged += (_, args) =>
                    {
                        if (Volatile.Read(ref closedFlag) != 0 &&
                            args.PropertyName == nameof(MainWindowViewModel.GlobalUnassignedMailOwnershipSummary))
                        {
                            Interlocked.Increment(ref propertyChangesAfterClose);
                        }
                    };
                    viewModel.OpenSettingsCompanionCommand.Execute(null);
                    viewModel.ShowSettingsSectionCommand.Execute("accounts");
                    var acct = viewModel.Accounts.First(a => a.Id == "acct-one");
                    InvokePrivate(viewModel, "SelectAccountForSettings", acct);
                });

                await observeEntered.Task.WaitAsync(DefaultTimeout);

                // CloseHistoricalMailOwnershipOwner + DisposeAsync must cancel the blocked observer,
                // join the flight and drain cleanly, with zero post-close notifications.
                Volatile.Write(ref closedFlag, 1);
                var closeTask = (Task)InvokePrivate(viewModel, "CloseHistoricalMailOwnershipOwner")!;
                Assert.True(await observeCanceledOrReleased.Task.WaitAsync(DefaultTimeout));
                await closeTask.WaitAsync(DefaultTimeout);

                Assert.Equal(0, Volatile.Read(ref propertyChangesAfterClose));
            });
    }

    private static object? InvokePrivate(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethods(AllInstanceFlags)
            .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length)
            ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        try
        {
            return method.Invoke(target, args);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(fieldName, AllInstanceFlags) is { } field)
            {
                return (T)field.GetValue(target)!;
            }
        }
        throw new MissingFieldException(target.GetType().FullName, fieldName);
    }

    private static T GetPrivateProperty<T>(object target, string propertyName)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetProperty(propertyName, AllInstanceFlags) is { } prop)
            {
                return (T)prop.GetValue(target)!;
            }
        }
        throw new MissingMemberException(target.GetType().FullName, propertyName);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.Add(DefaultTimeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(20);
        }
        Assert.True(await condition(), "Timed out waiting for historical ownership state transition.");
    }

    public interface IHistoricalOwnershipCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IMailSourceLifetimeVerificationService,
        IFolderMetadataWriteStore,
        IAgentAuditStore,
        IProviderMessageIdentityStore,
        IHistoricalMailOwnershipObserver,
        ILocalJournalStore,
        IPeerChatHistoryStore,
        IImapHistoricalHeaderStore,
        IAttachmentSourceVerificationService,
        IMailSubscriptionCatalogueStore,
        IOriginalMailingListFrozenCohortStore,
        IOriginalMailSubscriptionCurrentActionsStore,
        IMailFutureRoutingLedgerStore,
        ITrackedSendHistoryRemovalStore,
        IRestoredAccountReservationStore,
        IAccountRemovalSqlIntentStore,
        IAccountRemovalSqlEvidenceStore,
        IProviderContentFetchStore,
        IProviderCommittedInboxPublicationStore,
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore,
        IRuleOriginalContinuityCompositionWitness
    {
    }

    private class HistoricalOwnershipStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IHistoricalMailOwnershipObserver, string, HistoricalMailOwnershipCursor?, CancellationToken, Task<HistoricalMailOwnershipObservation>>? onObserveAsync;

        internal static IHistoricalOwnershipCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IHistoricalMailOwnershipObserver, string, HistoricalMailOwnershipCursor?, CancellationToken, Task<HistoricalMailOwnershipObservation>>? onObserveAsync)
        {
            var proxy = Create<IHistoricalOwnershipCompositeStore, HistoricalOwnershipStoreProxy>();
            var state = (HistoricalOwnershipStoreProxy)(object)proxy;
            state.inner = inner;
            state.onObserveAsync = onObserveAsync;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IHistoricalMailOwnershipObserver.ObserveHistoricalMailOwnershipAsync) &&
                onObserveAsync is not null &&
                args is [string accountId, var cursorObj, CancellationToken ct])
            {
                return onObserveAsync((IHistoricalMailOwnershipObserver)inner, accountId, (HistoricalMailOwnershipCursor?)cursorObj, ct);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class HistoricalOwnershipFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor? headless;

        private HistoricalOwnershipFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            StatusPresentationHeadlessActor? headless)
        {
            this.root = root;
            this.services = services;
            ViewModel = viewModel;
            this.headless = headless;
        }

        internal MainWindowViewModel ViewModel { get; }

        internal Task<T> OnActorAsync<T>(Func<T> action) =>
            headless is not null
                ? SubmitOnHeadlessAsync(headless, action)
                : Task.FromResult(action());

        internal Task OnActorAsync(Action action) =>
            OnActorAsync(() => { action(); return true; });

        internal static async Task RunHeadlessAsync(
            Func<IHistoricalMailOwnershipObserver, string, HistoricalMailOwnershipCursor?, CancellationToken, Task<HistoricalMailOwnershipObservation>> onObserveAsync,
            Func<HistoricalOwnershipFixture, Task> body)
        {
            var root = CreateCanonicalTempDirectory("tapal-hist-own-headless-");
            var headless = new StatusPresentationHeadlessActor(pendingCapacity: 16);
            var services = AppCompositionRoot.Build(
                root,
                headlessPresentationActor: headless.Binding,
                mcpPresentationHost: headless);
            MainWindowViewModel? vm = null;
            try
            {
                var innerStore = services.GetRequiredService<ILocalMailStore>();
                await innerStore.InitializeAsync(CancellationToken.None);
                await SeedAccountsAsync(innerStore);
                var wrappedStore = HistoricalOwnershipStoreProxy.Wrap(innerStore, onObserveAsync);

                vm = await SubmitOnHeadlessAsync(headless, () => CreateViewModel(services, wrappedStore));
                await await SubmitOnHeadlessAsync(headless, vm.InitializeAsync);

                await using var fixture = new HistoricalOwnershipFixture(root, services, vm, headless);
                await body(fixture);
            }
            catch
            {
                if (vm is not null)
                {
                    await DisposeHeadlessViewModelAsync(vm, headless);
                }
                else
                {
                    await headless.CloseAdmission();
                }
                await services.DisposeAsync();
                DeleteRoot(root);
                throw;
            }
        }

        internal static async Task RunUnboundAsync(Func<HistoricalOwnershipFixture, Task> body)
        {
            var root = CreateCanonicalTempDirectory("tapal-hist-own-unbound-");
            var services = AppCompositionRoot.Build(root);
            MainWindowViewModel? vm = null;
            try
            {
                var innerStore = services.GetRequiredService<ILocalMailStore>();
                await innerStore.InitializeAsync(CancellationToken.None);
                await SeedAccountsAsync(innerStore);
                var wrappedStore = HistoricalOwnershipStoreProxy.Wrap(innerStore, null);
                vm = CreateViewModel(services, wrappedStore);
                await vm.InitializeAsync();
                await using var fixture = new HistoricalOwnershipFixture(root, services, vm, null);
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

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IHistoricalOwnershipCompositeStore mailStore) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                mailStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                mailStore,
                mailStore,
                mailStore,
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
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                mailStore,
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
                attachmentMemoryService: mailStore,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
                journalUnfinishedWorkService: services.GetService<JournalUnfinishedWorkService>(),
                taskUnfinishedWorkService: services.GetService<TaskUnfinishedWorkService>(),
                calendarUnfinishedWorkService: services.GetService<CalendarUnfinishedWorkService>(),
                applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
                settingsIdentityUnfinishedWorkService: services.GetService<SettingsIdentityUnfinishedWorkService>(),
                settingsSenderUnfinishedWorkService: services.GetService<SettingsSenderUnfinishedWorkService>(),
                undoSendWindowUnfinishedWorkService: services.GetService<UndoSendWindowUnfinishedWorkService>(),
                settingsNotificationUnfinishedWorkService: services.GetService<SettingsNotificationUnfinishedWorkService>(),
                mailReminderDefaultsUnfinishedWorkService: services.GetService<MailReminderDefaultsUnfinishedWorkService>(),
                mailRulesEditorUnfinishedWorkService: services.GetService<MailRulesEditorUnfinishedWorkService>(),
                composerTemplateMetadataUnfinishedWorkService: services.GetService<ComposerTemplateMetadataUnfinishedWorkService>(),
                accountSetupUnfinishedWorkService: services.GetService<AccountSetupUnfinishedWorkService>(),
                replyDeadlineUnfinishedWorkService: services.GetService<ReplyDeadlineUnfinishedWorkService>());

        private static async Task SeedAccountsAsync(ILocalMailStore store)
        {
            foreach (var id in new[] { "acct-one", "acct-two" })
            {
                await store.UpsertAccountAsync(
                    new MailAccount(id, id, $"{id}@example.com", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = Guid.NewGuid().ToString("N")
                    },
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [new MailFolder($"{id}-inbox", id, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                    CancellationToken.None);
            }
        }

        private static async Task<T> SubmitOnHeadlessAsync<T>(
            StatusPresentationHeadlessActor actor, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = actor.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception error) { tcs.SetException(error); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
            Assert.NotNull(submission.Receipt);
            Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
            return await tcs.Task;
        }

        private static async Task DisposeHeadlessViewModelAsync(
            MainWindowViewModel vm, StatusPresentationHeadlessActor actor)
        {
            try
            {
                await vm.DisposeAsync();
            }
            finally
            {
                await actor.CloseAdmission();
                await actor.Completion;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (headless is not null)
                {
                    await DisposeHeadlessViewModelAsync(ViewModel, headless);
                }
                else
                {
                    await ViewModel.DisposeAsync();
                }
            }
            finally
            {
                await services.DisposeAsync();
                DeleteRoot(root);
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
