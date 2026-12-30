// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Tests.Shared;

namespace Tapal.UiTests;

public sealed class Wave43HelpersMcpStatusAndUndoTests
{
    private enum UndoProxyMode
    {
        PassThrough,
        ProvenNoEffect,
        UncertainUnconfirmed
    }

    [Fact]
    public async Task L1292_message_undo_distinguishes_committed_no_effect_and_uncertain_effects()
    {
        var undoMode = UndoProxyMode.PassThrough;
        var undoProxyCalls = 0;
        await using var fixture = await HelpersUndoFixture.CreateAsync(
            onUndoImap: (inner, request, admission, ct) =>
            {
                Interlocked.Increment(ref undoProxyCalls);
                return undoMode switch
                {
                    UndoProxyMode.ProvenNoEffect => Task.FromResult(new MessageMoveEffectResult(
                        MessageMoveEffectDisposition.NoEffect,
                        request.OriginalOperation.AccountId,
                        request.OriginalOperation.MessageId ?? "fixture-001",
                        request.OriginalSourceFolderId,
                        null,
                        null,
                        null,
                        false,
                        "Simulated proven no-op before store commit.")),
                    UndoProxyMode.UncertainUnconfirmed => Task.FromResult(new MessageMoveEffectResult(
                        MessageMoveEffectDisposition.Unconfirmed,
                        request.OriginalOperation.AccountId,
                        request.OriginalOperation.MessageId ?? "fixture-001",
                        request.OriginalSourceFolderId,
                        null,
                        null,
                        null,
                        false,
                        "Simulated unconfirmed store cleanup after execution.")
                    {
                        AttemptedOriginalCancellationId = request.OriginalOperation.Id
                    }),
                    _ => inner.CancelPendingOriginalImapMoveAndRestoreWithEffectAsync(request, admission, ct)
                };
            });

        var vm = fixture.ViewModel;
        var store = fixture.Services.GetRequiredService<ILocalMailStore>();

        // Phase 1: Committed restore.
        await fixture.OpenMailAndSelectAsync("fixture-001");
        await fixture.ExecuteOnActorAsync(() => vm.ArchiveCommand.ExecuteAsync(null));
        Assert.Equal("fixture-archive", (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.HasUndo);
            Assert.True(vm.CanUndoMessage);
        });

        await fixture.ExecuteOnActorAsync(() => vm.UndoCommand.ExecuteAsync(null));
        Assert.Equal("fixture-inbox", (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.False(vm.HasUndo);
            Assert.False(vm.CanUndoMessage);
            Assert.Contains("Pending provider moves cancelled before replay: 1", vm.StatusText, StringComparison.Ordinal);
        });

        // Phase 2: Proven NoEffect retains Undo authority and permits an explicit retry that commits cleanly.
        await fixture.OpenMailAndSelectAsync("fixture-001");
        await fixture.ExecuteOnActorAsync(() => vm.ArchiveCommand.ExecuteAsync(null));
        undoMode = UndoProxyMode.ProvenNoEffect;
        await fixture.ExecuteOnActorAsync(() => vm.UndoCommand.ExecuteAsync(null));

