using System.Collections.ObjectModel;
using Tapal.Core.Contracts;

namespace Tapal.Core.Calendar;

/// <summary>
/// Acquisition and expansion are separate completeness gates. A source failure
/// never supplies a snapshot prefix to the engine or an occurrence total.
/// </summary>
public sealed record CalendarOccurrenceQueryResult(CalendarSourceReadStatus SourceStatus,
    CalendarSourceReadFailureReason? SourceFailure, long SourceRowsExamined,
    CalendarOccurrenceResult? Expansion)
{
    public bool IsComplete => SourceStatus == CalendarSourceReadStatus.Complete && Expansion?.IsComplete == true;
    public CalendarOccurrenceSourceSnapshot? SourceSnapshot { get; init; }
    internal static IReadOnlyDictionary<string, CalendarRowObservation> EmptyOriginalRows { get; } =
        new ReadOnlyDictionary<string, CalendarRowObservation>(new Dictionary<string, CalendarRowObservation>(StringComparer.Ordinal));
    public IReadOnlyDictionary<string, CalendarRowObservation> OriginalRows { get; init; } = EmptyOriginalRows;
}

/// <summary>Composes one complete source read with one off-thread, bounded occurrence expansion.</summary>
public static class CalendarOccurrenceQueryService
{
    public static Task<CalendarOccurrenceQueryResult> QueryAsync(IPersonalInformationService reader,
        CalendarOccurrenceSourceScope scope, CalendarOccurrenceQuery query,
        CalendarSourceReadLimits sourceLimits, CalendarOccurrenceLimits occurrenceLimits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.ContextTimeZone);
        ArgumentNullException.ThrowIfNull(sourceLimits);
        ArgumentNullException.ThrowIfNull(occurrenceLimits);
        cancellationToken.ThrowIfCancellationRequested();
        if (query.RangeStart >= query.RangeEnd || query.Text?.Length > 65536)
            throw new ArgumentException("The occurrence query range or text exceeds its contract.", nameof(query));
        var capturedScope = scope.ValidateAndSnapshot(cancellationToken);
        var capturedQuery = query with { };
        var capturedSourceLimits = sourceLimits with { };
        occurrenceLimits.Validate();
        var capturedOccurrenceLimits = occurrenceLimits with { SourceZoneLimits = occurrenceLimits.SourceZoneLimits with { } };
        capturedSourceLimits.Validate();
        capturedOccurrenceLimits.Validate();
        return QueryCoreAsync(reader, capturedScope, capturedQuery, capturedSourceLimits,
            capturedOccurrenceLimits, cancellationToken);
    }

    private static async Task<CalendarOccurrenceQueryResult> QueryCoreAsync(IPersonalInformationService reader,
        CalendarOccurrenceSourceScope scope, CalendarOccurrenceQuery query,
        CalendarSourceReadLimits sourceLimits, CalendarOccurrenceLimits occurrenceLimits,
        CancellationToken cancellationToken)
    {
        var source = await reader.ReadCalendarOccurrenceSourcesAsync(scope, sourceLimits, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (source is null || !Enum.IsDefined(source.Status) || source.RowsExamined < 0)
            throw BrokenReaderContract();
        if (source.Status != CalendarSourceReadStatus.Complete)
        {
            if (source.Snapshot is not null || source.Failure is not { } failure || !Enum.IsDefined(failure))
                throw BrokenReaderContract();
            return new(source.Status, source.Failure, source.RowsExamined, null);
        }
        if (source.Failure is not null || source.Snapshot is not { } snapshot || snapshot.Events is null ||
            snapshot.Events.Count != source.RowsExamined || snapshot.Events.Count > sourceLimits.MaximumRows ||
            snapshot.Scope is null)
            throw BrokenReaderContract();
        // A different scope is not permission to expand an incomplete or wider
        // source set. Ordering within the captured account set has no meaning.
        var observedScope = snapshot.Scope.ValidateAndSnapshot(cancellationToken);
        if (observedScope.AccountScope != scope.AccountScope || observedScope.IncludeLocal != scope.IncludeLocal ||
            observedScope.AccountIds.Count != scope.AccountIds.Count ||
            observedScope.AccountIds.Any(id => !scope.AccountIds.Contains(id, StringComparer.Ordinal)))
            throw BrokenReaderContract();

        // The owned snapshot's aligned identity capture stays in the same original
        // off-thread expansion envelope, including readers that complete synchronously.
        var captured = await Task.Run(() =>
        {
            var capturedVersions = snapshot.RowVersions is { } versions
                ? CalendarRowVersion.CaptureAligned(snapshot.Events, versions, sourceLimits, cancellationToken) : null;
            if (snapshot.DatabaseEpoch is { } epoch && !CalendarRowObservation.IsValidDatabaseEpoch(epoch))
                throw BrokenReaderContract();
            var capturedSource = snapshot with { RowVersions = capturedVersions };
            var observations = new Dictionary<string, CalendarRowObservation>(StringComparer.Ordinal);
            if (capturedSource.DatabaseEpoch is { } databaseEpoch && capturedVersions is not null)
                foreach (var version in capturedVersions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    observations.Add(version.EventId, new(databaseEpoch, version));
                }
            var originalRows = new ReadOnlyDictionary<string, CalendarRowObservation>(observations);
            var expanded = CalendarOccurrenceEngine.Expand(capturedSource, query, occurrenceLimits, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new CalendarOccurrenceQueryResult(CalendarSourceReadStatus.Complete, null, source.RowsExamined, expanded)
            {
                SourceSnapshot = expanded.IsComplete ? capturedSource : null,
                OriginalRows = expanded.IsComplete ? originalRows : CalendarOccurrenceQueryResult.EmptyOriginalRows
            };
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return captured;
    }

    private static InvalidOperationException BrokenReaderContract() =>
        new("The calendar source reader did not return a complete result for the requested scope.");
}
