using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

/// <summary>
/// Optional delete-only move path that rechecks the destination's server-reported
/// Trash role on the same IMAP connection used to submit MOVE.
/// </summary>
public interface IImapTrashMoveGateway
{
    Task<RemoteMessageMoveResult> MoveMessageToTrashAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        CancellationToken cancellationToken);
}
