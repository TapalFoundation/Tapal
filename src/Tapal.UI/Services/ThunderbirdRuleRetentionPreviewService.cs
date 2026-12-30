using Tapal.Data.Store;

namespace Tapal.App.Services;

// Every value describes a read-only observation. In particular, a complete
// future creation witness is still withheld without immutable supersession and
// a fresh, explicit cleanup protocol. No preview entry is deletion authority.
public enum ThunderbirdRuleRetentionHoldReason
{
    FutureCustodyButSupersessionUnproven,
    CurrentSourceRun,
    LegacyOrTokenless,
    EditedOrRecreated,
    UncertainReceipt,
    MissingReceipt,
    CrossAccountOrSource,
    AmbiguousIdentity,
    MalformedEvidence
}

public sealed record ThunderbirdRuleRetentionPreviewEntry(
    string RuleId,
    ThunderbirdRuleRetentionHoldReason WithheldReason)
{
    public bool HasExactFutureCreationEvidence =>
        WithheldReason is ThunderbirdRuleRetentionHoldReason.FutureCustodyButSupersessionUnproven
            or ThunderbirdRuleRetentionHoldReason.CurrentSourceRun;
}

public sealed record ThunderbirdRuleRetentionPreviewPage(
    string AccountId,
    string RunFingerprint,
    int Offset,
    int TotalImportedRuleRows,
    int? NextOffset,
    bool ExactSourceRunAndAccount,
    ThunderbirdRulePointerObservation Pointer,
    IReadOnlyList<ThunderbirdRuleRetentionPreviewEntry> Entries)
{
    public bool GrantsDeletionAuthority => false;
    public int ExactFutureCreationEvidenceCount => Entries.Count(entry => entry.HasExactFutureCreationEvidence);
}

public sealed class ThunderbirdRuleRetentionPreviewService
{
    public const int MaximumDocumentRules = 4096;
    public const int MaximumPageRules = 128;
    private readonly MailRuleService rules;
    private readonly IThunderbirdRuleRetentionEvidenceReader evidence;

    public ThunderbirdRuleRetentionPreviewService(
        MailRuleService rules, IThunderbirdRuleRetentionEvidenceReader evidence)
    {
        this.rules = rules ?? throw new ArgumentNullException(nameof(rules));
        this.evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
    }

    public async Task<ThunderbirdRuleRetentionPreviewPage> PreviewAsync(
        string accountId, string runFingerprint, int offset, int limit,
        CancellationToken cancellationToken)
    {
        if (!IsBoundedAccountId(accountId))
            throw new ArgumentException("A bounded exact account is required.", nameof(accountId));
        if (!IsLowerHex(runFingerprint, 24))
            throw new ArgumentException("A canonical source run is required.", nameof(runFingerprint));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > MaximumPageRules) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();

