// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using System.Runtime.ExceptionServices;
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

namespace Tapal.UiTests;

public sealed class Wave21BlockedSenderMoveAndComposerRecoveryEndTests
{
    [Fact]
    public async Task L1172_L1173_blocked_sender_cleanup_and_explicit_move_retain_counts_when_post_mutation_refresh_throws()
    {
        await using var fixture = await Wave21MailFixture.CreateAsync();
        var vm = fixture.ViewModel;
        var store = fixture.InnerStore;

        // 1. Explicit move retains move acknowledgment even when post-move ListMessagesAsync throws.
        await fixture.WaitForMessageAsync("msg-move");
        await fixture.OnActorAsync(() =>
        {
            vm.SelectedMessage = vm.Messages.Single(m => m.Id == "msg-move");
            vm.SelectedMoveTarget = vm.MoveTargets.Single(t => t.FolderId == "project");
        });
        fixture.ThrowNextListMessages = true;
        await await fixture.OnActorAsync(() => vm.MoveToSelectedFolderCommand.ExecuteAsync(null));

        var moved = await store.ReadMessageAsync("msg-move", CancellationToken.None);
        Assert.NotNull(moved);
        Assert.Equal("project", moved!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("1 local move(s) acknowledged", vm.BulkActionStatus, StringComparison.Ordinal);
            Assert.Contains("final mailbox refresh could not be confirmed", vm.BulkActionStatus, StringComparison.Ordinal);
        });

