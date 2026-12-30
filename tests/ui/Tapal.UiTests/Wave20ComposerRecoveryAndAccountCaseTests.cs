// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Specialized;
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
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave20ComposerRecoveryAndAccountCaseTests
{
    [Fact]
    public async Task L1931_composer_attachment_collection_zeros_displaced_bytes_while_preserving_captured_and_aliased_buffers()
    {
        var draft = new ComposeDraftViewModel();

        // 1. Displaced item on Remove zeros the unreferenced byte array, while captured DraftRequestCapture retains its private copy.
        var removedBytes = Encoding.UTF8.GetBytes("secret-removed-attachment-bytes");
        var keptBytes = Encoding.UTF8.GetBytes("secret-kept-attachment-bytes");
        var sharedBytes = Encoding.UTF8.GetBytes("shared-aliased-attachment-bytes");

        var itemToRemove = new ComposerAttachmentViewModel("remove.txt", "text/plain", removedBytes);
        var itemToKeep = new ComposerAttachmentViewModel("keep.txt", "text/plain", keptBytes);
        var alias1 = new ComposerAttachmentViewModel("alias1.txt", "text/plain", sharedBytes);
        var alias2 = new ComposerAttachmentViewModel("alias2.txt", "text/plain", sharedBytes);

        draft.Attachments.Add(itemToRemove);
        draft.Attachments.Add(itemToKeep);
        draft.Attachments.Add(alias1);
        draft.Attachments.Add(alias2);
        draft.From = "user@example.com";
        draft.To = "dest@example.com";
        draft.Subject = "Byte retirement test";
        draft.Body = "Body";

        using var captured = ComposerDraftSaveCapture.Capture(draft, CancellationToken.None);

        Assert.True(draft.Attachments.Remove(itemToRemove));
        Assert.All(removedBytes, b => Assert.Equal((byte)0, b));
        // Captured draft request keeps its independent private buffer intact after editor removal!
        Assert.Contains(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("secret-removed-attachment-bytes")),
            captured.SerializeSend(CancellationToken.None),
            StringComparison.Ordinal);

        // 2. Removing one alias while second alias still sits in collection must NOT zero sharedBytes!
        Assert.True(draft.Attachments.Remove(alias1));
        Assert.Equal("shared-aliased-attachment-bytes", Encoding.UTF8.GetString(sharedBytes));

        // 3. Replacing item via SetItem zeros displaced unique buffer without touching replacement.
        var replacementBytes = Encoding.UTF8.GetBytes("fresh-replacement-bytes");
        var keptIndex = draft.Attachments.IndexOf(itemToKeep);
        draft.Attachments[keptIndex] = new ComposerAttachmentViewModel("replacement.txt", "text/plain", replacementBytes);
        Assert.All(keptBytes, b => Assert.Equal((byte)0, b));
        Assert.Equal("fresh-replacement-bytes", Encoding.UTF8.GetString(replacementBytes));

        // 4. Clearing collection zeros ALL displaced buffers once their last composer owner leaves.
        draft.Attachments.Clear();
        Assert.All(sharedBytes, b => Assert.Equal((byte)0, b));
        Assert.All(replacementBytes, b => Assert.Equal((byte)0, b));

        // Captured request STILL retains intact snapshot even after Clear().
        Assert.Contains(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("shared-aliased-attachment-bytes")),
            captured.SerializeSend(CancellationToken.None),
            StringComparison.Ordinal);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task L1927_L1928_L1929_recovery_preserves_sender_and_body_and_binds_followons_and_suggestions()
    {
        var readContactsEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseContacts = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayNextContactList = false;

        // L1927: Save snapshot with uppercase variant matching identity + trailing signature-like footer in recovered body
        // before InitializeAsync so VM initializes cleanly with pending recovery state.
        var bodyWithSignature = "Recovered original body.\n\n-- \nAlice Custom Footer";
        var savedSnapshot = new ComposerRecoverySnapshot(
            ComposerPreservedInputContract.CanonicalSnapshotSchemaVersion,
            DateTimeOffset.UtcNow,
            From: "ALICE@EXAMPLE.COM",
            To: "bob@example.com",
            Cc: "",
            Bcc: "",
            Subject: "Recovered Subject",
            Body: bodyWithSignature,
            Attachments: [],
            RecoveryId: null);

        await using var fixture = await ComposerRecoveryFixture.CreateAsync(
            onListContacts: async (inner, query, page, ct) =>
            {
                if (delayNextContactList)
                {
                    delayNextContactList = false;
                    readContactsEntered.TrySetResult(true);
                    await releaseContacts.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                return await inner.ListContactsAsync(query, page, ct);
            },
            initialRecovery: savedSnapshot);

        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnActorAsync(() => vm.HasComposerRecovery);

        // Seed delay on suggestion lookup so L1929 unrelated Subject edit & stale To test can run mid-flight!
        delayNextContactList = true;
        await fixture.ExecuteOnActorAsync(() => vm.RestoreComposerRecoveryCommand.ExecuteAsync(null));

        await readContactsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsComposerOpen);
            // Recovered From (exact recovered spelling preserved) & full body including footer preserved!
            Assert.Equal("ALICE@EXAMPLE.COM", vm.Composer.From);
            Assert.Equal(bodyWithSignature, vm.Composer.Body);
            Assert.NotNull(vm.SelectedComposerIdentity);
            // L1929: Unrelated Subject edit must NOT abandon the pending recipient-suggestion lookup!
            vm.Composer.Subject = "Updated Subject Unrelated Edit";
        });
        releaseContacts.TrySetResult(true);

        await fixture.WaitUntilOnActorAsync(() => vm.RecipientSuggestions.Any(c => c.PrimaryEmail == "bob@example.com"));

        // L1928 / L1929: When To changes mid-flight (or newer draft takes over), stale lookup stops cleanly.
        var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.SetContactDelayHookAsync(secondEntered, releaseSecond);

        await fixture.OnActorAsync(() => vm.Composer.To = "carol");
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While lookup for "carol" is awaiting, start a brand new draft (advances epoch/ID/changes To).
        await fixture.OnActorAsync(() =>
        {
            vm.CloseComposerCommand.Execute(null);
            vm.ComposeNewCommand.Execute(null);
            vm.Composer.To = "dave@example.com";
        });
        releaseSecond.TrySetResult(true);
        await Task.Delay(50);

        await fixture.OnActorAsync(() =>
        {
            Assert.Equal("dave@example.com", vm.Composer.To);
            // Stale "carol" contact suggestion must NEVER overwrite the newer draft's suggestions!
            Assert.DoesNotContain(vm.RecipientSuggestions, s => s.PrimaryEmail == "carol@example.com");
        });
    }

    [Fact]
    public async Task L2014_account_id_casing_variants_remain_isolated_across_badges_reminders_and_contact_merge_removal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w20-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            // Seed two distinct accounts whose AccountIds differ ONLY in ASCII case ("acct-Case" vs "acct-case").
            await store.UpsertAccountAsync(
                new MailAccount("acct-Case", "Upper Case Account", "upper@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-case", "Lower Case Account", "lower@example.com", MailProviderKind.ImapSmtp, false),
                CancellationToken.None);

            var config = new AccountConfigurationStore(platform);
            var reminders = new MailReminderService(platform);
            var now = DateTimeOffset.UtcNow;

            await reminders.SaveAsync(
                "msg-upper",
                "acct-Case",
                "Upper Reminder",
                "sender@example.com",
                MailReminderKind.FollowUp,
                now.AddMinutes(-10),
                "Enabled account reminder",
                CancellationToken.None);
            await reminders.SaveAsync(
                "msg-lower",
                "acct-case",
                "Lower Reminder",
                "sender@example.com",
                MailReminderKind.FollowUp,
                now.AddMinutes(-10),
                "Disabled account reminder",
                CancellationToken.None);

            var badges = new NotificationBadgeService(store, store, reminders, config, platform);
            var snapshot = await badges.RefreshAsync("NeedsAttention", CancellationToken.None);
            // ONLY "acct-Case" is enabled; exact ordinal check must count 1, NOT 2!
            Assert.Equal(1, snapshot.NeedsResponse);

            // ContactMergeResolutionStore distinguishes exact casing ("acct-Case" vs "acct-case") in provenance keys and persists separately while pruning fails closed.
            var merges = new ContactMergeResolutionStore(platform);
            var cUpper = new Contact("c-upper", "Upper Person", ["shared@example.com"], SourceAccountId: "acct-Case");
            var cLower = new Contact("c-lower", "Lower Person", ["shared@example.com"], SourceAccountId: "acct-case");
            var cOther = new Contact("c-other", "Other Person", ["shared@example.com"], SourceAccountId: "acct-other");
            var keyUpper = ContactMergeDecisionProvenance.CreateResolutionKey([cUpper, cOther]);
            var keyLower = ContactMergeDecisionProvenance.CreateResolutionKey([cLower, cOther]);
            Assert.NotEqual(keyUpper, keyLower);

            await merges.KeepSeparateAsync(keyUpper, [cUpper, cOther], "Upper account decision", CancellationToken.None);
            await merges.KeepSeparateAsync(keyLower, [cLower, cOther], "Lower account decision", CancellationToken.None);

            await Assert.ThrowsAsync<NotSupportedException>(() =>
                merges.RemoveSourceAccountAsync("acct-Case", CancellationToken.None));
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                merges.RemoveSourceAccountForOperationAsync("acct-Case", Guid.NewGuid(), Guid.NewGuid().ToString("N"), CancellationToken.None));

            var surviving = await merges.ListAsync(CancellationToken.None);
            Assert.Equal(2, surviving.Count);
            Assert.Contains(surviving, r => r.ResolutionKey == keyUpper);
            Assert.Contains(surviving, r => r.ResolutionKey == keyLower);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ComposerRecoveryFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly MailStoreListContactProxy mailProxy;

        private ComposerRecoveryFixture(
            string rootDirectory,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            MainWindowViewModel viewModel,
            MailStoreListContactProxy mailProxy)
        {
            this.rootDirectory = rootDirectory;
            Services = services;
            Actor = actor;
            ViewModel = viewModel;
            this.mailProxy = mailProxy;
        }

        public ServiceProvider Services { get; }
        public StatusPresentationHeadlessActor Actor { get; }
        public MainWindowViewModel ViewModel { get; }

        public Task SetContactDelayHookAsync(
            TaskCompletionSource<bool> entered,
            TaskCompletionSource<bool> release)
        {
            mailProxy.SetOneShotDelay(entered, release);
            return Task.CompletedTask;
        }

        public static async Task<ComposerRecoveryFixture> CreateAsync(
            Func<ILocalMailStore, ContactQuery, PageRequest, CancellationToken, Task<PageResult<Contact>>> onListContacts,
            ComposerRecoverySnapshot? initialRecovery = null)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w20-s5-{Guid.NewGuid():N}");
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
            if (initialRecovery is not null)
            {
                await services.GetRequiredService<ComposerRecoveryService>().SaveAsync(
                    initialRecovery, CancellationToken.None);
            }

            var realStore = (SqliteLocalMailStore)services.GetRequiredService<ILocalMailStore>();
            await realStore.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync("acct-s5", CancellationToken.None);
            var req = new StoredImapSmtpAccount(
                AccountId: "acct-s5",
                DisplayName: "Alice",
                EmailAddress: "alice@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "alice@example.com",
                SecretName: "secret-s5",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var prov = await config.BeginImapProvisioningAsync(req, owner, CancellationToken.None);
            await config.SaveAsync(prov.Account, CancellationToken.None, owner);
            await realStore.UpsertAccountAsync(
                new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = prov.Account.AccountIncarnationId
                },
                CancellationToken.None);
            await realStore.UpsertContactsAsync(
                [
                    new Contact("c-bob", "Bob Example", ["bob@example.com"]),
                    new Contact("c-carol", "Carol Example", ["carol@example.com"])
                ],
                CancellationToken.None);

            var proxy = MailStoreListContactProxy.Wrap(realStore, onListContacts);
            var vm = await ExecuteOnActorAsync(actor, () => new MainWindowViewModel(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                proxy.Store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                proxy.Query,
                services.GetRequiredService<IMailCommandService>(),
                proxy.Store,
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
                notificationBadgeService: services.GetRequiredService<NotificationBadgeService>(),
                attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var t = await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            await t;
            return new ComposerRecoveryFixture(root, services, actor, vm, proxy);
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(Actor, action);
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(Actor, () => { action(); return true; });
        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            var t = await ExecuteOnActorAsync(Actor, action);
            await t;
        }

        public async Task WaitUntilOnActorAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Step 5 condition.");
        }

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

        public async ValueTask DisposeAsync()
        {
            try
            {
                var t = await ExecuteOnActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask());
                await t;
            }
            finally
            {
                await Services.DisposeAsync();
                await Actor.CloseAdmission();
                try { if (Directory.Exists(rootDirectory)) Directory.Delete(rootDirectory, recursive: true); } catch { }
            }
        }
    }

    private sealed class MailStoreListContactProxy
    {
        private readonly ILocalMailStore inner;
        private readonly Func<ILocalMailStore, ContactQuery, PageRequest, CancellationToken, Task<PageResult<Contact>>> callback;
        private (TaskCompletionSource<bool> Entered, TaskCompletionSource<bool> Release)? oneShot;

        private MailStoreListContactProxy(
            ILocalMailStore inner,
            Func<ILocalMailStore, ContactQuery, PageRequest, CancellationToken, Task<PageResult<Contact>>> callback)
        {
            this.inner = inner;
            this.callback = callback;
            Store = (ILocalMailStore)ProxyDispatch.Wrap(inner, this);
            Query = (IMailQueryService)ProxyDispatch.Wrap(inner, this);
        }

        public ILocalMailStore Store { get; }
        public IMailQueryService Query { get; }

        public void SetOneShotDelay(TaskCompletionSource<bool> entered, TaskCompletionSource<bool> release) =>
            oneShot = (entered, release);

        public static MailStoreListContactProxy Wrap(
            ILocalMailStore inner,
            Func<ILocalMailStore, ContactQuery, PageRequest, CancellationToken, Task<PageResult<Contact>>> callback) =>
            new(inner, callback);

        public async Task<PageResult<Contact>> HandleListContactsAsync(
            ContactQuery query, PageRequest page, CancellationToken ct)
        {
            if (oneShot is { } hook)
            {
                oneShot = null;
                hook.Entered.TrySetResult(true);
                await hook.Release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            return await callback(inner, query, page, ct);
        }

        private class ProxyDispatch : System.Reflection.DispatchProxy
        {
            private object? innerTarget;
            private MailStoreListContactProxy? owner;

            public static object Wrap(ILocalMailStore inner, MailStoreListContactProxy owner)
            {
                if (inner is IMailQueryService)
                {
                    var p = Create<ILocalMailStore, ProxyDispatch>();
                    var d = (ProxyDispatch)(object)p;
                    d.innerTarget = inner;
                    d.owner = owner;
                    return p;
                }
                throw new InvalidOperationException();
            }

            protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod?.Name == nameof(IPersonalInformationService.ListContactsAsync) && owner is not null)
                {
                    return owner.HandleListContactsAsync(
                        (ContactQuery)args![0]!,
                        (PageRequest)args[1]!,
                        (CancellationToken)args[2]!);
                }
                return targetMethod!.Invoke(innerTarget, args);
            }
        }
    }
}
