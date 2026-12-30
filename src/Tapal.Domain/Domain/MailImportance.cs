namespace Tapal.Core.Domain;

/// <summary>Local observation of a literal MIME Importance header, never a star, label or transport priority.</summary>
public enum MailImportance { Unknown = 0, Low = 1, Normal = 2, High = 3 }

public static class MailImportancePolicy
{
    public static bool IsKnown(MailImportance value) => value is MailImportance.Low or MailImportance.Normal or MailImportance.High;
}

// One immutable parser-bound value shared by the two existing raw MIME write requests.
// It is not a message identity, provider capability or persistence receipt.
internal sealed class ParserIssuedMimeImportance
{
    internal ParserIssuedMimeImportance(MailImportance value, string rawSha256)
    {
        if (!MailImportancePolicy.IsKnown(value) || rawSha256 is null || rawSha256.Length != 64 ||
            rawSha256.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("MIME Importance evidence is unsupported.");
        Value = value; RawSha256 = rawSha256;
    }
    internal MailImportance Value { get; }
    internal string RawSha256 { get; }
    internal bool Matches(string rawSha256) => string.Equals(RawSha256, rawSha256, StringComparison.Ordinal);
}
