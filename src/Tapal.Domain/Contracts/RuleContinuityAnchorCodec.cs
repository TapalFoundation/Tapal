using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Contracts;

/// <summary>
/// Neutral finite data codec. It does not read or write a secret, key, marker,
/// database or profile; decode success cannot produce an authority capability.
/// No JSON reflection, fallback, normalization or legacy promotion is used.
/// </summary>
public static class RuleContinuityAnchorCodec
{
    public const int FormatVersion = 1;
    private const string Prefix = "TRCA1";
    private const int FieldCount = 14;
    private const int IdentifierCharacters = 32;
    private const int DigestCharacters = 64;
    private const int MaximumDecimalCharacters = 19; // Int64.MaxValue.

    // 14 ordered fields and 13 separators:
    // prefix, authority, installation, profile, epoch, sequence, head, marker,
    // key binding, original ID, request digest, roster digest, stage, pending.
    // All characters are ASCII, including '-' for each absent original field.
    // The maximum is attained by a present original and two Int64.MaxValue
    // values, independently. No sequence/head ordering is inferred.
    public const int MaximumCanonicalCharacters = 5 +
        4 * IdentifierCharacters + 5 * DigestCharacters +
        2 * MaximumDecimalCharacters + 2 + (FieldCount - 1); // 506.
    public const int MaximumUtf8Bytes = MaximumCanonicalCharacters; // 506.
    public const int MaximumUtf16BlobBytes = 2 * MaximumCanonicalCharacters; // 1012, no terminator.
    public const int NativeTextBudgetCharacters = 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool TryEncode(
        RuleContinuityAnchorData? data, out RuleContinuityEncodedAnchor? encoded)
    {
        encoded = null;
        if (data is null || !IsValid(data)) return false;
        var original = data.Original;
        var text = string.Join('|', Prefix, data.AuthorityGeneration,
            data.Binding.InstallationId, data.Binding.ProfileFingerprint,
            data.Binding.DatabaseEpoch,
            data.Sequence.ToString(CultureInfo.InvariantCulture),
            data.JournalHeadFloor.ToString(CultureInfo.InvariantCulture),
            data.WholeMarkerSha256, data.MarkerKeyBindingSha256,
            original?.ExecutionId ?? "-", original?.RequestSha256 ?? "-",
            original?.RosterSha256 ?? "-",
            ((int)data.Stage).ToString(CultureInfo.InvariantCulture),
            data.PublicationPending ? "1" : "0");
        if (text.Length > MaximumCanonicalCharacters) return false;
        var bytes = StrictUtf8.GetBytes(text);
        if (bytes.Length != text.Length || bytes.Length > MaximumUtf8Bytes) return false;
        encoded = new(data, text, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return true;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> utf8, out RuleContinuityAnchorData? data)
    {
        data = null;
        if (utf8.Length is < 1 or > MaximumUtf8Bytes) return false;
        // The wire is an ASCII subset of strict UTF8. Reject BOM, multi-byte,
        // malformed UTF8, NUL and controls before any string allocation.
        foreach (var value in utf8)
            if (value is < 0x20 or > 0x7e) return false;
        return TryDecode(StrictUtf8.GetString(utf8), out data);
    }

    public static bool TryDecode(string? canonicalText, out RuleContinuityAnchorData? data)
    {
        data = null;
        if (canonicalText is null || canonicalText.Length is < 1 or > MaximumCanonicalCharacters)
            return false;
        foreach (var value in canonicalText)
            if (value is < ' ' or > '~') return false;
        var fields = canonicalText.Split('|', StringSplitOptions.None);
        if (fields.Length != FieldCount || fields[0] != Prefix ||
            !TryNumber(fields[5], out var sequence) || !TryNumber(fields[6], out var head) ||
            fields[12].Length != 1 || fields[12][0] is < '0' or > '7' ||
            fields[13] is not ("0" or "1")) return false;
        var absent = fields[9] == "-" && fields[10] == "-" && fields[11] == "-";
        var original = absent ? null : new RuleContinuityOriginalData(fields[9], fields[10], fields[11]);
        var candidate = new RuleContinuityAnchorData(FormatVersion, fields[1],
            new(fields[2], fields[3], fields[4]), sequence, head, fields[7], fields[8],
            (RuleContinuityAnchorStage)(fields[12][0] - '0'), fields[13] == "1", original);
        if (!TryEncode(candidate, out var encoded) ||
            !string.Equals(encoded!.CanonicalText, canonicalText, StringComparison.Ordinal)) return false;
        data = candidate;
        return true;
    }

    private static bool IsValid(RuleContinuityAnchorData? data)
    {
        if (data is null || data.FormatVersion != FormatVersion || data.Binding is null ||
            !LowerHex(data.AuthorityGeneration, IdentifierCharacters) ||
            !LowerHex(data.Binding.InstallationId, IdentifierCharacters) ||
            !LowerHex(data.Binding.ProfileFingerprint, DigestCharacters) ||
            !LowerHex(data.Binding.DatabaseEpoch, IdentifierCharacters) ||
            data.Sequence < 0 || data.JournalHeadFloor < 0 ||
            !LowerHex(data.WholeMarkerSha256, DigestCharacters) ||
            !LowerHex(data.MarkerKeyBindingSha256, DigestCharacters)) return false;
        if (data.Original is { } original &&
            (!LowerHex(original.ExecutionId, IdentifierCharacters) ||
             !LowerHex(original.RequestSha256, DigestCharacters) ||
             !LowerHex(original.RosterSha256, DigestCharacters))) return false;
        return data.Stage switch
        {
            RuleContinuityAnchorStage.EnrollmentPending => data.Original is null && data.PublicationPending,
            RuleContinuityAnchorStage.Ready => data.Original is null && !data.PublicationPending,
            RuleContinuityAnchorStage.Prepared or RuleContinuityAnchorStage.Reserved or
                RuleContinuityAnchorStage.EffectMayHaveStarted or RuleContinuityAnchorStage.LocalOutcomeKnown or
                RuleContinuityAnchorStage.TerminalPublication => data.Original is not null,
            RuleContinuityAnchorStage.SupportedRestoreHeld => data.PublicationPending,
            _ => false
        };
    }

    private static bool TryNumber(string field, out long value)
    {
        value = 0;
        if (field.Length is < 1 or > MaximumDecimalCharacters ||
            field.Length > 1 && field[0] == '0') return false;
        foreach (var digit in field)
            if (digit is < '0' or > '9') return false;
        return long.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool LowerHex(string? value, int length)
    {
        if (value is null || value.Length != length) return false;
        foreach (var character in value)
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }
}
