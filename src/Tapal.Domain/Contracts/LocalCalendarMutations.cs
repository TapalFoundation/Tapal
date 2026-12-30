using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Explicit local-only intent. Borrowed DTO values require bounded immutable
/// capture and validation at the store boundary; construction grants no authority.
/// IDs and expected versions must never be generated or refreshed during apply.
/// </summary>
public abstract record LocalCalendarMutationRequest;

/// <summary>Create a fresh standalone root at the supplied stable ID; never adopt an existing UID or row.</summary>
public sealed record CreateLocalCalendarRoot(CalendarEvent Proposed) : LocalCalendarMutationRequest;

/// <summary>Replace one captured row while preserving its exact immutable identity and retained child originals.</summary>
public sealed record ReplaceLocalCalendarEvent(CalendarEvent Proposed, CalendarMutationGuard Expected)
    : LocalCalendarMutationRequest;

/// <summary>
/// Write Edited or Cancelled for the exact captured original slot. A null expected
/// child requires an unoccupied slot and fresh proposed ID; otherwise both IDs
/// must name the exact captured child. No automatic replacement of a new occupant.
/// </summary>
public sealed record WriteLocalCalendarOccurrence(CalendarEvent Proposed, CalendarMutationGuard Expected,
    CalendarSlotProbe Original, string? ExpectedExistingChildId = null) : LocalCalendarMutationRequest;

/// <summary>Remove only the captured cancellation when the original slot will be positive, unoccupied and not excluded.</summary>
public sealed record RestoreLocalCalendarOccurrence(string CancellationEventId, CalendarMutationGuard Expected,
    CalendarSlotProbe Original) : LocalCalendarMutationRequest;

/// <summary>
/// Remove one captured local leaf without a cascade. A recurring root requires
/// explicit DeleteLocalCalendarSeries even with no stored children. A cancellation
/// requires RestoreLocalCalendarOccurrence so independent exclusions are checked.
/// </summary>
public sealed record DeleteLocalCalendarLeaf(string EventId, CalendarMutationGuard Expected)
    : LocalCalendarMutationRequest;

/// <summary>Explicitly delete the complete captured local family, checking each exact row; never an open-ended cascade.</summary>
public sealed record DeleteLocalCalendarSeries(CalendarMutationGuard Expected) : LocalCalendarMutationRequest;

public enum LocalCalendarMutationStatus
{
    Applied,
    NoChange,
    Conflict,
    Missing,
    NotLocal,
    InvalidSource,
    Unsupported,
    LimitExceeded
}

public enum LocalCalendarMutationReason
{
    InvalidInput,
    ExpectedStateChanged,
    SelectedMissing,
    ProviderOwned,
    InvalidStoredValue,
    InvalidRowVersion,
    MissingParent,
    NestedFamily,
    IdAlreadyExists,
    DanglingIdentity,
    DependentEventsExist,
    IdentityChange,
    UnsupportedTemporalChange,
    InvalidRecurrence,
    UnsupportedRecurrence,
    RecurrenceConflict,
    OccurrenceNotFound,
    OccurrenceKeyChanged,
    OccurrenceOccupantChanged,
    OriginalStillExcluded,
    SeriesIntentRequired,
    RestoreIntentRequired,
    RevisionExhausted,
    ResourceLimit
}

/// <summary>
/// Applied/NoChange are acknowledgements returned only after commit. Affected IDs
/// are an owned immutable list of rows actually changed; NoChange has none.
/// Context is the same-transaction resulting family when retained, never a later
/// reread. Refusals expose no context or affected IDs. NoChange still requires the
/// original complete guard comparison. There is no durable replay/rollback claim.
/// </summary>
public sealed record LocalCalendarMutationResult(LocalCalendarMutationStatus Status,
    LocalCalendarMutationReason? Reason, IReadOnlyList<string> AffectedEventIds,
    CalendarMutationContext? Context = null);

/// <summary>
/// The transaction acknowledged its result before owned-resource cleanup failed.
/// Callers must retain that result and show cleanup attention, not repeat a write.
/// An ordinary commit exception carries no such acknowledgement.
/// </summary>
public sealed class LocalCalendarMutationAcknowledgedException : Exception
{
    public LocalCalendarMutationResult Result { get; }

    public LocalCalendarMutationAcknowledgedException(LocalCalendarMutationResult result, Exception cleanupFailure)
        : base("Calendar changes were acknowledged, but local cleanup did not finish. Review the result before continuing.", cleanupFailure)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(cleanupFailure);
        if (result.Status is not (LocalCalendarMutationStatus.Applied or LocalCalendarMutationStatus.NoChange))
            throw new ArgumentException("Only an acknowledged calendar mutation result can be retained.", nameof(result));
        Result = result;
    }
}
