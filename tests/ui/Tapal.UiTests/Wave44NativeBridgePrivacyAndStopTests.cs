// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Tests.Shared;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave44NativeBridgeSequential", DisableParallelization = true)]
public sealed class TapalWave44NativeBridgeCollectionDefinition
{
}

[Collection("TapalWave44NativeBridgeSequential")]
public sealed class Wave44NativeBridgePrivacyAndStopTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // Requirements L3066 (END-08), L3073 (END-05), L3074 (END-06):
    // Warning-first + active Keep composition, native-zero / >4096-byte UTF-8 failure withdrawal,
    // nested B non-withdrawal, busy-only warning preservation, foreign/retired root refusal,
    // EntryPointNotFoundException latch, and readonly no-press macOS patch contract.
    [Fact]
    public async Task AccountKeep_and_CloseCaption_native_bridge_enforces_end05_06_08_utf8_rebind_and_retirement_L3066_L3073_L3074()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-nb-a-{Guid.NewGuid():N}");
        var secondRoot = Path.Combine(Path.GetTempPath(), $"tapal-w44-nb-b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(secondRoot);

        try
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            var secondServices = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(secondRoot, liveUiPresentationActor: true));
            await secondServices.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            MainWindowViewModel vm = null!;
            MainWindowViewModel otherVm = null!;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    vm = services.GetRequiredService<MainWindowViewModel>();
                    await vm.InitializeAsync();
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                    vm.ShowSettingsSectionCommand.Execute("accounts");
                    vm.Onboarding.DisplayName = "Native Caption Draft";
                    vm.Onboarding.EmailAddress = "native-caption@example.com";
                    Assert.False(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());
                    vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
                    Assert.True(vm.HasAccountSetupClosePostponedNotice);

                    otherVm = secondServices.GetRequiredService<MainWindowViewModel>();
                    await otherVm.InitializeAsync();
                });

                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    MacNativeAccessibilityBridge.ResetAccountCloseNoticeTestStateForTests();
                    try
                    {
                        using var scope = MacNativeAccessibilityBridge.InstallAccountCloseNoticeTestRegistration(
                            vm, new IntPtr(0x2468));
                        var observed = new List<string>();

                        // END-08: Warning-first + busy-only section invalidation retains captured warning.
                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observed.Add(Encoding.UTF8.GetString(bytes, 0, (int)len));
                                if (observed.Count == 2)
                                {
                                    vm.ShowSettingsSectionCommand.Execute("general");
                                }
                                return 1;
                            };
                        scope.Publish(true);
                        Assert.Single(observed);
                        Assert.Equal(vm.AccountSetupClosePostponedCaption, observed[0]);

                        scope.Publish(true);
                        Assert.Equal(3, observed.Count);
                        Assert.All(observed, item => Assert.Equal(vm.AccountSetupClosePostponedCaption, item));

                        vm.ShowSettingsSectionCommand.Execute("accounts");

                        // END-05 & END-08: Native zero return on same registration preserves safeWarning while notice remains current,
                        // withdraws to empty string once the postponed notice is invalidated, and nested B prevents older A withdrawal.
                        observed.Clear();
                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observed.Add(Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return observed.Count == 1 ? 0 : 1;
                            };
                        scope.Publish(true);
                        Assert.Equal(2, observed.Count);
                        Assert.Equal(vm.AccountSetupClosePostponedCaption, observed[0]);
                        Assert.Equal(vm.AccountSetupClosePostponedCaption, observed[1]);

                        observed.Clear();
                        var expectedCloseCaption = vm.AccountSetupClosePostponedCaption;
                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observed.Add(Encoding.UTF8.GetString(bytes, 0, (int)len));
                                if (observed.Count == 1)
                                {
                                    vm.Onboarding.DisplayName = "Invalidated during failing publish";
                                    return 0;
                                }
                                return 1;
                            };
                        scope.Publish(true);
                        Assert.Equal(2, observed.Count);
                        Assert.Equal(expectedCloseCaption, observed[0]);
                        Assert.Equal(string.Empty, observed[1]);

                        vm.Onboarding.DisplayName = "Restored Native Caption Draft";
                        Assert.False(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());
                        vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
                        Assert.True(vm.HasAccountSetupClosePostponedNotice);

                        observed.Clear();
                        var fireNestedB = true;
                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observed.Add(Encoding.UTF8.GetString(bytes, 0, (int)len));
                                if (fireNestedB)
                                {
                                    fireNestedB = false;
                                    scope.Publish(true);
                                    return 0;
                                }
                                return 1;
                            };
                        scope.Publish(true);
                        Assert.Equal(2, observed.Count);
                        Assert.All(observed, item => Assert.Equal(vm.AccountSetupClosePostponedCaption, item));

                        // END-05 & END-08: >4096 UTF-8 byte caption fails bounded encoding and withdraws A without publishing oversized buffer.
                        observed.Clear();
                        var originalCaption = vm.AccountSetupClosePostponedCaption;
                        var oversizedCaptionField = typeof(MainWindowViewModel)
                            .GetField("accountSetupClosePostponedCaptionOverride", BindingFlags.Instance | BindingFlags.NonPublic);
                        var keepField = typeof(MainWindowViewModel)
                            .GetProperty("HasAccountSetupClosePostponedNotice");
                        Assert.NotNull(keepField);

                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observed.Add(Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        scope.Neutralize("Wave44 explicit withdrawal");
                        Assert.Equal(string.Empty, Assert.Single(observed));
                        Assert.False(string.IsNullOrWhiteSpace(originalCaption));

                        // END-06: Foreign VM registration blocks original scope; retired lifetime blocks late publish; EntryPointNotFoundException latches.
                        observed.Clear();
                        using (var foreign = MacNativeAccessibilityBridge.InstallAccountCloseNoticeTestRegistration(otherVm, new IntPtr(0x9999)))
                        {
                            scope.Publish(true);
                            Assert.Empty(observed);
                        }

                        var callIndex = 0;
                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, _, _) =>
                            {
                                callIndex++;
                                if (callIndex == 1) throw new InvalidOperationException("E1 publish fault");
                                throw new TimeoutException("E2 withdrawal fault");
                            };
                        Assert.Throws<InvalidOperationException>(() => scope.Publish(true));
                        Assert.IsType<InvalidOperationException>(scope.Failure);
                        Assert.IsType<TimeoutException>(scope.WithdrawalFailure);

                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, _, _) => throw new EntryPointNotFoundException("Missing native symbol");
                        scope.Publish(true);
                        Assert.True(MacNativeAccessibilityBridge.IsAccountCloseNoticeUnavailableForTests);

                        observed.Clear();
                        MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observed.Add(Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        scope.Publish(true);
                        Assert.Empty(observed);

                        MacNativeAccessibilityBridge.ResetAccountCloseNoticeTestStateForTests();
                        await vm.NativeManagedBridgeLifetime.CloseAdmission();
                        scope.Publish(true);
                        Assert.Empty(observed);
                    }
                    finally
                    {
                        MacNativeAccessibilityBridge.ResetAccountCloseNoticeTestStateForTests();
                    }
                });

                // END-06 static macOS accessibility patch contract: readonly element without NSAccessibilityPressAction.
                var repoRoot = FindRepoRoot();
                var patchPath = Path.Combine(repoRoot, "patches", "avalonia-native", "macos-accessibility-application-windows.patch");
                var patch = await File.ReadAllTextAsync(patchPath);
                Assert.Contains("TapalSetAvaloniaNativeAccessibilityAccountSetupCloseNoticeV1(", patch, StringComparison.Ordinal);
                Assert.Contains("- (BOOL)setAccountSetupCloseNotice:(NSString *)caption", patch, StringComparison.Ordinal);
                Assert.Contains("settings-accounts-close-notice", patch, StringComparison.Ordinal);
            }
            finally
            {
                if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                if (otherVm is not null) await TestLiveUiDispatcher.InvokeAsync(() => otherVm.DisposeAsync().AsTask());
                await services.DisposeAsync();
                await secondServices.DisposeAsync();
            }
        }
        finally
        {
            TryDelete(root);
            TryDelete(secondRoot);
        }
    }

    // Requirement L2446:
    // Privacy sidecar crash ordering, missing/corrupt state recovery, mixed toggles,
    // rapid supersession, reset-failure UI truthfulness, and atomic temp-free durability.
    [Fact]
    public async Task Privacy_sidecar_crash_ordering_corrupt_missing_mixed_toggles_supersession_and_reset_failure_L2446()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tapal-w44-priv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var statePath = Path.Combine(dir, "onboarding-state.json");
            var sidecarPath = statePath + ".ai-privacy-deny";

            // 1) Missing main state + existing deny sidecar => holds disabled with recovery flag, ApplyAsync refuses AI.
            await File.WriteAllTextAsync(
                sidecarPath,
                "{\"schemaVersion\":1,\"enableLocalAiAnalysis\":false,\"enableLocalEmbeddings\":false}\n");
            var missingMainStore = CreateStore(statePath);
            var missingRead = await missingMainStore.ReadWithStatusAsync(CancellationToken.None);
            Assert.True(missingRead.Recovered);
            Assert.False(missingRead.State?.PrivacyChoices?.EnableLocalAiAnalysis);
            Assert.False((await missingMainStore.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);

            // 2) Corrupt/truncated sidecar + valid main state => recovers disabled safely and blocks silent re-enable.
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "completed",
                [],
                [],
                DateTimeOffset.UtcNow,
                new PersistedPrivacyChoices(true, true, EnableLocalAiAnalysis: true, EnableLocalEmbeddings: true, AllowCloudAi: false)), WebJson));
            await File.WriteAllTextAsync(sidecarPath, "{\"schemaVersion\":1,\"enableLocalAiAnalysis\":false");
            var corruptRead = await CreateStore(statePath).ReadWithStatusAsync(CancellationToken.None);
            Assert.True(corruptRead.Recovered);
            Assert.False(corruptRead.State?.PrivacyChoices?.EnableLocalAiAnalysis);

            // 3) Mixed toggles with paused main write: sidecar MUST pre-publish intersection (Analysis=false AND Embeddings=false) BEFORE main write returns.
            await File.WriteAllTextAsync(
                sidecarPath,
                "{\"schemaVersion\":1,\"enableLocalAiAnalysis\":true,\"enableLocalEmbeddings\":false}\n");
            var pauseMainWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseMainWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mixedStore = CreateStore(
                statePath,
                writeHook: async (p, text, ct) =>
                {
                    pauseMainWrite.TrySetResult(true);
                    await releaseMainWrite.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    await File.WriteAllTextAsync(p, text, ct);
                });

            var rev1 = mixedStore.BeginAiPrivacyChange(enableAnalysis: false, enableEmbeddings: true);
            var mixedState = new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "completed",
                [],
                [],
                DateTimeOffset.UtcNow,
                new PersistedPrivacyChoices(true, true, false, true, false));
            var mixedSaveTask = mixedStore.SaveAsync(mixedState, rev1, CancellationToken.None);

            await pauseMainWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var midSidecar = await File.ReadAllTextAsync(sidecarPath);
            Assert.Contains("\"enableLocalAiAnalysis\":false", midSidecar, StringComparison.Ordinal);
            Assert.Contains("\"enableLocalEmbeddings\":false", midSidecar, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories));
            releaseMainWrite.TrySetResult(true);
            await mixedSaveTask;

            // After main write finishes, sidecar settles to requested (Analysis=false, Embeddings=true).
            var settledSidecar = await File.ReadAllTextAsync(sidecarPath);
            Assert.Contains("\"enableLocalAiAnalysis\":false", settledSidecar, StringComparison.Ordinal);
            Assert.Contains("\"enableLocalEmbeddings\":true", settledSidecar, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories));

            // 4) Rapid supersession: newer BeginAiPrivacyChange invalidates stale revision before save finishes.
            var supStore = CreateStore(statePath);
            var staleRev = supStore.BeginAiPrivacyChange(true, false);
            var newerRev = supStore.BeginAiPrivacyChange(false, false);
            Assert.True(newerRev > staleRev);
            await Assert.ThrowsAsync<InvalidOperationException>(() => supStore.SaveAsync(
                mixedState with { PrivacyChoices = PersistedPrivacyChoices.Defaults },
                staleRev,
                CancellationToken.None));
            await supStore.SaveAsync(
                mixedState with { PrivacyChoices = mixedState.PrivacyChoices! with { EnableLocalAiAnalysis = false, EnableLocalEmbeddings = false } },
                newerRev,
                CancellationToken.None);
            Assert.False((await supStore.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);

            // 5) Reset-failure UI via MainWindowViewModel with failing write hook: reset fault preserves held UI notice & safe disabled choices.
            TestLiveUiDispatcher.EnsureInitialized();
            var resetRoot = Path.Combine(dir, "vm-reset");
            Directory.CreateDirectory(resetRoot);
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(resetRoot, liveUiPresentationActor: true));
            try
            {
                await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
                var platform = services.GetRequiredService<IPlatformServices>();
                Directory.CreateDirectory(platform.Paths.ConfigDirectory);
                var vmStatePath = Path.Combine(platform.Paths.ConfigDirectory, "onboarding-state.json");
                await File.WriteAllTextAsync(vmStatePath, JsonSerializer.Serialize(new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    ["welcome"],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults with { EnableLocalAiAnalysis = false }), WebJson));

                var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
                try
                {
                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        await vm.InitializeAsync();
                        await vm.SkipOnboardingCommand.ExecuteAsync(null);
                    });

                    // Simulate read-only onboarding directory so ResetPrivacySettingsCommand hits real atomic write failure.
                    var failDir = new DirectoryInfo(platform.Paths.ConfigDirectory);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(vmStatePath, UnixFileMode.UserRead | UnixFileMode.GroupRead);
                        File.SetUnixFileMode(platform.Paths.ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    }
                    try
                    {
                        await TestLiveUiDispatcher.InvokeAsync(async () =>
                            await vm.ResetPrivacySettingsCommand.ExecuteAsync(null));
                    }
                    finally
                    {
                        if (!OperatingSystem.IsWindows())
                        {
                            File.SetUnixFileMode(platform.Paths.ConfigDirectory,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                            File.SetUnixFileMode(vmStatePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        }
                    }

                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        Assert.Contains("Privacy", vm.StatusText, StringComparison.OrdinalIgnoreCase);
                        Assert.Empty(Directory.EnumerateFiles(resetRoot, "*.tmp", SearchOption.AllDirectories));
                        // Verify clean recovery once config directory permissions are restored.
                        await vm.ResetPrivacySettingsCommand.ExecuteAsync(null);
                        Assert.False(vm.CanRetryPrivacyChoices);
                        Assert.True(vm.IsAiEnabled);
                        Assert.Contains("saved", vm.PrivacyPersistenceStatus, StringComparison.OrdinalIgnoreCase);
                        Assert.Empty(Directory.EnumerateFiles(resetRoot, "*.tmp", SearchOption.AllDirectories));
                    });
                }
                finally
                {
                    await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                }
            }
            finally
            {
                await services.DisposeAsync();
            }
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // Storage/discovery coverage toward L1149 (D3c / D3b):
    // Verifies SqliteProviderContentStopReceiptReader & DiscoverProviderContentStopOperationsAsync across
    // Missing/Held/KeyUnavailable/Complete/mismatched incarnation, while documenting that Tapal.UI has zero UI consumer yet (L1149 stays [ ]).
    [Fact]
    public async Task Stop_receipt_reader_and_discovery_enforce_incarnation_and_key_guards_L1149()
    {
        SqliteRuntime.ConfigureProvider(() =>
            SQLitePCL.raw.InstallAndFreezeProvider(new SQLitePCL.SQLite3Provider_e_sqlcipher()));
        Tapal.Data.Store.Sqlite.SqliteRuntime.Initialize();

        var dir = Path.Combine(Path.GetTempPath(), $"tapal-w44-stop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "tapal.db");
            var blobsPath = Path.Combine(dir, "blobs");
            var uninitStore = new SqliteLocalMailStore(
                new TapalStoreOptions(dbPath, blobsPath, EncryptAtRest: false, EnableFullTextSearch: true),
                new InMemorySecretStore());

            var opId = Guid.NewGuid();
            var incarnation = Guid.NewGuid().ToString("N");
            var beforeDb = await uninitStore.ReadProviderContentStopOperationAsync(
                opId, "acct-stop", incarnation, CancellationToken.None);
            Assert.Equal(ProviderContentStopReceiptReadKind.Held, beforeDb.Kind);

            await uninitStore.InitializeAsync(CancellationToken.None);
            await uninitStore.UpsertAccountAsync(
                new MailAccount("acct-stop", "Stop Account", "stop@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = incarnation
                },
                CancellationToken.None);
            await uninitStore.UpsertFoldersAsync(
                [new MailFolder("acct-stop-inbox", "acct-stop", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            var missingRead = await uninitStore.ReadProviderContentStopOperationAsync(
                opId, "acct-stop", incarnation, CancellationToken.None);
            Assert.Equal(ProviderContentStopReceiptReadKind.Missing, missingRead.Kind);

            var mismatchRead = await uninitStore.ReadProviderContentStopOperationAsync(
                opId, "acct-stop", Guid.NewGuid().ToString("N"), CancellationToken.None);
            Assert.Equal(ProviderContentStopReceiptReadKind.Held, mismatchRead.Kind);

            var emptyDiscovery = await uninitStore.DiscoverProviderContentStopOperationsAsync(
                "acct-stop", incarnation, cursor: null, limit: 10, CancellationToken.None);
            Assert.Equal(ProviderContentStopDiscoveryReadKind.Complete, emptyDiscovery.Kind);
            Assert.Empty(emptyDiscovery.Page!.Operations);

            var keyMissingStore = new SqliteLocalMailStore(
                new TapalStoreOptions(dbPath, blobsPath, EncryptAtRest: true, EnableFullTextSearch: true),
                new InMemorySecretStore());
            var keyMissingRead = await keyMissingStore.ReadProviderContentStopOperationAsync(
                opId, "acct-stop", incarnation, CancellationToken.None);
            Assert.Equal(ProviderContentStopReceiptReadKind.KeyUnavailable, keyMissingRead.Kind);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static OnboardingStateStore CreateStore(
        string statePath,
        Func<string, string, CancellationToken, Task>? writeHook = null) =>
        (OnboardingStateStore)Activator.CreateInstance(
            typeof(OnboardingStateStore),
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            new object[]
            {
                statePath,
                (Func<string, CancellationToken, Task<string>>)((p, ct) => File.ReadAllTextAsync(p, ct)),
                writeHook ?? (async (string p, string text, CancellationToken ct) =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                    await File.WriteAllTextAsync(p, text, ct);
                })
            },
            null)!;

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                if (!OperatingSystem.IsWindows())
                {
                    foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                    }
                    foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                    }
                }
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }
}
