using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public enum LocalImportOwnedItemKind
{
    Message,
    Contact,
    Rule,
    Identity
}

public enum LocalImportOwnedItemState
{
    Planned,
    Committed,
    RolledBack,
    Preserved
}

public enum LocalImportMessageIdFamily
{
    Direct,
    AppleMail,
    Thunderbird
}

public sealed record LocalImportOwnedItem(
    string RunFingerprint,
    LocalImportOwnedItemKind Kind,
    string LocalId,
    string ContentFingerprint,
    LocalImportOwnedItemState State,
    DateTimeOffset RecordedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    /// <summary>
    /// Captured immutable message creation evidence from this receipt. Null means
    /// legacy, incomplete or invalid evidence; never infer it from today's message.
    /// The tuple is necessary evidence, not independent authorization to delete.
    /// </summary>
    public LocalImportMessageCreationIdentity? MessageCreation { get; init; }
    /// <summary>Only contacts inserted with a durable creation receipt can be removed by rollback.</summary>
    public string? ContactCreationToken { get; init; }
    /// <summary>Only future Thunderbird rule receipts carry this immutable creation evidence.</summary>
    public LocalImportRuleCreationIdentity? RuleCreation { get; init; }
}

public sealed record LocalImportMessageCreationIdentity(
    string CreationToken,
    string AccountId,
    string FolderId);

public sealed record LocalImportRuleCreationIdentity(
    string CreationToken,
    string AccountId);

public enum LocalImportContactRollbackDisposition
{
    Removed,
    AlreadyMissing,
    PreservedChanged,
    PreservedUnverified,
    ReceiptChanged
}

public sealed record LocalImportOwnershipSummary(
    string RunFingerprint,
    int PlannedCount,
    int CommittedCount,
    int RolledBackCount,
    int PreservedCount,
    DateTimeOffset UpdatedAtUtc)
{
    public int ActiveCount => PlannedCount + CommittedCount;
}

public enum LocalImportMessageFingerprintKind
{
    Unsupported,
    LegacyNormalizedText,
    RawMimeBytesV2
}

public static class LocalImportFingerprint
{
    private const string RawMimeBytesV2Prefix = "mime-bytes-v2:sha256:";

    /// <summary>Legacy lookup fingerprint. It does not prove original byte equality or ownership.</summary>
    public static string ForMessageRaw(string raw) =>
        ForCanonicalText(raw
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n'));

    /// <summary>
    /// Hash exactly the supplied MIME octets without decoding or normalization.
    /// Content equality alone does not prove creation ownership or authorize deletion.
    /// </summary>
    public static string ForMessageRawBytes(ReadOnlySpan<byte> raw) =>
        RawMimeBytesV2Prefix + Convert.ToHexStringLower(SHA256.HashData(raw));

    public static LocalImportMessageFingerprintKind ClassifyMessage(string? fingerprint)
    {
        if (fingerprint is null) return LocalImportMessageFingerprintKind.Unsupported;
        if (fingerprint.StartsWith(RawMimeBytesV2Prefix, StringComparison.Ordinal))
            return IsSha256Hex(fingerprint.AsSpan(RawMimeBytesV2Prefix.Length), allowUppercase: false)
                ? LocalImportMessageFingerprintKind.RawMimeBytesV2
                : LocalImportMessageFingerprintKind.Unsupported;
        return IsSha256Hex(fingerprint.AsSpan(), allowUppercase: true)
            ? LocalImportMessageFingerprintKind.LegacyNormalizedText
            : LocalImportMessageFingerprintKind.Unsupported;
    }

    private static bool IsSha256Hex(ReadOnlySpan<char> value, bool allowUppercase)
    {
        if (value.Length != 64) return false;
        foreach (var character in value)
            if (!(character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
                !(allowUppercase && character is >= 'A' and <= 'F')) return false;
        return true;
    }

    public static string ForContact(Contact contact) =>
        ForCanonicalText(string.Join(
            '\u001f',
            contact.Id,
            contact.DisplayName,
            string.Join('\u001e', contact.EmailAddresses),
            contact.Organization ?? string.Empty,
            contact.Notes ?? string.Empty,
            contact.IsFavorite ? "1" : "0",
            contact.ExternalUid ?? string.Empty,
            contact.PhotoUri ?? string.Empty,
            contact.SourceAccountId ?? string.Empty));

    public static string ForIdentity(MailIdentity identity) =>
        ForCanonicalText(string.Join(
            '\u001f',
            identity.Id,
            identity.AccountId,
            identity.EmailAddress,
            identity.DisplayName,
            identity.SignatureHtml ?? string.Empty));

    public static string ForCanonicalText(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

public static class LocalImportLegacyMessageIds
{
    public const int MaximumCandidateCount = 16;

    public static IReadOnlyList<string> Create(
        LocalImportMessageIdFamily family,
        string sourceIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);

        var candidates = new List<string>(MaximumCandidateCount);
        var normalizedIdentity = sourceIdentity.Trim();
        AddIdentityForms(candidates, family, normalizedIdentity);

        var withoutAngles = normalizedIdentity.Trim('<', '>');
        if (!string.Equals(withoutAngles, normalizedIdentity, StringComparison.Ordinal))
        {
            AddIdentityForms(candidates, family, withoutAngles);
        }
        else
        {
            AddIdentityForms(candidates, family, $"<{withoutAngles}>");
        }

        return candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
            .Distinct(StringComparer.Ordinal)
            .Take(MaximumCandidateCount)
            .ToArray();
    }

    public static string SourceIdentity(MailMessageSummary summary, string raw)
    {
        if (!string.IsNullOrWhiteSpace(summary.ProviderMessageId))
        {
            return summary.ProviderMessageId;
        }

        var normalized = raw
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"raw-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static void AddIdentityForms(
        ICollection<string> candidates,
        LocalImportMessageIdFamily family,
        string identity)
    {
        candidates.Add(identity);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var shortHash = hash[..16];
        var longHash = hash[..24];
        switch (family)
        {
            case LocalImportMessageIdFamily.Direct:
                candidates.Add($"imported-eml-{shortHash}");
                candidates.Add($"imported-eml-{longHash}");
                candidates.Add($"local-import-{shortHash}");
                break;
            case LocalImportMessageIdFamily.AppleMail:
                candidates.Add($"apple-import-{shortHash}");
                candidates.Add($"apple-import-{longHash}");
                candidates.Add($"apple-mail-{shortHash}");
                break;
            case LocalImportMessageIdFamily.Thunderbird:
                candidates.Add($"thunderbird-import-{shortHash}");
                candidates.Add($"thunderbird-import-{longHash}");
                candidates.Add($"thunderbird-{shortHash}");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(family), family, null);
        }
    }
}
