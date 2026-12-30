// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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

namespace Tapal.UiTests;

public sealed class Wave19LabelSaveAndFilesOwnershipEndTests
{
    private const int DefaultFilesMaxFlights = 4;

    // Requirements L1080 & L1081:
    // Verifies Files initial-load/Search/LoadMore ingress settles once on cancellation/failure/layout toggle
    // without getting stuck in Loading, and enforces bounded producer flight capacity (CapacityHeld) when
    // superseded reads ignore cancellation.
    [Fact]
    public async Task FilesPage_End_IngressSettleOnce_LayoutIndependence_And_CapacityHeld_L1080_L1081()
    {
        var heldGates = new ConcurrentQueue<(TaskCompletionSource<bool> Entered, TaskCompletionSource<bool> Release)>();
        var holdReads = false;

        await using var fixture = await Wave19UiFixture.CreateAsync(
            seedAttachmentsCount: 60,
            onSearchWindow: async (inner, query, page, expectedWindow, ct) =>
            {
                if (holdReads)
                {
                    var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    heldGates.Enqueue((entered, release));
                    entered.TrySetResult(true);
                    // Intentionally ignore ct to model superseded store reads that do not abort on cancel.
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return await inner.SearchAttachmentWindowAsync(query, page, expectedWindow, ct);
            });

        var vm = fixture.ViewModel;
        try
        {
            await fixture.OnActorAsync(() => vm.OpenFilesCompanionCommand.Execute(null));
            await await fixture.OnActorAsync(() => vm.WaitForCompanionLoadAsync());
            await fixture.OnActorAsync(() =>
            {
                vm.AttachmentMemorySearchText = "Attachment";
                vm.AttachmentMemorySenderText = "sender@example.com";
            });
            await await fixture.OnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));

            var senderChipKey = string.Empty;
            await fixture.OnActorAsync(() =>
            {
                Assert.False(vm.IsFilesLoadingState);
                Assert.False(vm.IsFilesErrorState, $"FilesError={vm.FilesPageDetail} Feedback={vm.AttachmentMemoryFeedback}");
                Assert.True(vm.HasVisibleAttachmentMemoryItems);
                Assert.True(vm.CanLoadMoreAttachmentMemory);
                senderChipKey = Assert.Single(
                    vm.ActiveAttachmentMemoryFilterChips,
                    chip => chip.Key.EndsWith(":sender", StringComparison.Ordinal)).Key;
                // Layout-only toggle must not leave Files stuck in Loading or lose verified page state.
                vm.IsSidebarVisible = !vm.IsSidebarVisible;
                Assert.False(vm.IsFilesLoadingState);
                Assert.True(vm.HasVisibleAttachmentMemoryItems);
            });

            // L1081: Saturate all DefaultMaximumActiveFlights (4) with unresponsive reads across
            // distinct Files commands, waiting for each flight to enter onSearchWindow before
            // the next command supersedes it, then trigger a 5th overflow command.
            // Run RemoveAttachmentMemoryFilterCommand before Refresh/Search because Refresh/Search
            // pass invalidateQuery: true, which increments attachmentMemoryQueryGeneration and
            // causes RemoveAttachmentMemoryFilterAsync to exit early for a stale senderChipKey.
            holdReads = true;
            var flightCommands = new Func<Task>[]
            {
                () => vm.LoadMoreAttachmentMemoryCommand.ExecuteAsync(null),
                () => vm.RemoveAttachmentMemoryFilterCommand.ExecuteAsync(senderChipKey),
                () => vm.RefreshAttachmentMemoryCommand.ExecuteAsync(null),
                () => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null)
            };
            var inFlightTasks = new List<Task>(DefaultFilesMaxFlights);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            for (var index = 0; index < flightCommands.Length; index++)
            {
                var command = flightCommands[index];
                inFlightTasks.Add(await fixture.OnActorAsync(command));
                while (heldGates.Count < index + 1 && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(15);
                }
            }
            Assert.Equal(DefaultFilesMaxFlights, heldGates.Count);

