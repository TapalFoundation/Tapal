using Tapal.Data.Store.Sqlite;

namespace Tapal.Providers.Graph;

/// <summary>
/// Issues an opaque commit request from a complete provider read for one
/// selected named folder. First and saved-cursor routes remain distinct.
/// </summary>
public interface IGraphSelectedContactFolderIssuer
{
    Task<GraphSelectedContactFolderCommitRequest> IssueFirstCursorAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphContactFolderCustodyObservation prior,
        CancellationToken cancellationToken);

    Task<GraphSelectedContactFolderCommitRequest> IssueSavedCursorAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphContactFolderCustodyObservation prior,
        CancellationToken cancellationToken);
}
