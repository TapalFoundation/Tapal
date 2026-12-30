using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public interface IImapGateway
{
    Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMailFolder folder,
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMailFolder folder,
        int limit,
        RemoteMessageSearchQuery query,
        CancellationToken cancellationToken);

    Task<RemoteMessage?> FetchMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMailFolder folder,
        string providerMessageId,
        CancellationToken cancellationToken);

    Task SaveDraftAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        SendMailRequest draft,
        string draftsFolderProviderPath,
        CancellationToken cancellationToken);

    Task<RemoteMessageMoveResult> MoveMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        CancellationToken cancellationToken);

    Task DeleteMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        bool permanent,
        CancellationToken cancellationToken);

    Task SetMessageFlagsAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken);
}

public interface IImapOperationReconciliationGateway
{
    Task<bool> ContainsOperationIdentityAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken);

    Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken);
}

public interface IImapOperationStateGateway
{
    Task<RemoteMessageState> GetMessageStateAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        CancellationToken cancellationToken);
}

public interface ISmtpGateway
{
    Task<SendMailResult> SendAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        SendMailRequest request,
        CancellationToken cancellationToken);
}

public interface IPop3Gateway
{
    Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        int limit,
        CancellationToken cancellationToken);
}
