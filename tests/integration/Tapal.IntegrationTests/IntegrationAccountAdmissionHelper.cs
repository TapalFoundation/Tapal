// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using MimeKit;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

internal static class IntegrationAccountAdmissionHelper
{
    public static async Task<(AccountConfigurationStore ConfigStore, ImapSmtpAccountSettings AdmittedSettings)> ProvisionImapAccountAsync(
        IPlatformServices platform,
        SqliteLocalMailStore store,
        ImapSmtpAccountSettings settings,
        string? secretValue = null,
        AccountConfigurationStore? existingConfigStore = null,
        SyncHealth? health = null,
        CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        if (secretValue is not null)
        {
            await platform.SecretStore.SaveAsync(settings.Credential.SecretName, secretValue, cancellationToken);
        }

        var configStore = existingConfigStore ?? new AccountConfigurationStore(platform, store);
        StoredImapSmtpAccount provisioned;
        await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(settings.AccountId, cancellationToken))
        {
            var draft = new StoredImapSmtpAccount(
                AccountId: settings.AccountId,
                DisplayName: settings.DisplayName,
                EmailAddress: settings.EmailAddress,
                ProviderProfileId: "imap-smtp",
                ImapHost: settings.Imap?.Host ?? string.Empty,
                ImapPort: settings.Imap?.Port ?? 0,
                ImapSecurity: settings.Imap?.Security ?? MailTransportSecurity.None,
                SmtpHost: settings.Smtp?.Host ?? string.Empty,
                SmtpPort: settings.Smtp?.Port ?? 0,
                SmtpSecurity: settings.Smtp?.Security ?? MailTransportSecurity.None,
                AuthenticationKind: settings.Credential.Kind,
                CredentialUserName: settings.Credential.UserName,
                SecretName: settings.Credential.SecretName,
                MaxMessagesPerFolder: settings.MaxMessagesPerFolder,
                DownloadBodies: true,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
                Health: health)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };

