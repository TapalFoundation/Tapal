// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.ComponentModel;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Attachments;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Core.Subscriptions;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave63Sequential", DisableParallelization = true)]
public sealed class TapalWave63CollectionDefinition;

[Collection("TapalWave63Sequential")]
public sealed class Wave63EndToEndViewModelAndExportUiTests
{
    static Wave63EndToEndViewModelAndExportUiTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task Composer_outbound_attachment_custody_pool_isolates_concurrent_mutation_bounds_aggregate_bytes_and_releases_on_dispose()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w63-pool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(
                    root,
                    platformServices: new LocalDevelopmentPlatformServices(root, false, false),
                    liveUiPresentationActor: true));
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            await MarkOnboardingCompleteAsync(services);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var callerBuffer = new byte[] { 10, 20, 30, 40 };
                Assert.True(vm.TryCaptureComposerOutboundAttachmentLease(
                    callerBuffer, "application/pdf", "invoice.pdf", out var lease, out var err));
                Assert.Null(err);
                Assert.NotNull(lease);
                Assert.Equal(4, vm.ComposerOutboundAttachmentReservedBytes);

                callerBuffer[0] = 0xFF;
                Assert.Equal((byte)10, lease!.ImmutablePayload[0]);

                var oversizedSingle = new byte[OutboundAttachmentCustodyPool.DefaultMaxSinglePayloadBytes + 1];
                Assert.False(vm.TryCaptureComposerOutboundAttachmentLease(
                    oversizedSingle, "application/octet-stream", "too-big.bin", out _, out var singleErr));
                Assert.Contains("exceeds", singleErr!, StringComparison.OrdinalIgnoreCase);
                return true;
            });

            await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            Assert.Equal(0, vm.ComposerOutboundAttachmentReservedBytes);
            vm = null;
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Files_consented_attachment_content_search_enforces_consent_strips_html_and_rejects_opaque_crypto_and_oversize()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w63-attsearch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(
                    root,
                    platformServices: new LocalDevelopmentPlatformServices(root, false, false),
                    liveUiPresentationActor: true));
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            await MarkOnboardingCompleteAsync(services);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());

            var candidates = new[]
            {
                new LocalAttachmentSearchCandidate("att-1", "notice.html", "text/html", false,
                    Encoding.UTF8.GetBytes("<html><script>alert('quarterly')</script><body>Approved Q4 budget</body></html>")),
                new LocalAttachmentSearchCandidate("att-2", "smime.p7m", "application/pkcs7-mime", true,
                    Encoding.UTF8.GetBytes("quarterly ciphertext")),
                new LocalAttachmentSearchCandidate("att-3", "huge.txt", "text/plain", false,
                    new byte[LocalAttachmentContentSearchGuard.MaximumInspectableBytes + 1])
            };

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.False(vm.IsAttachmentContentSearchConsented);
                var unconsented = vm.EvaluateConsentedLocalAttachmentSearch("budget", candidates);
                Assert.Equal(LocalAttachmentSearchDisposition.ConsentRequired, unconsented.OverallDisposition);
                Assert.Contains("consent", vm.AttachmentContentSearchDisclosure, StringComparison.OrdinalIgnoreCase);

                vm.IsAttachmentContentSearchConsented = true;
                var scriptHit = vm.EvaluateConsentedLocalAttachmentSearch("alert('quarterly')", candidates);
                Assert.Equal(0, scriptHit.MatchedCount);

                var validHit = vm.EvaluateConsentedLocalAttachmentSearch("budget", candidates);
                Assert.Equal(1, validHit.MatchedCount);
                Assert.Equal(LocalAttachmentSearchDisposition.RefusedEncryptedOrOpaque, validHit.Entries[1].Disposition);
                Assert.Equal(LocalAttachmentSearchDisposition.OversizedUnsupported, validHit.Entries[2].Disposition);

                vm.RevokeAttachmentContentSearchConsent();
                Assert.False(vm.IsAttachmentContentSearchConsented);
                Assert.Equal(
                    LocalAttachmentSearchDisposition.ConsentRequired,
                    vm.EvaluateConsentedLocalAttachmentSearch("budget", candidates).OverallDisposition);
                return true;
            });
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Contact_account_history_merged_survivor_and_subscription_combined_preview_flow_through_live_viewmodel_and_sqlite()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w63-contact-sub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(
                    root,
                    platformServices: new LocalDevelopmentPlatformServices(root, false, false),
                    liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            var configStore = services.GetRequiredService<AccountConfigurationStore>();
            await store.InitializeAsync(CancellationToken.None);
            await MarkOnboardingCompleteAsync(services);

            var acct1 = await SeedImapAccountAsync(configStore, store, "acct-w63-vm1", "work@example.test");
            var acct2 = await SeedImapAccountAsync(configStore, store, "acct-w63-vm2", "personal@example.test");
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fld-vm1-in", acct1.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 1),
                    new MailFolder("fld-vm2-in", acct2.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
                ],
                CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-vm-1", acct1.AccountId, "fld-vm1-in", "alice@vendor.test", ["work@example.test"], [],
                        "Primary Alice Mail", "Hi", DateTimeOffset.UtcNow.AddMinutes(-20), true, false, false, "thread-vm-1"),
                    "Hi", null, [], [], false),
                null, CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-vm-2", acct1.AccountId, "fld-vm1-in", "alice+billing@vendor.test", ["work@example.test"], [],
                        "Merged Alias Mail", "Bill", DateTimeOffset.UtcNow.AddMinutes(-10), true, false, false, "thread-vm-2"),
                    "Bill", null, [], [], false),
                null, CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-vm-other", acct2.AccountId, "fld-vm2-in", "alice@vendor.test", ["personal@example.test"], [],
                        "Other Account Leakage Check", "No", DateTimeOffset.UtcNow.AddMinutes(-5), true, false, false, "thread-vm-other"),
                    "No", null, [], [], false),
                null, CancellationToken.None);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());

            var survivor = new ContactCardIdentityScope(
                "card-surv", acct1.AccountId, acct1.AccountIncarnationId!, "Alice", ["alice@vendor.test"], true, false, false);
            var mergedAlias = new ContactCardIdentityScope(
                "card-alias", acct1.AccountId, acct1.AccountIncarnationId!, "Alice Billing", ["alice+billing@vendor.test"], false, true, false);

            var history = await vm.LoadAccountScopedContactHistoryAsync(survivor, [mergedAlias], CancellationToken.None);
            Assert.Equal(2, history.MatchedMessageCount);
            Assert.All(history.Items, item => Assert.Equal(acct1.AccountId, item.AccountId));
            Assert.DoesNotContain(history.Items, item => item.MessageId == "msg-vm-other");

            var cohort = new[]
            {
                new SubscriptionCohortMessageRef("m1", acct1.AccountId, acct1.AccountIncarnationId!, "fld-vm1-in", "INBOX", false, false, false, 1),
                new SubscriptionCohortMessageRef("m2", acct1.AccountId, acct1.AccountIncarnationId!, "fld-vm1-in", "INBOX", true, false, false, 2)
            };
            var preview = vm.BuildSelectedSubscriptionCombinedPreview(
                "cohort-vm",
                SubscriptionFutureActionKind.Unsubscribe,
                SubscriptionCurrentMailActionKind.Archive,
                MailUnsubscribeLadderLevel.L4_Rfc8058OneClickPostConsent,
                cohort);
            Assert.Equal(1, preview.EligibleCount);
            Assert.Equal(1, preview.ProtectedCount);

            Assert.True(vm.RequiresSelectedSubscriptionPreviewRefresh(
                preview,
                [cohort[0] with { IsAlreadyRead = true }, cohort[1]]));

            var plan = vm.PlanSelectedSubscriptionLargeCohort("cohort-vm", cohort, SubscriptionCurrentMailActionKind.Archive);
            Assert.True(plan.Admitted);
            Assert.Equal(1, plan.ChunkCount);

            var predVerdict = await vm.EvaluateSelectedSubscriptionPredecessorAsync(
                "cohort-vm", "batch-1", 0, "op-move", "op-read-absent", CancellationToken.None);
            Assert.False(predVerdict.Admitted);
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Encrypted_mail_disposition_and_app_wide_axaml_placeholder_text_have_zero_watermark_regressions()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w63-enc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            var uiDir = Path.Combine(RepositoryRoot(), "src", "Tapal.UI");
            var axamlFiles = Directory.GetFiles(uiDir, "*.axaml", SearchOption.AllDirectories);
            Assert.NotEmpty(axamlFiles);
            foreach (var axamlFile in axamlFiles)
            {
                var content = await File.ReadAllTextAsync(axamlFile);
                Assert.DoesNotContain("Watermark=", content, StringComparison.Ordinal);
            }

            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(
                    root,
                    platformServices: new LocalDevelopmentPlatformServices(root, false, false),
                    liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            var configStore = services.GetRequiredService<AccountConfigurationStore>();
            await store.InitializeAsync(CancellationToken.None);
            await MarkOnboardingCompleteAsync(services);

            var acct = await SeedImapAccountAsync(configStore, store, "acct-w63-enc", "enc@example.test");
            await store.UpsertFoldersAsync(
                [new MailFolder("fld-enc-in", acct.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-enc-1", acct.AccountId, "fld-enc-in",
                        "sender@example.test", ["enc@example.test"], [],
                        "Encrypted S/MIME Mail", "Encrypted", DateTimeOffset.UtcNow,
                        IsRead: false, IsFlagged: false, HasAttachments: true,
                        ThreadId: "thread-enc-1",
                        ProviderMessageId: "provider-enc-1"),
                    "Encrypted", null,
                    [new MimePart("application/pkcs7-mime", "smime.p7m", 28, "parts/msg-enc-1.p7m")],
                    [], false),
                rawMimeStorageKey: null, CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-enc-1",
                "smime.p7m",
                "application/pkcs7-mime",
                new MemoryStream(Encoding.ASCII.GetBytes("MIAGCSqGSIb3DQEHAqCAMIACAQA=")),
                CancellationToken.None);

            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
            });

            await WaitUntilAsync(vm!, () => vm!.IsInboxMailLayoutVisible && vm.Messages.Any(m => m.Id == "msg-enc-1"));
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm!.SelectedMessage = vm.Messages.Single(m => m.Id == "msg-enc-1");
                return true;
            });
            await WaitUntilAsync(vm!, () => vm!.SelectedMessageDetail.MessageId == "msg-enc-1" && vm.SelectedMessageDetail.HasAttachments);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var disposition = vm.SelectedMessageEncryptedDisposition;
                Assert.Equal(EncryptedMailProtectionKind.SmimeMimeOrAttachment, disposition.ProtectionKind);
                Assert.True(disposition.PreservedAsOpaquePayload);
                Assert.False(disposition.AllowAiSummary);
                Assert.False(disposition.AllowSearchIndexing);
                Assert.False(disposition.AllowDiagnosticExport);
                Assert.False(disposition.AllowMcpBodyRead);
                Assert.True(vm.IsSelectedMessageUnsupportedEncrypted);
                return true;
            });
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Delete_confirmation_throwing_observers_and_selected_message_eml_export_no_overwrite_0600_hold_end_to_end()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w63-del-eml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(
                    root,
                    platformServices: new LocalDevelopmentPlatformServices(root, false, false),
                    liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            var configStore = services.GetRequiredService<AccountConfigurationStore>();
            var platform = services.GetRequiredService<IPlatformServices>();
            await store.InitializeAsync(CancellationToken.None);
            await MarkOnboardingCompleteAsync(services);

            var acct = await SeedImapAccountAsync(configStore, store, "acct-w63-eml", "eml@example.test");
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fld-eml-in", acct.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fld-eml-trash", acct.AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
                ],
                CancellationToken.None);

            var rawMimeText = "From: sender@example.test\r\nTo: eml@example.test\r\nSubject: Original EML Bytes\r\n\r\nExact payload.\r\n";
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-eml-1", acct.AccountId, "fld-eml-in",
                        "sender@example.test", ["eml@example.test"], [],
                        "Original EML Bytes", "Exact payload.", DateTimeOffset.UtcNow.AddMinutes(-3),
                        IsRead: true, IsFlagged: false, HasAttachments: false,
                        ThreadId: "thread-eml-1",
                        ProviderMessageId: "provider-eml-1"),
                    "Exact payload.", null,
                    [new MimePart("text/plain", null, 14, "parts/msg-eml-1.txt")],
                    [], false),
                rawMimeStorageKey: "raw/msg-eml-1.eml",
                CancellationToken.None);
            await store.SaveRawMimeAsync(
                "msg-eml-1",
                new MemoryStream(Encoding.UTF8.GetBytes(rawMimeText)),
                CancellationToken.None);

            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
            });

            await WaitUntilAsync(vm!, () => vm!.IsInboxMailLayoutVisible && vm.Messages.Any(m => m.Id == "msg-eml-1"));
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm!.SelectedMessage = vm.Messages.Single(m => m.Id == "msg-eml-1");
                return true;
            });
            await WaitUntilAsync(vm!, () => vm!.SelectedMessageDetail.MessageId == "msg-eml-1" && vm.SelectedMessageDetail.HasUsableProjection);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var observerInvocationCount = 0;
                PropertyChangedEventHandler throwingObserver = (_, args) =>
                {
                    if (args.PropertyName is nameof(MainWindowViewModel.IsDestructiveConfirmationOpen)
                        or nameof(MainWindowViewModel.DestructiveConfirmationText))
                    {
                        observerInvocationCount++;
                        throw new InvalidOperationException("Simulated persistent observer fault");
                    }
                };
                vm!.PropertyChanged += throwingObserver;
                try
                {
                    vm.DeleteCommand.Execute(null);
                }
                catch (InvalidOperationException)
                {
                    // RequestDestructiveConfirmation catches & fails closed without rethrowing; either way verify closed.
                }
                finally
                {
                    vm.PropertyChanged -= throwingObserver;
                }

                Assert.True(observerInvocationCount > 0);
                Assert.False(vm.IsDestructiveConfirmationOpen);
                Assert.False(vm.DestructiveConfirmation.IsOpen);
                Assert.False(vm.ConfirmDestructiveActionCommand.CanExecute(null));

                // Subsequent delete request after observer stops throwing recovers cleanly.
                vm.DeleteCommand.Execute(null);
                Assert.True(vm.IsDestructiveConfirmationOpen);
                Assert.True(vm.DestructiveConfirmation.IsOpen);
                vm.CancelDestructiveActionCommand.Execute(null);
                Assert.False(vm.IsDestructiveConfirmationOpen);
                return true;
            });

            await TestLiveUiDispatcher.InvokeAsync(() => vm.ExportSelectedMessageEmlCommand.ExecuteAsync(null));
            var exportsDir = Path.Combine(platform.Paths.DataDirectory, "exports", "messages");
            var firstFiles = Directory.GetFiles(exportsDir, "*.eml");
            var firstEml = Assert.Single(firstFiles);
            Assert.Equal(rawMimeText, await File.ReadAllTextAsync(firstEml));

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(firstEml);
                var groupAndOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite));
                Assert.Equal(UnixFileMode.None, mode & groupAndOther);
            }

            await TestLiveUiDispatcher.InvokeAsync(() => vm.ExportSelectedMessageEmlCommand.ExecuteAsync(null));
            var secondFiles = Directory.GetFiles(exportsDir, "*.eml");
            Assert.Equal(2, secondFiles.Length);
            Assert.All(secondFiles, f => Assert.Equal(rawMimeText, File.ReadAllText(f)));
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    private static async Task MarkOnboardingCompleteAsync(ServiceProvider services)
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

    private static async Task<StoredImapSmtpAccount> SeedImapAccountAsync(
        AccountConfigurationStore configuration,
        ILocalMailStore store,
        string accountId,
        string emailAddress)
    {
        await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
        var draft = new StoredImapSmtpAccount(
            accountId, accountId, emailAddress, "custom-imap-smtp",
            "imap.example.test", 993, MailTransportSecurity.SslTls,
            "smtp.example.test", 587, MailTransportSecurity.StartTls,
            MailAuthenticationKind.AppPassword, emailAddress, $"sec-{accountId}", 250, true,
            Identities:
            [
                new MailIdentity($"{accountId}:primary", accountId, emailAddress, accountId, "<p>Signature</p>")
            ])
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
        return issued;
    }

    private static async Task WaitUntilAsync(MainWindowViewModel vm, Func<bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(predicate))
                return;
            await Task.Delay(25);
        }

        var diagnostics = await TestLiveUiDispatcher.InvokeAsync(() =>
            $"InboxLayout={vm.IsInboxMailLayoutVisible}, HasRealAccounts={vm.HasRealAccounts}, Accounts={vm.Accounts.Count}, Messages={vm.Messages.Count}, MailLoading={vm.MailLoading.State}:{vm.MailLoading.Detail}, Status={vm.StatusText}");
        Assert.True(await TestLiveUiDispatcher.InvokeAsync(predicate), $"Timed out waiting for Wave 63 UI condition ({diagnostics}).");
    }

    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.Desktop.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
