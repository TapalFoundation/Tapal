namespace Tapal.Core.Domain;

/// <summary>
/// Local presentation placement. These values do not change provider flags,
/// folders, labels, categories, or notification rules.
/// </summary>
public enum InboxFocusPlacement
{
    Priority = 0,
    Normal = 1,
    Later = 2
}

/// <summary>One grouping dimension; it is independent of conversation threading.</summary>
public enum InboxGroupingDimension
{
    Sender = 0,
    Category = 1,
    MailingList = 2
}

/// <summary>
/// Evidence for an inbox presentation decision. Provider labels are not category
/// evidence unless an explicit provider mapping has verified their semantics.
/// </summary>
public enum InboxClassificationSource
{
    Unknown = 0,
    UserCorrection = 1,
    ObservedFlag = 2,
    ObservedUnread = 3,
    VerifiedProviderCategory = 4,
    VerifiedMimeListId = 5,
    ObservedVipContact = 6
}

/// <summary>
/// The reason travels with a Focus row or group in the same query snapshot.
/// EvidenceKey is optional display context; it is never a mutation authority.
/// </summary>
public sealed record InboxPresentationReason(
    InboxFocusPlacement Placement,
    InboxClassificationSource Source,
    string? EvidenceKey);

/// <summary>
/// A local category key can be published only with a named source. Unknown is an
/// explicit group, not a reason to omit mail from a view. The provider category
/// source is reserved for a provider-specific mapping that has been verified.
/// </summary>
public sealed record InboxCategoryEvidence(string? Key, InboxClassificationSource Source)
{
    public static InboxCategoryEvidence Unknown { get; } = new(null, InboxClassificationSource.Unknown);
}

/// <summary>
/// A locally observed MIME List-ID is distinct from a sender guess or a provider
/// label. Null means unavailable or not verified; it never means "not a list".
/// </summary>
public sealed record InboxMailingListEvidence(string? ObservedListId, InboxClassificationSource Source)
{
    public static InboxMailingListEvidence Unknown { get; } = new(null, InboxClassificationSource.Unknown);
}

/// <summary>
/// Classification state is versioned independently of the mailbox query. The
/// generation is meaningful only with its owning account and correction store;
/// a later slice must capture and compare it with the query snapshot.
/// </summary>
public readonly record struct InboxCorrectionGeneration(long Value);