            using var scope = await configStore.BeginImapProvisioningAsync(draft, owner, cancellationToken);
            provisioned = scope.Account;
            await configStore.SaveAsync(provisioned, cancellationToken, owner);
        }

        await store.UpsertAccountAsync(
            new MailAccount(
                settings.AccountId,
                settings.DisplayName,
                settings.EmailAddress,
                MailProviderKind.ImapSmtp,
                IsEnabled: true)
            {
                AccountIncarnationId = provisioned.AccountIncarnationId
            },
            cancellationToken);

        return (configStore, settings with
        {
            WriterGeneration = provisioned.WriterGeneration,
            AccountIncarnationId = provisioned.AccountIncarnationId
        });
    }

    public static async Task<(AccountConfigurationStore ConfigStore, GmailAccountSettings AdmittedSettings)> ProvisionGmailAccountAsync(
        IPlatformServices platform,
        SqliteLocalMailStore store,
        GmailAccountSettings settings,
        GoogleOAuthPrincipal? principal = null,
        string? secretValue = null,
        AccountConfigurationStore? existingConfigStore = null,
        SyncHealth? health = null,
        CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        if (secretValue is not null)
        {
            await platform.SecretStore.SaveAsync(settings.CredentialSecretName, secretValue, cancellationToken);
        }

        var resolvedPrincipal = principal ?? new GoogleOAuthPrincipal(
            GoogleOAuthPrincipal.CanonicalIssuer,
            $"google-sub-{settings.AccountId}");
        var configStore = existingConfigStore ?? new AccountConfigurationStore(platform, store);
        StoredImapSmtpAccount provisioned;
        await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(settings.AccountId, cancellationToken))
        {
            var draft = new StoredImapSmtpAccount(
                AccountId: settings.AccountId,
                DisplayName: settings.DisplayName,
                EmailAddress: settings.EmailAddress,
                ProviderProfileId: GmailProvider.Descriptor.Id,
                ImapHost: string.Empty,
                ImapPort: 0,
                ImapSecurity: MailTransportSecurity.None,
                SmtpHost: string.Empty,
                SmtpPort: 0,
                SmtpSecurity: MailTransportSecurity.None,
                AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                CredentialUserName: settings.EmailAddress,
                SecretName: settings.CredentialSecretName,
                MaxMessagesPerFolder: settings.MaxMessagesPerLabel,
                DownloadBodies: true,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
                Health: health)
            {
                GooglePrincipal = resolvedPrincipal,
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };

            using var scope = await configStore.BeginGmailProvisioningAsync(draft, owner, cancellationToken);
            provisioned = scope.Account;
            await configStore.SaveAsync(provisioned, cancellationToken, owner);
        }

        await store.UpsertAccountAsync(
            new MailAccount(
                settings.AccountId,
                settings.DisplayName,
                settings.EmailAddress,
                MailProviderKind.Gmail,
                IsEnabled: true)
            {
                AccountIncarnationId = provisioned.AccountIncarnationId
            },
            cancellationToken);

        return (configStore, settings with
        {
            AccountIncarnationId = provisioned.AccountIncarnationId,
            GooglePrincipal = resolvedPrincipal,
            WriterGeneration = provisioned.WriterGeneration
        });
    }

    public static async Task<(AccountConfigurationStore ConfigStore, GraphAccountSettings AdmittedSettings)> ProvisionGraphAccountAsync(
        IPlatformServices platform,
        SqliteLocalMailStore store,
        GraphAccountSettings settings,
        MicrosoftOAuthPrincipal? principal = null,
        string? secretValue = null,
        AccountConfigurationStore? existingConfigStore = null,
        SyncHealth? health = null,
        CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        if (secretValue is not null)
        {
            await platform.SecretStore.SaveAsync(settings.CredentialSecretName, secretValue, cancellationToken);
        }

        var resolvedPrincipal = principal ?? new MicrosoftOAuthPrincipal(
            "tenant-test",
            $"oid-{settings.AccountId}",
            "https://login.microsoftonline.com/tenant-test/v2.0",
            $"pairwise-{settings.AccountId}");
        var configStore = existingConfigStore ?? new AccountConfigurationStore(platform, store);
        StoredImapSmtpAccount provisioned;
        await using (var owner = await configStore.AcquireAccountSyncLeaseAsync(settings.AccountId, cancellationToken))
        {
            var draft = new StoredImapSmtpAccount(
                AccountId: settings.AccountId,
                DisplayName: settings.DisplayName,
                EmailAddress: settings.EmailAddress,
                ProviderProfileId: GraphProvider.Descriptor.Id,
                ImapHost: string.Empty,
                ImapPort: 0,
                ImapSecurity: MailTransportSecurity.None,
                SmtpHost: string.Empty,
                SmtpPort: 0,
                SmtpSecurity: MailTransportSecurity.None,
                AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                CredentialUserName: settings.EmailAddress,
                SecretName: settings.CredentialSecretName,
                MaxMessagesPerFolder: settings.MaxMessagesPerFolder,
                DownloadBodies: true,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
                {
                    HeaderBatchSize = Math.Clamp(settings.MaxMessagesPerFolder, 25, 1000)
                },
                Health: health)
            {
                MicrosoftPrincipal = resolvedPrincipal,
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };

            using var scope = await configStore.BeginGraphProvisioningAsync(draft, owner, cancellationToken);
            provisioned = scope.Account;
            await configStore.SaveAsync(provisioned, cancellationToken, owner);
        }

        await store.UpsertAccountAsync(
            new MailAccount(
                settings.AccountId,
                settings.DisplayName,
                settings.EmailAddress,
                MailProviderKind.MicrosoftGraph,
                IsEnabled: true)
            {
                AccountIncarnationId = provisioned.AccountIncarnationId
            },
            cancellationToken);

        return (configStore, settings with
        {
            AccountIncarnationId = provisioned.AccountIncarnationId,
            MicrosoftPrincipal = resolvedPrincipal,
            WriterGeneration = provisioned.WriterGeneration
        });
    }

    public static async Task<QueuedMailOperation> EnqueueAdmittedAsync(
        AccountConfigurationStore configStore,
        SqliteLocalMailStore store,
        QueuedMailOperation operation,
        CancellationToken cancellationToken = default)
    {
        var selection = await configStore.CaptureCurrentSelectionAsync(operation.AccountId, cancellationToken);
        await using var admission = await configStore.AcquireSameSelectedAdmissionAsync(selection, cancellationToken);
        var admittedOperation = operation with { CreationIdentity = admission.Identity };
        return await store.EnqueueOperationAsync(admittedOperation, admission, cancellationToken);
    }

    public static async Task<bool> RetryReviewedOperationAsync(
        SqliteLocalMailStore store,
        string operationId,
        CancellationToken cancellationToken = default)
    {
        var summaries = await store.ListQueuedOperationSummariesAsync(250, cancellationToken);
        var selected = summaries.First(summary => string.Equals(summary.Id, operationId, StringComparison.Ordinal));
        var decision = new ReviewedOperationRetryDecision(
            OperationId: selected.Id,
            AccountId: selected.AccountId,
            Kind: selected.Kind,
            ReviewGeneration: selected.ReviewGeneration,
            ObservedMessageId: selected.MessageId,
            ObservedAttemptCount: selected.AttemptCount,
            ObservedLastAttemptAt: selected.LastAttemptAt,
            ObservedErrorPreview: selected.LastError,
            ObservedErrorWasTruncated: selected.ErrorWasTruncated,
            ConfirmedAt: DateTimeOffset.UtcNow);
        return await store.RetryOperationAfterUserReviewAsync(decision, cancellationToken);
    }

    public static byte[] BuildRawMimeBytes(
        string from,
        string to,
        string subject,
        string bodyText,
        params (string FileName, string ContentType, byte[] Content)[] attachments)
    {
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        var builder = new BodyBuilder
        {
            TextBody = bodyText
        };
        foreach (var (fileName, contentType, content) in attachments)
        {
            builder.Attachments.Add(fileName, content, ContentType.Parse(contentType));
        }

        message.Body = builder.ToMessageBody();
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }
}
