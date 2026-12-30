// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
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
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.OAuth;

namespace Tapal.UiTests;

public sealed class Wave41MailRulesApplyBoundaryTests
{
    [Fact]
    public async Task ApplyMailRules_on_unenrolled_workspace_sets_hold_status_cleanly_without_throwing()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-rules-unenrolled-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await (await ExecuteOnActorAsync(actor, () => vm.InitializeAsync()));
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
                await (await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null)));

            // ApplyMailRulesCommand must hold gracefully instead of crashing with an unhandled InvalidOperationException.
            await (await ExecuteOnActorAsync(actor, () => vm.ApplyMailRulesCommand.ExecuteAsync(null)));
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.Contains("no configured original Rules continuity owner", vm.MailRulesOriginalResultStatus, StringComparison.OrdinalIgnoreCase);
                return true;
            });
        }
        finally
        {
            await actor.CloseAdmission();
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Enrolled_Move_rule_Apply_allows_Acknowledge_while_Undo_facts_remain_unconsumed_and_isolates_busy_clicks()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-rules-enrolled-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var nativeStore = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        using var nativeGate = new SemaphoreSlim(1, 1);

        try
        {
            var basePlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            Directory.CreateDirectory(basePlatform.Paths.DataDirectory);

            var selected = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                basePlatform.Paths.DataDirectory,
                basePlatform.SecretStore,
                issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                CancellationToken.None);

            var selectedPaths = new AppDataPaths(
                Path.Combine(selected.ProfileDirectory, "config"),
                Path.GetDirectoryName(selected.Options.DatabasePath)!,
                Path.Combine(selected.ProfileDirectory, "cache"),
                Path.Combine(selected.ProfileDirectory, "logs"));
            using var selectedPlatform = new SelectedProfileTestPlatformServices(basePlatform, selectedPaths);

            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.BuildForSelectedProfileAsync(
                    selected,
                    selectedPlatform,
                    issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                    CancellationToken.None,
                    liveUiPresentationActor: true));

            MainWindowViewModel? vm = null;
            try
            {
                await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                    new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                    CancellationToken.None);

                var config = services.GetRequiredService<AccountConfigurationStore>();
                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);
                const string acctId = "acct-rules";
                await using (var owner = await config.AcquireAccountSyncLeaseAsync(acctId, CancellationToken.None))
                {
                    var draft = new StoredImapSmtpAccount(acctId, "Rules", "rules@example.test", "gmail", "imap.gmail.com", 993,
                        MailTransportSecurity.SslTls, "smtp.gmail.com", 465, MailTransportSecurity.SslTls,
                        MailAuthenticationKind.OAuth2Bearer, "rules@example.test", "secret-rules", 100, true)
                    {
                        GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, "synthetic-bound-rules-subject"),
                        SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                    };
                    using var prov = await config.BeginGmailProvisioningAsync(draft, owner, CancellationToken.None);
                    await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                    await store.UpsertAccountAsync(
                        new MailAccount(acctId, "Rules", "rules@example.test", MailProviderKind.Gmail, true)
                        { AccountIncarnationId = prov.Account.AccountIncarnationId },
                        CancellationToken.None);
                    await store.UpsertFoldersAsync(
                        [
                            new MailFolder($"{acctId}-inbox", acctId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                            new MailFolder($"{acctId}-archive", acctId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                        ],
                        CancellationToken.None);
                    await store.UpsertMessageAsync(
                        new MailMessage(
                            new MailMessageSummary("msg-rule-move", acctId, $"{acctId}-inbox", "invoice@vendor.test", ["rules@example.test"], [],
                                "Monthly Invoice", "Preview", DateTimeOffset.UtcNow, true, false, false, null, "18c0000000000201"),
                            "Invoice body", null, [], [], false),
                        null,
                        CancellationToken.None);
                }

                // Seed the Move rule BEFORE InitializeAsync so startup LoadMailRulesAsync loads it cleanly.
                var ruleService = services.GetRequiredService<MailRuleService>();
                await ruleService.SaveAsync(
                    [
                        new MailRuleDefinition(
                            "rule-move-invoice", "Move Invoices", 1, true,
                            MailRuleMatchField.Subject, "Invoice",
                            MailRuleActionKind.MoveToFolder, $"{acctId}-archive", "Archive", "Archive", acctId, true)
                    ],
                    CancellationToken.None);

                vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    await vm.InitializeAsync();
                    if (vm.IsFirstRunOnboardingActive)
                        await vm.SkipOnboardingCommand.ExecuteAsync(null);
                    vm.OpenMailWorkspaceCommand.Execute(null);
                });

                var ready = false;
                for (var i = 0; i < 600 && !ready; i++)
                {
                    ready = await TestLiveUiDispatcher.InvokeAsync(() =>
                        vm.Messages.Count == 1 &&
                        vm.Messages[0].Id == "msg-rule-move" &&
                        vm.SelectedMessage?.Id == "msg-rule-move" &&
                        vm.SelectedMessageDetail.MessageId == "msg-rule-move" &&
                        vm.SelectedMessageDetail.HasUsableProjection &&
                        vm.MailLoading.IsReady &&
                        vm.MailRules.Count == 1 &&
                        vm.ApplyMailRulesCommand.CanExecute(null));
                    if (!ready) await Task.Delay(25);
                }
                Assert.True(ready, "Timed out waiting for enrolled rules mailbox + reader readiness.");

                Task? applyTask = null;
                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    Assert.True(vm.ApplyMailRulesCommand.CanExecute(null));
                    applyTask = vm.ApplyMailRulesCommand.ExecuteAsync(null);
                    // Post concurrent Preview at Background priority so Apply's RunOriginalAsync continuation
                    // (Normal priority) acquires mailRulesActionGate and BeginMailRulesApplyOperation first.
                    Avalonia.Threading.Dispatcher.UIThread.Post(
                        () => vm.PreviewMailRulesCommand.Execute(null),
                        Avalonia.Threading.DispatcherPriority.Background);
                    return true;
                });
                await applyTask!;

                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    Assert.True(
                        vm.LastMailRulesApplyCommittedEffectReceipt is not null,
                        $"Receipt null; MailRuleStatus='{vm.MailRuleStatus}'; ResultStatus='{vm.MailRulesOriginalResultStatus}'; Cards={vm.MailRulesOriginalResults.Count}");
                    Assert.DoesNotContain("A mail action is in progress", vm.MailRuleStatus, StringComparison.Ordinal);
                    Assert.Equal(1, vm.OriginalMailRulesRetainedUndoFactCount);
                    Assert.NotEmpty(vm.MailRulesOriginalResults);
                    vm.SelectedMailRulesOriginalResult = Assert.Single(vm.MailRulesOriginalResults, c => c.IsEffect && c.OperationId is not null);
                    return true;
                });

                await TestLiveUiDispatcher.InvokeAsync(() => vm.ReviewOriginalMailRulesResultCommand.ExecuteAsync(null));

                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    Assert.True(vm.CanAcknowledgeOriginalMailRulesResult);
                    vm.AcknowledgeOriginalMailRulesResultCommand.Execute(null);
                    Assert.False(vm.CanAcknowledgeOriginalMailRulesResult);
                    Assert.DoesNotContain(vm.MailRulesOriginalResults, c => c.IsEffect && c.OperationId is not null);
                    return true;
                });
            }
            finally
            {
                if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attachLife)
                        await attachLife.CloseComposerRecoveryAttachmentOutputsAsync();
                }
                catch { }
                try { await services.GetRequiredService<IProfileDocumentMutationBindingLifetime>().CloseProfileDocumentBindingsAsync(); } catch { }
                try { await services.GetRequiredService<IProfileMutationDomainLifetime>().CloseProfileMutationDomainAsync(); } catch { }
                try { if (services.GetService<IRuleOriginalSourceStoreLifetime>() is { } srcLife) await srcLife.CloseSourceStoreLifetimeAsync(); } catch { }
                try { if (services.GetService<IClaimedProviderCompletionLifetime>() is { } compLife) await compLife.CloseClaimedProviderCompletionsAsync(); } catch { }
                await services.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}.");
        await submission.Receipt.Settlement;
        return await tcs.Task;
    }

    private static void DeleteDirectorySafe(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
