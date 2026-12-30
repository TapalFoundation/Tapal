using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>One exact current local source folder/list. Data only; no provider or effect grant.</summary>
public sealed record OriginalMailingListCleaningScope(
    string AccountId, string ExpectedAccountIncarnationId,
    string ExpectedLocalAccountGeneration, MailProviderKind ExpectedProviderKind,
    string SourceFolderId, string ObservedListId)
{
    public override string ToString() => "Original mailing-list cleaning scope; identities omitted.";
}

public static class OriginalMailingListCleaningLimits
{
    public const int MaximumCompleteRows = 256;
    public const long MaximumRetainedSummaryEncodedBytes = 8L * 1024 * 1024;
    public const long MaximumRetainedSummaryCharacters = 4L * 1024 * 1024;
    public const long MaximumRetainedHeaderCharacters = 4L * 1024 * 1024;
    public const long MaximumRetainedHeaderEncodedBytes = 4L * MaximumRetainedHeaderCharacters;
    // The old advisory owner remains character bounded. The new complete raw
    // projection additionally requires its entire header block within 64KiB bytes.
    public const int MaximumCompleteHeaderBytes = 64 * 1024;
    // Separate ingestion-only optional header destinations. Never credit from
    // the ordinary body projection or an earlier observation; no heap claim.
    public const int MaximumIngestionHeaderCharacters = checked((int)MaximumRetainedHeaderCharacters);
    public const int MaximumIngestionHeaderEncodedBytes = 4 * MaximumIngestionHeaderCharacters;
}

public enum OriginalMailingListCleaningDisposition
{
    Complete = 0, CapacityHeld = 1, SourceChanged = 2, Unavailable = 3,
    InvalidStoredProjection = 4
}

/// <summary>Same-snapshot original materialization. Never persisted as membership permission.</summary>
public sealed record OriginalMailingListCleaningRow(
    SelectedOriginalMessageSource Source, MailMessageSummary Summary,
    string ContentWitness, string RawPointerWitness, string RawMimeSha256)
{
    [JsonIgnore] public OriginalCleaningProtectionHeaderObservation? PublishedProtectionHeaders { get; init; }
    [JsonIgnore] public MailSubscriptionReadSourceObservation? ReadSource { get; init; }
    public override string ToString() => "Original mailing-list cleaning row; content and witnesses omitted.";
}

/// <summary>Complete matching relation or no executable rows. Count is local, never a provider total.</summary>
public sealed record OriginalMailingListCleaningCohort(
    OriginalMailingListCleaningDisposition Disposition,
    OriginalMailingListCleaningScope Scope, string? DatabaseEpoch,
    long WholeMatchCount, long FolderRowCount, long UnknownListRowCount,
    IReadOnlyList<OriginalMailingListCleaningRow> Rows)
{
    public int PublishedHeaderChargedCharacters { get; init; }
    public override string ToString() => "Original mailing-list cleaning cohort; sources omitted.";
}

/// <summary>
/// Ingestion observes these inputs through the original MIME parser and computes
/// the digest from its owned raw copy. The explicit lightweight Data read may
/// reconstruct the immutable inputs after exact persisted/raw/publication or
/// creation lineage checks in its current metadata snapshot; that read performs
/// no new raw parse. The internal constructor is also accessible
/// to existing Domain friend assemblies, including Data; it is not an assembly
/// security boundary. This observation carries no independent effect authority.
/// This is not sender authentication, current selection, or permission to move.
/// </summary>
public sealed class OriginalCleaningProtectionHeaderObservation
{
    [JsonIgnore] public string RawSha256 { get; }
    [JsonIgnore] public string ListId { get; }
    [JsonIgnore] public string ListUnsubscribe { get; }
    internal OriginalCleaningProtectionHeaderObservation(string rawSha256, string listId, string listUnsubscribe)
    { RawSha256 = rawSha256; ListId = listId; ListUnsubscribe = listUnsubscribe; }
    // Shape/raw comparison only, never proof of constructor origin or effect
    // permission. Real parser/copy/publication/current-source owners are required.
    public bool MatchesBoundedRaw(string rawSha256)
    {
        if (RawSha256 is null || !string.Equals(RawSha256, rawSha256, StringComparison.Ordinal) ||
            RawSha256.Length != 64 || ListId is null || ListId.Length == 0 || ListUnsubscribe is null ||
            (long)ListId.Length + ListUnsubscribe.Length > OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters)
            return false;
        foreach (var c in RawSha256) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return ValidText(ListId) && ValidText(ListUnsubscribe);
    }
    private static bool ValidText(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            { if (++i >= value.Length || !char.IsLowSurrogate(value[i])) return false; }
            else if (char.IsLowSurrogate(value[i]) || value[i] == '\0') return false;
        }
        return true;
    }
    public override string ToString() => "Complete original protection headers; values omitted.";
}

/// <summary>One original policy owner, also used by the unchanged advisory caller.</summary>
public static class OriginalCleaningProtectionPolicy
{
    private static readonly string[] HighRiskSignals =
    [
        "bank", "statement", "tax", "irs", "government", "passport", "visa", "medical",
        "doctor", "hospital", "legal", "lawyer", "attorney", "court", "password",
        "security", "otp", "verification code", "two-factor", "2fa", "job", "offer letter",
        "family", "school", "insurance", "mortgage", "loan"
    ];

    public static IReadOnlyList<string> RiskFlags(string value) =>
        HighRiskSignals.Where(signal => value.Contains(signal, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();

    public static IReadOnlyList<string> RiskFlags(MailMessageSummary summary,
        OriginalCleaningProtectionHeaderObservation headers) =>
        RiskFlags($"{summary.From} {summary.Subject} {summary.BodyPreview} {headers.ListId} {headers.ListUnsubscribe}");
}

/// <summary>Every source is classified; protected/unknown rows never enter the approved Move set.</summary>
public sealed record OriginalMailingListCleaningReviewedRow(
    OriginalMailingListCleaningRow Row,
    OriginalCleaningProtectionHeaderObservation? ProtectionHeaders,
    IReadOnlyList<string> RiskFlags)
{
    public bool ProtectionKnown => ProtectionHeaders is not null;
    public bool IsProtected => RiskFlags.Count != 0;
    public bool CanMove => ProtectionKnown && !IsProtected;
    public override string ToString() => "Original mailing-list cleaning protection review; values omitted.";
}

public sealed record OriginalMailingListCleaningReview(
    OriginalMailingListCleaningCohort Cohort,
    IReadOnlyList<OriginalMailingListCleaningReviewedRow> Rows)
{
    public override string ToString() => "Original mailing-list cleaning review; values omitted.";
}

/// <summary>
/// Explicit opt-in transient comparison through the original local/queue Move
/// transaction. Never added to route-only intent/replay formats, never a later
/// provider revalidation or restart approval. The real caller/writer remains required.
/// </summary>
public sealed record OriginalMailingListCleaningExpectation(
    OriginalMailingListCleaningScope Scope, string DatabaseEpoch,
    OriginalMailingListCleaningRow Row,
    OriginalCleaningProtectionHeaderObservation ProtectionHeaders)
{
    public override string ToString() => "Original mailing-list Move expectation; values omitted.";
}

/// <summary>Bounded same-snapshot route DATA, never account/native effect permission.</summary>
public sealed record OriginalMailingListCleaningRoutes(
    OriginalMailingListCleaningDisposition Disposition, OriginalMailingListCleaningScope Scope,
    string? DatabaseEpoch, string DestinationFolderId, IReadOnlyList<MailFolder> Folders)
{
    public override string ToString() => "Original mailing-list Move routes; values omitted.";
}
