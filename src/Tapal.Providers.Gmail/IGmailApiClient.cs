using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

public interface IGmailApiClient
{
    Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(
        GmailAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
        GmailAccountSettings settings,
        string accessToken,
        string labelId,
        int limit,
        string? searchQuery,
        CancellationToken cancellationToken);

    Task<GmailMessage?> GetMessageAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);

    Task<GmailSendResult> SendAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailDraftRequest request,
        CancellationToken cancellationToken);

    Task<string> CreateDraftAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailDraftRequest request,
        CancellationToken cancellationToken);

    Task ModifyLabelsAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailLabelMutation mutation,
        CancellationToken cancellationToken);

    Task TrashAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);

    Task DeleteAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);
}

public interface IGmailOperationReconciliationClient
{
    Task<bool> ContainsOperationIdentityAsync(
        GmailAccountSettings settings,
        string accessToken,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken);

    Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        GmailAccountSettings settings,
        string accessToken,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken);
}

public interface IGmailOperationStateClient
{
    Task<GmailMessageState> GetMessageStateAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);
}
