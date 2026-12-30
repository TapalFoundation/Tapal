using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

/// <summary>
/// Explicit, locally enrolled POP source. This is not portable configuration or
/// automatic enrollment. Limits and Settings.MaxMessagesPerFolder both cap selection.
/// No account/folder is provisioned. Summary/folder counters remain zero because
/// this path receives original content, not provider summaries or new folder listings.
/// </summary>
public sealed record Pop3ContentSyncRequest(ImapSmtpAccountSettings Settings,
    string ScopeToken, long ExpectedAccountLifecycleVersion, Pop3MaildropDescriptor Descriptor,
    string InitialFolderId, bool DownloadBodies = true, Pop3RawSessionLimits? Limits = null);
