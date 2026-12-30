// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

/// <summary>The one narrow observed List-ID spelling/equality policy, never MIME or action proof.</summary>
public static class ObservedMailingListIdentity
{
    public const int MaximumCharacters = 253;
    // Only use after IsSupported. The admitted alphabet is ASCII, so this has
    // the same equality as SQLite's built-in NOCASE, with no culture folding.
    public static StringComparer Comparer { get; } = StringComparer.OrdinalIgnoreCase;

    public static bool IsSupported(string? value) => value is not null && IsSupported(value.AsSpan());

    public static bool IsSupported(ReadOnlySpan<char> value)
    {
        if (value.Length is < 3 or > MaximumCharacters || value[0] == '.' || value[^1] == '.') return false;
        var separator = false;
        var previous = '\0';
        foreach (var character in value)
        {
            if (!((character >= 'A' && character <= 'Z') ||
                  (character >= 'a' && character <= 'z') ||
                  (character >= '0' && character <= '9') ||
                  character is '.' or '-' or '_' or '+')) return false;
            if (character == '.')
            {
                if (previous == '.') return false;
                separator = true;
            }
            previous = character;
        }
        return separator;
    }
}
