// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using MimeKit;

namespace Tapal.Mime;

/// <summary>
/// One opt-in literal original header observation, not URI-safety, sender/DKIM,
/// consent, browser, mailto or one-click effect authority. Unsupported forms
/// remain Unknown. Original byte owners clear their buffers; strings cannot be.
/// </summary>
public sealed class MimeUnsubscribeHeaderObservation
{
    public const int MaximumHeaderBytes = 64 * 1024;
    public const int MaximumTargets = 5;
    public const int MaximumTargetCharacters = 2048;

    private MimeUnsubscribeHeaderObservation(VerifiedMimeListId listIdentity, List<string> targets)
    {
        ListIdentity = listIdentity;
        Targets = Array.AsReadOnly(targets.ToArray());
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public VerifiedMimeListId ListIdentity { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Targets { get; }
    public override string ToString() => "Original unsubscribe-header observation; targets omitted.";

    internal static MimeUnsubscribeHeaderObservation? FromParsedHeaders(HeaderList headers,
        VerifiedMimeListId? listIdentity, int remainingProjectedCharacters,
        out int chargedCharacters, CancellationToken cancellationToken)
    {
        chargedCharacters = 0;
        if (listIdentity is null) return null;
        Header? unsubscribe = null;
        foreach (var header in headers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!header.Field.Equals("List-Unsubscribe", StringComparison.OrdinalIgnoreCase)) continue;
            if (unsubscribe is not null) return null;
            unsubscribe = header;
        }
        if (unsubscribe is null || unsubscribe.RawValue.Length is 0 or > MaximumHeaderBytes)
            return null;
        var raw = unsubscribe.RawValue.AsSpan();
        for (var index = 0; index < raw.Length; index++)
        {
            if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var value = raw[index];
            if (value > 0x7e || value < 0x20 && value is not (9 or 10 or 13)) return null;
        }
        // Encoded words must not manufacture a different apparent literal token.
        if (raw.IndexOf("=?"u8) >= 0) return null;
        // Charge BOTH full-header text destinations and all five target slots
        // BEFORE the first Header.Value. Later syntax refusals keep the charge.
        var charge = checked(2 * raw.Length + MaximumTargets * MaximumTargetCharacters);
        if (charge > remainingProjectedCharacters) return null;
        chargedCharacters = charge;
        var text = unsubscribe.Value;
        if (text.Length > MaximumHeaderBytes) return null;
        var targets = new List<string>(MaximumTargets);
        var position = 0;
        while (TryReadBracketedTarget(text, position, out var open, out var close))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSeparator(text.AsSpan(position, open - position), targets.Count == 0) ||
                targets.Count == MaximumTargets) return null;
            var target = text.AsSpan(open + 1, close - open - 1);
            if (target.Length is 0 or > MaximumTargetCharacters) return null;
            foreach (var character in target)
                if (character <= ' ' || character > '~' || character is '<' or '>') return null;
            foreach (var prior in targets)
                if (target.SequenceEqual(prior.AsSpan())) return null;
            // Literal case, percent escapes and entity-looking text remain intact.
            // A later published shared URI core owns destination/scheme admission.
            targets.Add(target.ToString());
            position = close + 1;
        }
        if (targets.Count == 0 || !IsHeaderWhitespace(text.AsSpan(position))) return null;
        return new MimeUnsubscribeHeaderObservation(listIdentity, targets);
    }

    /// <summary>
    /// Original Cleaning advisory tokenizer moved once, preserving bracket-first
    /// and comma-fallback semantics. Its caller retains the original input bound;
    /// advisory strings cannot construct a verified observation or action right.
    /// </summary>
    public static IReadOnlyList<string> ReadAdvisoryTargets(string value)
    {
        var targets = new List<string>();
        var index = 0;
        while (index < value.Length &&
            TryReadBracketedTarget(value, index, out var start, out var end))
        {
            var target = value[(start + 1)..end].Trim();
            if (!string.IsNullOrWhiteSpace(target)) targets.Add(target);
            index = end + 1;
        }
        if (targets.Count > 0) return targets;
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(target => target.Trim().Trim('<', '>'))
            .Where(target => !string.IsNullOrWhiteSpace(target)).ToArray();
    }

    // One physical bracket scan serves both modes. Only the verified projection
    // requires the complete separators/remainder and refuses an accepted prefix.
    private static bool TryReadBracketedTarget(string value, int position, out int open, out int close)
    {
        open = value.IndexOf('<', position);
        close = open < 0 ? -1 : value.IndexOf('>', open + 1);
        return close >= 0;
    }

    private static bool IsSeparator(ReadOnlySpan<char> value, bool first)
    {
        var index = 0;
        while (index < value.Length && IsHeaderWhitespace(value[index])) index++;
        if (!first)
        {
            if (index == value.Length || value[index++] != ',') return false;
            while (index < value.Length && IsHeaderWhitespace(value[index])) index++;
        }
        return index == value.Length;
    }

    private static bool IsHeaderWhitespace(ReadOnlySpan<char> value)
    {
        foreach (var character in value) if (!IsHeaderWhitespace(character)) return false;
        return true;
    }
    private static bool IsHeaderWhitespace(char value) => value is ' ' or '\t' or '\r' or '\n';
}
