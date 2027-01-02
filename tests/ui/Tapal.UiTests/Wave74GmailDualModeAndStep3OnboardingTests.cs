// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave74GmailDualModeAndStep3OnboardingTests
{
    [Theory]
    [InlineData("Secure sign-in is not configured for this provider in the current build.", "Gmail")]
    [InlineData("OAuth client is not configured for this mailbox.", "Outlook")]
    [InlineData("Missing sign-in configuration for provider.", "Gmail")]
    public void AccountSetupRecoveryPresenter_maps_not_configured_errors_to_Configuration_not_Credentials(
        string providerMessage,
        string providerDisplayName)
    {
        var presentation = AccountSetupRecoveryPresenter.Present(
            providerMessage,
            providerDisplayName,
            usesSecureBrowserSignIn: true);

        Assert.Equal(AccountSetupRecoveryKind.Configuration, presentation.Kind);
        Assert.False(presentation.CanRetry);
        Assert.True(presentation.CanReviewSetup);
        Assert.DoesNotContain("did not accept", presentation.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProviderProfileResolver_Discover_routes_gmail_using_IOAuthProviderAvailability()
    {
        var oauthUnavailable = new StubOAuthProviderAvailability(gmailConfigured: false, microsoftConfigured: false);
        var gmailImapDiscovery = ProviderProfileResolver.Discover("reader@gmail.com", oauthUnavailable);
        var googlemailImapDiscovery = ProviderProfileResolver.Discover("reader@googlemail.com", oauthUnavailable);

        Assert.Equal("gmail-imap", gmailImapDiscovery.Id);
        Assert.NotNull(gmailImapDiscovery.Incoming);
        Assert.NotNull(gmailImapDiscovery.Outgoing);
        Assert.Equal("imap.gmail.com", gmailImapDiscovery.Incoming!.Host);
        Assert.Contains(MailAuthenticationKind.AppPassword, gmailImapDiscovery.SupportedAuthentication);
        Assert.Equal("gmail-imap", googlemailImapDiscovery.Id);

        var oauthAvailable = new StubOAuthProviderAvailability(gmailConfigured: true, microsoftConfigured: false);
        var gmailOAuthDiscovery = ProviderProfileResolver.Discover("reader@gmail.com", oauthAvailable);

        Assert.Equal("gmail", gmailOAuthDiscovery.Id);
        Assert.Equal(MailProviderKind.Gmail, gmailOAuthDiscovery.PreferredProviderKind);

        var defaultDiscovery = ProviderProfileResolver.Discover("reader@gmail.com");
        Assert.Equal("gmail", defaultDiscovery.Id);
    }

    [Fact]
    public void NormalizeSetupSecret_strips_ascii_spaces_only_for_gmail_imap_app_passwords()
    {
        Assert.Equal(
            "abcdefghijklmnop",
            AccountSetupService.NormalizeSetupSecret("gmail-imap", MailAuthenticationKind.AppPassword, "abcd efgh ijkl mnop"));
        Assert.Equal(
            "ab cd",
            AccountSetupService.NormalizeSetupSecret("icloud", MailAuthenticationKind.AppPassword, "ab cd"));
        Assert.Equal(
            "ab cd",
            AccountSetupService.NormalizeSetupSecret("gmail-imap", MailAuthenticationKind.BasicPassword, "ab cd"));
    }

    [Fact]
    public void OnboardingViewModel_supports_dual_mode_gmail_icloud_outlook_and_provider_lock()
    {
        var unconfiguredVm = new OnboardingViewModel(
            new StubOAuthProviderAvailability(gmailConfigured: false, microsoftConfigured: false));

        Assert.False(unconfiguredVm.IsGmailOAuthConfigured);
        Assert.False(unconfiguredVm.IsMicrosoftOAuthConfigured);

        // Selecting Gmail when OAuth is unconfigured resolves gmail-imap with App Password guide.
        var gmailCard = Assert.Single(unconfiguredVm.ProviderChoiceCards, c => c.ProviderId == "gmail");
        unconfiguredVm.SelectedProviderChoice = gmailCard;
        unconfiguredVm.EmailAddress = "reader@gmail.com";

        Assert.Equal("gmail-imap", unconfiguredVm.SelectedProvider.Id);
        Assert.Equal(MailAuthenticationKind.AppPassword, unconfiguredVm.SelectedAuthenticationKind);
        Assert.True(unconfiguredVm.IsGmailProviderSelected);
        Assert.True(unconfiguredVm.HasExternalAppPasswordGuide);
        Assert.Equal("Create Google App Password ↗", unconfiguredVm.ExternalAppPasswordButtonText);
        Assert.Equal("https://myaccount.google.com/apppasswords", unconfiguredVm.ExternalAppPasswordUrl);
        Assert.True(unconfiguredVm.IsManualCredentialEntryVisible);
        Assert.False(unconfiguredVm.IsRecommendedOAuthActionVisible);
        Assert.False(unconfiguredVm.IsSelectedProviderUnconfiguredOAuthNoticeVisible);

        // Selecting iCloud shows Apple Account guide.
        var icloudCard = Assert.Single(unconfiguredVm.ProviderChoiceCards, c => c.ProviderId == "icloud");
        unconfiguredVm.SelectedProviderChoice = icloudCard;
        unconfiguredVm.EmailAddress = "reader@icloud.com";

        Assert.True(unconfiguredVm.IsIcloudProviderSelected);
        Assert.True(unconfiguredVm.HasExternalAppPasswordGuide);
        Assert.Equal("https://account.apple.com", unconfiguredVm.ExternalAppPasswordUrl);

        // Selecting Outlook without OAuth shows honest configuration notice and hides password entry.
        var outlookCard = Assert.Single(unconfiguredVm.ProviderChoiceCards, c => c.ProviderId == "microsoft-graph");
        unconfiguredVm.SelectedProviderChoice = outlookCard;
        unconfiguredVm.EmailAddress = "reader@outlook.com";

        Assert.True(unconfiguredVm.IsSelectedProviderUnconfiguredOAuthNoticeVisible);
        Assert.False(unconfiguredVm.IsManualCredentialEntryVisible);
        Assert.False(unconfiguredVm.IsRecommendedOAuthActionVisible);
        Assert.False(string.IsNullOrWhiteSpace(unconfiguredVm.UnconfiguredOAuthNoticeText));

        // Explicit provider lock keeps selected provider even for custom domains.
        unconfiguredVm.SetQuickStartProviderLock(true);
        unconfiguredVm.SelectedProviderChoice = gmailCard;
        unconfiguredVm.EmailAddress = "founder@custom-workspace.example";
        Assert.Equal("gmail-imap", unconfiguredVm.SelectedProvider.Id);

        // When Gmail OAuth IS configured, "gmail" exposes recommended OAuth plus App Password fallback switch.
        var configuredVm = new OnboardingViewModel(
            new StubOAuthProviderAvailability(gmailConfigured: true, microsoftConfigured: false));
        Assert.True(configuredVm.IsGmailOAuthConfigured);
        var gmailOAuthCard = Assert.Single(configuredVm.ProviderChoiceCards, c => c.ProviderId == "gmail");
        configuredVm.SelectedProviderChoice = gmailOAuthCard;
        configuredVm.EmailAddress = "reader@gmail.com";

        Assert.Equal("gmail", configuredVm.SelectedProvider.Id);
        Assert.True(configuredVm.IsRecommendedOAuthActionVisible);
        Assert.True(configuredVm.CanSwitchGmailToAppPassword);
    }

    [Fact]
    public async Task MainWindowViewModel_Step3A_Step3B_preexchange_recovery_and_AddMailAccount_work_cleanly()
    {
        var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-w74-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDirectory);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            services = AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform);

            var oauthAvailability = services.GetRequiredService<IOAuthProviderAvailability>();
            var setupService = services.GetRequiredService<AccountSetupService>();

            if (!oauthAvailability.IsProviderConfigured("gmail"))
            {
                var unconfiguredProvision = await setupService.ProvisionAsync(
                    new AccountProvisioningRequest(
                        DisplayName: "Gmail Reader",
                        EmailAddress: "reader@gmail.com",
                        Discovery: ProviderProfileResolver.Discover("reader@gmail.com"),
                        CredentialUserName: "reader@gmail.com",
                        Secret: string.Empty,
                        SyncPolicy: ProductionDefaults.DefaultSyncPolicy),
                    CancellationToken.None);

                Assert.False(unconfiguredProvision.Succeeded);
                Assert.DoesNotContain("candidate local", unconfiguredProvision.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("credential may remain", unconfiguredProvision.Message, StringComparison.OrdinalIgnoreCase);

                var recovery = AccountSetupRecoveryPresenter.Present(
                    unconfiguredProvision.Message,
                    "Gmail",
                    usesSecureBrowserSignIn: true);
                Assert.Equal(AccountSetupRecoveryKind.Configuration, recovery.Kind);
            }

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();

            Assert.True(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsOnboardingWizardOpen);

            // Step 3A -> Step 3B inline inside TapalOnboardingFlowHost
            vm.OnboardingFlowStep = InnvtOnboardingStep.ProductQuickStart;
            Assert.True(vm.IsOnboardingQuickStartPickerVisible);
            Assert.False(vm.IsOnboardingQuickStartFormVisible);

            vm.StartQuickProviderSetupCommand.Execute("gmail");
            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);
            Assert.False(vm.IsOnboardingQuickStartPickerVisible);
            Assert.True(vm.IsOnboardingQuickStartFormVisible);

            var expectedGmailProviderId = oauthAvailability.IsProviderConfigured("gmail") ? "gmail" : "gmail-imap";
            Assert.Equal(expectedGmailProviderId, vm.Onboarding.SelectedProvider.Id);

            // Typing a Google Workspace domain preserves the explicitly chosen Gmail card.
            vm.Onboarding.EmailAddress = "person@custom-workspace.example";
            Assert.Equal(expectedGmailProviderId, vm.Onboarding.SelectedProvider.Id);

            vm.BackToQuickStartProvidersCommand.Execute(null);
            Assert.True(vm.IsOnboardingQuickStartPickerVisible);
            Assert.False(vm.IsOnboardingQuickStartFormVisible);

            // Other Email keeps Server settings collapsed initially until an unresolved domain is entered.
            vm.Onboarding.EmailAddress = string.Empty;
            vm.StartQuickProviderSetupCommand.Execute("custom-imap-smtp");
            Assert.True(vm.IsOnboardingQuickStartFormVisible);
            Assert.Equal("custom-imap-smtp", vm.Onboarding.SelectedProvider.Id);
            Assert.False(vm.IsQuickStartServerSettingsExpanded);

            vm.Onboarding.EmailAddress = "reader@unknown-mail-host.example";
            Assert.True(vm.IsQuickStartServerSettingsExpanded);

            // Completing/skipping onboarding closes wizard; AddMailAccount opens Settings -> Accounts.
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.False(vm.IsOnboardingWizardOpen);

            vm.AddMailAccountCommand.Execute(null);
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsSettingsSection);
            Assert.Equal("accounts", vm.SelectedSettingsSection);
        }
        finally
        {
            if (vm is not null)
            {
                await vm.DisposeAsync();
            }

            if (services is not null)
            {
                await services.DisposeAsync();
            }
            if (Directory.Exists(rootDirectory))
            {
                Directory.Delete(rootDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void Wave74_retired_legacy_OnboardingActionPane_from_xaml_and_theme()
    {
        var repoRoot = LocateRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        var theme = File.ReadAllText(Path.Combine(repoRoot, "src", "Tapal.UI", "Styles", "TapalTheme.axaml"));

        Assert.DoesNotContain("OnboardingActionPane", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("OnboardingActionPane", theme, StringComparison.Ordinal);
        Assert.DoesNotContain("GET STARTED", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Link an account now or open Tapal directly.", xaml, StringComparison.Ordinal);
    }

    private static string LocateRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    private sealed class StubOAuthProviderAvailability(bool gmailConfigured, bool microsoftConfigured)
        : IOAuthProviderAvailability
    {
        public bool IsProviderConfigured(string providerId) => providerId switch
        {
            "gmail" => gmailConfigured,
            "microsoft-graph" => microsoftConfigured,
            _ => false
        };
    }
}
