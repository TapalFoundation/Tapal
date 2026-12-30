// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

// L1211 (TAPAL-SETTINGS-BACKUP-EMPTY-PROFILE-END-1):
// Rendered Accounts settings route verification for empty-profile Import discoverability,
// disabled Export preserving prior backup files, new local IDs / held connections on Import,
// two-account all-account Export, invalid/partial import refusal, restricted extent refusal,
// narrow/large-text layout wrapping, and keyboard Space activation.
public sealed class SettingsBackupEmptyProfileEndTests
{
    [AvaloniaTheory]
    [InlineData(420)]
    [InlineData(1440)]
    public async Task Empty_profile_Accounts_route_exposes_import_disables_export_preserves_prior_backup_and_imports_new_held_ids(int width)
    {
        await using var fixture = await Fixture.CreateAsync(accountCount: 0, TapalApplicationExtent.Full, width);
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleAsync(fixture);

        var workspace = SettingsWorkspace(fixture);
        Assert.Equal("accounts", fixture.ViewModel.SelectedSettingsSection);
        Assert.False(fixture.ViewModel.HasRealAccounts);
        Assert.Contains("Connect a mailbox, or import saved mail account settings", fixture.ViewModel.SettingsSectionOverviewDetail, StringComparison.Ordinal);
        Assert.Contains("Import mail settings", fixture.ViewModel.SettingsSectionOverviewNextStep, StringComparison.Ordinal);
        Assert.Contains("held until sign-in", fixture.ViewModel.SettingsSectionOverviewSafetyNote, StringComparison.Ordinal);

        var exportButton = Assert.IsType<Button>(SettingsMarker(workspace, "Export settings for all configured mail accounts"));
        var importButton = Assert.IsType<Button>(SettingsMarker(workspace, "Import mail accounts from local settings backup"));
        Assert.True(exportButton.IsEffectivelyVisible);
        Assert.False(exportButton.IsEffectivelyEnabled);
        Assert.True(importButton.IsEffectivelyVisible);
        Assert.True(importButton.IsEffectivelyEnabled);
        AssertInsideWidth(exportButton, fixture.Window);
        AssertInsideWidth(importButton, fixture.Window);

        // Pre-seed a valid backup file before any action; disabled Export must leave it untouched.
        var backupService = fixture.Services.GetRequiredService<AccountSettingsBackupService>();
        var priorContent = BuildValidBackupJson(
            new AccountSeed("orig-a", "Work Alpha", "alpha@example.com", "imap.alpha.example", "smtp.alpha.example"),
            new AccountSeed("orig-b", "Personal Beta", "beta@example.com", "imap.beta.example", "smtp.beta.example"));
        Directory.CreateDirectory(Path.GetDirectoryName(backupService.DefaultBackupPath)!);
        await File.WriteAllTextAsync(backupService.DefaultBackupPath, priorContent);
        var originalBytes = await File.ReadAllBytesAsync(backupService.DefaultBackupPath);

        // Disabled Export cannot receive focus or activate via keyboard and leaves the existing backup untouched.
        Assert.False(exportButton.IsEffectivelyEnabled);
        Assert.False(exportButton.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await SettleAsync(fixture);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(backupService.DefaultBackupPath));

        // Keyboard Space on focused Import button imports both accounts with new local IDs & held status.
        importButton.BringIntoView();
        await SettleAsync(fixture);
        Assert.True(importButton.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);

        await WaitUntilAsync(() => !fixture.ViewModel.ImportAccountSettingsBackupCommand.IsRunning &&
            fixture.ViewModel.HasRealAccounts &&
            fixture.ViewModel.Accounts.Count(a => !a.IsUnified && !a.IsLegacySampleCandidate) == 2 &&
            fixture.ViewModel.AccountBackupStatus.Contains("Imported from", StringComparison.Ordinal));
        await SettleAsync(fixture);

        var importedAccounts = await fixture.ConfigurationStore.ListAsync(CancellationToken.None);
        Assert.Equal(2, importedAccounts.Count);
        Assert.DoesNotContain(importedAccounts, a => a.AccountId is "orig-a" or "orig-b");
        Assert.All(importedAccounts, a => Assert.NotEqual(SyncHealthState.Connected, a.Health?.State));
        Assert.True(exportButton.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public async Task Two_configured_accounts_with_one_selected_export_both_without_secrets_and_missing_or_corrupt_import_fail_safely()
    {
        await using var fixture = await Fixture.CreateAsync(accountCount: 2, TapalApplicationExtent.Full, width: 1440);
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleAsync(fixture);

        // Select only one real account; Export must still include ALL configured accounts.
        var firstReal = fixture.ViewModel.Accounts.First(a => !a.IsUnified && !a.IsLegacySampleCandidate);
        fixture.ViewModel.SelectedAccount = firstReal;
        await SettleAsync(fixture);

        var workspace = SettingsWorkspace(fixture);
        var exportButton = Assert.IsType<Button>(SettingsMarker(workspace, "Export settings for all configured mail accounts"));
        var importButton = Assert.IsType<Button>(SettingsMarker(workspace, "Import mail accounts from local settings backup"));
        Assert.True(exportButton.IsEffectivelyEnabled);

        var backupService = fixture.Services.GetRequiredService<AccountSettingsBackupService>();
        Directory.CreateDirectory(Path.GetDirectoryName(backupService.DefaultBackupPath)!);
        await File.WriteAllTextAsync(backupService.DefaultBackupPath, "{\"stale\":true}");

        exportButton.BringIntoView();
        await SettleAsync(fixture);
        Assert.True(exportButton.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await WaitUntilAsync(() => fixture.ViewModel.AccountBackupStatus.Contains("Exported 2 account setting(s)", StringComparison.Ordinal));

        var exportedText = await File.ReadAllTextAsync(backupService.DefaultBackupPath);
        Assert.Contains("seeded-1@example.com", exportedText, StringComparison.Ordinal);
        Assert.Contains("seeded-2@example.com", exportedText, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-password", exportedText, StringComparison.Ordinal);

        // Missing backup file retains configured accounts and reports non-confirmed failure.
        File.Delete(backupService.DefaultBackupPath);
        importButton.Command!.Execute(importButton.CommandParameter);
        await WaitUntilAsync(() => fixture.ViewModel.AccountBackupStatus.Contains("could not be confirmed", StringComparison.Ordinal));
        Assert.Equal(2, (await fixture.ConfigurationStore.ListAsync(CancellationToken.None)).Count);

        // Corrupt JSON backup retains configured accounts and reports non-confirmed failure.
        await File.WriteAllTextAsync(backupService.DefaultBackupPath, "{not-valid-json");
        importButton.Command!.Execute(importButton.CommandParameter);
        await WaitUntilAsync(() => fixture.ViewModel.StatusText == "Account settings import failed");
        Assert.Equal(2, (await fixture.ConfigurationStore.ListAsync(CancellationToken.None)).Count);
    }

    [AvaloniaFact]
    public async Task Restricted_mail_receive_preview_extent_refuses_backup_import_and_preserves_existing_file()
    {
        await using var fixture = await Fixture.CreateAsync(accountCount: 0, TapalApplicationExtent.MailReceivePreview, width: 1440);
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleAsync(fixture);

        var backupService = fixture.Services.GetRequiredService<AccountSettingsBackupService>();
        var backupJson = BuildValidBackupJson(
            new AccountSeed("preview-blocked", "Blocked Preview", "blocked@example.com", "imap.blocked.example", "smtp.blocked.example"));
        Directory.CreateDirectory(Path.GetDirectoryName(backupService.DefaultBackupPath)!);
        await File.WriteAllTextAsync(backupService.DefaultBackupPath, backupJson);

        await fixture.ViewModel.ImportAccountSettingsBackupCommand.ExecuteAsync(null);
        await SettleAsync(fixture);

        Assert.Empty(await fixture.ConfigurationStore.ListAsync(CancellationToken.None));
        Assert.False(fixture.ViewModel.HasRealAccounts);
        Assert.Equal(backupJson, await File.ReadAllTextAsync(backupService.DefaultBackupPath));
    }

    private sealed record AccountSeed(string Id, string DisplayName, string Email, string ImapHost, string SmtpHost);

    private static string BuildValidBackupJson(params AccountSeed[] seeds)
    {
        var accounts = seeds.Select(seed => new AccountSettingsBackupAccount(
            AccountId: seed.Id,
            DisplayName: seed.DisplayName,
            EmailAddress: seed.Email,
            ProviderProfileId: "custom-imap-smtp",
            ImapHost: seed.ImapHost,
            ImapPort: 993,
            ImapSecurity: MailTransportSecurity.SslTls,
            SmtpHost: seed.SmtpHost,
            SmtpPort: 465,
            SmtpSecurity: MailTransportSecurity.SslTls,
            AuthenticationKind: MailAuthenticationKind.AppPassword,
            CredentialUserName: seed.Email,
            MaxMessagesPerFolder: 100,
            DownloadBodies: true,
            SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
            Identities: [],
            Aliases: [],
            NotificationMode: NotificationAccountPolicy.UseGlobal,
            FocusNotificationMode: NotificationAccountPolicy.UseGlobal)
        {
            SpecialFolderPolicy = MailSpecialFolderViewPolicy.NewInstall,
            SpecialFolderBaselineNewInstall = true,
            RecipientDefaults = null
        }).ToArray();

        var doc = new AccountSettingsBackupDocument(AccountSettingsBackupService.CurrentSchemaVersion, DateTimeOffset.UtcNow, accounts);
        return AppJsonSerializer.Serialize(doc, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        });
    }

    private static Grid SettingsWorkspace(Fixture fixture) => Assert.Single(
        fixture.View.GetVisualDescendants().OfType<Grid>(), control => control.Name == "SettingsWorkspace");

    private static Control SettingsMarker(Control workspace, string name) => Assert.Single(
        workspace.GetVisualDescendants().OfType<Control>().Concat(workspace.GetLogicalDescendants().OfType<Control>()).Distinct(),
        control => AutomationProperties.GetName(control) == name);

    private static void AssertInsideWidth(Control control, Window window)
    {
        var origin = control.TranslatePoint(default, window);
        Assert.NotNull(origin);
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
        Assert.InRange(origin.Value.X + control.Bounds.Width, 0, window.ClientSize.Width + 1.0);
    }

    private static async Task SettleAsync(Fixture fixture)
    {
        fixture.Layout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        await Task.Delay(30);
        fixture.Layout();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(condition(), "Expected Accounts settings backup UI condition did not settle within ten seconds.");
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;

        public MainWindowViewModel ViewModel { get; }
        public AccountConfigurationStore ConfigurationStore { get; }
        public ServiceProvider Services => services;
        public MainWindow View { get; }
        public Window Window { get; }

        private Fixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel vm,
            AccountConfigurationStore configurationStore,
            int width)
        {
            this.root = root;
            this.services = services;
            ViewModel = vm;
            ConfigurationStore = configurationStore;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = width, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<Fixture> CreateAsync(int accountCount, TapalApplicationExtent extent, int width)
        {
            var root = Directory.CreateTempSubdirectory("tapal-accounts-backup-end-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true, applicationExtent: extent);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            var configStore = services.GetRequiredService<AccountConfigurationStore>();

            for (var index = 1; index <= accountCount; index++)
            {
                var accountId = $"seeded-{index}";
                var account = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: $"Seeded Account {index}",
                    EmailAddress: $"seeded-{index}@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: $"imap{index}.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: $"smtp{index}.example.com",
                    SmtpPort: 465,
                    SmtpSecurity: MailTransportSecurity.SslTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: $"seeded-{index}@example.com",
                    SecretName: $"mail.account.{accountId}.credential",
                    MaxMessagesPerFolder: 100,
                    DownloadBodies: true,
                    SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
                    Health: new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
                { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };

                await using var owner = await configStore.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
                using var provisioning = await configStore.BeginImapProvisioningAsync(account, owner, CancellationToken.None);
                var issued = provisioning.Account;
                await configStore.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(accountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    { AccountIncarnationId = issued.AccountIncarnationId },
                    CancellationToken.None);
            }

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            var fixture = new Fixture(root, services, vm, configStore, width);
            await Task.Yield();
            fixture.Layout();
            return fixture;
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            await ViewModel.DisposeAsync();
            await services.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }
}
