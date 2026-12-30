using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Imap;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitImapGateway : IImapRawMimeGateway
{
    public Task<ImapRawMimeContent> FetchRawMimeAsync(ImapSmtpAccountSettings settings, string secret,
        RemoteMessageLocation expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.Imap is null) throw new InvalidOperationException("IMAP endpoint is not configured.");
        ValidateRawMailboxPath(expected.FolderProviderPath);
        if (expected.UidValidity is not > 0 || expected.ProviderMessageId is null ||
            expected.ProviderMessageId.Length is 0 or > 10 ||
            !uint.TryParse(expected.ProviderMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
            uid == 0 || uid.ToString(CultureInfo.InvariantCulture) != expected.ProviderMessageId)
            throw new ArgumentException("Raw IMAP acquisition requires a canonical positive UID and UIDVALIDITY.", nameof(expected));
        var location = expected with { };
        return FetchRawMimeCoreAsync(settings, secret, location, new UniqueId(uid), cancellationToken);
    }

    private async Task<ImapRawMimeContent> FetchRawMimeCoreAsync(ImapSmtpAccountSettings settings,
        string secret, RemoteMessageLocation expected, UniqueId uid, CancellationToken ct)
    {
        ImapClient? client = null;
        Stream? source = null;
        byte[]? bytes = null;
        Exception? failure = null;
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                client = CreateImapClient(settings.Imap!);
                await ConnectAndAuthenticateAsync(client, settings, secret, ct).ConfigureAwait(false);
                var folder = await client.GetFolderAsync(expected.FolderProviderPath, ct).ConfigureAwait(false);
                await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
                RequireRawUidValidity(folder, expected);
                try
                {
                    source = await folder.GetStreamAsync(uid, ct).ConfigureAwait(false);
                }
                catch (MessageNotFoundException)
                {
                    throw new ProviderMessageNotFoundException("imap-smtp", "The mail server");
                }
                bytes = await MailKitRawMessageCapture.ReadAsync(source,
                    ImapRawMimeContent.MaximumRawBytes, ct).ConfigureAwait(false);
                RequireRawUidValidity(folder, expected);
                ct.ThrowIfCancellationRequested();

                // Take ownership out of the cleanup slot before disposal: a
                // throwing Dispose must not result in a second disposal attempt.
                var completedSource = source;
                source = null;
                await completedSource.DisposeAsync().ConfigureAwait(false);
                await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }
            finally
            {
                // All cleanup is awaited/finished here. An original acquisition,
                // epoch or disconnect failure takes priority over cleanup errors.
                if (source is not null)
                {
                    try { await source.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { failure ??= error; }
                }
                if (client is not null)
                {
                    try { client.Dispose(); }
                    catch (Exception error) { failure ??= error; }
                }
            }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            ct.ThrowIfCancellationRequested();
            if (bytes is null) throw new InvalidDataException("The IMAP raw message stream was not captured.");
            var result = new ImapRawMimeContent(expected, bytes);
            bytes = null;
            return result;
        }
        finally
        {
            // Ownership transfers only after stream/client cleanup completes.
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void RequireRawUidValidity(IMailFolder folder, RemoteMessageLocation expected)
    {
        if (expected.UidValidity is not > 0 || folder.UidValidity != expected.UidValidity.Value)
            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
    }

    private static void ValidateRawMailboxPath(string? value)
    {
        if (value is null || value.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("The IMAP mailbox path is missing or exceeds the supported bound.");
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index])) throw new ArgumentException("The IMAP mailbox path contains an unsupported character.");
            if (char.IsHighSurrogate(value[index]))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                    throw new ArgumentException("The IMAP mailbox path contains invalid Unicode.");
            }
            else if (char.IsLowSurrogate(value[index]))
                throw new ArgumentException("The IMAP mailbox path contains invalid Unicode.");
        }
    }
}
