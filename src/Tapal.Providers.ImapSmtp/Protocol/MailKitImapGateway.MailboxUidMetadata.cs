// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Innvt.Framework.Core.Lifetime;
using MailKit;
using MailKit.Net.Imap;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.Shared;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitImapGateway : IImapMailboxUidMetadataGateway
{
    public Task<ImapMailboxUidMetadataPair> ObserveMailboxUidMetadataAsync(
        ImapSmtpAccountSettings settings, string secret,
        string sourceFolderProviderPath, string destinationFolderProviderPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(settings.Credential);
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.Imap is null)
            throw new InvalidOperationException("Mailbox metadata requires an IMAP endpoint.");

        // Reuse the original linked account admission (4096 scalar UTF16
        // characters) and raw-mailbox path admission (4096 each). All three
        // immutable strings are admitted before any client or output factory.
        var accountId = settings.AccountId;
        OutboundQueuePayloadAdmission.AdmitAccountId(accountId, cancellationToken);
        ValidateRawMailboxPath(sourceFolderProviderPath);
        ValidateRawMailboxPath(destinationFolderProviderPath);
        if (string.Equals(sourceFolderProviderPath, destinationFolderProviderPath, StringComparison.Ordinal))
            throw new ArgumentException("Choose distinct source and destination mailboxes.", nameof(destinationFolderProviderPath));
        cancellationToken.ThrowIfCancellationRequested();
        return ObserveMailboxUidMetadataCoreAsync(settings, secret, accountId,
            sourceFolderProviderPath, destinationFolderProviderPath, cancellationToken);
    }

    private async Task<ImapMailboxUidMetadataPair> ObserveMailboxUidMetadataCoreAsync(
        ImapSmtpAccountSettings settings, string secret, string accountId,
        string sourcePath, string destinationPath, CancellationToken token)
    {
        // One original task retains the actual client and callbacks through
        // retirement. Later cleanup never replaces the first raw body failure.
        var first = new OperationLocalExceptionKeeper();
        // One body error plus at most six removal and one Dispose errors.
        // Preallocate the seven extra-reference slots before provider entry.
        var additionalFailures = new List<Exception>(7);
        ImapClient? client = null;
        IMailFolder? source = null;
        IMailFolder? destination = null;
        (uint UidValidity, uint UidNext) sourceState = default;
        (uint UidValidity, uint UidNext) destinationState = default;
        var metadataChanged = 0;
        void MetadataChanged(object? sender, EventArgs args) =>
            Interlocked.Exchange(ref metadataChanged, 1);

        try
        {
            token.ThrowIfCancellationRequested();
            client = CreateImapClient(settings.Imap!);
            await ConnectAndAuthenticateAsync(client, settings, secret, token).ConfigureAwait(false);
            sourceState = await ObserveOneMailboxAsync(sourcePath, sourceSlot: true).ConfigureAwait(false);
            destinationState = await ObserveOneMailboxAsync(destinationPath, sourceSlot: false).ConfigureAwait(false);

            // STATUS requires the folders to be unselected. Keep the initial
            // lower bounds: arrivals may increase UIDNEXT during this pair.
            await source!.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext, token).ConfigureAwait(false);
            RequireObservedState(source!, sourcePath, sourceState);
            await destination!.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext, token).ConfigureAwait(false);
            RequireObservedState(destination!, destinationPath, destinationState);
            await client.DisconnectAsync(true, token).ConfigureAwait(false);
        }
        catch (Exception error) { RetainFailure(error); }
        finally
        {
            RetireMetadataHandlers(destination);
            if (!ReferenceEquals(source, destination)) RetireMetadataHandlers(source);
            if (client is not null)
            {
                try { client.Dispose(); }
                catch (Exception error) { RetainFailure(error); }
            }
        }

        // A change observed while LOGOUT/retirement was settling also refuses
        // the pair; an earlier raw operation/cleanup error still stays first.
        if (first.FirstFailure is null && Volatile.Read(ref metadataChanged) != 0)
            RetainFailure(MailboxUidObservationChanged());
        if (first.FirstFailure is { } failure)
        {
            if (additionalFailures.Count != 0)
            {
                // Aggregation allocates only after all physical cleanup. Keep
                // the exact raw first reference and every later observation.
                var failures = new Exception[additionalFailures.Count + 1];
                failures[0] = failure;
                additionalFailures.CopyTo(failures, 1);
                throw new AggregateException("The mailbox metadata operation or its cleanup failed.", failures);
            }
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
        token.ThrowIfCancellationRequested();
        // Fixed output: two descriptors + one pair, no arrays or copied text.
        // At most 3*4096 UTF16 units (24576 string-payload bytes) are referenced.
        // This is not a MailKit parser/native-memory or network-time guarantee.
        return new ImapMailboxUidMetadataPair(accountId,
            new ImapMailboxUidMetadata(sourcePath, sourceState.UidValidity, sourceState.UidNext),
            new ImapMailboxUidMetadata(destinationPath, destinationState.UidValidity, destinationState.UidNext));

        async Task<(uint UidValidity, uint UidNext)> ObserveOneMailboxAsync(string path, bool sourceSlot)
        {
            var folder = await client!.GetFolderAsync(path, token).ConfigureAwait(false);
            // Store the actual folder before Open or callback registration can
            // fail, so the outer original cleanup still reaches this resource.
            if (sourceSlot) source = folder; else destination = folder;
            await folder.OpenAsync(FolderAccess.ReadOnly, token).ConfigureAwait(false);
            var initial = CaptureExactMailboxUidMetadata(folder, path);
            folder.UidValidityChanged += MetadataChanged;
            folder.Renamed += MetadataChanged;
            folder.Deleted += MetadataChanged;
            await folder.CloseAsync(false, token).ConfigureAwait(false);
            await folder.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext, token).ConfigureAwait(false);
            RequireObservedState(folder, path, initial);
            return initial;
        }

        void RequireObservedState(IMailFolder folder, string path, (uint UidValidity, uint UidNext) initial) =>
            RequireExactMailboxUidMetadata(folder, path, initial.UidValidity, initial.UidNext,
                Volatile.Read(ref metadataChanged) != 0);

        void RetainFailure(Exception error)
        {
            // Only this original task's sequential body/cleanup catches call
            // here; the metadata callback only sets its Interlocked flag.
            // Do not deduplicate repeated observations of the same exception.
            if (first.FirstFailure is null) first.RetainFirst(error);
            else additionalFailures.Add(error);
        }

        void RetireMetadataHandlers(IMailFolder? folder)
        {
            if (folder is null) return;
            // Removal is safe even when an earlier registration did not return.
            // Attempt all three actual removals before the client is disposed.
            try { folder.UidValidityChanged -= MetadataChanged; }
            catch (Exception error) { RetainFailure(error); }
            try { folder.Renamed -= MetadataChanged; }
            catch (Exception error) { RetainFailure(error); }
            try { folder.Deleted -= MetadataChanged; }
            catch (Exception error) { RetainFailure(error); }
        }
    }

    // These pure checks are shared only with the existing UID-page owner.
    // They do no IO, parse no protocol and acquire no account/profile authority.
    private static (uint UidValidity, uint UidNext) CaptureExactMailboxUidMetadata(
        IMailFolder folder, string exactPath)
    {
        if (!string.Equals(folder.FullName, exactPath, StringComparison.Ordinal)) throw MailboxUidObservationChanged();
        var epoch = folder.UidValidity;
        var next = folder.UidNext;
        if (epoch == 0 || next is not { IsValid: true }) throw MailboxUidObservationChanged();
        return (epoch, next.Value.Id);
    }

    private static void RequireExactMailboxUidMetadata(IMailFolder folder, string exactPath,
        uint expectedEpoch, uint minimumUidNext, bool originalObservedChange)
    {
        if (originalObservedChange) throw MailboxUidObservationChanged();
        var actual = CaptureExactMailboxUidMetadata(folder, exactPath);
        if (actual.UidValidity != expectedEpoch || actual.UidNext < minimumUidNext)
            throw MailboxUidObservationChanged();
    }

    private static ProviderMessageIdentityChangedException MailboxUidObservationChanged() =>
        new("imap-smtp", "The mail server");
}
