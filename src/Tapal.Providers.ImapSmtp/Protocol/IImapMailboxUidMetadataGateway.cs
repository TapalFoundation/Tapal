// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

/// <summary>Optional metadata-only observation on the original IMAP gateway.</summary>
/// <remarks>
/// This capability is independent of UID-page acquisition. Its result is data,
/// not account-writer ownership, persistent UID support, activation, a durable
/// cursor or permission to move mail. A future original consumer must separately
/// require both capabilities and retain its actual account/configuration owners.
/// </remarks>
public interface IImapMailboxUidMetadataGateway
{
    Task<ImapMailboxUidMetadataPair> ObserveMailboxUidMetadataAsync(
        ImapSmtpAccountSettings settings, string secret,
        string sourceFolderProviderPath, string destinationFolderProviderPath,
        CancellationToken cancellationToken);
}

/// <summary>One exact mailbox's initially observed positive UID metadata.</summary>
/// <remarks>
/// Construction stays with the original in-assembly bounded producer. These
/// values do not certify UID persistence or remain current after observation.
/// Selected MailKit does not expose UIDNOTSTICKY here; its absence is not proof
/// of persistence. A later operation must compare UIDVALIDITY again.
/// UIDNEXT is a lower bound, not a promise that its exact UID exists. In
/// particular, uint.MaxValue grants no extendable exclusive-high-water cursor.
/// </remarks>
public sealed class ImapMailboxUidMetadata
{
    internal ImapMailboxUidMetadata(string folderProviderPath, uint uidValidity, uint uidNext)
    {
        FolderProviderPath = folderProviderPath;
        UidValidity = uidValidity;
        UidNext = uidNext;
    }

    public string FolderProviderPath { get; }
    public uint UidValidity { get; }
    public uint UidNext { get; }
}

/// <summary>Two bounded observations from one authenticated client operation.</summary>
/// <remarks>
/// The source and destination are observed sequentially, not atomically. Their
/// paths/epochs and nondecreasing UIDNEXT are checked again before publication.
/// AccountId is exact request correspondence, not proof of a live account
/// incarnation, provider principal, selected configuration or native authority.
/// No connection, secret or mailbox resource is returned.
/// </remarks>
public sealed class ImapMailboxUidMetadataPair
{
    internal ImapMailboxUidMetadataPair(string accountId,
        ImapMailboxUidMetadata source, ImapMailboxUidMetadata destination)
    {
        AccountId = accountId;
        Source = source;
        Destination = destination;
    }

    public string AccountId { get; }
    public ImapMailboxUidMetadata Source { get; }
    public ImapMailboxUidMetadata Destination { get; }
}