        // Explicitly refresh mail to clear Part 1's fail-closed originalMoveListNeedsPostEffectRefresh hold before Part 2.
        await await fixture.OnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null));
        await fixture.WaitForMessageAsync("msg-blocked");

        // 2. Blocked-sender cleanup retains moved count even when post-cleanup ListMessagesAsync throws.
        await fixture.OnActorAsync(() =>
        {
            vm.SenderPreferenceEmail = "blocked@example.com";
            vm.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
        });
        await await fixture.OnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
        await await fixture.OnActorAsync(() => vm.ApplyBlockedSendersCommand.ExecuteAsync(null));
        Assert.True(vm.IsBlockedSenderApplyConfirmationOpen);

        fixture.ThrowNextListMessages = true;
        await await fixture.OnActorAsync(() => vm.ConfirmApplyBlockedSendersCommand.ExecuteAsync(null));

        var blockedMoved = await store.ReadMessageAsync("msg-blocked", CancellationToken.None);
        Assert.NotNull(blockedMoved);
        Assert.Equal("junk", blockedMoved!.Summary.FolderId);
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Moved 1 loaded message(s)", vm.SenderPreferenceStatus, StringComparison.Ordinal);
            Assert.Contains("Refresh mail to confirm the updated view.", vm.SenderPreferenceStatus, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task L1932_to_L1942_composer_attachment_bytes_zeroed_on_remove_reset_and_disposal_with_sole_memory_emergency_eml()
    {
        await using var fixture = await Wave21MailFixture.CreateAsync();
        var vm = fixture.ViewModel;
        var platform = fixture.Services.GetRequiredService<IPlatformServices>();

        // 1. Live attachment removed via RemoveCommand is zeroed upon disposal / replacement.
        var file1 = Path.Combine(fixture.Root, "secret1.bin");
        var file2 = Path.Combine(fixture.Root, "secret2.bin");
        await File.WriteAllBytesAsync(file1, "SENSITIVE-PAYLOAD-ONE"u8.ToArray());
        await File.WriteAllBytesAsync(file2, "SENSITIVE-PAYLOAD-TWO"u8.ToArray());

        await fixture.OnActorAsync(() => vm.ComposeNewCommand.Execute(null));
        await await fixture.OnActorAsync(() => vm.AddComposerAttachmentFilesAsync([file1, file2]));
        byte[] removedBytes = null!;
        byte[] retainedBytes = null!;
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(2, vm.Composer.Attachments.Count);
            removedBytes = vm.Composer.Attachments[0].Content;
            retainedBytes = vm.Composer.Attachments[1].Content;
            vm.Composer.Attachments[0].RemoveCommand.Execute(null);
            Assert.Single(vm.Composer.Attachments);
        });
        Assert.All(removedBytes, b => Assert.Equal(0, b));
        Assert.Contains(retainedBytes, b => b != 0);

        // 2. Shared byte[] aliased across slot 0 and Composer.Attachments survives slot clear while Retained;
        // onceComposer.Attachments is replaced/reset on ComposeNewCommand or disposal, buffer is zeroed.
        var sharedBuffer = "SHARED-ATTACHMENT-ALIAS"u8.ToArray();
        var unretainedSlotBuffer = "UNRETAINED-SLOT-BUFFER"u8.ToArray();
        await fixture.OnActorAsync(() =>
        {
            var aliasAttachment = new ComposerAttachmentViewModel("alias.bin", "application/octet-stream", sharedBuffer);
            vm.Composer.Attachments.Add(aliasAttachment);
        });
        var trySetSlot = typeof(MainWindowViewModel).GetMethod(
            "TrySetComposerRecoveryAttachmentSlotOwned",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var snapShared = new ComposerRecoverySnapshot(
            1, DateTimeOffset.UtcNow, "w21@example.com", "to@example.com", "", "", "Sub", "Body",
            [new ComposerRecoveryAttachment("alias.bin", "application/octet-stream", sharedBuffer)],
            "rec-slot-0", 1);
        var snapUnretained = new ComposerRecoverySnapshot(
            1, DateTimeOffset.UtcNow, "w21@example.com", "to@example.com", "", "", "Sub", "Body",
            [new ComposerRecoveryAttachment("unret.bin", "application/octet-stream", unretainedSlotBuffer)],
            "rec-slot-other", 2);

        await fixture.OnActorAsync(() =>
        {
            Assert.True((bool)trySetSlot.Invoke(vm, [0, snapShared, new Func<bool>(() => true)])!);
            Assert.True((bool)trySetSlot.Invoke(vm, [1, snapUnretained, new Func<bool>(() => true)])!);
            // Replace slot 0 with null: sharedBuffer is STILL in Composer.Attachments so MUST stay non-zero.
            Assert.True((bool)trySetSlot.Invoke(vm, [0, null, new Func<bool>(() => true)])!);
            Assert.Contains(sharedBuffer, b => b != 0);
            // Replace slot 1 with null: unretainedSlotBuffer has no other live alias -> zeroed immediately.
            Assert.True((bool)trySetSlot.Invoke(vm, [1, null, new Func<bool>(() => true)])!);
        });
        Assert.All(unretainedSlotBuffer, b => Assert.Equal(0, b));

        // 3. Block composer-recovery.json with a directory and trigger sole-memory uncertain submission.
        var recoveryFile = Path.Combine(platform.Paths.ConfigDirectory, "composer-recovery.json");
        if (File.Exists(recoveryFile)) File.Delete(recoveryFile);
        Directory.CreateDirectory(recoveryFile);

        var serializedSend = ProviderNeutralMailOperationPayloads.Serialize(
            MessageOperationKind.Send,
            new SendMailRequest(
                "w21@example.com",
                ["dest@example.com"],
                [],
                [],
                "Urgent Sole Memory",
                "Must not be lost",
                null,
                [new RemoteAttachment("alias.bin", "application/octet-stream", (byte[])sharedBuffer.Clone())],
                "op-w21-uncertain"));
        var op = new QueuedMailOperation(
            "op-w21-uncertain",
            MessageOperationKind.Send,
            "acct-mail",
            null,
            DateTimeOffset.UtcNow,
            serializedSend,
            0);
        var fallbackSnap = new ComposerRecoverySnapshot(
            1, DateTimeOffset.UtcNow, "w21@example.com", "dest@example.com", "", "",
            "Urgent Sole Memory", "Must not be lost",
            [new ComposerRecoveryAttachment("alias.bin", "application/octet-stream", sharedBuffer)],
            "rec-sole-memory", 5, PreparedSend: op);

        var uncertainProperty = typeof(MainWindowViewModel).GetProperty(
            "uncertainComposerSubmission",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await fixture.OnActorAsync(() =>
        {
            uncertainProperty.SetValue(vm, fallbackSnap);
            Assert.True(vm.HasSoleMemoryUncertainComposerSubmission);
            Assert.True(vm.TryCheckSoleMemoryUncertainCloseGuard(out var warning));
            Assert.Contains("Keep Tapal open", warning, StringComparison.Ordinal);
        });

        // 4. Disposal writes owner-only emergency .eml BEFORE zeroing remaining buffers (including Composer.Attachments & retainedBytes).
        await fixture.DisposeExplicitlyAsync();

        var emergencyPath = vm.LastEmergencyUncertainCopyPath;
        Assert.False(string.IsNullOrWhiteSpace(emergencyPath));
        Assert.True(File.Exists(emergencyPath));
        Assert.Contains("Urgent Sole Memory", await File.ReadAllTextAsync(emergencyPath!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(emergencyPath!));
        }

        Assert.All(retainedBytes, b => Assert.Equal(0, b));
        Assert.All(sharedBuffer, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task L2817_right_rail_reorder_updates_tabindex_order_and_command_palette_exposes_rail_commands()
    {
        await using var fixture = await Wave21MailFixture.CreateAsync();
        var vm = fixture.ViewModel;

        Assert.True(await await fixture.OnActorAsync(() => vm.MoveRightRailModuleAsync("contacts", -1)));
        await fixture.OnActorAsync(() =>
        {
            var visible = vm.RightRailDisplayItems.Where(i => i.IsVisible).ToArray();
            Assert.True(visible.Length >= 3);
            for (var i = 1; i < visible.Length; i++)
            {
                Assert.True(visible[i].TabIndex > visible[i - 1].TabIndex);
            }
        });

        // Command palette exposes toggle-right-rail & reset-right-rail; headless actor executes reset-right-rail safely
        // while toggle-right-rail live shell-layout persistence is proved in Wave21UiInteractionTests on live Dispatcher.UIThread.
        await fixture.OnActorAsync(() =>
        {
            vm.OpenCommandPaletteCommand.Execute(null);
            vm.CommandPaletteQuery = "Context Rail";
            Assert.Contains(vm.CommandPaletteItems, item => item.ActionKey == "toggle-right-rail");
            Assert.Contains(vm.CommandPaletteItems, item => item.ActionKey == "reset-right-rail");

            vm.CommandPaletteQuery = "Reset Context Rail";
            vm.SelectedCommandPaletteItem = vm.CommandPaletteItems.Single(item => item.ActionKey == "reset-right-rail");
            vm.RunSelectedCommandPaletteActionCommand.Execute(null);
            Assert.False(vm.IsRightRailCollapsed);
        });
    }

    public interface IMailQueryAndWindowService : IMailQueryService, IMailQueryWindowService
    {
    }

    private class StoreRefreshFailureProxy : DispatchProxy
    {
        public object Target { get; set; } = null!;
        public Wave21MailFixture? Owner { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Owner is { ThrowNextListMessages: true } &&
                (targetMethod?.Name == nameof(IMailQueryService.ListMessagesAsync) ||
                 targetMethod?.Name == nameof(IMailQueryService.ListUnifiedInboxAsync) ||
                 targetMethod?.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync)))
            {
                Owner.ThrowNextListMessages = false;
                if (targetMethod.ReturnType == typeof(Task<PageResult<MailMessageSummary>>))
                {
                    return Task.FromException<PageResult<MailMessageSummary>>(
                        new IOException("Simulated post-mutation refresh failure."));
                }
                if (targetMethod.ReturnType == typeof(Task<MailQueryWindowResult>))
                {
                    return Task.FromException<MailQueryWindowResult>(
                        new IOException("Simulated post-mutation refresh failure."));
                }
                throw new IOException("Simulated post-mutation refresh failure.");
            }
            try
            {
                return targetMethod!.Invoke(Target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                return null;
            }
        }
    }

    private sealed class Wave21MailFixture : IAsyncDisposable
    {
        private bool disposed;
        public string Root { get; }
        public ServiceProvider Services { get; }
        public StatusPresentationHeadlessActor Actor { get; }
        public ILocalMailStore InnerStore { get; }
        public MainWindowViewModel ViewModel { get; }
        public bool ThrowNextListMessages { get; set; }

        private Wave21MailFixture(
            string root,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            ILocalMailStore innerStore,
            MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            Actor = actor;
            InnerStore = innerStore;
            ViewModel = vm;
        }

        public static async Task<Wave21MailFixture> CreateAsync()
        {
            var root = Path.Combine("/private/tmp", $"tapal-w21-mail-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () =>
                AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: false,
                    headlessPresentationActor: actor.Binding,
                    mcpPresentationHost: actor));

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

            const string accountId = "acct-mail";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var draft = new StoredImapSmtpAccount(
                accountId, "Mail User", "w21@example.com",
                "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 587, MailTransportSecurity.StartTls,
                MailAuthenticationKind.AppPassword, "w21@example.com", "secret-w21",
                250, true)
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None))
            {
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await innerStore.UpsertAccountAsync(
                    new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                    { AccountIncarnationId = prov.Account.AccountIncarnationId },
                    CancellationToken.None);
            }
            await innerStore.UpsertFoldersAsync([
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 0),
                new("archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new("project", accountId, "Project", WellKnownFolder.Custom, "Project", 0, 0),
                new("junk", accountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                new("trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
            ], CancellationToken.None);
            await innerStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary("msg-move", accountId, "inbox", "friend@example.com", ["w21@example.com"], [],
                        "Move target", "Body", DateTimeOffset.UtcNow, true, false, false, null, "m-move"),
                    "Body", null, [], [], false),
                "raw/msg-move.eml",
                CancellationToken.None);
            await innerStore.SaveRawMimeAsync(
                "msg-move",
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                    "From: friend@example.com\r\nTo: w21@example.com\r\nSubject: Move target\r\n\r\nBody")),
                CancellationToken.None);
            await innerStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary("msg-blocked", accountId, "inbox", "blocked@example.com", ["w21@example.com"], [],
                        "Blocked mail", "Blocked body", DateTimeOffset.UtcNow.AddMinutes(-1), true, false, false, null, "m-blk"),
                    "Blocked body", null, [], [], false),
                "raw/msg-blocked.eml",
                CancellationToken.None);
            await innerStore.SaveRawMimeAsync(
                "msg-blocked",
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                    "From: blocked@example.com\r\nTo: w21@example.com\r\nSubject: Blocked mail\r\n\r\nBlocked body")),
                CancellationToken.None);

            var queryProxy = DispatchProxy.Create<IMailQueryAndWindowService, StoreRefreshFailureProxy>();
            ((StoreRefreshFailureProxy)(object)queryProxy).Target = innerStore;

            var vm = await ExecuteOnActorAsync(actor, () => new MainWindowViewModel(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                innerStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                queryProxy,
                services.GetRequiredService<IMailCommandService>(),
                innerStore,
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
                config,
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
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var fixture = new Wave21MailFixture(root, services, actor, innerStore, vm);
            ((StoreRefreshFailureProxy)(object)queryProxy).Owner = fixture;

            await await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                await await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            return fixture;
        }

        public async Task WaitForMessageAsync(string id)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(() => ViewModel.Messages.Any(m => m.Id == id))) return;
                await Task.Delay(20);
            }
            var diag = await OnActorAsync(() =>
                $"messages={ViewModel.Messages.Count}, folders={ViewModel.Folders.Count}, accounts={ViewModel.Accounts.Count}, selectedAcct='{ViewModel.SelectedAccount?.Id}', selectedFolder='{ViewModel.SelectedFolder?.Id}', loading={ViewModel.MailLoading.IsLoading}, error='{ViewModel.MailLoading.Detail}', onboarding={ViewModel.IsFirstRunOnboardingActive}, status='{ViewModel.StatusText}'");
            Assert.True(await OnActorAsync(() => ViewModel.Messages.Any(m => m.Id == id)),
                $"Timed out waiting for message '{id}'. Diagnostics: {diag}");
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(Actor, action);
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(Actor, () => { action(); return true; });

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
            await sub.Receipt!.Settlement;
            return await tcs.Task;
        }

        public async Task DisposeExplicitlyAsync()
        {
            if (disposed) return;
            disposed = true;
            await ExecuteOnActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask()).Unwrap();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await DisposeExplicitlyAsync();
            }
            finally
            {
                await Services.DisposeAsync();
                await Actor.CloseAdmission();
                try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
            }
        }
    }
}