        var documentRules = await rules.ReadRetentionPreviewRulesAsync(cancellationToken);
        var imported = documentRules.Where(rule =>
            rule.Id.StartsWith("thunderbird-rule-", StringComparison.Ordinal) ||
            rule.ThunderbirdImportRunFingerprint is not null).ToArray();
        if (offset > imported.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        var page = imported.Skip(offset).Take(limit).ToArray();

        // Check ambiguity against the whole bounded raw document, not just the
        // displayed page. A duplicate on a later page cannot certify custody.
        var duplicateIds = documentRules.GroupBy(rule => rule.Id, StringComparer.Ordinal)
            .Where(group => group.Count() != 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var duplicateTokens = documentRules
            .Where(rule => rule.ThunderbirdImportCreationToken is not null)
            .GroupBy(rule => rule.ThunderbirdImportCreationToken!, StringComparer.Ordinal)
            .Where(group => group.Count() != 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var idsToObserve = page.Select(rule => rule.Id)
            .Where(id => !duplicateIds.Contains(id) && id.Length is > 0 and <= 512 &&
                !id.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).ToArray();
        var observed = await evidence.ObserveThunderbirdRuleRetentionEvidenceAsync(
            accountId, runFingerprint, idsToObserve, cancellationToken);
        if (observed.Receipts.Count != idsToObserve.Length ||
            observed.Receipts.Where((receipt, index) => receipt.RuleId != idsToObserve[index]).Any())
            throw new InvalidDataException("The Thunderbird rule receipt observation was incomplete.");
        var receipts = observed.Receipts.ToDictionary(receipt => receipt.RuleId, StringComparer.Ordinal);
        var entries = new ThunderbirdRuleRetentionPreviewEntry[page.Length];
        for (var index = 0; index < page.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rule = page[index];
            var reason = Classify(rule, accountId, runFingerprint, observed, receipts,
                duplicateIds, duplicateTokens);
            entries[index] = new(rule.Id.Length <= 512 ? rule.Id : "<oversized rule identity>", reason);
        }

        var next = offset + page.Length;
        return new(accountId, runFingerprint, offset, imported.Length,
            next < imported.Length ? next : null,
            observed.ExactSourceRunAndAccount, observed.Pointer,
            Array.AsReadOnly(entries));
    }

    private static ThunderbirdRuleRetentionHoldReason Classify(
        MailRuleDefinition rule, string accountId, string runFingerprint,
        ThunderbirdRuleRetentionEvidenceBatch observed,
        IReadOnlyDictionary<string, ThunderbirdRuleRetentionReceiptObservation> receipts,
        IReadOnlySet<string> duplicateIds, IReadOnlySet<string> duplicateTokens)
    {
        if (!IsBoundedRuleId(rule.Id))
            return ThunderbirdRuleRetentionHoldReason.MalformedEvidence;
        if (duplicateIds.Contains(rule.Id) ||
            rule.ThunderbirdImportCreationToken is { } candidateToken && duplicateTokens.Contains(candidateToken))
            return ThunderbirdRuleRetentionHoldReason.AmbiguousIdentity;
        if (rule.ThunderbirdImportCreationToken is null &&
            rule.ThunderbirdImportRunFingerprint is null)
            return ThunderbirdRuleRetentionHoldReason.LegacyOrTokenless;
        if (rule.MatchAccountId != accountId ||
            rule.ThunderbirdImportRunFingerprint != runFingerprint ||
            !observed.ExactSourceRunAndAccount)
            return ThunderbirdRuleRetentionHoldReason.CrossAccountOrSource;
        if (rule.ThunderbirdImportCreationToken is null)
            return ThunderbirdRuleRetentionHoldReason.LegacyOrTokenless;
        if (!receipts.TryGetValue(rule.Id, out var receipt) || !receipt.Exists)
            return ThunderbirdRuleRetentionHoldReason.MissingReceipt;
        if (receipt.MalformedFields)
            return ThunderbirdRuleRetentionHoldReason.MalformedEvidence;
        if (receipt.State != "Committed")
            return ThunderbirdRuleRetentionHoldReason.UncertainReceipt;
        if (receipt.AccountId != accountId)
            return ThunderbirdRuleRetentionHoldReason.CrossAccountOrSource;
        // Only the exact shape emitted by the future Thunderbird importer can
        // carry creation evidence. Equal but malformed file/receipt strings
        // must never become a positive custody observation.
        if (!IsCanonicalThunderbirdRuleId(rule.Id, runFingerprint) ||
            !IsBoundedAccountId(rule.MatchAccountId) ||
            !IsBoundedAccountId(receipt.AccountId) ||
            !IsLowerHex(rule.ThunderbirdImportRunFingerprint, 24) ||
            !IsCanonicalCreationToken(rule.ThunderbirdImportCreationToken) ||
            !IsCanonicalCreationToken(receipt.CreationToken) ||
            !IsLowerHex(receipt.ContentFingerprint, 64))
            return ThunderbirdRuleRetentionHoldReason.MalformedEvidence;
        if (receipt.CreationToken != rule.ThunderbirdImportCreationToken ||
            !rule.ThunderbirdImportCustody)
            return ThunderbirdRuleRetentionHoldReason.EditedOrRecreated;
        string fingerprint;
        try { fingerprint = MailRuleService.FingerprintForImport(rule); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        { return ThunderbirdRuleRetentionHoldReason.MalformedEvidence; }
        if (!IsLowerHex(fingerprint, 64))
            return ThunderbirdRuleRetentionHoldReason.MalformedEvidence;
        if (receipt.ContentFingerprint != fingerprint)
            return ThunderbirdRuleRetentionHoldReason.EditedOrRecreated;
        return observed.Pointer == ThunderbirdRulePointerObservation.SameActive
            ? ThunderbirdRuleRetentionHoldReason.CurrentSourceRun
            : ThunderbirdRuleRetentionHoldReason.FutureCustodyButSupersessionUnproven;
    }

    private static bool IsLowerHex(string? value, int length) =>
        value is not null && value.Length == length &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsCanonicalCreationToken(string? value) =>
        value is not null && value.Length == 32 &&
        Guid.TryParseExact(value, "N", out var token) && token != Guid.Empty &&
        string.Equals(token.ToString("N"), value, StringComparison.Ordinal);

    private static bool IsCanonicalThunderbirdRuleId(string? value, string runFingerprint)
    {
        var prefix = $"thunderbird-rule-{runFingerprint}-";
        return value is not null && value.StartsWith(prefix, StringComparison.Ordinal) &&
            IsLowerHex(value[prefix.Length..], 16);
    }

    private static bool IsBoundedRuleId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512 &&
        !value.Any(char.IsControl);

    private static bool IsBoundedAccountId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 ||
            !string.Equals(value.Trim(), value, StringComparison.Ordinal)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]) || char.IsLowSurrogate(value[index])) return false;
            if (char.IsHighSurrogate(value[index]) &&
                (++index == value.Length || !char.IsLowSurrogate(value[index]))) return false;
        }
        return true;
    }
}
