// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.AI.Abstractions;

namespace Tapal.Ai;

/// <summary>
/// Resolves Ava Wave 39 Stage 2 <see cref="AiLanguageTrack"/> selection (<see cref="AiLanguageTrack.Global"/>
/// default vs <see cref="AiLanguageTrack.Indic"/> for Indian languages and Indic scripts) without altering
/// legacy wire payloads when no explicit track or Indic context is requested.
/// </summary>
public static class TapalAiLanguageTrack
{
    private static readonly HashSet<string> IndicTagsAndNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "as",
        "assamese",
        "bn",
        "bengali",
        "brx",
        "bodo",
        "doi",
        "dogri",
        "gu",
        "gujarati",
        "hi",
        "hindi",
        "indic",
        "kn",
        "kannada",
        "kok",
        "konkani",
        "ks",
        "kashmiri",
        "mai",
        "maithili",
        "ml",
        "malayalam",
        "mni",
        "manipuri",
        "mr",
        "marathi",
        "ne",
        "nepali",
        "or",
        "odia",
        "oriya",
        "pa",
        "punjabi",
        "sa",
        "sanskrit",
        "sat",
        "santali",
        "sd",
        "sindhi",
        "ta",
        "tamil",
        "te",
        "telugu",
        "ur",
        "urdu",
    };

    public static AiLanguageTrack DefaultTrack => AiLanguageTrack.Global;

    public static bool IsIndicLanguageTag(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag))
            return false;

        var trimmed = languageTag.Trim();
        var separatorIndex = trimmed.IndexOfAny(['-', '_']);
        var primary = separatorIndex > 0 ? trimmed[..separatorIndex] : trimmed;
        return IndicTagsAndNames.Contains(primary) || IndicTagsAndNames.Contains(trimmed);
    }

    public static bool ContainsIndicScript(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var ch in text)
        {
            if (ch is >= '\u0900' and <= '\u0D7F')
                return true;
        }

        return false;
    }

    public static AiLanguageTrack ResolveTrack(
        AiLanguageTrack? explicitTrack = null,
        string? targetLanguageTag = null,
        params string?[] sampleTexts)
    {
        AiRoutingPolicy.ValidateOptionalLanguageTrack(explicitTrack, nameof(explicitTrack));
        if (explicitTrack is { } selected)
            return selected;

        if (IsIndicLanguageTag(targetLanguageTag))
            return AiLanguageTrack.Indic;

        if (sampleTexts is not null)
        {
            foreach (var sample in sampleTexts)
            {
                if (ContainsIndicScript(sample))
                    return AiLanguageTrack.Indic;
            }
        }

        return AiLanguageTrack.Global;
    }

    public static AiRoutingPolicy WithLanguageTrack(AiRoutingPolicy routing, AiLanguageTrack languageTrack)
    {
        ArgumentNullException.ThrowIfNull(routing);
        routing.Validate();
        AiRoutingPolicy.ValidateOptionalLanguageTrack(languageTrack, nameof(languageTrack));
        return routing.LanguageTrack == languageTrack
            ? routing
            : routing with { LanguageTrack = languageTrack };
    }

    public static AiRoutingPolicy ApplyToRouting(
        AiRoutingPolicy routing,
        AiLanguageTrack? explicitTrack = null,
        string? targetLanguageTag = null,
        params string?[] sampleTexts)
    {
        ArgumentNullException.ThrowIfNull(routing);
        routing.Validate();
        AiRoutingPolicy.ValidateOptionalLanguageTrack(explicitTrack, nameof(explicitTrack));

        if (explicitTrack is { } forced)
        {
            return routing.LanguageTrack == forced
                ? routing
                : routing with { LanguageTrack = forced };
        }

        if (routing.LanguageTrack is not null)
            return routing;

        if (IsIndicLanguageTag(targetLanguageTag))
            return routing with { LanguageTrack = AiLanguageTrack.Indic };

        if (sampleTexts is not null)
        {
            foreach (var sample in sampleTexts)
            {
                if (ContainsIndicScript(sample))
                    return routing with { LanguageTrack = AiLanguageTrack.Indic };
            }
        }

        return routing;
    }

    public static bool TryParseTrackOption(string? value, out AiLanguageTrack? track)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            track = null;
            return true;
        }

        var normalized = value.Trim();
        if (string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
        {
            track = null;
            return true;
        }

        if (string.Equals(normalized, "global", StringComparison.OrdinalIgnoreCase))
        {
            track = AiLanguageTrack.Global;
            return true;
        }

        if (string.Equals(normalized, "indic", StringComparison.OrdinalIgnoreCase))
        {
            track = AiLanguageTrack.Indic;
            return true;
        }

        track = null;
        return false;
    }
}
