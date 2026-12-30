using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Mime;

/// <summary>The one original advisory-header tokenizer, also used in explicit complete mode.</summary>
public sealed record CleaningMimeHeaderFields(string ListId, string ListUnsubscribe,
    string ListUnsubscribePost, string AutoSubmitted, string Precedence)
{
    public static CleaningMimeHeaderFields Empty { get; } = new("", "", "", "", "");
    public int ListIdFieldCount { get; init; }
    private const int MaxHeaderCharacters = 64 * 1024;

    // The old advisory behavior, including duplicate concatenation and EOF,
    // stays literal through this one moved tokenizer. It is not verified data.
    public static CleaningMimeHeaderFields ParseAdvisory(string? rawMime) =>
        ParseCore(rawMime, false, null, CancellationToken.None) ?? Empty;

    internal static OriginalCleaningProtectionHeaderObservation? ObserveComplete(byte[] ownedRaw,
        int remainingTextCharacters, out int chargedCharacters, CancellationToken token)
    {
        var budget = new HeaderTextAdmission(remainingTextCharacters);
        try
        {
            token.ThrowIfCancellationRequested();
            var length = CompleteHeaderLength(ownedRaw);
            if (length == 0) return null;
            // The entire decoded prefix and known digest destinations are owned
            // before factories. A missing separator inside this encoded prefix
            // is Unknown, never an accepted prefix of header facts.
            if (!budget.Charge(checked(length + 128))) return null;
            var prefix = Encoding.UTF8.GetString(ownedRaw.AsSpan(0, length));
            var headers = ParseCore(prefix, true, budget, token);
            if (headers is null || headers.ListIdFieldCount != 1) return null;
            var sha = Convert.ToHexStringLower(SHA256.HashData(ownedRaw));
            return new(sha, headers.ListId, headers.ListUnsubscribe);
        }
        finally { chargedCharacters = budget.Charged; }
    }

    // Locate a whole bounded original header block before decoding. This adds
    // no field grammar or second tokenizer, and does not decode a body prefix.
    private static int CompleteHeaderLength(ReadOnlySpan<byte> raw)
    {
        var maximum = Math.Min(raw.Length, OriginalMailingListCleaningLimits.MaximumCompleteHeaderBytes);
        var position = 0;
        while (position < maximum)
        {
            var start = position;
            while (position < maximum && raw[position] != (byte)'\r' && raw[position] != (byte)'\n') position++;
            if (position == maximum) return 0;
            var empty = position == start;
            if (raw[position] == (byte)'\r') position++;
            if (position < maximum && raw[position] == (byte)'\n') position++;
            if (empty) return position;
        }
        return 0;
    }

    private sealed class HeaderTextAdmission(int maximum)
    {
        internal int Charged { get; private set; }
        internal bool Charge(int count)
        {
            if (count < 0 || count > maximum - Charged) return false;
            Charged += count; return true;
        }
    }

    private static CleaningMimeHeaderFields? ParseCore(string? rawMime, bool requireComplete,
        HeaderTextAdmission? budget, CancellationToken token)
    {
        if (string.IsNullOrEmpty(rawMime)) return requireComplete ? null : Empty;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentName = null;
        var currentValue = new StringBuilder();
        var listIdFieldCount = 0;
        var position = 0;
        var complete = false;
        while (position < rawMime.Length)
        {
            token.ThrowIfCancellationRequested();
            if (position >= MaxHeaderCharacters) return requireComplete ? null : Empty;
            var available = Math.Min(rawMime.Length - position, MaxHeaderCharacters - position);
            var line = rawMime.AsSpan(position, available);
            var separatorIndex = line.IndexOfAny('\r', '\n');
            if (separatorIndex < 0)
            {
                if (rawMime.Length - position > available) return requireComplete ? null : Empty;
                separatorIndex = available;
            }
            var rawLine = line[..separatorIndex];
            if (rawLine.Length == 0) { complete = true; break; }
            position += separatorIndex;
            if (position < rawMime.Length && rawMime[position] == '\r') position++;
            if (position < rawMime.Length && rawMime[position] == '\n') position++;
            if (position > MaxHeaderCharacters) return requireComplete ? null : Empty;
            if ((rawLine[0] == ' ' || rawLine[0] == '\t') && currentName is not null)
            {
                var folded = rawLine.Trim();
                if (budget is not null && !budget.Charge(checked(1 + folded.Length))) return null;
                currentValue.Append(' ');
                currentValue.Append(folded);
                continue;
            }
            if (!FlushHeader(headers, currentName, currentValue, budget)) return null;
            var separator = rawLine.IndexOf(':');
            if (separator <= 0)
            {
                if (requireComplete) return null;
                currentName = null;
                currentValue.Clear();
                continue;
            }
            var name = rawLine[..separator].Trim();
            var value = rawLine[(separator + 1)..].Trim();
            if (budget is not null && !budget.Charge(checked(name.Length + value.Length))) return null;
            currentName = name.ToString();
            if (string.Equals(currentName, "List-ID", StringComparison.OrdinalIgnoreCase)) listIdFieldCount++;
            currentValue.Clear();
            currentValue.Append(value);
        }
        if (requireComplete && !complete) return null;
        if (!FlushHeader(headers, currentName, currentValue, budget)) return null;
        return new(Header(headers, "List-ID"), Header(headers, "List-Unsubscribe"),
            Header(headers, "List-Unsubscribe-Post"), Header(headers, "Auto-Submitted"), Header(headers, "Precedence"))
        { ListIdFieldCount = listIdFieldCount };
    }

    private static bool FlushHeader(IDictionary<string, string> headers, string? name,
        StringBuilder value, HeaderTextAdmission? budget)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (headers.TryGetValue(name, out var existing))
        {
            if (budget is not null && !budget.Charge(checked(existing.Length + 2 + 2 * value.Length))) return false;
            headers[name] = $"{existing}, {value}";
        }
        else
        {
            if (budget is not null && !budget.Charge(value.Length)) return false;
            headers[name] = value.ToString();
        }
        return true;
    }

    private static string Header(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var value) ? value : string.Empty;
}
