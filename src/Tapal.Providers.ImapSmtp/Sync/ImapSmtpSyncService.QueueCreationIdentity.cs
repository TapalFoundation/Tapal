using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed partial class ImapSmtpSyncService
{
    private async Task<QueuedMailOperation> EnqueueBoundQueueOperationAsync(
        ImapSmtpAccountSettings settings, QueuedMailOperation queued, CancellationToken cancellationToken)
    {
        // One admission acquisition owns the account writer from current
        // configuration verification through the generic queue commit.
        if (accountWriterAdmission is not IRetainedQueueCreationIdentityIssuer issuer)
            throw new InvalidOperationException(
                "IMAP queue creation requires a retained current-account admission.");
        var identity = CreateImapQueueCreationIdentity(settings);
        await using var admission = await issuer.AcquireSameCurrentAdmissionAsync(
            identity, settings.Credential.SecretName, settings.WriterGeneration,
            cancellationToken);
        return await store.EnqueueOperationAsync(
            queued with { CreationIdentity = admission.Identity }, admission, cancellationToken);
    }

    private static void RequireImapQueueCreationIdentity(
        ImapSmtpAccountSettings settings, QueuedMailOperation operation)
    {
        QueueCreationIdentity expected;
        try { expected = CreateImapQueueCreationIdentity(settings); }
        catch (ArgumentException) { throw new OperationReplayLeaseLostException(operation.Id); }
        catch (InvalidOperationException) { throw new OperationReplayLeaseLostException(operation.Id); }
        if (operation.CreationIdentity is null || operation.CreationIdentity != expected ||
            !string.Equals(operation.AccountId, expected.AccountId, StringComparison.Ordinal))
            throw new OperationReplayLeaseLostException(operation.Id);
    }

    private static QueueCreationIdentity CreateImapQueueCreationIdentity(ImapSmtpAccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsCanonicalGeneration(settings.AccountIncarnationId) ||
            !IsCanonicalGeneration(settings.WriterGeneration) ||
            settings.PreferPop3Import || settings.Pop3 is not null ||
            settings.Credential is null ||
            !BoundText(settings.AccountId, 4096) ||
            !BoundText(settings.EmailAddress, 4096) ||
            !BoundText(settings.Credential.UserName, 4096) ||
            settings.Imap is null && settings.Smtp is null)
            throw new InvalidOperationException("The current IMAP queue creation identity is unavailable.");
        return new QueueCreationIdentity(settings.AccountId, settings.AccountIncarnationId!,
            MailProviderKind.ImapSmtp, settings.EmailAddress,
            ImapWriterGeneration: settings.WriterGeneration,
            ImapAuthorityDigest: ImapQueueAuthorityDigest(settings));
    }

    private static bool IsCanonicalGeneration(string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);

    private static bool BoundText(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit &&
        value.All(character => !char.IsControl(character) && !char.IsSurrogate(character));

    // A length-prefixed, local configuration fingerprint. It does not establish
    // a remote login principal; the retained writer and current configuration
    // admission must be paired with the SQL account/incarnation check.
    private static string ImapQueueAuthorityDigest(ImapSmtpAccountSettings settings)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true), leaveOpen: true))
        {
            writer.Write("tapal-imap-queue-authority-v1");
            writer.Write(settings.Credential.Kind.ToString());
            writer.Write(settings.Credential.UserName);
            WriteEndpoint(writer, settings.Imap);
            WriteEndpoint(writer, settings.Smtp);
            WriteEndpoint(writer, settings.Pop3);
            writer.Write(settings.PreferPop3Import);
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))))
            .ToLowerInvariant();
    }

    private static void WriteEndpoint(BinaryWriter writer, MailServerEndpoint? endpoint)
    {
        writer.Write(endpoint is not null);
        if (endpoint is null) return;
        if (!BoundText(endpoint.Host, 255) || endpoint.Port is < 1 or > 65535 ||
            !Enum.IsDefined(endpoint.Security))
            throw new InvalidOperationException("The IMAP queue endpoint authority is unavailable.");
        writer.Write(endpoint.Host);
        writer.Write(endpoint.Port);
        writer.Write(endpoint.Security.ToString());
    }
}
