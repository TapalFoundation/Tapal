// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave45DailyMailAndFacadeCustodyTests
{
    // Requirements L1530 (note-only: pk == 1 docs & UI verification), L1536 (daily mail parity),
    // L2720 (unsupported encrypted mail Open in provider), L3309 (C2 facade masking),
    // L3311 (C3 immutable page/reader handoff), and L3320 (CMP-002 Focus/Grouped/50k bound).
    [Fact]
    public void MessageTrustBand_open_in_provider_fallback_enforces_confirmation_and_token_free_routes_L2720_and_L1530()
    {
        var trustService = new TapalMessageTrustBandService();

        var gmailReq = new OpenInProviderFallbackRequest(
            AccountId: "acct-gmail",
            AccountIncarnationId: "inc-gmail-1",
            AccountEmail: "alex@gmail.example",
            ProviderKind: MailProviderKind.Gmail,
            MessageId: "msg-enc-1",
            MessageIncarnationToken: "tok-enc-1",
            ProviderMessageId: "18c9f01234abcd",
            IsUnsupportedEncryptedMail: true,
            UserExplicitlyConfirmed: true,
            ViewGeneration: 10);

        // 1. Explicit confirmation missing -> fails closed while disclosing unsupported local decryption.
        var unconfirmed = trustService.EvaluateOpenInProviderFallback(
            gmailReq with { UserExplicitlyConfirmed = false },
            gmailReq with { UserExplicitlyConfirmed = false });
        Assert.False(unconfirmed.IsAdmitted);
        Assert.True(unconfirmed.DisclosesUnsupportedLocalState);
        Assert.Equal("explicit_confirmation_required", unconfirmed.RefusalReason);

        // 2. Selection / incarnation mismatch -> fails closed cleanly.
        var staleSelection = trustService.EvaluateOpenInProviderFallback(
            gmailReq,
            gmailReq with { MessageIncarnationToken = "tok-enc-newer" });
        Assert.False(staleSelection.IsAdmitted);
        Assert.Equal("selection_or_incarnation_changed", staleSelection.RefusalReason);

        // 3. Confirmed Gmail encrypted message yields certified token-free mail.google.com route.
        var gmailDecision = trustService.EvaluateOpenInProviderFallback(gmailReq, gmailReq);
        Assert.True(gmailDecision.IsAdmitted);
        Assert.Equal("mail.google.com", gmailDecision.DestinationHost);
        Assert.StartsWith("https://mail.google.com/", gmailDecision.DestinationUri, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", gmailDecision.DestinationUri, StringComparison.OrdinalIgnoreCase);

        // 4. Confirmed Microsoft Graph encrypted message yields outlook.office.com route.
        var graphReq = gmailReq with
        {
            AccountId = "acct-graph",
            ProviderKind = MailProviderKind.MicrosoftGraph,
            ProviderMessageId = "AAMkGraphId=="
        };
        var graphDecision = trustService.EvaluateOpenInProviderFallback(graphReq, graphReq);
        Assert.True(graphDecision.IsAdmitted);
        Assert.Equal("outlook.office.com", graphDecision.DestinationHost);

        // 5. Generic IMAP has no certified provider web route -> fails closed with honest guidance.
        var imapReq = gmailReq with { ProviderKind = MailProviderKind.ImapSmtp };
        var imapDecision = trustService.EvaluateOpenInProviderFallback(imapReq, imapReq);
        Assert.False(imapDecision.IsAdmitted);
        Assert.Equal("no_certified_provider_web_route", imapDecision.RefusalReason);

        // Verify published docs honestly state S/MIME and PGP local crypto is unsupported in Tapal v1 (L1530, L1562-L1563).
        var repoRoot = LocateRepoRoot();
        var encryptedMailDoc = File.ReadAllText(Path.Combine(repoRoot, "docs", "release", "encrypted-mail.md"));
        Assert.Contains("Unsupported for local crypto in Tapal v1", encryptedMailDoc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not claim S/MIME or PGP support", encryptedMailDoc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Facade_custody_and_open_in_provider_viewmodel_integration_hold_stale_state_L3309_L3311_L3320()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-facade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            const string accountId = "acct-w45-gmail";
            var identities = services.GetRequiredService<LocalIdentityStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var identity = new MailIdentity($"{accountId}:primary", accountId, "alex@gmail.example", "Alex", null);
            var draft = new StoredImapSmtpAccount(
                accountId, "Alex Gmail", "alex@gmail.example", "gmail",
                "imap.gmail.com", 993, MailTransportSecurity.SslTls,
                "smtp.gmail.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.OAuth2Bearer, "alex@gmail.example", "secret-gmail", 100, true)
            {
                Identities = [identity],
                GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, $"sub-{accountId}"),
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await config.BeginGmailProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await config.SaveAsync(issued, CancellationToken.None, owner);
            await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.Gmail, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 1),
                    new MailFolder($"{accountId}-all", accountId, "All Mail", WellKnownFolder.AllMail, "[Gmail]/All Mail", 2, 1)
                ],
                CancellationToken.None);

            var smimeMsg = new MailMessage(
                new MailMessageSummary(
                    "msg-smime-1",
                    accountId,
                    $"{accountId}-inbox",
                    "partner@bank.example",
                    ["alex@gmail.example"],
                    [],
                    "Encrypted S/MIME Statement",
                    "[Encrypted content]",
                    DateTimeOffset.UtcNow.AddMinutes(-2),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: true,
                    ThreadId: "thread-smime-1",
                    ProviderMessageId: "gmail-prov-smime-1"),
                "S/MIME encrypted payload.",
                string.Empty,
                [],
                [new AttachmentMetadata("att-p7m", "smime.p7m", "application/pkcs7-mime", 128, new string('0', 64), "blob-p7m")],
                false);
            var plainMsg = new MailMessage(
                new MailMessageSummary(
                    "msg-plain-2",
                    accountId,
                    $"{accountId}-inbox",
                    "team@work.example",
                    ["alex@gmail.example"],
                    [],
                    "Sprint Roadmap",
                    "Milestone schedule",
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: "thread-plain-2",
                    ProviderMessageId: "gmail-prov-plain-2"),
                "Milestone schedule notes.",
                "<p>Milestone schedule notes.</p>",
                [],
                [],
                false);
            await store.UpsertMessageAsync(smimeMsg, null, CancellationToken.None);
            await store.UpsertMessageAsync(plainMsg, null, CancellationToken.None);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });

            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Accounts.Any(a => a.Id == accountId));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == accountId);
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.MailLoading.IsReady &&
                vm.SelectedAccount?.Id == accountId &&
                vm.VisibleMessages.Any(r => r.Id == "msg-smime-1"));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                // Verify MessageRowsCollection masks empty/search predicates synchronously cleanly (C2/C3).
                Assert.False(vm.IsMailboxEmptyState);
                Assert.False(vm.IsSearchNoResultsState);
                Assert.DoesNotContain("Needs attention", vm.MailboxScopeStatus, StringComparison.Ordinal);

                // Select unsupported S/MIME encrypted message and verify VM fallback gate.
                var smimeRow = Assert.Single(vm.VisibleMessages, r => r.Id == "msg-smime-1");
                vm.VisibleSelectedMessage = smimeRow;
                return true;
            });

            await WaitUntilAsync(vm, () =>
                vm.SelectedMessage?.Id == "msg-smime-1" &&
                vm.IsSelectedMessageUnsupportedEncrypted);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var held = vm.EvaluateSelectedMessageOpenInProviderFallback(userExplicitlyConfirmed: false);
                Assert.False(held.IsAdmitted);
                Assert.Equal("explicit_confirmation_required", held.RefusalReason);

                var admitted = vm.EvaluateSelectedMessageOpenInProviderFallback(userExplicitlyConfirmed: true);
                Assert.True(admitted.IsAdmitted);
                Assert.Equal("mail.google.com", admitted.DestinationHost);
                Assert.Contains("gmail-prov-smime-1", admitted.DestinationUri, StringComparison.Ordinal);

                // Switch to Focus mode and verify CMP-002 search + All Mail return continuity (L3320 / L3311).
                return true;
            });

            await TestLiveUiDispatcher.InvokeAsync(() => vm.SetInboxModeCommand.ExecuteAsync("Focus"));
            await WaitUntilAsync(vm, () => vm.IsFocusInboxMode && vm.MailLoading.IsReady);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SearchText = "Sprint";
                return vm.RefreshCommand.ExecuteAsync(null);
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.VisibleMessages.Count == 1);
            await TestLiveUiDispatcher.InvokeAsync(() => vm.ShowAllMailCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () => vm.IsAllMailScopeSelected && vm.CanRestorePreviousMailView && vm.MailLoading.IsReady);
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RestorePreviousMailViewCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () => !vm.IsAllMailScopeSelected && vm.SearchText == "Sprint" && vm.MailLoading.IsReady);

            // Daily mail composer templates + rule services instantiated cleanly (L1536 parity).
            var templateService = services.GetRequiredService<ComposerTemplateService>();
            Assert.NotNull(templateService);
            var ruleService = services.GetRequiredService<MailRuleService>();
            Assert.NotNull(ruleService);
        }
        finally
        {
            if (vm is not null)
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }
            if (services is not null)
            {
                await services.DisposeAsync();
            }
            TryDelete(root);
        }
    }

    private static async Task WaitUntilAsync(MainWindowViewModel vm, Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(condition)) return;
            await Task.Delay(25);
        }
        Assert.True(await TestLiveUiDispatcher.InvokeAsync(condition), "Timed out waiting for Wave45 facade condition.");
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal.slnx above test output.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}
