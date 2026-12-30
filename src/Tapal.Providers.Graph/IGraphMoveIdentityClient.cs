namespace Tapal.Providers.Graph;

/// <summary>
/// Read-only identity observations for a future durable Graph MOVE handoff.
/// Callers must verify the expected account, folder and persisted witness before
/// using a translated ID. These observations do not authorize a MOVE retry.
/// </summary>
public interface IGraphMoveIdentityClient
{
    Task<GraphImmutableMessageLocation> GetImmutableMessageLocationAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken);

    Task<string> TranslateRestIdToImmutableAsync(
        GraphAccountSettings settings,
        string accessToken,
        string restId,
        CancellationToken cancellationToken);

    Task<string> TranslateImmutableIdToRestAsync(
        GraphAccountSettings settings,
        string accessToken,
        string immutableId,
        CancellationToken cancellationToken);
}

public sealed record GraphImmutableMessageLocation(
    string ImmutableId,
    string FolderId);
