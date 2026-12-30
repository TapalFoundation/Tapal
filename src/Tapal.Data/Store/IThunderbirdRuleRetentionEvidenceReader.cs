namespace Tapal.Data.Store;

// Observations for a read-only maintenance preview. None of these values
// authorize deletion, receipt retirement, or a rule-document publication.
public enum ThunderbirdRulePointerObservation
{
    Missing = 0,
    SameActive = 1,
    SamePending = 2,
    SameInvalidated = 3,
    DifferentActive = 4,
    DifferentNonActive = 5
}

public sealed record ThunderbirdRuleRetentionReceiptObservation(
    string RuleId,
    bool Exists,
    string? State,
    string? ContentFingerprint,
    string? CreationToken,
    string? AccountId,
    bool MalformedFields);

public sealed record ThunderbirdRuleRetentionEvidenceBatch(
    bool ExactSourceRunAndAccount,
    ThunderbirdRulePointerObservation Pointer,
    IReadOnlyList<ThunderbirdRuleRetentionReceiptObservation> Receipts);

public interface IThunderbirdRuleRetentionEvidenceReader
{
    // At most 128 exact IDs, observed in one SQLite read transaction. The
    // mutable active pointer is context, never a supersession proof.
    Task<ThunderbirdRuleRetentionEvidenceBatch> ObserveThunderbirdRuleRetentionEvidenceAsync(
        string accountId, string runFingerprint, IReadOnlyList<string> ruleIds,
        CancellationToken cancellationToken);
}
