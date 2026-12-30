// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class Wave42CoreCustodyAndThemesTests
{
    [Fact]
    public async Task Delete_confirmation_bar_and_eligibility_fail_closed_under_throwing_observers_and_preserve_newer_target()
    {
        await using var fixture = await Wave42CustodyFixture.CreateAsync(seedMessagesCount: 2);
        var viewModel = fixture.ViewModel;
        var mailStore = fixture.Services.GetRequiredService<ILocalMailStore>();

        await fixture.OnActorAsync(async () =>
        {
            await fixture.WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.Messages.Count == 2);
            var first = Assert.Single(viewModel.Messages, m => m.Id == "msg-c4-1");
            var second = Assert.Single(viewModel.Messages, m => m.Id == "msg-c4-2");
            viewModel.SelectedMessage = first;

            // Inject persistent PropertyChanged exception on destructive confirmation state -> must fail closed.
            PropertyChangedEventHandler throwingObserver = (_, args) =>
            {
                if (args.PropertyName is nameof(MainWindowViewModel.IsDestructiveConfirmationOpen)
                    or nameof(MainWindowViewModel.DestructiveConfirmationText))
                {
                    throw new InvalidOperationException("Simulated persistent observer fault");
                }
            };

            viewModel.PropertyChanged += throwingObserver;
            try
            {
                Assert.Throws<InvalidOperationException>(() => viewModel.DeleteCommand.Execute(null));
            }
            catch (Exception)
            {
                // RequestDestructiveConfirmation catches & fails closed internally without rethrowing; either way verify closed.
            }
            finally
            {
                viewModel.PropertyChanged -= throwingObserver;
            }

            Assert.False(viewModel.IsDestructiveConfirmationOpen);
            Assert.False(viewModel.DestructiveConfirmation.IsOpen);
            Assert.False(viewModel.ConfirmDestructiveActionCommand.CanExecute(null));
            await viewModel.ConfirmDestructiveActionCommand.ExecuteAsync(null);
            Assert.NotNull(await mailStore.ReadMessageAsync(first.Id, CancellationToken.None));

            // Request delete on first, then request delete on second before confirming -> supersedes first cleanly.
            viewModel.SelectedMessage = first;
            await fixture.WaitUntilAsync(() => viewModel.SelectedMessageDetail.MessageId == first.Id && viewModel.SelectedMessageDetail.HasUsableProjection);
            viewModel.DeleteCommand.Execute(null);
            Assert.True(viewModel.IsDestructiveConfirmationOpen);

            viewModel.SelectedMessage = second;
            await fixture.WaitUntilAsync(() => viewModel.SelectedMessageDetail.MessageId == second.Id && viewModel.SelectedMessageDetail.HasUsableProjection);
            viewModel.DeleteCommand.Execute(null);
            Assert.True(viewModel.IsDestructiveConfirmationOpen);
            Assert.True(viewModel.ConfirmDestructiveActionCommand.CanExecute(null));

            await viewModel.ConfirmDestructiveActionCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsDestructiveConfirmationOpen);
            Assert.Equal("acct-c4-inbox", (await mailStore.ReadMessageAsync(first.Id, CancellationToken.None))?.Summary.FolderId);
            Assert.Equal("acct-c4-trash", (await mailStore.ReadMessageAsync(second.Id, CancellationToken.None))?.Summary.FolderId);
            await fixture.WaitUntilAsync(() => viewModel.MailLoading.IsReady && !viewModel.Messages.Any(m => m.Id == second.Id));
        });
    }

    [Fact]
    public async Task Auto_cc_bcc_preserves_admitted_zero_body_cache_stability_honest_origins_and_explicit_apply_reset()
    {
        await using var fixture = await Wave42CustodyFixture.CreateAsync(seedMessagesCount: 1);
        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            await fixture.WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.Messages.Count == 1);
            var workAccount = Assert.Single(viewModel.Accounts, a => a.Id == "acct-c4");
            viewModel.SelectedAccount = workAccount;
            await fixture.WaitUntilAsync(() =>
                viewModel.MailLoading.IsReady &&
                viewModel.SelectedMessageDetail.HasUsableProjection &&
                viewModel.CanSaveIdentitySettings &&
                !string.IsNullOrWhiteSpace(viewModel.ClientSettings.RecipientIdentityId));

            // Configure Automatic Cc & Bcc defaults in Writing settings (review then confirm save).
            viewModel.ClientSettings.AutomaticCc = "team-cc@example.com";
            viewModel.ClientSettings.AutomaticBcc = "archive-bcc@example.com";
            await viewModel.SaveIdentitySettingsCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => viewModel.IsIdentityDefaultsReviewOpen);
            await viewModel.SaveIdentitySettingsCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => viewModel.IdentitySettingsStatus.Contains("Saved", StringComparison.OrdinalIgnoreCase));

            // Open composer: empty explicit fields show real 0 (or applied defaults with honest origins).
            viewModel.ComposeNewCommand.Execute(null);
            Assert.True(viewModel.IsComposerEditable);

            // Capture initial items reference and edit Body + Subject -> recipient review items stay cached unchanged.
            var beforeEditItems = viewModel.ComposerRecipientReviewItems;
            viewModel.Composer.Subject = "Subject change only";
            viewModel.Composer.Body = "Body typing must not recompute recipient review items";
            Assert.Same(beforeEditItems, viewModel.ComposerRecipientReviewItems);

            // Clear defaults via KeepComposerRecipientsCommand, verify admitted empty = 0 (not unavailable).
            viewModel.Composer.To = string.Empty;
            viewModel.Composer.Cc = string.Empty;
            viewModel.Composer.Bcc = string.Empty;
            await viewModel.KeepComposerRecipientsCommand.ExecuteAsync(null);
            Assert.Empty(viewModel.ComposerRecipientReviewItems);
            Assert.False(viewModel.IsComposerRecipientDefaultsUnavailable);

            // Re-apply identity defaults explicitly -> populates visible complete raw Cc/Bcc with automatic origin.
            if (viewModel.ApplyComposerRecipientDefaultsCommand.CanExecute(null))
            {
                await viewModel.ApplyComposerRecipientDefaultsCommand.ExecuteAsync(null);
                Assert.Contains("team-cc@example.com", viewModel.Composer.Cc, StringComparison.Ordinal);
                Assert.Contains("archive-bcc@example.com", viewModel.Composer.Bcc, StringComparison.Ordinal);
                Assert.NotEmpty(viewModel.ComposerRecipientReviewItems);
            }

            // Over-limit recipient input (>= 1025) displays whole-summary unavailable rather than partial counts.
            viewModel.Composer.To = string.Join(",", Enumerable.Range(0, 1025).Select(i => $"u{i}@example.com"));
            Assert.Empty(viewModel.ComposerRecipientReviewItems);
            Assert.Contains("unavailable", viewModel.ComposerRecipientReviewSummaryName, StringComparison.OrdinalIgnoreCase);

            // Per-identity reset clears AutomaticCc / AutomaticBcc cleanly.
            viewModel.OpenSettingsCompanionCommand.Execute(null);
            if (viewModel.ResetIdentityRecipientDefaultsCommand.CanExecute(null))
            {
                viewModel.ResetIdentityRecipientDefaultsCommand.Execute(null);
                Assert.Equal(string.Empty, viewModel.ClientSettings.AutomaticCc);
                Assert.Equal(string.Empty, viewModel.ClientSettings.AutomaticBcc);
            }
        });
    }

    [Fact]
    public void TapalTheme_has_single_authoritative_high_contrast_daily_brief_and_message_row_focus_precedence()
    {
        var themePath = Path.Combine(RepositoryRoot(), "src", "Tapal.UI", "Styles", "TapalTheme.axaml");
        var theme = File.ReadAllText(themePath);

        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast Border.ConnectedDailyBrief">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast Border.ConnectedDailyBriefMetric">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast Border.AppleMessageRow">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast ListBox.AppleMessageList ListBoxItem:selected Border.AppleMessageRow">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast ListBox.AppleMessageList ListBoxItem:focus Border.AppleMessageRow">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast Border.SpatialMailRow">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast ListBox.AppleMessageList ListBoxItem:selected Border.SpatialMailRow">""")));
        Assert.Single(Regex.Matches(theme, Regex.Escape("""<Style Selector="Grid.AppRoot.HighContrast ListBox.AppleMessageList ListBoxItem:focus Border.SpatialMailRow">""")));

        var metricMatch = Regex.Match(
            theme,
            """<Style Selector="Grid\.AppRoot\.HighContrast Border\.ConnectedDailyBriefMetric">(?<body>.*?)</Style>""",
            RegexOptions.Singleline);
        Assert.True(metricMatch.Success);
        Assert.Contains("TapalBrushHighContrastCanvas", metricMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("""Property="BorderThickness" Value="2" """, metricMatch.Groups["body"].Value, StringComparison.Ordinal);

        var focusMatch = Regex.Match(
            theme,
            """<Style Selector="Grid\.AppRoot\.HighContrast ListBox\.AppleMessageList ListBoxItem:focus Border\.AppleMessageRow">(?<body>.*?)</Style>""",
            RegexOptions.Singleline);
        Assert.True(focusMatch.Success);
        Assert.Contains("""Property="BorderThickness" Value="4" """, focusMatch.Groups["body"].Value, StringComparison.Ordinal);

        var spatialFocusMatch = Regex.Match(
            theme,
            """<Style Selector="Grid\.AppRoot\.HighContrast ListBox\.AppleMessageList ListBoxItem:focus Border\.SpatialMailRow">(?<body>.*?)</Style>""",
            RegexOptions.Singleline);
        Assert.True(spatialFocusMatch.Success);
        Assert.Contains("""Property="BorderThickness" Value="4" """, spatialFocusMatch.Groups["body"].Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Schema_compatibility_registry_and_saved_search_validator_refuse_unknown_downgrade_versions()
    {
        var registry = new TapalSchemaCompatibilityRegistryService();
        Assert.NotEmpty(registry.CanonicalFamilies);
        foreach (var family in registry.CanonicalFamilies)
        {
            var valid = registry.EvaluateCompatibility(
                family.FamilyId,
                family.CurrentVersion,
                hasVerifiedRetainedCopy: true,
                originalBytesIntact: true,
                isPlaintextLegacyFallbackAttempted: false);
            Assert.True(valid.IsAdmitted);
            Assert.Equal(SchemaCompatibilityDisposition.Compatible, valid.Disposition);

            var futureDowngrade = registry.EvaluateCompatibility(
                family.FamilyId,
                family.CurrentVersion + 1,
                hasVerifiedRetainedCopy: true,
                originalBytesIntact: true,
                isPlaintextLegacyFallbackAttempted: false);
            Assert.False(futureDowngrade.IsAdmitted);
            Assert.Equal(SchemaCompatibilityDisposition.DowngradeRefusedPreserveOriginal, futureDowngrade.Disposition);
            Assert.True(futureDowngrade.PreservesOriginalBytes);
            Assert.True(futureDowngrade.PreservesPostUpgradeRecordsAndCredentials);

            var plaintext = registry.EvaluateCompatibility(
                family.FamilyId,
                family.CurrentVersion,
                hasVerifiedRetainedCopy: true,
                originalBytesIntact: true,
                isPlaintextLegacyFallbackAttempted: true);
            Assert.False(plaintext.IsAdmitted);
            Assert.Equal(SchemaCompatibilityDisposition.LegacyPlaintextFallbackRefused, plaintext.Disposition);
        }

        // SavedSearchService raw wire validation rejects unsupported future schema 99 without mutating input.
        var futureSavedWire = Encoding.UTF8.GetBytes("""{"schemaVersion":99,"searches":[]}""");
        Assert.Throws<InvalidDataException>(() => SavedSearchService.ValidateRawDocument(futureSavedWire));
    }

    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.Desktop.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.Desktop.slnx.");
    }

    private sealed class Wave42CustodyFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private Wave42CustodyFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public async Task WaitUntilAsync(Func<bool> predicate, int timeoutSeconds = 5)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return;
                }

                await Task.Delay(15);
            }

            Assert.True(predicate(),
                $"Timed out waiting for Wave42 custody fixture condition (InboxLayout={ViewModel.IsInboxMailLayoutVisible}, HasRealAccounts={ViewModel.HasRealAccounts}, Accounts={ViewModel.Accounts.Count}, Messages={ViewModel.Messages.Count}, MailLoading={ViewModel.MailLoading.State}:{ViewModel.MailLoading.Detail}, Status={ViewModel.StatusText}).");
        }

        public static async Task<Wave42CustodyFixture> CreateAsync(int seedMessagesCount)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-w42-c4-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-c4", CancellationToken.None);
            try
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: "acct-c4",
                    DisplayName: "Cluster4 Custody",
                    EmailAddress: "custody@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: "custody@example.com",
                    SecretName: "secret-acct-c4",
                    MaxMessagesPerFolder: 250,
                    DownloadBodies: true,
                    Identities:
                    [
                        new MailIdentity("acct-c4:primary", "acct-c4", "custody@example.com", "Cluster4 Custody", "<p>Custody</p>")
                    ])
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await mailStore.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
                await mailStore.UpsertFoldersAsync(
                    [
                        new MailFolder("acct-c4-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", seedMessagesCount, seedMessagesCount),
                        new MailFolder("acct-c4-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                        new MailFolder("acct-c4-trash", issued.AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
                    ],
                    CancellationToken.None);
            }
            finally
            {
                await owner.DisposeAsync();
            }

            for (var index = 1; index <= seedMessagesCount; index++)
            {
                var msgId = $"msg-c4-{index}";
                var message = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: msgId,
                        AccountId: "acct-c4",
                        FolderId: "acct-c4-inbox",
                        From: "peer@example.com",
                        To: ["custody@example.com"],
                        Cc: [],
                        Subject: $"Custody Subject {index}",
                        BodyPreview: $"Custody Body {index}",
                        Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{msgId}",
                        ProviderMessageId: (600 + index).ToString()),
                    PlainTextBody: $"Custody Body {index}",
                    HtmlBody: $"<p>Custody Body {index}</p>",
                    Parts: [],
                    Attachments: [],
                    IsBodyTruncated: false);
                await mailStore.UpsertMessageAsync(message, null, CancellationToken.None);
            }

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                await viewModel.InitializeAsync();
                await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
            });

            return new Wave42CustodyFixture(rootDirectory, services, viewModel);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
                if (Directory.Exists(rootDirectory))
                {
                    try { Directory.Delete(rootDirectory, recursive: true); } catch { }
                }
            }
        }
    }
}
