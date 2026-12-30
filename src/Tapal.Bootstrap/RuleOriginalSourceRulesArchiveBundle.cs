using Tapal.Core.Contracts;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Composition;

/// <summary>
/// Bounded Rules-source observations only, not a full mailbox/profile backup.
/// Requires the concrete configured selected Data store and its privately
/// issued result before constructing the projector. Decoded TRSS/TRAC/TRAF
/// data, request metadata and historical native facts cannot enter this API.
/// Source-result/global-store retirement belongs to the encompassing caller;
/// never close them inside the retained source consumer this projector joins.
/// </summary>
public sealed class RuleOriginalSourceRulesArchiveBundle : IAsyncDisposable
{
    private readonly SqliteLocalMailStore actualSourceStore;
    private readonly RuleOriginalSourceSnapshotResult exactSourceResult;
    private readonly RuleOriginalSourceArchiveProjection projection;
    private RuleOriginalSourceRulesArchiveBundle(SqliteLocalMailStore source, RuleOriginalSourceSnapshotResult result)
    {
        actualSourceStore = source; exactSourceResult = result;
        projection = new(source, result.ExpectedBinding);
    }
    public static RuleOriginalSourceRulesArchiveBundle CreateForActualSource(
        SqliteLocalMailStore configuredActualSource, RuleOriginalSourceSnapshotResult exactResult)
    {
        ArgumentNullException.ThrowIfNull(configuredActualSource); ArgumentNullException.ThrowIfNull(exactResult);
        if (!ReferenceEquals(exactResult.Issuer, configuredActualSource) ||
            !configuredActualSource.OwnsSourceSnapshotResult(exactResult)) throw Held();
        return new(configuredActualSource, exactResult);
    }
    public RuleOriginalSourceArchiveProjection.ProjectionOperation StartProjection(
        long exportedAtUnixMilliseconds, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(exactSourceResult.Issuer, actualSourceStore) ||
            !actualSourceStore.OwnsSourceSnapshotResult(exactSourceResult)) throw Held();
        return projection.StartProjection(exactSourceResult, exportedAtUnixMilliseconds, cancellationToken);
    }
    public ProfileTransferOperation<ProfileTransferAcknowledgement> StartRulesObservationEnvelopeExport(
        RuleOriginalSourceArchiveProjection.ProjectionResult exactOwnedProjection,
        ProfileTransferOwnedFile ownedUnpublishedOutput, ProfileTransferKey explicitUserRecoveryKey,
        CancellationToken cancellationToken)
    {
        // Closed copied-result origin survives real source-result retirement;
        // its private projection registry is still required before export. No
        // caller may substitute a parsed data object or alternate source issuer.
        if (!ReferenceEquals(exactSourceResult.Issuer, actualSourceStore) ||
            !projection.OwnsProjectionResult(exactOwnedProjection) || !exactOwnedProjection.HasCanonicalCohort) throw Held();
        return projection.StartRulesObservationEnvelopeExport(exactOwnedProjection,
            ownedUnpublishedOutput, explicitUserRecoveryKey, cancellationToken);
    }
    public ValueTask DisposeAsync() => projection.DisposeAsync();
    private static InvalidOperationException Held() => new("The actual Rules source result is unavailable.");
}
