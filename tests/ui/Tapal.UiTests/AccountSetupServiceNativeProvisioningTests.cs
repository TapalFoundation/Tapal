using System.Text.Json.Nodes;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.UiTests;

public sealed class AccountSetupServiceNativeProvisioningTests
{
    [Fact]
    public async Task Provision_native_gmail_oauth_account_saves_configuration_and_runs_native_sync()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            Labels = [new GmailLabel("INBOX", "INBOX", "system", null)]
        };
        var service = fixture.CreateService(gmail, new FakeGraphClient());
        var policy = ProductionDefaults.DefaultSyncPolicy with
        {
            HeaderBatchSize = 25,
            DownloadBodies = false,
            BodyDownloadLimitPerFolder = 0
        };

        var result = await service.ProvisionAsync(
            new AccountProvisioningRequest(
                DisplayName: "Gmail Reader",
                EmailAddress: "reader@gmail.com",
                Discovery: ProviderProfileResolver.Discover("reader@gmail.com"),
                CredentialUserName: "reader@gmail.com",
                Secret: "gmail-access-token",
                SyncPolicy: policy),
            CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var savedSecret = await fixture.Platform.SecretStore.ReadAsync(stored.SecretName, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Account);
        Assert.Equal(MailProviderKind.Gmail, result.Account.ProviderKind);
        Assert.Equal("Gmail API", result.Account.Incoming?.Protocol);
        Assert.Contains("gmail.modify", string.Join(" ", result.Account.Credential.Scopes), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("gmail", stored.ProviderProfileId);
        Assert.Equal(MailAuthenticationKind.OAuth2Bearer, stored.AuthenticationKind);
        Assert.Equal("gmail-access-token", savedSecret);
        Assert.Equal("gmail-access-token", gmail.LastAccessToken);
        Assert.Equal(1, result.InitialSync?.FoldersDiscovered);
        Assert.Equal(0, fixture.Imap.ListFoldersCalls);
    }

    [Fact]
    public async Task Provision_native_graph_oauth_account_saves_configuration_and_runs_native_sync()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var graph = new FakeGraphClient
        {
            Folders =
            [
                new GraphMailFolder("inbox", "Inbox", WellKnownFolder.Inbox, 0, 0, null)
            ]
        };
        var service = fixture.CreateService(new FakeGmailClient(), graph);
        var policy = ProductionDefaults.DefaultSyncPolicy with
        {
            HeaderBatchSize = 25,
            DownloadBodies = false,
            BodyDownloadLimitPerFolder = 0
        };

        var result = await service.ProvisionAsync(
            new AccountProvisioningRequest(
                DisplayName: "Outlook Reader",
                EmailAddress: "reader@outlook.com",
                Discovery: ProviderProfileResolver.Discover("reader@outlook.com"),
                CredentialUserName: "reader@outlook.com",
                Secret: "graph-access-token",
                SyncPolicy: policy),
            CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var savedSecret = await fixture.Platform.SecretStore.ReadAsync(stored.SecretName, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Account);
        Assert.Equal(MailProviderKind.MicrosoftGraph, result.Account.ProviderKind);
        Assert.Equal("Microsoft Graph", result.Account.Incoming?.Protocol);
        Assert.Contains("Mail.ReadWrite", result.Account.Credential.Scopes);
        Assert.Equal("microsoft-graph", stored.ProviderProfileId);
        Assert.Equal(MailAuthenticationKind.OAuth2Bearer, stored.AuthenticationKind);
        Assert.Equal("graph-access-token", savedSecret);
        Assert.Equal("graph-access-token", graph.LastAccessToken);
        Assert.Equal(1, result.InitialSync?.FoldersDiscovered);
        Assert.Equal(0, fixture.Imap.ListFoldersCalls);
    }

    [Fact]
    public async Task Interactive_gmail_sign_in_stores_provider_session_and_runs_native_sync()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            Labels = [new GmailLabel("INBOX", "INBOX", "system", null)]
        };
        var authorization = new FakeOAuthAuthorizationService(
            fixture.Platform.SecretStore,
            succeed: true,
            accessToken: "interactive-access-token");
        var service = fixture.CreateService(gmail, new FakeGraphClient(), authorization);

        var result = await service.ProvisionAsync(
            new AccountProvisioningRequest(
                "Gmail Reader",
                "reader@gmail.com",
                ProviderProfileResolver.Discover("reader@gmail.com"),
                "reader@gmail.com",
                Secret: string.Empty,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
                {
                    HeaderBatchSize = 25,
                    DownloadBodies = false,
                    BodyDownloadLimitPerFolder = 0
                }),
            CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("gmail", authorization.LastRequest?.ProviderId);
        Assert.Equal("reader@gmail.com", authorization.LastRequest?.EmailAddress);
        Assert.Equal(stored.SecretName, authorization.LastRequest?.CredentialSecretName);
        Assert.Equal("interactive-access-token", gmail.LastAccessToken);
        Assert.Equal(SyncHealthState.Connected, stored.Health?.State);
        Assert.Contains(stored.SyncHealthTimeline ?? [], item =>
            item.Summary.Contains("Secure provider sign-in completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelled_interactive_sign_in_does_not_create_an_account()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var authorization = new FakeOAuthAuthorizationService(
            fixture.Platform.SecretStore,
            succeed: false,
            accessToken: null);
        var service = fixture.CreateService(new FakeGmailClient(), new FakeGraphClient(), authorization);

        var result = await service.ProvisionAsync(
            new AccountProvisioningRequest(
                "Gmail Reader",
                "reader@gmail.com",
                ProviderProfileResolver.Discover("reader@gmail.com"),
                "reader@gmail.com",
                Secret: string.Empty,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("cancelled", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await fixture.Configuration.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OAuth_reconnect_renews_sign_in_and_verifies_provider_access()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            Labels = [new GmailLabel("INBOX", "INBOX", "system", null)]
        };
        var authorization = new FakeOAuthAuthorizationService(
            fixture.Platform.SecretStore,
            succeed: true,
            accessToken: "renewed-access-token");
        var service = fixture.CreateService(gmail, new FakeGraphClient(), authorization);
        var account = fixture.NativeAccount("acct-gmail", "Gmail Reader", "reader@gmail.com", "gmail") with
        {
            Health = ProductionDefaults.NotConfiguredHealth with { State = SyncHealthState.AuthExpired }
        };
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);

        var result = await service.ReconnectOAuthAsync(account.AccountId, CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("renewed-access-token", gmail.LastAccessToken);
        Assert.Equal(SyncHealthState.Connected, stored.Health?.State);
        Assert.Equal(0, stored.Health?.ConsecutiveFailureCount);
        Assert.Contains(stored.SyncHealthTimeline ?? [], item =>
            item.Summary.Contains("renewed and verified", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pause_and_resume_account_update_configuration_and_local_sync_state()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var service = fixture.CreateService(new FakeGmailClient(), new FakeGraphClient());
        var account = fixture.NativeAccount("acct-pause", "Pause Reader", "pause@gmail.com", "gmail");
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Store.UpsertAccountAsync(
            new MailAccount(account.AccountId, account.DisplayName, account.EmailAddress, MailProviderKind.Gmail, true),
            CancellationToken.None);
        var paused = await service.SetSyncEnabledAsync(account.AccountId, false, CancellationToken.None);
        var pausedConfiguration = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var pausedLocal = Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None));

        Assert.True(paused.Succeeded, paused.Message);
        Assert.False(pausedConfiguration.SyncPolicy?.IsEnabled);
        Assert.Equal(SyncHealthState.Paused, pausedConfiguration.Health?.State);
        Assert.False(pausedLocal.IsEnabled);

        var resumed = await service.SetSyncEnabledAsync(account.AccountId, true, CancellationToken.None);
        var resumedConfiguration = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var resumedLocal = Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None));

        Assert.True(resumed.Succeeded, resumed.Message);
        Assert.True(resumedConfiguration.SyncPolicy?.IsEnabled);
        Assert.Equal(SyncHealthState.Ready, resumedConfiguration.Health?.State);
        Assert.True(resumedLocal.IsEnabled);
    }

    [Fact]
    public async Task Remove_oauth_account_can_keep_then_delete_a_local_archive()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var revocation = new FakeOAuthCredentialRevocationService(fixture.Platform.SecretStore, succeed: true);
        var photoService = new RecordingContactProviderPhotoService();
        var service = fixture.CreateService(
            new FakeGmailClient(),
            new FakeGraphClient(),
            oauthCredentialRevocationService: revocation,
            contactProviderPhotoService: photoService);
        var account = fixture.NativeAccount("acct-remove", "Remove Reader", "remove@gmail.com", "gmail");
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Platform.SecretStore.SaveAsync(account.SecretName, "access-token", CancellationToken.None);
        await fixture.Store.UpsertAccountAsync(
            new MailAccount(account.AccountId, account.DisplayName, account.EmailAddress, MailProviderKind.Gmail, true),
            CancellationToken.None);
        await fixture.Store.UpsertContactsAsync(
            [
                new Contact("owned-contact", "Owned Contact", ["owned@example.com"], SourceAccountId: account.AccountId),
                new Contact("other-contact", "Other Contact", ["other@example.com"], SourceAccountId: "acct-other"),
                new Contact("local-contact", "Local Contact", ["local@example.com"])
            ],
            CancellationToken.None);
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                AccountEvent("owned-event", "Owned event", account.AccountId),
                AccountEvent("other-event", "Other event", "acct-other"),
                AccountEvent("local-event", "Local event", null)
            ],
            CancellationToken.None);
        var mergeResolutionStore = new ContactMergeResolutionStore(fixture.Platform);
        await mergeResolutionStore.KeepSeparateAsync(
            "owned-resolution",
            [new Contact("owned-contact", "Owned Contact", ["owned@example.com"], SourceAccountId: account.AccountId)],
            "Keep provider duplicate separate.",
            CancellationToken.None);
        await mergeResolutionStore.KeepSeparateAsync(
            "local-resolution",
            [new Contact("local-contact", "Local Contact", ["local@example.com"])],
            "Keep local duplicate separate.",
            CancellationToken.None);

        var preview = await service.PreviewRemovalAsync(account.AccountId, CancellationToken.None);
        var removed = await service.RemoveAccountAsync(
            new AccountRemovalRequest(account.AccountId, KeepLocalMail: true),
            CancellationToken.None);
        var archivedAccount = Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None));

        Assert.True(preview.Succeeded, preview.Message);
        Assert.False(preview.IsLocalArchive);
        Assert.Equal(1, preview.LocalData?.ContactCount);
        Assert.Equal(1, preview.LocalData?.CalendarEventCount);
        Assert.True(removed.Succeeded, removed.Message);
        Assert.True(removed.ConfigurationRemoved);
        Assert.True(removed.CredentialRemoved);
        Assert.Empty(await fixture.Configuration.ListAsync(CancellationToken.None));
        Assert.Null(await fixture.Platform.SecretStore.ReadAsync(account.SecretName, CancellationToken.None));
        Assert.False(archivedAccount.IsEnabled);
        Assert.Equal(account.SecretName, revocation.CredentialSecretName);
        Assert.Equal(account.AccountId, photoService.PrunedAccountId);
        Assert.Equal(1, removed.PersonalInformationDeletion?.DeletedContactCount);
        Assert.Equal(1, removed.PersonalInformationDeletion?.DeletedCalendarEventCount);
        Assert.Equal(1, removed.PersonalInformationDeletion?.DeletedMergeResolutionCount);
        Assert.Equal(
            "local-resolution",
            Assert.Single(await mergeResolutionStore.ListAsync(CancellationToken.None)).ResolutionKey);
        Assert.Contains("Local, imported, and other-account items were retained", removed.Message, StringComparison.Ordinal);
        var retainedContacts = await fixture.Store.ListContactsAsync(
            new ContactQuery(string.Empty, 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var retainedEvents = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, null),
            new PageRequest(0, 10),
            CancellationToken.None);
        Assert.DoesNotContain(retainedContacts.Items, contact => contact.SourceAccountId == account.AccountId);
        Assert.Contains(retainedContacts.Items, contact => contact.Id == "other-contact");
        Assert.Contains(retainedContacts.Items, contact => contact.Id == "local-contact");
        Assert.DoesNotContain(retainedEvents.Items, calendarEvent => calendarEvent.SourceAccountId == account.AccountId);
        Assert.Contains(retainedEvents.Items, calendarEvent => calendarEvent.Id == "other-event");
        Assert.Contains(retainedEvents.Items, calendarEvent => calendarEvent.Id == "local-event");

        var archivePreview = await service.PreviewRemovalAsync(account.AccountId, CancellationToken.None);
        var archiveDeletion = await service.RemoveAccountAsync(
            new AccountRemovalRequest(account.AccountId, KeepLocalMail: false),
            CancellationToken.None);

        Assert.True(archivePreview.IsLocalArchive);
        Assert.True(archiveDeletion.Succeeded, archiveDeletion.Message);
        Assert.Empty(await fixture.Store.ListAccountsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Tampered_contact_decisions_block_account_removal_before_credentials_or_local_data_change()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var revocation = new FakeOAuthCredentialRevocationService(fixture.Platform.SecretStore, succeed: true);
        var service = fixture.CreateService(
            new FakeGmailClient(),
            new FakeGraphClient(),
            oauthCredentialRevocationService: revocation);
        var account = fixture.NativeAccount("acct-private-removal", "Private Reader", "private@gmail.com", "gmail");
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Platform.SecretStore.SaveAsync(account.SecretName, "access-token", CancellationToken.None);
        await fixture.Store.UpsertAccountAsync(
            new MailAccount(account.AccountId, account.DisplayName, account.EmailAddress, MailProviderKind.Gmail, true),
            CancellationToken.None);
        await fixture.Store.UpsertContactsAsync(
            [new Contact("owned-private", "Private Contact", ["owned@example.com"], SourceAccountId: account.AccountId)],
            CancellationToken.None);
        var decisions = new ContactMergeResolutionStore(fixture.Platform);
        await decisions.KeepSeparateAsync(
            "private-resolution",
            [new Contact("owned-private", "Private Contact", ["owned@example.com"], SourceAccountId: account.AccountId)],
            "Private duplicate decision",
            CancellationToken.None);
        var path = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "contact-merge-resolutions.json");
        var envelope = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var ciphertext = envelope["ciphertext"]!.GetValue<string>();
        envelope["ciphertext"] = (ciphertext[0] == 'A' ? 'B' : 'A') + ciphertext[1..];
        var tampered = envelope.ToJsonString();
        await File.WriteAllTextAsync(path, tampered);

        var result = await service.RemoveAccountAsync(
            new AccountRemovalRequest(account.AccountId, KeepLocalMail: false),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("could not authenticate", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nothing was intentionally removed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(revocation.CredentialSecretName);
        Assert.Equal("access-token", await fixture.Platform.SecretStore.ReadAsync(account.SecretName, CancellationToken.None));
        Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        Assert.True(Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None)).IsEnabled);
        var contacts = await fixture.Store.ListContactsAsync(
            new ContactQuery(string.Empty, 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        Assert.Contains(contacts.Items, contact => contact.Id == "owned-private");
        Assert.Equal(tampered, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Failed_remote_oauth_revocation_restores_account_without_deleting_token()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var revocation = new FakeOAuthCredentialRevocationService(fixture.Platform.SecretStore, succeed: false);
        var service = fixture.CreateService(
            new FakeGmailClient(),
            new FakeGraphClient(),
            oauthCredentialRevocationService: revocation);
        var account = fixture.NativeAccount("acct-revoke-fail", "Keep Reader", "keep@gmail.com", "gmail");
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Platform.SecretStore.SaveAsync(account.SecretName, "access-token", CancellationToken.None);
        await fixture.Store.UpsertAccountAsync(
            new MailAccount(account.AccountId, account.DisplayName, account.EmailAddress, MailProviderKind.Gmail, true),
            CancellationToken.None);

        var result = await service.RemoveAccountAsync(
            new AccountRemovalRequest(account.AccountId, KeepLocalMail: false),
            CancellationToken.None);
        var restored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var local = Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None));

        Assert.False(result.Succeeded);
        Assert.Equal(account.Health, restored.Health);
        Assert.True(restored.SyncPolicy?.IsEnabled);
        Assert.True(local.IsEnabled);
        Assert.Equal("access-token", await fixture.Platform.SecretStore.ReadAsync(account.SecretName, CancellationToken.None));
    }

    [Fact]
    public async Task Sync_configured_accounts_uses_native_dispatch_for_gmail_accounts()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            Labels = [new GmailLabel("INBOX", "INBOX", "system", null)]
        };
        var service = fixture.CreateService(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-gmail", "Gmail Reader", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Platform.SecretStore.SaveAsync(account.SecretName, "gmail-access-token", CancellationToken.None);

        var result = await service.SyncConfiguredAccountsAsync(CancellationToken.None);

        Assert.Equal(1, result.AccountsAttempted);
        Assert.Equal(1, result.AccountsSynced);
        Assert.Empty(result.Errors);
        Assert.Equal(1, gmail.ListLabelsCalls);
        Assert.Equal("gmail-access-token", gmail.LastAccessToken);
        Assert.Equal(0, fixture.Imap.ListFoldersCalls);
    }

    [Fact]
    public async Task Account_settings_backup_round_trips_without_secret_material()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var account = fixture.NativeAccount("acct-gmail", "Gmail Reader", "reader@gmail.com", GmailProvider.Descriptor.Id) with
        {
            NotificationMode = NotificationAccountPolicy.Quiet,
            FocusNotificationMode = NotificationAccountPolicy.PriorityOnly
        };
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Platform.SecretStore.SaveAsync(account.SecretName, "gmail-access-token", CancellationToken.None);
        var backupPath = Path.Combine(fixture.Root, "account-settings-backup.json");
        var service = new AccountSettingsBackupService(fixture.Platform, fixture.Configuration);

        var exportResult = await service.ExportAsync(backupPath, CancellationToken.None);
        var exportedJson = await File.ReadAllTextAsync(backupPath, CancellationToken.None);

        Assert.Equal(1, exportResult.AccountCount);
        Assert.DoesNotContain(account.SecretName, exportedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("gmail-access-token", exportedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("secretName", exportedJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("credentialUserName", exportedJson, StringComparison.Ordinal);
        Assert.Contains(NotificationAccountPolicy.Quiet, exportedJson, StringComparison.Ordinal);
        Assert.Contains("focusNotificationMode", exportedJson, StringComparison.Ordinal);
        Assert.Contains(NotificationAccountPolicy.PriorityOnly, exportedJson, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(backupPath));
        }

        using var restoredFixture = await ProvisioningFixture.CreateAsync();
        var restoreService = new AccountSettingsBackupService(restoredFixture.Platform, restoredFixture.Configuration);
        var importResult = await restoreService.ImportAsync(backupPath, CancellationToken.None);
        var restored = Assert.Single(await restoredFixture.Configuration.ListAsync(CancellationToken.None));
        var restoredSecret = await restoredFixture.Platform.SecretStore.ReadAsync(restored.SecretName, CancellationToken.None);

        Assert.Equal(1, importResult.AccountCount);
        Assert.Equal(account.EmailAddress, restored.EmailAddress);
        Assert.Equal(account.ProviderProfileId, restored.ProviderProfileId);
        Assert.Equal(NotificationAccountPolicy.Quiet, restored.NotificationMode);
        Assert.Equal(NotificationAccountPolicy.PriorityOnly, restored.FocusNotificationMode);
        Assert.NotEqual(account.SecretName, restored.SecretName);
        Assert.Contains("reconnect", restored.SecretName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SyncHealthState.ManualActionRequired, restored.Health?.State);
        Assert.NotNull(restored.SyncHealthTimeline);
        Assert.Contains(restored.SyncHealthTimeline, item =>
            item.State == SyncHealthState.ManualActionRequired &&
            item.Summary.Contains("imported", StringComparison.OrdinalIgnoreCase));
        Assert.Null(restoredSecret);
    }

    [Fact]
    public async Task Schema_one_account_backup_imports_with_global_notification_mode()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var account = fixture.NativeAccount(
            "acct-legacy",
            "Legacy Reader",
            "legacy@gmail.com",
            GmailProvider.Descriptor.Id);
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        var backupPath = Path.Combine(fixture.Root, "legacy-account-settings-backup.json");
        var service = new AccountSettingsBackupService(fixture.Platform, fixture.Configuration);
        await service.ExportAsync(backupPath, CancellationToken.None);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(backupPath))!.AsObject();
        document["schemaVersion"] = 1;
        foreach (var item in document["accounts"]!.AsArray())
        {
            var accountObject = item!.AsObject();
            accountObject.Remove("notificationMode");
            accountObject.Remove("focusNotificationMode");
        }

        await File.WriteAllTextAsync(backupPath, document.ToJsonString());

        using var restoredFixture = await ProvisioningFixture.CreateAsync();
        var restoreService = new AccountSettingsBackupService(restoredFixture.Platform, restoredFixture.Configuration);
        await restoreService.ImportAsync(backupPath, CancellationToken.None);
        var restored = Assert.Single(await restoredFixture.Configuration.ListAsync(CancellationToken.None));

        Assert.Equal(NotificationAccountPolicy.UseGlobal, restored.NotificationMode);
        Assert.Equal(NotificationAccountPolicy.UseGlobal, restored.FocusNotificationMode);
    }

    [Fact]
    public async Task Schema_two_account_backup_keeps_normal_mode_and_migrates_focus_mode_to_global()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var account = fixture.NativeAccount(
            "acct-schema-two",
            "Schema Two Reader",
            "schema-two@gmail.com",
            GmailProvider.Descriptor.Id) with
        {
            NotificationMode = NotificationAccountPolicy.Quiet,
            FocusNotificationMode = NotificationAccountPolicy.PriorityOnly
        };
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        var backupPath = Path.Combine(fixture.Root, "schema-two-account-settings-backup.json");
        var service = new AccountSettingsBackupService(fixture.Platform, fixture.Configuration);
        await service.ExportAsync(backupPath, CancellationToken.None);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(backupPath))!.AsObject();
        document["schemaVersion"] = 2;
        foreach (var item in document["accounts"]!.AsArray())
        {
            item!.AsObject().Remove("focusNotificationMode");
        }

        await File.WriteAllTextAsync(backupPath, document.ToJsonString());

        using var restoredFixture = await ProvisioningFixture.CreateAsync();
        var restoreService = new AccountSettingsBackupService(restoredFixture.Platform, restoredFixture.Configuration);
        await restoreService.ImportAsync(backupPath, CancellationToken.None);
        var restored = Assert.Single(await restoredFixture.Configuration.ListAsync(CancellationToken.None));

        Assert.Equal(NotificationAccountPolicy.Quiet, restored.NotificationMode);
        Assert.Equal(NotificationAccountPolicy.UseGlobal, restored.FocusNotificationMode);
    }

    [Fact]
    public async Task Reconnect_account_updates_existing_secret_and_records_health_timeline()
    {
        using var fixture = await ProvisioningFixture.CreateAsync();
        var service = fixture.CreateService(new FakeGmailClient(), new FakeGraphClient());
        var account = fixture.NativeAccount("acct-gmail", "Gmail Reader", "reader@gmail.com", GmailProvider.Descriptor.Id) with
        {
            Health = new SyncHealth(
                SyncHealthState.AuthExpired,
                LastSuccessfulSync: null,
                LastAttemptAt: DateTimeOffset.UtcNow.AddMinutes(-5),
                UserAction: "Sign in again.",
                LastError: "Missing OAuth token",
                RetryStatus: "Reconnect before retrying.",
                ConsecutiveFailureCount: 2)
        };
        await fixture.Configuration.SaveAsync(account, CancellationToken.None);
        await fixture.Platform.SecretStore.SaveAsync(account.SecretName, "old-token", CancellationToken.None);

        var result = await service.ReconnectAsync(
            new AccountReconnectRequest(account.AccountId, "reader@gmail.com", "new-token"),
            CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var secret = await fixture.Platform.SecretStore.ReadAsync(account.SecretName, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("new-token", secret);
        Assert.Equal(SyncHealthState.Ready, stored.Health?.State);
        Assert.Equal(0, stored.Health?.ConsecutiveFailureCount);
        Assert.Contains("Ready to retry", stored.Health?.RetryStatus);
        Assert.NotNull(stored.SyncHealthTimeline);
        Assert.Contains(stored.SyncHealthTimeline, item =>
            item.State == SyncHealthState.Ready &&
            item.Summary.Contains("credential", StringComparison.OrdinalIgnoreCase));
    }

    private static CalendarEvent AccountEvent(string id, string summary, string? sourceAccountId) =>
        new(
            id,
            ExternalUid: $"provider-{id}",
            Summary: summary,
            StartsAt: DateTimeOffset.Parse("2026-07-13T09:00:00Z"),
            EndsAt: DateTimeOffset.Parse("2026-07-13T10:00:00Z"),
            Location: null,
            OrganizerEmail: "organizer@example.com",
            AttendeeEmails: [],
            SourceAccountId: sourceAccountId);

    private sealed class ProvisioningFixture : IDisposable
    {
        private ProvisioningFixture(
            string root,
            LocalDevelopmentPlatformServices platform,
            SqliteLocalMailStore store,
            AccountConfigurationStore configuration,
            FakeImapGateway imap)
        {
            Root = root;
            Platform = platform;
            Store = store;
            Configuration = configuration;
            Imap = imap;
        }

        public string Root { get; }

        public LocalDevelopmentPlatformServices Platform { get; }

        public SqliteLocalMailStore Store { get; }

        public AccountConfigurationStore Configuration { get; }

        public FakeImapGateway Imap { get; }

        public static async Task<ProvisioningFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-native-provisioning-tests-").FullName;
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            await store.InitializeAsync(CancellationToken.None);

            return new ProvisioningFixture(
                root,
                platform,
                store,
                new AccountConfigurationStore(platform),
                new FakeImapGateway());
        }

        public AccountSetupService CreateService(
            FakeGmailClient gmail,
            FakeGraphClient graph,
            IOAuthAuthorizationService? oauthAuthorizationService = null,
            IOAuthCredentialRevocationService? oauthCredentialRevocationService = null,
            IContactProviderPhotoService? contactProviderPhotoService = null)
        {
            var imapSmtpSyncService = new ImapSmtpSyncService(
                Imap,
                new FakeSmtpGateway(),
                new FakePop3Gateway(),
                Store,
                Platform.SecretStore);
            var gmailSyncService = new GmailSyncService(gmail, Store, Platform.SecretStore);
            var graphSyncService = new GraphMailSyncService(graph, Store, Platform.SecretStore);
            var syncCoordinator = new BackgroundSyncCoordinator(
                Configuration,
                imapSmtpSyncService,
                gmailSyncService,
                graphSyncService);

            return new AccountSetupService(
                Platform,
                Configuration,
                imapSmtpSyncService,
                gmailSyncService,
                graphSyncService,
                syncCoordinator,
                oauthAuthorizationService,
                Store,
                oauthCredentialRevocationService,
                contactProviderPhotoService,
                new ContactMergeResolutionStore(Platform));
        }

        public StoredImapSmtpAccount NativeAccount(
            string accountId,
            string displayName,
            string emailAddress,
            string providerProfileId) =>
            new(
                AccountId: accountId,
                DisplayName: displayName,
                EmailAddress: emailAddress,
                ProviderProfileId: providerProfileId,
                ImapHost: string.Empty,
                ImapPort: 0,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: string.Empty,
                SmtpPort: 0,
                SmtpSecurity: MailTransportSecurity.SslTls,
                AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                CredentialUserName: emailAddress,
                SecretName: $"mail.account.{accountId}.oauth",
                MaxMessagesPerFolder: 25,
                DownloadBodies: false,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
                {
                    HeaderBatchSize = 25,
                    BodyDownloadLimitPerFolder = 0,
                    DownloadBodies = false
                },
                Health: ProductionDefaults.NotConfiguredHealth,
                Identities:
                [
                    new MailIdentity(
                        Id: $"{accountId}:primary",
                        AccountId: accountId,
                        EmailAddress: emailAddress,
                        DisplayName: displayName,
                        SignatureHtml: null)
                ],
                Aliases: []);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeOAuthAuthorizationService(
        ISecretStore secretStore,
        bool succeed,
        string? accessToken) : IOAuthAuthorizationService
    {
        public OAuthAuthorizationRequest? LastRequest { get; private set; }

        public async Task<OAuthAuthorizationResult> AuthorizeAsync(
            OAuthAuthorizationRequest request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (!succeed)
            {
                return new OAuthAuthorizationResult(
                    false,
                    null,
                    null,
                    null,
                    "Google sign-in was cancelled.",
                    []);
            }

            await secretStore.SaveAsync(request.CredentialSecretName, accessToken!, cancellationToken);
            return new OAuthAuthorizationResult(
                true,
                request.CredentialSecretName,
                $"{request.CredentialSecretName}.refresh",
                DateTimeOffset.UtcNow.AddHours(1),
                null,
                request.Scopes);
        }
    }

    private sealed class FakeOAuthCredentialRevocationService(
        ISecretStore secretStore,
        bool succeed) : IOAuthCredentialRevocationService
    {
        public string? CredentialSecretName { get; private set; }

        public async Task<OAuthCredentialRevocationResult> RevokeAsync(
            string providerId,
            string credentialSecretName,
            CancellationToken cancellationToken)
        {
            CredentialSecretName = credentialSecretName;
            if (!succeed)
            {
                return new OAuthCredentialRevocationResult(
                    false,
                    true,
                    false,
                    "Google did not confirm revocation. Tapal kept the local session.");
            }

            await secretStore.DeleteAsync(credentialSecretName, cancellationToken);
            return new OAuthCredentialRevocationResult(
                true,
                true,
                true,
                "Provider access revoked.");
        }
    }

    private sealed class RecordingContactProviderPhotoService : IContactProviderPhotoService
    {
        public string? PrunedAccountId { get; private set; }

        public Task<ContactProviderPhotoResult> CacheProviderPhotoAsync(
            Contact contact,
            StoredImapSmtpAccount account,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public bool IsCachedProviderPhotoUri(string? photoUri) => false;

        public Task<ContactProviderPhotoPruneResult> PruneExpiredCachedPhotosAsync(
            TimeSpan maxAge,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ContactProviderPhotoPruneResult(0, 0));

        public Task<ContactProviderPhotoPruneResult> PruneAccountCachedPhotosAsync(
            string accountId,
            CancellationToken cancellationToken)
        {
            PrunedAccountId = accountId;
            return Task.FromResult(new ContactProviderPhotoPruneResult(0, 0));
        }
    }

    private sealed class FakeGmailClient : IGmailApiClient
    {
        public IReadOnlyList<GmailLabel> Labels { get; init; } = [];

        public string? LastAccessToken { get; private set; }

        public int ListLabelsCalls { get; private set; }

        public Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(
            GmailAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken)
        {
            ListLabelsCalls++;
            LastAccessToken = accessToken;
            return Task.FromResult(Labels);
        }

        public Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
            GmailAccountSettings settings,
            string accessToken,
            string labelId,
            int limit,
            string? searchQuery,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GmailMessageSummary>>([]);

        public Task<GmailMessage?> GetMessageAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<GmailMessage?>(null);

        public Task<GmailSendResult> SendAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GmailSendResult(true, "sent-gmail", DateTimeOffset.UtcNow));

        public Task<string> CreateDraftAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult("draft-gmail");

        public Task ModifyLabelsAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailLabelMutation mutation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task TrashAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeGraphClient : IGraphMailClient
    {
        public IReadOnlyList<GraphMailFolder> Folders { get; init; } = [];

        public string? LastAccessToken { get; private set; }

        public Task<IReadOnlyList<GraphMailFolder>> ListFoldersAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken)
        {
            LastAccessToken = accessToken;
            return Task.FromResult(Folders);
        }

        public Task<IReadOnlyList<GraphCategory>> ListCategoriesAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GraphCategory>>([]);

        public Task<IReadOnlyList<GraphMessageSummary>> ListMessagesAsync(
            GraphAccountSettings settings,
            string accessToken,
            string folderId,
            int limit,
            GraphMessageQuery? query,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GraphMessageSummary>>([]);

        public Task<GraphMessage?> GetMessageAsync(
            GraphAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<GraphMessage?>(null);

        public Task<GraphSendResult> SendAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GraphSendResult(true, "sent-graph", DateTimeOffset.UtcNow));

        public Task<string> CreateDraftAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult("draft-graph");

        public Task MoveAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphMoveOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDeleteOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetReadAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphReadOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetFlagAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphFlagOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetCategoriesAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphCategoryUpdateOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeImapGateway : IImapGateway
    {
        public int ListFoldersCalls { get; private set; }

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            CancellationToken cancellationToken)
        {
            ListFoldersCalls++;
            return Task.FromResult<IReadOnlyList<RemoteMailFolder>>([]);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            RemoteMessageSearchQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<RemoteMessage?> FetchMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            string providerMessageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<RemoteMessage?>(null);

        public Task SaveDraftAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest draft,
            string draftsFolderProviderPath,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task MoveMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            string destinationFolderProviderPath,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool permanent,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetMessageFlagsAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool? isRead,
            bool? isFlagged,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeSmtpGateway : ISmtpGateway
    {
        public Task<SendMailResult> SendAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SendMailResult(true, "sent-imap", DateTimeOffset.UtcNow));
    }

    private sealed class FakePop3Gateway : IPop3Gateway
    {
        public Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>([]);
    }
}
