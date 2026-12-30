using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed partial class ImapSmtpSyncService
{
    /// <summary>
    /// Forms an offline queue witness after the caller retained the current
    /// account writer and admitted these exact settings. Replay must compare
    /// the retained writer generation and authority digest before effects.
    /// </summary>
    public static QueueCreationIdentity CreateOfflineQueueCreationIdentity(ImapSmtpAccountSettings settings) =>
        CreateImapQueueCreationIdentity(settings);
}