            var fifthTask = await fixture.OnActorAsync(() => vm.ClearAttachmentMemorySearchCommand.ExecuteAsync(null));
            await fifthTask;

            await fixture.OnActorAsync(() =>
            {
                Assert.False(vm.IsFilesLoadingState);
                Assert.True(vm.IsFilesErrorState);
                Assert.False(string.IsNullOrWhiteSpace(vm.FilesPageDetail));
            });

            holdReads = false;
            while (heldGates.TryDequeue(out var gate))
            {
                gate.Release.TrySetResult(true);
            }
            await Task.WhenAll(inFlightTasks);

            // Clean recovery when capacity frees.
            await fixture.OnActorAsync(() =>
            {
                vm.AttachmentMemorySearchText = string.Empty;
                return Task.CompletedTask;
            });
            await await fixture.OnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.False(vm.IsFilesLoadingState);
                Assert.False(vm.IsFilesErrorState, $"FilesError={vm.FilesPageDetail} Feedback={vm.AttachmentMemoryFeedback}");
                Assert.True(vm.HasVisibleAttachmentMemoryItems);
            });
        }
        finally
        {
            while (heldGates.TryDequeue(out var gate))
            {
                gate.Release.TrySetResult(true);
            }
        }
    }

    // Requirements L1083 & L1084:
    // Verifies finite bounded Files page reset replay under synchronous observer reentry/throw (L1083)
    // and durable loading settlement when actor publication is refused or closed (L1084).
    [Fact]
    public async Task FilesPage_End_ReentrantResetBound_And_ActorHeldSettlement_L1083_L1084()
    {
        var throwOnSearch = true;
        await using (var fixture = await Wave19UiFixture.CreateAsync(
            seedAttachmentsCount: 4,
            onSearchWindow: async (inner, query, page, expectedWindow, ct) =>
            {
                if (throwOnSearch)
                {
                    throw new InvalidOperationException("Simulated Files store failure.");
                }
                return await inner.SearchAttachmentWindowAsync(query, page, expectedWindow, ct);
            }))
        {
            var vm = fixture.ViewModel;
            var reentries = 0;
            void OnChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MainWindowViewModel.AttachmentMemoryFeedback) &&
                    reentries < 15)
                {
                    reentries++;
                    _ = vm.RefreshAttachmentMemoryCommand.ExecuteAsync(null);
                }
            }

            await fixture.OnActorAsync(() => vm.OpenFilesCompanionCommand.Execute(null));
            await await fixture.OnActorAsync(() => vm.WaitForCompanionLoadAsync());
            await fixture.OnActorAsync(() => vm.PropertyChanged += OnChanged);
            try
            {
                await await fixture.OnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(
                    () => !vm.IsFilesLoadingState && vm.IsFilesErrorState,
                    describeFailure: () => $"Loading={vm.IsFilesLoadingState}, Error={vm.IsFilesErrorState}, Reentries={Volatile.Read(ref reentries)}, Detail={vm.FilesPageDetail}, Feedback={vm.AttachmentMemoryFeedback}, IsFiles={vm.IsFilesInspector}, CompanionOpen={vm.IsCompanionInspectorOpen}");

                await fixture.OnActorAsync(() =>
                {
                    Assert.InRange(reentries, 1, 15);
                    Assert.False(vm.IsFilesLoadingState);
                    Assert.True(vm.IsFilesErrorState);
                });

                await fixture.OnActorAsync(() => vm.PropertyChanged -= OnChanged);

                var observerThrows = 0;
                void ThrowingObserver(object? sender, PropertyChangedEventArgs args)
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.AttachmentMemoryFeedback))
                    {
                        observerThrows++;
                        throw new InvalidOperationException("Simulated Files observer failure.");
                    }
                }

                await fixture.OnActorAsync(() => vm.PropertyChanged += ThrowingObserver);
                try
                {
                    await await fixture.OnActorAsync(() => vm.RefreshAttachmentMemoryCommand.ExecuteAsync(null));
                    await fixture.OnActorAsync(() =>
                    {
                        Assert.True(observerThrows > 0);
                        Assert.False(vm.IsFilesLoadingState);
                        Assert.True(vm.IsFilesErrorState);
                    });
                }
                finally
                {
                    await fixture.OnActorAsync(() => vm.PropertyChanged -= ThrowingObserver);
                }

                throwOnSearch = false;
                await await fixture.OnActorAsync(() => vm.RefreshAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => !vm.IsFilesLoadingState && !vm.IsFilesErrorState && vm.HasVisibleAttachmentMemoryItems);
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(vm.IsFilesLoadingState);
                    Assert.False(vm.IsFilesErrorState);
                    Assert.True(vm.HasVisibleAttachmentMemoryItems);
                });
            }
            finally
            {
                await fixture.OnActorAsync(() => vm.PropertyChanged -= OnChanged);
            }
        }

        // L1084: Actor admission closure while store read is in flight settles non-Loading cleanly.
        var searchEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdOnce = false;
        await using (var actorFixture = await Wave19UiFixture.CreateAsync(
            seedAttachmentsCount: 2,
            onSearchWindow: async (inner, query, page, expectedWindow, ct) =>
            {
                if (holdOnce)
                {
                    holdOnce = false;
                    searchEntered.TrySetResult(true);
                    await releaseSearch.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return await inner.SearchAttachmentWindowAsync(query, page, expectedWindow, ct);
            }))
        {
            var vm = actorFixture.ViewModel;
            try
            {
                await actorFixture.OnActorAsync(() => vm.OpenFilesCompanionCommand.Execute(null));
                await await actorFixture.OnActorAsync(() => vm.WaitForCompanionLoadAsync());
                holdOnce = true;
                var openTask = await actorFixture.OnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));

                await searchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                actorFixture.Actor.StopNormalAdmission();
                releaseSearch.TrySetResult(true);
                await openTask;

                Assert.False(vm.IsFilesLoadingState);
                Assert.True(vm.IsFilesErrorState);
            }
            finally
            {
                releaseSearch.TrySetResult(true);
            }
        }
    }

    // Requirements L1107, L1108 & L1109 V4 store audit:
    // Verifies nested PropertyChanging/Changed edits supersede presentation while preserving separate
    // storage receipt (L1107), acknowledged receipt remains terminal when readback fails/stale (L1108),
    // and V4 enforces account incarnation + cross-account identity conflict (L1109).
    [Fact]
    public async Task LabelSave_End_NestedPropertyIntent_TerminalReceipt_And_V4Isolation_L1107_L1108_L1109()
    {
        var gateUpsert = false;
        var upsertEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpsert = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleReadbackOnce = false;

        await using var fixture = await Wave19UiFixture.CreateAsync(
            seedSecondAccount: true,
            onUpsertLabel: async (inner, label, expectedIncarnation, ct) =>
            {
                if (gateUpsert)
                {
                    gateUpsert = false;
                    upsertEntered.TrySetResult(true);
                    await releaseUpsert.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                return await inner.UpsertLabelForOriginalAccountAsync(label, expectedIncarnation, ct);
            },
            onObserveLabel: async (inner, expectedLabel, expectedIncarnation, ct) =>
            {
                if (staleReadbackOnce)
                {
                    staleReadbackOnce = false;
                    return new OriginalAccountLabelViewResult(
                        expectedLabel.AccountId,
                        expectedIncarnation,
                        expectedLabel.Id,
                        OriginalAccountLabelViewDisposition.HeldOriginalChanged);
                }
                return await inner.ObserveLabelForOriginalAccountAsync(expectedLabel, expectedIncarnation, ct);
            });

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.SelectedAccount = Assert.Single(vm.Accounts, a => !a.IsUnified && a.Id == "acct-work");
        });
        await fixture.WaitUntilOnActorAsync(() =>
        {
            var draftStatus = vm.LabelCategoryDraftStatus;
            return !string.IsNullOrWhiteSpace(draftStatus) &&
                !draftStatus.Contains("Select one original account", StringComparison.OrdinalIgnoreCase) &&
                !draftStatus.Contains("loading", StringComparison.OrdinalIgnoreCase);
        });
        await fixture.OnActorAsync(() =>
        {
            vm.LabelCategoryName = "UrgentWork";
            vm.LabelCategoryColor = "#C94A2A";
        });
        await fixture.WaitUntilOnActorAsync(() =>
            vm.LabelCategoryDraftStatus.Contains("retained for", StringComparison.OrdinalIgnoreCase) &&
            !vm.LabelCategoryDraftStatus.Contains("pending", StringComparison.OrdinalIgnoreCase));

        // L1107: During await of Upsert, nested user edit changes LabelCategoryName -> newer user field must win
        // while LastLabelCategorySaveEffectObservation records the separate acknowledged write of "UrgentWork".
        gateUpsert = true;
        var saveTask = await fixture.OnActorAsync(() => vm.SaveLabelCategoryCommand.ExecuteAsync(null));
        await upsertEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.OnActorAsync(() =>
        {
            vm.LabelCategoryName = "NewerUserDraft";
        });
        releaseUpsert.TrySetResult(true);
        await saveTask;

        await fixture.OnActorAsync(() =>
        {
            var obs = vm.LastLabelCategorySaveEffectObservation;
            Assert.NotNull(obs);
            Assert.True(obs!.EffectAcknowledged);
            Assert.Equal("UrgentWork", obs.LabelName);
            Assert.Equal("NewerUserDraft", vm.LabelCategoryName);

            vm.AcknowledgeLabelCategorySaveOutcomeCommand.Execute(null);
            Assert.Null(vm.LastLabelCategorySaveEffectObservation);
        });

        // L1108: Acknowledged write followed by stale/missing readback keeps EffectAcknowledged = true
        // (terminal, non-resurrectable) with ViewConfirmed = false and truthful unconfirmed guidance.
        staleReadbackOnce = true;
        await fixture.OnActorAsync(() =>
        {
            vm.LabelCategoryName = "ReceiptOnlyLabel";
        });
        await fixture.WaitUntilOnActorAsync(() =>
            vm.LabelCategoryDraftStatus.Contains("retained for", StringComparison.OrdinalIgnoreCase) &&
            !vm.LabelCategoryDraftStatus.Contains("pending", StringComparison.OrdinalIgnoreCase));
        await await fixture.OnActorAsync(() => vm.SaveLabelCategoryCommand.ExecuteAsync(null));

        await fixture.OnActorAsync(() =>
        {
            var obs = vm.LastLabelCategorySaveEffectObservation;
            Assert.NotNull(obs);
            Assert.True(obs!.EffectAcknowledged);
            Assert.False(obs.ViewConfirmed);
            Assert.Contains("not confirmed", vm.LabelCategorySaveOutcomeStatus, StringComparison.OrdinalIgnoreCase);

            vm.RefreshLabelCategorySaveOutcomeCommand.Execute(null);
            Assert.True(vm.LastLabelCategorySaveEffectObservation!.EffectAcknowledged);
            Assert.False(vm.LastLabelCategorySaveEffectObservation!.ViewConfirmed);
        });

        // L1109 V4 store audit: cross-account same label ID & stale account incarnation refuse cleanly.
        var store = fixture.InnerStore;
        var workAccount = (await store.ListAccountsAsync(CancellationToken.None)).First(a => a.Id == "acct-work");
        var secondAccount = (await store.ListAccountsAsync(CancellationToken.None)).First(a => a.Id == "acct-second");
        var existingLabel = Assert.Single(
            await store.ListLabelsAsync("acct-work", CancellationToken.None),
            l => l.Name == "UrgentWork");

        var crossAccount = await store.UpsertLabelForOriginalAccountAsync(
            existingLabel with { AccountId = secondAccount.Id },
            secondAccount.AccountIncarnationId!,
            CancellationToken.None);
        Assert.Equal(OriginalAccountLabelSaveDisposition.HeldIdentityConflict, crossAccount.Disposition);

        var staleIncarnation = await store.UpsertLabelForOriginalAccountAsync(
            existingLabel with { Name = "StaleIncarnationEdit" },
            Guid.NewGuid().ToString("N"),
            CancellationToken.None);
        Assert.Equal(OriginalAccountLabelSaveDisposition.HeldOriginalChanged, staleIncarnation.Disposition);
    }

    // Requirement L1208:
    // Verifies McpClientPresentationAdmission rejects duplicate ID/hash/permission, >MaximumClients,
    // fluctuating Count, oversized tokens (>MaximumTokenUnits), hash mismatch, and throwing enumerators
    // without truncating prefixes; plus MainWindowViewModel separates Registry vs Presentation outcomes.
    [Fact]
    public async Task HelpersAdmission_End_RejectsTamperedOrOversizedRegistryAndSeparatesReceipt_L1208()
    {
        var tokenBytes = Encoding.UTF8.GetBytes("tapal-valid-test-token-material-0123456789");
        var validHash = "sha256:" + Convert.ToHexString(SHA256.HashData(tokenBytes)).ToLowerInvariant();
        var validToken = Encoding.UTF8.GetString(tokenBytes);
        var validId = "agent-" + new string('a', 32);
        var policy = new AgentAccessPolicy(validId, "Valid Helper", new HashSet<AgentPermission> { AgentPermission.ReadMail },
            SendActionMode.ConfirmInApp, DestructiveActionMode.ConfirmInApp, 30);
        var client = new AgentClient(validId, "Valid Helper", validHash, policy, DateTimeOffset.UtcNow, null, null);

        // Duplicate client ID rejected.
        Assert.Throws<InvalidDataException>(() => McpClientPresentationAdmission.AdmitList([client, client]));

        // Duplicate token hash across distinct IDs rejected.
        var secondId = "agent-" + new string('b', 32);
        var secondPolicy = policy with { ClientId = secondId, DisplayName = "Second Helper" };
        var sameHashClient = new AgentClient(secondId, "Second Helper", validHash, secondPolicy, DateTimeOffset.UtcNow, null, null);
        Assert.Throws<InvalidDataException>(() => McpClientPresentationAdmission.AdmitList([client, sameHashClient]));

        // Oversized > MaximumClients rejected whole without prefix truncation.
        var tooMany = Enumerable.Range(0, McpClientPresentationAdmission.MaximumClients + 1)
            .Select(i =>
            {
                var id = "agent-" + i.ToString("x32");
                var t = $"token-{i}-0123456789abcdef0123456789abcdef";
                var h = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t))).ToLowerInvariant();
                var p = policy with { ClientId = id, DisplayName = $"Helper {i}" };
                return new AgentClient(id, $"Helper {i}", h, p, DateTimeOffset.UtcNow, null, null);
            })
            .ToArray();
        Assert.Throws<InvalidDataException>(() => McpClientPresentationAdmission.AdmitList(tooMany));

        // Fluctuating foreign IReadOnlyList<AgentClient>.Count rejected.
        Assert.Throws<InvalidDataException>(() =>
            McpClientPresentationAdmission.AdmitList(new FluctuatingClientList(client)));

        // Oversized token (> MaximumTokenUnits) & hash mismatch rejected without truncating prefix into preview.
        const int MaximumTokenUnits = 256;
        var oversizedToken = new string('x', MaximumTokenUnits + 1);
        Assert.Throws<InvalidDataException>(() =>
            McpClientPresentationAdmission.AdmitRegistration(new McpClientRegistrationResult(client, oversizedToken, "tampered")));
        Assert.Throws<InvalidDataException>(() =>
            McpClientPresentationAdmission.AdmitRegistration(new McpClientRegistrationResult(client, validToken + "!", "tampered")));

        var validAdmitted = McpClientPresentationAdmission.AdmitRegistration(
            new McpClientRegistrationResult(client, validToken, "caller-supplied-ignored"));
        Assert.NotEqual("caller-supplied-ignored", validAdmitted.TokenPreview);
        Assert.DoesNotContain(validToken, validAdmitted.TokenPreview, StringComparison.Ordinal);

        // ViewModel separation of Durable Registry ACK vs UI Presentation fault.
        await using var fixture = await Wave19UiFixture.CreateAsync(seedAttachmentsCount: 0);
        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.ShowSettingsSectionCommand.Execute("agents");
            vm.McpNewClientName = "Wave19 Helper";
        });

        await await fixture.OnActorAsync(() => vm.CreateMcpClientCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            var obs = vm.LastMcpClientOperationObservation;
            Assert.NotNull(obs);
            Assert.Equal(McpClientOperation.Register, obs!.Operation);
            Assert.Equal(McpClientRegistryOutcome.Acknowledged, obs.Registry);
            Assert.Equal(McpClientPresentationOutcome.Published, obs.Presentation);
            Assert.Single(vm.McpClients, c => c.DisplayName == "Wave19 Helper");
        });
    }

    private sealed class FluctuatingClientList(AgentClient item) : IReadOnlyList<AgentClient>
    {
        private int countReads;
        public int Count => ++countReads > 1 ? 2 : 1;
        public AgentClient this[int index] => item;
        public IEnumerator<AgentClient> GetEnumerator() { yield return item; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Wave19UiFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private int disposed;

        public StatusPresentationHeadlessActor Actor { get; }
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore InnerStore { get; }

        private Wave19UiFixture(
            string root,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            MainWindowViewModel viewModel,
            ILocalMailStore innerStore)
        {
            this.root = root;
            this.services = services;
            Actor = actor;
            ViewModel = viewModel;
            InnerStore = innerStore;
        }

        public Task OnActorAsync(Action action) =>
            ExecuteOnActorAsync(Actor, () => { action(); return true; });

        public Task<T> OnActorAsync<T>(Func<T> action) =>
            ExecuteOnActorAsync(Actor, action);

        public async Task WaitUntilOnActorAsync(Func<bool> predicate, int timeoutSeconds = 10, Func<string>? describeFailure = null)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (true)
            {
                if (await OnActorAsync(predicate))
                {
                    return;
                }
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    var detail = describeFailure is null ? string.Empty : " " + await OnActorAsync(describeFailure);
                    throw new TimeoutException($"Timed out waiting for Wave19UiFixture actor condition.{detail}");
                }
                await Task.Delay(15);
            }
        }

        public static async Task<Wave19UiFixture> CreateAsync(
            int seedAttachmentsCount = 1,
            bool seedSecondAccount = false,
            Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow = null,
            Func<ILocalMailStore, MailLabel, string, CancellationToken, Task<OriginalAccountLabelSaveResult>>? onUpsertLabel = null,
            Func<ILocalMailStore, MailLabel, string, CancellationToken, Task<OriginalAccountLabelViewResult>>? onObserveLabel = null)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w19-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = new StatusPresentationHeadlessActor();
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

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);

            await ProvisionAccountAsync(services, innerStore, "acct-work", "Work", "work@example.com");
            if (seedSecondAccount)
            {
                await ProvisionAccountAsync(services, innerStore, "acct-second", "Personal", "personal@example.com");
            }

            await innerStore.UpsertFoldersAsync(
                [new MailFolder("inbox-work", "acct-work", "Inbox", WellKnownFolder.Inbox, "INBOX", seedAttachmentsCount, 0)],
                CancellationToken.None);

            for (var index = 0; index < seedAttachmentsCount; index++)
            {
                var msgId = $"msg-file-{index:D3}";
                await innerStore.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary(
                            msgId, "acct-work", "inbox-work", "sender@example.com", ["work@example.com"], [],
                            $"Attachment Subject {index}", "Body", DateTimeOffset.UtcNow.AddMinutes(-index),
                            true, false, true, $"thread-{msgId}", $"pid-{index}"),
                        "Body", null, [new MimePart("text/plain", null, 8, $"part-{index}.txt")], [], false),
                    null,
                    CancellationToken.None);
                await using var ms = new MemoryStream(Encoding.UTF8.GetBytes($"content-{index}"));
                await innerStore.SaveAttachmentAsync(msgId, $"doc-{index}.txt", "text/plain", ms, CancellationToken.None);
            }

            var wrappedStore = CompositeMailStoreProxy.Wrap(
                innerStore,
                onSearchWindow,
                onUpsertLabel,
                onObserveLabel);

            var vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, wrappedStore, actor));
            await await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                await await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }

            return new Wave19UiFixture(root, services, actor, vm, innerStore);
        }

        private static async Task ProvisionAccountAsync(
            ServiceProvider services, ILocalMailStore store, string id, string name, string email)
        {
            var cfg = services.GetRequiredService<AccountConfigurationStore>();
            var acc = new StoredImapSmtpAccount(
                id, name, email, "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, email, $"secret-{id}", 100, true)
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
            await using var lease = await cfg.AcquireAccountSyncLeaseAsync(id, CancellationToken.None);
            using var prov = await cfg.BeginImapProvisioningAsync(acc, lease, CancellationToken.None);
            await cfg.SaveAsync(prov.Account, CancellationToken.None, lease);
            await store.UpsertAccountAsync(
                new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress,
                    MailProviderKind.ImapSmtp, true) { AccountIncarnationId = prov.Account.AccountIncarnationId },
                CancellationToken.None);
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor actor, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = actor.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (sub.Admission != StatusActorAdmission.Accepted || sub.Receipt is null)
            {
                throw new InvalidOperationException($"Actor refused submission: {sub.Admission}");
            }
            var outcome = await sub.Receipt.Settlement;
            Assert.Equal(StatusActorTurnOutcome.Completed, outcome);
            return await tcs.Task;
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            MailRefreshWorkingUndoEndTests.ICompositeTestMailStore store,
            StatusPresentationHeadlessActor actor) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                services.GetRequiredService<IMailCommandService>(),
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
                attachmentMemoryService: store,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor,
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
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

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                try
                {
                    await await ExecuteOnActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask());
                }
                catch (InvalidOperationException)
                {
                    // If a test closed actor admission early, dispose directly to release handles cleanly.
                    await ViewModel.DisposeAsync();
                }
            }
            finally
            {
                await services.DisposeAsync();
                await Actor.CloseAdmission();
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    public class CompositeMailStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow;
        private Func<ILocalMailStore, MailLabel, string, CancellationToken, Task<OriginalAccountLabelSaveResult>>? onUpsertLabel;
        private Func<ILocalMailStore, MailLabel, string, CancellationToken, Task<OriginalAccountLabelViewResult>>? onObserveLabel;

        public static MailRefreshWorkingUndoEndTests.ICompositeTestMailStore Wrap(
            ILocalMailStore inner,
            Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow,
            Func<ILocalMailStore, MailLabel, string, CancellationToken, Task<OriginalAccountLabelSaveResult>>? onUpsertLabel,
            Func<ILocalMailStore, MailLabel, string, CancellationToken, Task<OriginalAccountLabelViewResult>>? onObserveLabel)
        {
            var proxy = Create<MailRefreshWorkingUndoEndTests.ICompositeTestMailStore, CompositeMailStoreProxy>();
            var impl = (CompositeMailStoreProxy)(object)proxy;
            impl.inner = inner;
            impl.onSearchWindow = onSearchWindow;
            impl.onUpsertLabel = onUpsertLabel;
            impl.onObserveLabel = onObserveLabel;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IAttachmentMemoryWindowService.SearchAttachmentWindowAsync) &&
                onSearchWindow is not null &&
                args is [AttachmentMemoryQuery query, PageRequest page, _, CancellationToken ct])
            {
                return onSearchWindow((IAttachmentMemoryWindowService)inner, query, page, (AttachmentMemoryWindowReceipt?)args[2], ct);
            }

            if (targetMethod.Name == nameof(ILocalMailStore.UpsertLabelForOriginalAccountAsync) &&
                onUpsertLabel is not null &&
                args is [MailLabel label, string incarnation, CancellationToken uct])
            {
                return onUpsertLabel(inner, label, incarnation, uct);
            }

            if (targetMethod.Name == nameof(ILocalMailStore.ObserveLabelForOriginalAccountAsync) &&
                onObserveLabel is not null &&
                args is [MailLabel obsLabel, string obsIncarnation, CancellationToken oct])
            {
                return onObserveLabel(inner, obsLabel, obsIncarnation, oct);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