        Assert.Equal("fixture-archive", (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.HasUndo);
            Assert.True(vm.CanUndoMessage);
        });

        undoMode = UndoProxyMode.PassThrough;
        await fixture.ExecuteOnActorAsync(() => vm.UndoCommand.ExecuteAsync(null));
        Assert.Equal("fixture-inbox", (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.False(vm.HasUndo);
            Assert.False(vm.CanUndoMessage);
        });

        // Phase 3: Uncertain/Unconfirmed outcome marks review required and refuses replay without rearming Undo.
        await fixture.OpenMailAndSelectAsync("fixture-001");
        await fixture.ExecuteOnActorAsync(() => vm.ArchiveCommand.ExecuteAsync(null));
        undoMode = UndoProxyMode.UncertainUnconfirmed;
        await fixture.ExecuteOnActorAsync(() => vm.UndoCommand.ExecuteAsync(null));

        var callsBeforeSecondAttempt = Volatile.Read(ref undoProxyCalls);
        await fixture.ExecuteOnActorAsync(() => vm.UndoCommand.ExecuteAsync(null));
        Assert.Equal(callsBeforeSecondAttempt, Volatile.Read(ref undoProxyCalls));
        Assert.Equal("fixture-archive", (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Undo needs review", vm.StatusText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task L1302_cleaning_operation_batch_store_enforces_exact_move_intent_admission_and_retires_held()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w43-cleaning-batch-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var batchStore = new CleaningOperationBatchStore(platform);
            var now = new DateTimeOffset(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);
            var route = new MessageMoveExpectedRoute(
                "fixture-inbox",
                WellKnownFolder.Inbox,
                "INBOX",
                "101",
                1u,
                WellKnownFolder.Archive,
                "Archive");
            var writer = new QueueCreationIdentity("fixture-work", "inc-w43-1", MailProviderKind.ImapSmtp, "work@example.com");

            CleaningOperationBatchActiveIntent MakeIntent(int i) =>
                new(
                    Id: Guid.NewGuid().ToString("N"),
                    AdmittedAtUtc: now.AddSeconds(i),
                    GroupId: $"group-{i:D2}",
                    GroupTitle: $"Group {i:D2}",
                    ActionKey: "move",
                    ActionLabel: "Move to Archive",
                    Items:
                    [
                        new CleaningOperationBatchIntentItem(
                            "fixture-work",
                            $"msg-{i:D2}",
                            nameof(MessageOperationKind.Archive),
                            "fixture-archive",
                            null,
                            "Archive",
                            "Archive")
                        {
                            ExactMoveScopeVersion = 2,
                            ExpectedLocalIncarnationToken = $"tok-{i:D2}",
                            ExpectedMoveRoute = route,
                            ExpectsProviderReplay = true,
                            SelectedQueueWriterIdentity = writer
                        }
                    ],
                    SenderAddresses: [])
                {
                    ApprovedAccountIds = ["fixture-work"]
                };

            var expectedIds = new List<string>(OriginalCleaningBatchPolicy.MaximumActiveIntents);
            for (var i = 0; i < OriginalCleaningBatchPolicy.MaximumActiveIntents; i++)
            {
                var proposed = MakeIntent(i);
                expectedIds.Add(proposed.Id);
                var admitted = await batchStore.AdmitNewExactMoveAsync(proposed, CancellationToken.None);
                Assert.Equal(proposed.Id, admitted.Id);
            }

            // Active-intent cap is enforced strictly without corrupting existing active intents.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                batchStore.AdmitNewExactMoveAsync(MakeIntent(99), CancellationToken.None));

            var listed = await batchStore.ListActiveIntentsAsync(CancellationToken.None);
            Assert.Equal(OriginalCleaningBatchPolicy.MaximumActiveIntents, listed.Count);

            // Finalize first active intent into history and confirm a fresh exact-move slot opens cleanly.
            var first = listed[0];
            var finalized = await batchStore.FinalizeAdmittedAsync(
                new CleaningOperationBatchRecord(
                    first.Id,
                    first.AdmittedAtUtc,
                    now.AddMinutes(1),
                    first.GroupId,
                    first.GroupTitle,
                    first.ActionKey,
                    first.ActionLabel,
                    CleaningOperationBatchState.Completed,
                    RequestedCount: 1,
                    CompletedCount: 1,
                    SkippedCount: 0,
                    FailedCount: 0,
                    Items:
                    [
                        new CleaningOperationBatchItem(
                            first.Items[0].MessageId,
                            "fixture-work",
                            nameof(MessageOperationKind.Archive),
                            CleaningOperationItemState.CompletedLocalOnly,
                            "Moved to Archive.",
                            null)
                    ])
                {
                    SourceAccountIds = ["fixture-work"]
                },
                CancellationToken.None);
            Assert.Equal(first.Id, finalized.Id);
            Assert.Equal(OriginalCleaningBatchPolicy.MaximumActiveIntents - 1,
                (await batchStore.ListActiveIntentsAsync(CancellationToken.None)).Count);

            var nextProposal = MakeIntent(99);
            var nextAdmitted = await batchStore.AdmitNewExactMoveAsync(nextProposal, CancellationToken.None);
            Assert.Equal(nextProposal.Id, nextAdmitted.Id);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task L1391_helpers_resource_boundaries_coordinator_and_viewmodel_mcp_lifecycle()
    {
        // 1. SecretStoreMcpClientRegistry capacity + input bounds + tamper fail-closed.
        var secretStore = new InMemorySecretStore();
        var registry = new SecretStoreMcpClientRegistry(secretStore);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            registry.RegisterAsync(new string('x', 257), McpClientPolicyPreset.ReadOnly, CancellationToken.None));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            registry.RegisterAsync("Valid", (McpClientPolicyPreset)999, CancellationToken.None));
        Assert.Null(await registry.AuthenticateAsync(new string('t', 257), CancellationToken.None));

        for (var i = 0; i < 256; i++)
        {
            await registry.RegisterAsync($"Client {i}", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.RegisterAsync("Overflow Client", McpClientPolicyPreset.ReadOnly, CancellationToken.None));

        await using (var tx = await secretStore.AcquireRegistryAsync(CancellationToken.None))
        {
            await tx.PublishAsync("{not-valid-json", CancellationToken.None);
        }
        await Assert.ThrowsAnyAsync<InvalidDataException>(() => registry.ListAsync(CancellationToken.None));
        await Assert.ThrowsAnyAsync<InvalidDataException>(() => registry.AuthenticateAsync("tapal_anything", CancellationToken.None));

        // 2. HelperAccessCoordinator lifecycle without opening real OS loopback sockets.
        var fakePrefs = new FakeHelperPreferences();
        var fakeServer = new FakeLoopbackServer();
        await using (var coordinator = new HelperAccessCoordinator(fakePrefs, fakeServer))
        {
            var initial = await coordinator.InitializeAsync(CancellationToken.None);
            Assert.Equal(HelperAccessPermission.Paused, initial.Permission);
            Assert.False(initial.ListenerRunning);

            var allowed = await coordinator.SetAllowedAsync(true, CancellationToken.None);
            Assert.Equal(HelperAccessPermission.Allowed, allowed.Permission);
            Assert.True(allowed.ListenerRunning);
            Assert.Equal("http://127.0.0.1:17873/mcp/", allowed.Endpoint?.ToString());

            var stopped = await coordinator.SetAllowedAsync(false, CancellationToken.None);
            Assert.Equal(HelperAccessPermission.Paused, stopped.Permission);
            Assert.False(stopped.ListenerRunning);

            await coordinator.DisposeAsync();
            await coordinator.ShutdownTask;
            Assert.True(fakeServer.JoinedStopped);
        }

        // 3. MainWindowViewModel Helpers registration, one-time token clear, and revocation.
        await using var fixture = await HelpersUndoFixture.CreateAsync();
        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.OpenSettingsCompanionCommand.Execute(null);
            vm.ShowSettingsSectionCommand.Execute("agents");
            vm.McpNewClientName = "Wave43 Local Helper";
            vm.SelectedMcpPolicy = vm.McpPolicyOptions[0];
        });
        await fixture.ExecuteOnActorAsync(() => vm.CreateMcpClientCommand.ExecuteAsync(null));

        await fixture.OnActorAsync(() =>
        {
            Assert.Single(vm.McpClients);
            Assert.NotNull(vm.SelectedMcpClient);
            Assert.True(vm.HasMcpOneTimeToken);
            Assert.False(string.IsNullOrWhiteSpace(vm.McpOneTimeToken));
        });

        await fixture.OnActorAsync(() => vm.ClearMcpOneTimeTokenCommand.Execute(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.False(vm.HasMcpOneTimeToken);
            Assert.Single(vm.McpClients);
        });

        await fixture.ExecuteOnActorAsync(() => vm.RevokeMcpClientCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            var client = Assert.Single(vm.McpClients);
            Assert.True(client.IsRevoked);
        });
    }

    [Fact]
    public async Task L1393_status_presentation_headless_actor_and_monotonic_status_text()
    {
        var actor = new StatusPresentationHeadlessActor(pendingCapacity: 3);
        var enteredFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = actor.TrySubmitNormal(() =>
        {
            enteredFirst.TrySetResult(true);
            releaseFirst.Task.GetAwaiter().GetResult();
        });
        Assert.Equal(StatusActorAdmission.Accepted, first.Admission);
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // pendingCapacity = 3 with reservedPendingSlots = 1 -> 2 pending normal turns allowed while active turn blocks, 3rd returns Busy.
        var queued1 = actor.TrySubmitNormal(() => { });
        var queued2 = actor.TrySubmitNormal(() => { });
        var queuedOverflow = actor.TrySubmitNormal(() => { });
        Assert.Equal(StatusActorAdmission.Accepted, queued1.Admission);
        Assert.Equal(StatusActorAdmission.Accepted, queued2.Admission);
        Assert.Equal(StatusActorAdmission.Busy, queuedOverflow.Admission);

        actor.StopNormalAdmission();
        Assert.Equal(StatusActorAdmission.Closed, actor.TrySubmitNormal(() => { }).Admission);

        releaseFirst.TrySetResult(true);
        Assert.Equal(StatusActorTurnOutcome.Completed, await first.Receipt!.Settlement);
        Assert.Equal(StatusActorTurnOutcome.Completed, await queued1.Receipt!.Settlement);
        Assert.Equal(StatusActorTurnOutcome.Completed, await queued2.Receipt!.Settlement);

        var teardownRan = false;
        var teardown = actor.TrySubmitTeardown(() => teardownRan = true);
        Assert.Equal(StatusActorAdmission.Accepted, teardown.Admission);
        Assert.Equal(StatusActorTurnOutcome.Completed, await teardown.Receipt!.Settlement);
        Assert.True(teardownRan);

        await actor.CloseAdmission();
        await actor.Completion;

        // Also confirm ViewModel StatusText remains non-throwing and monotonic across headless actor turns.
        await using var fixture = await HelpersUndoFixture.CreateAsync();
        await fixture.OnActorAsync(() =>
        {
            fixture.ViewModel.StatusText = "Wave43 monotonic status A";
            Assert.Equal("Wave43 monotonic status A", fixture.ViewModel.StatusText);
            fixture.ViewModel.StatusText = "Wave43 monotonic status B";
            Assert.Equal("Wave43 monotonic status B", fixture.ViewModel.StatusText);
        });
    }

    [Fact]
    public async Task L1523_mcp_config_installer_and_viewmodel_hold_automatic_publication()
    {
        var home = Directory.CreateTempSubdirectory("tapal-w43-mcp-install-").FullName;
        try
        {
            var generator = new McpConfigGenerator(
                new McpConfigGeneratorOptions(
                    "/Applications/Tapal.app/Contents/MacOS/Tapal.App",
                    ["--mcp-stdio"],
                    new Uri("http://127.0.0.1:17873/mcp/")));
            await using var installer = new McpConfigInstaller(generator, home);

            var preview = await installer.PreviewForApprovalAsync("tapal_secret_token", CancellationToken.None);
            Assert.Null(preview.ApprovalTicket);
            Assert.Contains("Automatic helper app setup is held", preview.Detail, StringComparison.Ordinal);

            var install = await installer.InstallApprovedAsync("tapal_secret_token", preview.ApprovalTicket, CancellationToken.None);
            Assert.NotEmpty(install);
            Assert.All(install, item => Assert.False(item.IsInstalled));

            var rollback = await installer.RollbackLastInstallAsync(CancellationToken.None);
            Assert.False(rollback.Succeeded);
        }
        finally
        {
            TryDeleteDirectory(home);
        }

        await using var fixture = await HelpersUndoFixture.CreateAsync();
        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.OpenSettingsCompanionCommand.Execute(null);
            vm.ShowSettingsSectionCommand.Execute("agents");
            vm.McpNewClientName = "Preview Holder";
        });
        await fixture.ExecuteOnActorAsync(() => vm.CreateMcpClientCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => vm.PreviewMcpConnectionsCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => vm.InstallMcpConnectionsCommand.ExecuteAsync(null));

        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Automatic app configuration is held", vm.McpInstallStatus, StringComparison.Ordinal);
            Assert.Contains("manual setup", vm.McpInstallStatus, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task L1899_mcp_tool_executor_descriptor_filtering_and_bulk_delete_policy()
    {
        await using var fixture = await HelpersUndoFixture.CreateAsync();
        var query = fixture.Services.GetRequiredService<IMailQueryService>();
        var command = fixture.Services.GetRequiredService<IMailCommandService>();
        var audit = new InMemoryMcpAuditSink();
        var rateLimiter = new InMemoryMcpRateLimiter();
        var admission = new AllowedMcpAdmission();

        // 1. Optional-service filtering & obsolete stub removal.
        var minimalExecutor = new McpToolExecutor(query, command, audit, rateLimiter, admission,
            personalInformationService: null, aiService: null, queueCreationIdentityIssuer: null);
        var fullExecutor = new McpToolExecutor(query, command, audit, rateLimiter, admission,
            personalInformationService: fixture.Services.GetRequiredService<IPersonalInformationService>(),
            aiService: fixture.Services.GetRequiredService<IAiMailboxIntelligenceService>(),
            queueCreationIdentityIssuer: fixture.Services.GetRequiredService<AccountConfigurationStore>());

        var readOnlyClient = new AgentClient(
            "agent-ro",
            "Read Only",
            "hash-ro",
            McpClientPolicies.Create(McpClientPolicyPreset.ReadOnly, "agent-ro", "Read Only"),
            DateTimeOffset.UtcNow,
            null);
        var confirmClient = new AgentClient(
            "agent-confirm",
            "Destructive Confirm",
            "hash-confirm",
            McpClientPolicies.Create(McpClientPolicyPreset.DestructiveWithConfirmation, "agent-confirm", "Destructive Confirm"),
            DateTimeOffset.UtcNow,
            null);
        var revokedClient = readOnlyClient with { RevokedAt = DateTimeOffset.UtcNow };

        Assert.Empty(fullExecutor.ListTools(revokedClient));

        var minimalTools = minimalExecutor.ListTools(readOnlyClient).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("mail_calendar_respond_ui", minimalTools);
        Assert.DoesNotContain("contact_list", minimalTools);
        Assert.DoesNotContain("ai_workflow", minimalTools);
        Assert.DoesNotContain("mail_move", minimalTools);
        Assert.Contains("mail_accounts", minimalTools);
        Assert.Contains("mail_bulk_delete", minimalTools);

        var fullTools = fullExecutor.ListTools(confirmClient).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("contact_list", fullTools);
        Assert.Contains("ai_workflow", fullTools);
        Assert.DoesNotContain("mail_calendar_respond_ui", fullTools);

        // 2. mail_bulk_delete preview allowed under ReadMail; destructive requires confirmation or denies under ReadOnly.
        var previewArgs = new Dictionary<string, JsonElement>
        {
            ["preview"] = JsonSerializer.SerializeToElement(true),
            ["category"] = JsonSerializer.SerializeToElement("promotions")
        };
        var previewResult = await fullExecutor.ExecuteAsync(
            readOnlyClient,
            new McpToolCall("mail_bulk_delete", previewArgs),
            CancellationToken.None);
        Assert.False(previewResult.IsError);

        var confirmArgs = new Dictionary<string, JsonElement>
        {
            ["messageIds"] = JsonSerializer.SerializeToElement(new[] { "fixture-001" })
        };
        var confirmResult = await fullExecutor.ExecuteAsync(
            confirmClient,
            new McpToolCall("mail_bulk_delete", confirmArgs),
            CancellationToken.None);
        Assert.False(confirmResult.IsError);
        Assert.Equal("requires_confirmation", confirmResult.StructuredContent?["status"]?.GetValue<string>());

        var deniedResult = await fullExecutor.ExecuteAsync(
            readOnlyClient,
            new McpToolCall("mail_bulk_delete", confirmArgs),
            CancellationToken.None);
        Assert.True(deniedResult.IsError);
        Assert.Equal("denied", deniedResult.StructuredContent?["status"]?.GetValue<string>());
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class AllowedMcpAdmission : IMcpRequestAdmission
    {
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(HelperAccessPermission.Allowed);
    }

    private sealed class FakeHelperPreferences : IHelperAccessPreferences
    {
        private HelperAccessPermission permission = HelperAccessPermission.Paused;

        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(permission);

        public Task<HelperAccessSaveResult> SaveAsync(bool allowHelpers, CancellationToken cancellationToken)
        {
            permission = allowHelpers ? HelperAccessPermission.Allowed : HelperAccessPermission.Paused;
            return Task.FromResult(new HelperAccessSaveResult(permission, true));
        }
    }

    private sealed class FakeLoopbackServer : IMcpLoopbackServer
    {
        public bool IsRunning { get; private set; }
        public Uri? Endpoint { get; private set; }
        public bool JoinedStopped { get; private set; }

        public Task<McpLoopbackServerStatus> StartAsync(string host, int port, CancellationToken cancellationToken)
        {
            IsRunning = true;
            Endpoint = new Uri($"http://{host}:{(port > 0 ? port : 17873)}/mcp/");
            return Task.FromResult(new McpLoopbackServerStatus(true, Endpoint, "Fake loopback started"));
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public Task JoinStoppedAsync(CancellationToken cancellationToken)
        {
            JoinedStopped = true;
            return Task.CompletedTask;
        }
    }

    private sealed class HelpersUndoFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly StatusPresentationHeadlessActor actor;

        private HelpersUndoFixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel vm)
        {
            this.root = root;
            Services = services;
            this.actor = actor;
            ViewModel = vm;
        }

        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }

        public static async Task<HelpersUndoFixture> CreateAsync(
            Func<IMailCommandService, PendingOriginalImapMoveUndoRequest, IQueueCreationIdentityAdmission, CancellationToken, Task<MessageMoveEffectResult>>? onUndoImap = null)
        {
            var actor = new StatusPresentationHeadlessActor();
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w43-c3-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var store = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            await SeedAccountAndMessageAsync(configuration, store);

            var queryService = services.GetRequiredService<IMailQueryService>();
            var baseCommand = services.GetRequiredService<IMailCommandService>();
            var commandService = onUndoImap is null
                ? baseCommand
                : CommandUndoProxy.Wrap(baseCommand, onUndoImap);

            var vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, store, queryService, commandService, actor));
            var initTask = await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }

            return new HelpersUndoFixture(root, services, actor, vm);
        }

        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(actor, () => { action(); return true; });
        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            var running = await ExecuteOnActorAsync(actor, action);
            await running;
        }

        public async Task OpenMailAndSelectAsync(string messageId)
        {
            await OnActorAsync(() => ViewModel.OpenMailWorkspaceCommand.Execute(null));
            await ExecuteOnActorAsync(() => ViewModel.RefreshCommand.ExecuteAsync(null));
            await WaitUntilAsync(() => ViewModel.Messages.Any(m => m.Id == messageId));
            await OnActorAsync(() =>
            {
                ViewModel.SelectedMessage = ViewModel.Messages.Single(m => m.Id == messageId);
            });
            await WaitUntilAsync(() => ViewModel.SelectedMessageDetail?.MessageId == messageId);
        }

        private async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(condition)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(condition), "Timed out waiting for headless ViewModel condition.");
        }

        private static async Task SeedAccountAndMessageAsync(AccountConfigurationStore configuration, ILocalMailStore store)
        {
            const string accountId = "fixture-work";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                accountId, "Work", "work@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 587, MailTransportSecurity.StartTls,
                MailAuthenticationKind.AppPassword, "work@example.com", "secret-fixture-work", 250, true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fixture-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fixture-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            var msg = new MailMessage(
                new MailMessageSummary(
                    "fixture-001", issued.AccountId, "fixture-inbox", "maya@example.com", ["work@example.com"], [],
                    "Wave43 Undo Subject", "Body preview", DateTimeOffset.UtcNow.AddMinutes(-15),
                    IsRead: false, IsFlagged: false, HasAttachments: false, ThreadId: "thread-fixture-001", ProviderMessageId: "101"),
                "Undo test body", "<p>Undo test body</p>",
                [new MimePart("text/plain", null, 14, "parts/fixture-001.txt")], [], false);
            await store.UpsertMessageAsync(msg, "raw/fixture-001.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                "fixture-001",
                new MemoryStream(Encoding.UTF8.GetBytes("From: maya@example.com\r\nTo: work@example.com\r\nSubject: Wave43 Undo Subject\r\n\r\nUndo test body")),
                CancellationToken.None);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ILocalMailStore store,
            IMailQueryService queryService,
            IMailCommandService commandService,
            StatusPresentationHeadlessActor actor) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                queryService,
                commandService,
                services.GetRequiredService<IPersonalInformationService>(),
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
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor);

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (sub.Admission != StatusActorAdmission.Accepted || sub.Receipt is null)
                throw new InvalidOperationException($"Actor refused turn: {sub.Admission}");
            Assert.Equal(StatusActorTurnOutcome.Completed, await sub.Receipt.Settlement);
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                var disposeTask = await ExecuteOnActorAsync(actor, () => ViewModel.DisposeAsync().AsTask());
                await disposeTask;
            }
            finally
            {
                await Services.DisposeAsync();
                await actor.CloseAdmission();
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(root);
            }
        }
    }

    public class CommandUndoProxy : DispatchProxy
    {
        private IMailCommandService inner = null!;
        private Func<IMailCommandService, PendingOriginalImapMoveUndoRequest, IQueueCreationIdentityAdmission, CancellationToken, Task<MessageMoveEffectResult>> interceptor = null!;

        public static IMailCommandService Wrap(
            IMailCommandService inner,
            Func<IMailCommandService, PendingOriginalImapMoveUndoRequest, IQueueCreationIdentityAdmission, CancellationToken, Task<MessageMoveEffectResult>> interceptor)
        {
            var proxy = Create<IMailCommandService, CommandUndoProxy>();
            var self = (CommandUndoProxy)(object)proxy;
            self.inner = inner;
            self.interceptor = interceptor;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMailCommandService.CancelPendingOriginalImapMoveAndRestoreWithEffectAsync) &&
                args is { Length: 3 } &&
                args[0] is PendingOriginalImapMoveUndoRequest req &&
                args[1] is IQueueCreationIdentityAdmission admission &&
                args[2] is CancellationToken ct)
            {
                return interceptor(inner, req, admission, ct);
            }

            try { return targetMethod.Invoke(inner, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
