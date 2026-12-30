namespace Tapal.Data.Store.Sqlite;

/// <summary>
/// An effectful request may be minted only by the trusted Graph provider
/// assembly from its complete selected named-folder delta issuance candidate.
/// Public callers can inspect the attempt for independent readback but cannot
/// construct an effect batch from a URL or caller-asserted route.
/// </summary>
public sealed class GraphSelectedContactFolderCommitRequest
{
    internal GraphSelectedContactFolderCommitRequest(
        GraphContactFolderCustodyObservation prior,
        GraphContactFolderEffectBatch batch)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(batch);
        var query = prior.Query ?? throw new ArgumentException("A selected folder custody query is required.", nameof(prior));
        var cursor = prior.Kind switch
        {
            GraphContactFolderCustodyKind.NoCursor when prior.Cursor is null => null,
            GraphContactFolderCustodyKind.Cursor when prior.Cursor is not null => prior.Cursor,
            _ => throw new ArgumentException("An admitted v2 cursor observation is required.", nameof(prior))
        };
        var generation = cursor?.Generation ?? 0;
        if (batch.Scope != GraphContactFolderScope.Selected ||
            string.IsNullOrWhiteSpace(batch.FolderId) ||
            !string.Equals(batch.FolderId, query.NamedFolderId, StringComparison.Ordinal) ||
            !string.Equals(batch.ScopeFolderId, query.NamedFolderId, StringComparison.Ordinal) ||
            !string.Equals(batch.AccountId, query.AccountId, StringComparison.Ordinal) ||
            !string.Equals(batch.AccountIncarnationId, query.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(batch.TenantId, query.TenantId, StringComparison.Ordinal) ||
            !string.Equals(batch.UserObjectId, query.UserObjectId, StringComparison.Ordinal) ||
            !string.Equals(batch.Issuer, query.SavedIssuer, StringComparison.Ordinal) ||
            batch.ExpectedGeneration != generation ||
            generation < 0 || generation == long.MaxValue ||
            cursor?.IssuanceId == batch.IssuanceId)
            throw new ArgumentException("The provider issuance does not match selected v2 custody.", nameof(batch));
        Prior = prior;
        Batch = batch;
        Attempt = new GraphContactFolderCommitAttempt(
            query, generation, cursor, batch.InventoryRunId, batch.IssuanceId,
            batch.TerminalDeltaLink);
    }

    public GraphContactFolderCommitAttempt Attempt { get; }
    internal GraphContactFolderCustodyObservation Prior { get; }
    internal GraphContactFolderEffectBatch Batch { get; }
}
