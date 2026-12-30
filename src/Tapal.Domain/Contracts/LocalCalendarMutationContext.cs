using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Observed root plus complete direct-child versions. Producers supply owned
/// immutable lists with unique exact IDs. This is neither creation ownership nor
/// permission to bypass local scope, content validation or a conditional compare.
/// </summary>
public sealed record CalendarMutationGuard(CalendarRowVersion Root,
    IReadOnlyList<CalendarRowVersion> DirectChildren);

/// <summary>
/// One structurally complete local family, captured with its versions in the same
/// read transaction. Root has no parent; every direct child names its exact ID;
/// all SourceAccountId values are null. Guard children align ordinally with rows.
/// SelectedEventId names the root or one direct child. Returned lists are owned
/// and immutable. Arbitrarily constructed records do not establish provenance.
/// This context does not certify recurrence semantics or occurrence membership.
/// </summary>
public sealed record CalendarMutationContext(string SelectedEventId, CalendarEvent RootEvent,
    IReadOnlyList<CalendarEvent> DirectChildren, CalendarMutationGuard Guard)
{
    /// <summary>Optional original epoch observed with this complete versioned family in its read transaction.</summary>
    public string? DatabaseEpoch { get; init; }
}

public enum CalendarMutationContextStatus
{
    Complete,
    Missing,
    NotLocal,
    InvalidSource,
    LimitExceeded
}

public enum CalendarMutationContextFailure
{
    SelectedMissing,
    ProviderOwned,
    MissingParent,
    NestedParent,
    InvalidStoredValue,
    InvalidRowVersion,
    RowLimit,
    EncodedByteLimit,
    RetainedCharacterLimit,
    FieldLimit,
    CollectionLimit,
    InvalidTemporalMetadata
}

/// <summary>
/// Only Complete contains a context; all failures expose no partial family.
/// RowsExamined counts family candidate rows visited, including the cap sentinel,
/// not locator probes or all possible descendants. It is acquisition work, not
/// a successful family total. Locator bytes/text still share the source budget.
/// Storage, cancellation and cleanup exceptions propagate separately.
/// </summary>
public sealed record CalendarMutationContextResult(CalendarMutationContextStatus Status,
    CalendarMutationContext? Context, long RowsExamined, CalendarMutationContextFailure? Failure);
