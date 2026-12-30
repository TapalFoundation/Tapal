using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public interface IGraphMailClient
{
    Task<IReadOnlyList<GraphMailFolder>> ListFoldersAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GraphCategory>> ListCategoriesAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GraphMessageSummary>> ListMessagesAsync(
        GraphAccountSettings settings,
        string accessToken,
        string folderId,
        int limit,
        GraphMessageQuery? query,
        CancellationToken cancellationToken);

    Task<GraphMessage?> GetMessageAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Observes acceptance of this sendMail request, not delivery or a Sent
    /// message identity. The HTTP adapter requires exactly 202 Accepted.
    /// </summary>
    Task<GraphSendResult> SendAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDraftRequest request,
        CancellationToken cancellationToken);

    Task<string> CreateDraftAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDraftRequest request,
        CancellationToken cancellationToken);

    Task MoveAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphMoveOperation operation,
        CancellationToken cancellationToken);

    Task DeleteAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDeleteOperation operation,
        CancellationToken cancellationToken);

    Task SetReadAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphReadOperation operation,
        CancellationToken cancellationToken);

    Task SetFlagAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphFlagOperation operation,
        CancellationToken cancellationToken);

    Task SetCategoriesAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphCategoryUpdateOperation operation,
        CancellationToken cancellationToken);
}

public interface IGraphOperationReconciliationClient
{
    Task<bool> ContainsOperationIdentityAsync(
        GraphAccountSettings settings,
        string accessToken,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken);

    Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        GraphAccountSettings settings,
        string accessToken,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken);
}

public interface IGraphOperationStateClient
{
    Task<GraphMessageState> GetMessageStateAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);
}
