// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UiTests;

// Checklist coverage: L1037 (native Files first-item captured identity) and L1157
// (native MCP-client choice exact publication identity & retained-element behavior).
// Audit note: MainWindowViewModelTests.cs:2515-2560 already covers right-rail shell
// navigation without raw files-*-first assertions, MainWindowViewModelTests.cs:3150-3228
// is already migrated to CaptureNativeFilesFirstSnapshot / TryRunCapturedNativeFilesFirstAction /
// Assert.False(viewModel.TryRunNativeAccessibilityAction("files-preview-first")), and
// MainWindowViewModelTests.cs:21765-21840 uses settings-agents-* button actions with no
// raw settings-agents-select-* or settings-agents-client-page-* fixtures, so
// MainWindowViewModelTests.cs is left untouched.
public sealed class NativeFilesAndMcpCapturedIdentityTests
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Native_files_first_raw_identifiers_are_refused_without_running_commands()
    {
        await CapturedIdentityFixture.RunAsync(seedMailbox: true, bindLivePresentation: true, body: async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var hostObservation = new object();

            await fixture.OnActorAsync(() =>
                viewModel.ObserveFilesHostPresentation(hostObservation, () => true));
            try
            {
                Assert.True(await fixture.OnActorAsync(() =>
                    viewModel.TryRunNativeAccessibilityAction("rail-open-files")));
                await await fixture.OnActorAsync(() => viewModel.WaitForCompanionLoadAsync());
                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    viewModel.CaptureNativeFilesFirstSnapshot() is not null));

                string[] rawActionIds =
                [
                    "files-preview-first",
                    "files-save-first",
                    "files-open-first",
                    "files-confirm-open-first",
                    "files-recover-first",
                    "files-confirm-recover-first",
                    "files-add-first-to-draft",
                    "files-open-first-source",
                    "files-preview-first:tapal-note.txt",
                    "files-open-first:0"
                ];

                await fixture.OnActorAsync(() =>
                {
                    var item = Assert.Single(viewModel.AttachmentMemoryItems);
                    foreach (var actionId in rawActionIds)
                    {
                        Assert.True(MainWindowViewModel.IsNativeFilesFirstActionIdentifier(actionId));
                        Assert.False(viewModel.TryRunNativeAccessibilityAction(actionId));
                    }

                    Assert.Equal(string.Empty, item.AttachmentActions.PreviewText);
                    Assert.False(item.AttachmentActions.IsOpenConfirmationArmed);
                    Assert.False(item.AttachmentActions.IsRecoveryConfirmationArmed);
                    Assert.Empty(viewModel.Composer.Attachments);
                    Assert.True(viewModel.IsFilesInspector);
                });
            }
            finally
            {
                await fixture.OnActorAsync(() => viewModel.RetireFilesHostPresentation(hostObservation));
            }
        });
    }

    [Fact]
    public async Task Native_files_first_snapshot_rejects_stale_row_query_account_route_and_confirmation_states()
    {
        await CapturedIdentityFixture.RunAsync(seedMailbox: true, bindLivePresentation: true, body: async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            await SeedSecondAttachmentAsync(store, fixture.RootDirectory);

            var hostObservation = new object();
            await fixture.OnActorAsync(() =>
                viewModel.ObserveFilesHostPresentation(hostObservation, () => true));
            try
            {
                Assert.True(await fixture.OnActorAsync(() =>
                    viewModel.TryRunNativeAccessibilityAction("rail-open-files")));
                await await fixture.OnActorAsync(() => viewModel.WaitForCompanionLoadAsync());
                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    viewModel.CaptureNativeFilesFirstSnapshot() is not null));

                var initialSnapshot = await fixture.OnActorAsync(() =>
                {
                    var snap = viewModel.CaptureNativeFilesFirstSnapshot();
                    Assert.NotNull(snap);
                    Assert.True(viewModel.IsNativeFilesFirstSnapshotCurrent(snap!));

                    // Single-use or revoked admission callback must refuse before executing.
                    var consumeCount = 0;
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.Preview,
                        () => false,
                        () => { consumeCount++; return true; }));
                    Assert.Equal(0, consumeCount);

                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.Preview,
                        () => true,
                        () => false));
                    Assert.Equal(string.Empty, snap.Actions.PreviewText);

                    // Wrong confirmation phase refuses both ConfirmOpen and ConfirmRecover.
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.ConfirmOpen,
                        () => true,
                        () => true));
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.ConfirmRecover,
                        () => true,
                        () => true));

                    return snap;
                });

                // Search query change retires earlier snapshot even if row object stays alive.
                Assert.True(await fixture.OnActorAsync(() =>
                    viewModel.TryRunNativeAccessibilityAction("files-search:tapal-note")));
                await viewModel.WaitForNativeAccessibilityActionAsync().WaitAsync(DefaultTimeout);
                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    viewModel.AttachmentMemorySearchText == "tapal-note" &&
                    viewModel.CaptureNativeFilesFirstSnapshot() is not null));

                var noteSnapshot = await fixture.OnActorAsync(() =>
                {
                    Assert.False(viewModel.IsNativeFilesFirstSnapshotCurrent(initialSnapshot));
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        initialSnapshot,
                        MainWindowViewModel.NativeFilesFirstAction.Preview,
                        () => true,
                        () => true));

                    var snap = viewModel.CaptureNativeFilesFirstSnapshot();
                    Assert.NotNull(snap);
                    Assert.Equal("tapal-note.txt", snap!.Row.Name);
                    Assert.True(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.Open,
                        () => true,
                        () => true));
                    return snap;
                });

                await viewModel.WaitForNativeFilesFirstPresentationAsync().WaitAsync(DefaultTimeout);
                await viewModel.WaitForNativeAccessibilityActionAsync().WaitAsync(DefaultTimeout);

                // Arming Open retires the pre-arm snapshot so replaying Open or Save against it fails.
                var armedSnapshot = await fixture.OnActorAsync(() =>
                {
                    Assert.True(noteSnapshot.Actions.IsOpenConfirmationArmed);
                    Assert.False(viewModel.IsNativeFilesFirstSnapshotCurrent(noteSnapshot));
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        noteSnapshot,
                        MainWindowViewModel.NativeFilesFirstAction.Open,
                        () => true,
                        () => true));
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        noteSnapshot,
                        MainWindowViewModel.NativeFilesFirstAction.ConfirmOpen,
                        () => true,
                        () => true));

                    var current = viewModel.CaptureNativeFilesFirstSnapshot();
                    Assert.NotNull(current);
                    Assert.True(current!.OpenConfirmationArmed);
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        current,
                        MainWindowViewModel.NativeFilesFirstAction.Open,
                        () => true,
                        () => true));
                    return current;
                });

                // Leaving Files inspector retires snapshot until host re-presents Files.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.ShowSettingsSectionCommand.Execute("accounts");
                    Assert.False(viewModel.IsFilesInspector);
                    Assert.False(viewModel.IsNativeFilesFirstSnapshotCurrent(armedSnapshot));
                    Assert.False(viewModel.TryRunCapturedNativeFilesFirstAction(
                        armedSnapshot,
                        MainWindowViewModel.NativeFilesFirstAction.ConfirmOpen,
                        () => true,
                        () => true));
                });
            }
            finally
            {
                await fixture.OnActorAsync(() => viewModel.RetireFilesHostPresentation(hostObservation));
            }
        });
    }

    [Fact]
    public async Task Native_files_first_rejects_reentry_while_busy_and_isolates_presentation_fault_on_retired_pane()
    {
        await CapturedIdentityFixture.RunAsync(seedMailbox: true, bindLivePresentation: true, body: async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var hostObservation = new object();

            await fixture.OnActorAsync(() =>
                viewModel.ObserveFilesHostPresentation(hostObservation, () => true));
            try
            {
                Assert.True(await fixture.OnActorAsync(() =>
                    viewModel.TryRunNativeAccessibilityAction("rail-open-files")));
                await await fixture.OnActorAsync(() => viewModel.WaitForCompanionLoadAsync());
                await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                    viewModel.CaptureNativeFilesFirstSnapshot() is not null));

                var reentrantRejection = false;
                var firstSnapshot = await fixture.OnActorAsync(() =>
                {
                    var snap = viewModel.CaptureNativeFilesFirstSnapshot()!;
                    Assert.True(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.Preview,
                        () => true,
                        () =>
                        {
                            // While nativeMailActionLock is already held by the active call,
                            // an immediate reentrant invocation must refuse cleanly.
                            reentrantRejection = !viewModel.TryRunCapturedNativeFilesFirstAction(
                                snap,
                                MainWindowViewModel.NativeFilesFirstAction.Save,
                                () => true,
                                () => true);
                            return true;
                        }));
                    return snap;
                });

                Assert.True(reentrantRejection);
                await viewModel.WaitForNativeFilesFirstPresentationAsync().WaitAsync(DefaultTimeout);
                await viewModel.WaitForNativeAccessibilityActionAsync().WaitAsync(DefaultTimeout);

                // Retiring host presentation while still in Files causes WaitForNativeFilesFirstPresentationAsync
                // to report the unconfirmed presentation separately after the underlying command returns.
                await fixture.OnActorAsync(() =>
                {
                    var snap = viewModel.CaptureNativeFilesFirstSnapshot()!;
                    Assert.NotNull(firstSnapshot);
                    Assert.True(viewModel.TryRunCapturedNativeFilesFirstAction(
                        snap,
                        MainWindowViewModel.NativeFilesFirstAction.Open,
                        () => true,
                        () =>
                        {
                            viewModel.RetireFilesHostPresentation(hostObservation);
                            return true;
                        }));
                });

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    viewModel.WaitForNativeFilesFirstPresentationAsync().WaitAsync(DefaultTimeout));
            }
            finally
            {
                await fixture.OnActorAsync(() => viewModel.RetireFilesHostPresentation(hostObservation));
            }
        });
    }

    [Fact]
    public async Task Native_files_first_rejects_headless_unbound_and_off_actor_access()
    {
        await CapturedIdentityFixture.RunAsync(seedMailbox: true, bindHeadlessPresentation: true, body: async headlessFixture =>
        {
            var viewModel = headlessFixture.ViewModel;
            var hostObservation = new object();

            await headlessFixture.OnActorAsync(() =>
            {
                Assert.Throws<StatusPresentationAffinityException>(() =>
                    viewModel.ObserveFilesHostPresentation(hostObservation, () => true));
                Assert.False(viewModel.IsNativeAccessibilityBridgeBindingEligible);
                Assert.Null(viewModel.CaptureNativeFilesFirstSnapshot());
                Assert.False(viewModel.TryRunNativeAccessibilityAction("files-preview-first"));
            });

            // Off-actor capture under an actor-bound ViewModel must throw StatusPresentationAffinityException.
            await Assert.ThrowsAsync<StatusPresentationAffinityException>(() =>
                Task.Run(() => viewModel.CaptureNativeFilesFirstSnapshot()));

            await headlessFixture.OnActorAsync(() =>
                viewModel.RetireFilesHostPresentation(hostObservation));
        });

        await CapturedIdentityFixture.RunAsync(seedMailbox: true, body: async unboundFixture =>
        {
            Assert.True(unboundFixture.ViewModel.IsNativeAccessibilityBridgeBindingEligible);
            Assert.Null(unboundFixture.ViewModel.CaptureNativeFilesFirstSnapshot());
            Assert.False(unboundFixture.ViewModel.TryRunNativeAccessibilityAction("files-preview-first"));
        });
    }

    [Fact]
    public async Task Native_mcp_client_choices_enforce_captured_identity_refuse_raw_routes_and_block_direct_mutators()
    {
        await CapturedIdentityFixture.RunAsync(bindLivePresentation: true, body: async fixture =>
        {
            var viewModel = fixture.ViewModel;

            await fixture.OnActorAsync(() =>
            {
                viewModel.OpenSettingsCompanionCommand.Execute(null);
                viewModel.ShowSettingsSectionCommand.Execute("agents");
                Assert.True(viewModel.IsSettingsAgentsSection);
            });

            await fixture.ExecuteOnActorAsync(() => viewModel.CreateMcpClientCommand);
            await WaitUntilAsync(() => fixture.OnActorAsync(() =>
                viewModel.McpClients.Count >= 1 && viewModel.SelectedMcpClient is not null));

            // Register a distinct second client so choice transitions target real owned entries.
            await fixture.OnActorAsync(() => viewModel.McpNewClientName = "Second Captured Helper");
            await fixture.ExecuteOnActorAsync(() => viewModel.CreateMcpClientCommand);
            await WaitUntilAsync(() => fixture.OnActorAsync(() => viewModel.McpClients.Count >= 2));

            await fixture.OnActorAsync(() =>
            {
                // Retired raw semantic routes and paging identifiers must always return false.
                string[] retiredRoutes =
                [
                    "settings-agents-select-client",
                    "settings-agents-select-client:0",
                    "settings-agents-select-policy:ReadOnly",
                    "settings-agents-select-target:CodexDesktop",
                    "settings-agents-client-page-next",
                    "settings-agents-client-page-prev",
                    "settings-agents-client-page-0"
                ];
                foreach (var route in retiredRoutes)
                {
                    Assert.False(viewModel.TryRunNativeAccessibilityAction(route));
                }

                Assert.False(MacNativeAccessibilityBridge.TryMoveAgentClientChoicePage(
                    viewModel, 1, "settings-agents-client-page-next"));
                Assert.False(MacNativeAccessibilityBridge.IsCurrentAgentChoiceAction(
                    viewModel, "settings-agents-choice-1-0"));
                Assert.False(MacNativeAccessibilityBridge.TryRunCapturedMcpChoice(
                    viewModel, "settings-agents-choice-1-0"));

                var snapshot = viewModel.CaptureMcpNativeChoiceSnapshot();
                Assert.NotNull(snapshot);
                Assert.True(viewModel.IsMcpNativeChoiceSnapshotCurrent(snapshot!));

                var otherClient = snapshot.Clients.First(client =>
                    !ReferenceEquals(client, snapshot.SelectedClient));
                var otherPolicy = snapshot.Policies.First(policy =>
                    !ReferenceEquals(policy, snapshot.SelectedPolicy));
                var otherTarget = snapshot.Targets.First(target =>
                    !ReferenceEquals(target, snapshot.SelectedTarget));

                // Direct collection mutation outside the owner must fail closed.
                Assert.Throws<InvalidOperationException>(() => viewModel.McpClients.Add(otherClient));
                Assert.Throws<InvalidOperationException>(() => viewModel.McpClients.Clear());
                Assert.Throws<InvalidOperationException>(() => viewModel.McpClients.RemoveAt(0));

                // Unowned foreign objects matching only by ID must be rejected by reference check.
                var foreignClient = new McpClientViewModel(
                    new AgentClient(
                        otherClient.Id,
                        otherClient.DisplayName,
                        new string('0', 64),
                        McpClientPolicies.Create(McpClientPolicyPreset.ReadOnly, otherClient.Id, otherClient.DisplayName),
                        DateTimeOffset.UtcNow,
                        null),
                    "stored",
                    string.Empty);
                Assert.False(viewModel.TryApplyMcpNativeChoice(snapshot, foreignClient, null, null));

                // Applying a captured client choice succeeds and immediately retires that snapshot revision.
                Assert.True(viewModel.TryApplyMcpNativeChoice(snapshot, otherClient, null, null));
                Assert.Same(otherClient, viewModel.SelectedMcpClient);
                Assert.False(viewModel.IsMcpNativeChoiceSnapshotCurrent(snapshot));
                Assert.False(viewModel.TryApplyMcpNativeChoice(snapshot, snapshot.Clients[0], null, null));

                var policySnapshot = viewModel.CaptureMcpNativeChoiceSnapshot()!;
                Assert.True(viewModel.TryApplyMcpNativeChoice(policySnapshot, null, otherPolicy, null));
                Assert.Same(otherPolicy, viewModel.SelectedMcpPolicy);
                Assert.False(viewModel.IsMcpNativeChoiceSnapshotCurrent(policySnapshot));

                var targetSnapshot = viewModel.CaptureMcpNativeChoiceSnapshot()!;
                Assert.True(viewModel.TryApplyMcpNativeChoice(targetSnapshot, null, null, otherTarget));
                Assert.Same(otherTarget, viewModel.SelectedMcpConfigTarget);
                Assert.False(viewModel.IsMcpNativeChoiceSnapshotCurrent(targetSnapshot));
            });

            // Capture before Revoke; revoking must invalidate prior snapshot.
            var beforeRevoke = await fixture.OnActorAsync(() => viewModel.CaptureMcpNativeChoiceSnapshot()!);
            await fixture.ExecuteOnActorAsync(() => viewModel.RevokeMcpClientCommand);
            await WaitUntilAsync(() => fixture.OnActorAsync(() => viewModel.SelectedMcpClient?.IsRevoked == true));

            await fixture.OnActorAsync(() =>
            {
                Assert.False(viewModel.IsMcpNativeChoiceSnapshotCurrent(beforeRevoke));
                Assert.False(viewModel.TryApplyMcpNativeChoice(beforeRevoke, beforeRevoke.Clients[0], null, null));
            });
        });
    }

    [Fact]
    public async Task Native_mcp_client_choice_reentry_and_headless_unbound_holds_are_enforced()
    {
        await CapturedIdentityFixture.RunAsync(bindLivePresentation: true, body: async fixture =>
        {
            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(() => viewModel.ShowSettingsSectionCommand.Execute("agents"));
            await fixture.ExecuteOnActorAsync(() => viewModel.CreateMcpClientCommand);
            await fixture.OnActorAsync(() => viewModel.McpNewClientName = "Reentrant Helper");
            await fixture.ExecuteOnActorAsync(() => viewModel.CreateMcpClientCommand);
            await WaitUntilAsync(() => fixture.OnActorAsync(() => viewModel.McpClients.Count >= 2));

            await fixture.OnActorAsync(() =>
            {
                var snap = viewModel.CaptureMcpNativeChoiceSnapshot()!;
                var firstClient = snap.Clients[0];
                var secondClient = snap.Clients.First(c => !ReferenceEquals(c, firstClient));
                var nestedCaptureRejectedOld = false;

                void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.SelectedMcpClient))
                    {
                        nestedCaptureRejectedOld =
                            !viewModel.IsMcpNativeChoiceSnapshotCurrent(snap) &&
                            !viewModel.TryApplyMcpNativeChoice(snap, secondClient, null, null);
                    }
                }

                viewModel.PropertyChanged += OnChanged;
                try
                {
                    var target = ReferenceEquals(viewModel.SelectedMcpClient, firstClient) ? secondClient : firstClient;
                    Assert.True(viewModel.TryApplyMcpNativeChoice(snap, target, null, null));
                    Assert.True(nestedCaptureRejectedOld);
                }
                finally
                {
                    viewModel.PropertyChanged -= OnChanged;
                }
            });

            // Off-actor call fails closed.
            await Assert.ThrowsAsync<StatusPresentationAffinityException>(() =>
                Task.Run(() => viewModel.CaptureMcpNativeChoiceSnapshot()));

            // Explicit close/drain succeeds cleanly.
            await fixture.OnActorAsync(() => viewModel.CloseMcpClientOwnership());
        });

        await CapturedIdentityFixture.RunAsync(bindHeadlessPresentation: true, body: async headless =>
        {
            await headless.OnActorAsync(() =>
            {
                Assert.False(headless.ViewModel.IsMcpNativeChoiceOwnerEligible);
                Assert.Null(headless.ViewModel.CaptureMcpNativeChoiceSnapshot());
            });
        });

        await CapturedIdentityFixture.RunAsync(body: async unbound =>
        {
            Assert.False(unbound.ViewModel.IsMcpNativeChoiceOwnerEligible);
            Assert.Null(unbound.ViewModel.CaptureMcpNativeChoiceSnapshot());
        });
    }

    private static async Task SeedSecondAttachmentAsync(ILocalMailStore store, string root)
    {
        _ = root;
        var extra = new MailMessage(
            new MailMessageSummary(
                "fixture-004",
                "fixture-work",
                "fixture-work-inbox",
                "finance@example.com",
                ["work@example.com"],
                [],
                "Quarterly Statement",
                "Statement attached.",
                DateTimeOffset.UtcNow.AddMinutes(10),
                IsRead: false,
                IsFlagged: false,
                HasAttachments: true,
                ThreadId: "thread-fixture-004",
                ProviderMessageId: "provider-fixture-004"),
            "Statement attached.",
            "<p>Statement attached.</p>",
            [new MimePart("text/plain", null, 19, "parts/fixture-004.txt")],
            [],
            IsBodyTruncated: false);
        await store.UpsertMessageAsync(extra, "raw/fixture-004.eml", CancellationToken.None);
        await store.SaveRawMimeAsync(
            "fixture-004",
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                "From: finance@example.com\r\nTo: work@example.com\r\nSubject: Quarterly Statement\r\n\r\nStatement attached.")),
            CancellationToken.None);
        await store.SaveAttachmentAsync(
            "fixture-004",
            "statement-q4.pdf",
            "application/pdf",
            new MemoryStream("%PDF-1.4\n%test\n"u8.ToArray()),
            CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.Add(DefaultTimeout);
        while (!await condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(await condition(), "Timed out waiting for captured native presentation state.");
    }

    private sealed class CapturedIdentityFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor? headlessActor;
        private readonly bool livePresentation;

        private CapturedIdentityFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            StatusPresentationHeadlessActor? headlessActor,
            bool livePresentation)
        {
            this.root = root;
            this.services = services;
            ViewModel = viewModel;
            this.headlessActor = headlessActor;
            this.livePresentation = livePresentation;
        }

        internal string RootDirectory => root;
        internal ServiceProvider Services => services;
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task RunAsync(
            bool seedMailbox = false,
            bool bindHeadlessPresentation = false,
            bool bindLivePresentation = false,
            Func<CapturedIdentityFixture, Task>? body = null)
        {
            ArgumentNullException.ThrowIfNull(body);
            var root = CreateCanonicalTempDirectory("tapal-native-captured-id-");
            StatusPresentationHeadlessActor? headless = null;
            ServiceProvider? services = null;
            MainWindowViewModel? vm = null;
            try
            {
                if (bindLivePresentation)
                {
                    TestLiveUiDispatcher.EnsureInitialized();
                    services = await TestLiveUiDispatcher.InvokeAsync(() =>
                        AppCompositionRoot.Build(root, liveUiPresentationActor: true));
                }
                else if (bindHeadlessPresentation)
                {
                    headless = new StatusPresentationHeadlessActor();
                    services = AppCompositionRoot.Build(
                        root,
                        headlessPresentationActor: headless.Binding,
                        mcpPresentationHost: headless);
                }
                else
                {
                    services = AppCompositionRoot.Build(root);
                }

                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);
                if (seedMailbox)
                {
                    await SeedFixtureMailboxAsync(store);
                }

                vm = bindLivePresentation
                    ? await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>())
                    : headless is not null
                        ? await SubmitOnHeadlessAsync(headless, () => services.GetRequiredService<MainWindowViewModel>())
                        : services.GetRequiredService<MainWindowViewModel>();

                if (bindLivePresentation)
                {
                    await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);
                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        if (vm.IsFirstRunOnboardingActive)
                        {
                            await vm.SkipOnboardingCommand.ExecuteAsync(null);
                        }
                    });
                }
                else if (headless is not null)
                {
                    await await SubmitOnHeadlessAsync(headless, vm.InitializeAsync);
                }
                else
                {
                    await vm.InitializeAsync();
                }

                await using var fixture = new CapturedIdentityFixture(
                    root, services, vm, headless, bindLivePresentation);
                await body(fixture);
            }
            catch
            {
                if (vm is not null && services is not null)
                {
                    await DisposeViewModelAsync(vm, headless, bindLivePresentation);
                }
                if (headless is not null) await headless.CloseAdmission();
                if (services is not null) await services.DisposeAsync();
                DeleteRoot(root);
                throw;
            }
        }

        internal Task<T> OnActorAsync<T>(Func<T> action) =>
            livePresentation
                ? TestLiveUiDispatcher.InvokeAsync(action)
                : headlessActor is not null
                    ? SubmitOnHeadlessAsync(headlessActor, action)
                    : Task.FromResult(action());

        internal Task OnActorAsync(Action action) =>
            OnActorAsync(() => { action(); return true; });

        internal async Task ExecuteOnActorAsync(Func<IAsyncRelayCommand> commandFactory)
        {
            Task? actual = null;
            await OnActorAsync(() =>
            {
                var command = commandFactory();
                actual = command.ExecuteAsync(null);
            });
            if (actual is not null)
            {
                await actual;
            }
        }

        private static async Task<T> SubmitOnHeadlessAsync<T>(
            StatusPresentationHeadlessActor actor, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = actor.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
            Assert.NotNull(submission.Receipt);
            Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
            return await tcs.Task;
        }

        private static async Task DisposeViewModelAsync(
            MainWindowViewModel vm, StatusPresentationHeadlessActor? headless, bool live)
        {
            if (live)
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                return;
            }
            await vm.DisposeAsync();
            if (headless is not null)
            {
                await headless.CloseAdmission();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await DisposeViewModelAsync(ViewModel, headlessActor, livePresentation);
            }
            finally
            {
                await services.DisposeAsync();
                DeleteRoot(root);
            }
        }

        private static async Task SeedFixtureMailboxAsync(ILocalMailStore store)
        {
            await store.UpsertAccountAsync(
                new MailAccount("fixture-work", "Work", "work@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fixture-work-inbox", "fixture-work", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fixture-work-drafts", "fixture-work", "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                    new MailFolder("fixture-work-sent", "fixture-work", "Sent", WellKnownFolder.Sent, "Sent", 0, 0)
                ],
                CancellationToken.None);
            var msg = new MailMessage(
                new MailMessageSummary(
                    "fixture-001",
                    "fixture-work",
                    "fixture-work-inbox",
                    "maya@example.com",
                    ["work@example.com"],
                    [],
                    "Design review",
                    "Please review the new compose flow.",
                    DateTimeOffset.UtcNow,
                    IsRead: false,
                    IsFlagged: true,
                    HasAttachments: true,
                    ThreadId: "thread-fixture-001",
                    ProviderMessageId: "101"),
                "Attachment created inside TAPAL.",
                "<p>Attachment created inside TAPAL.</p>",
                [new MimePart("text/plain", null, 30, "parts/fixture-001.txt")],
                [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(msg, "raw/fixture-001.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                "fixture-001",
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                    "From: maya@example.com\r\nTo: work@example.com\r\nSubject: Design review\r\n\r\nAttachment created inside TAPAL.")),
                CancellationToken.None);
            await store.SaveAttachmentAsync(
                "fixture-001",
                "tapal-note.txt",
                "text/plain",
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes("Attachment created inside TAPAL.")),
                CancellationToken.None);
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
