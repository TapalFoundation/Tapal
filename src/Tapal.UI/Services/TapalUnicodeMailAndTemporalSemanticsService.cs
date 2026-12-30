// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Text;

namespace Tapal.App.Services;

public sealed record UnicodeMailAddressEvaluation(
    bool CanSendOverProvider,
    bool RequiresSmtpUtf8,
    string NormalizedAddress,
    string PunycodeDomain,
    string BidiIsolatedDisplayHeader,
    bool HasMixedScriptOrConfusableRisk,
    string? RefusalReason = null);

public sealed record TemporalZonePreservationSnapshot(
    DateTimeOffset OriginalInstantUtc,
    string IanaOrWindowsZoneId,
    TimeSpan OriginalUtcOffset,
    DateTimeOffset? ReconstructedNextLocalWallTime,
    bool PreservedOriginalOffsetAndZone);

/// <summary>
/// Unicode mail (<c>SMTPUTF8</c>/EAI), IDN/punycode spoof detection, bidi isolation, UTF-8 normalization,
/// and timezone/offset/DST original-timestamp preservation (<c>L3624</c>).
/// </summary>
public sealed class TapalUnicodeMailAndTemporalSemanticsService
{
    private const char FirstStrongIsolate = '\u2068';
    private const char PopDirectionalIsolate = '\u2069';

    public UnicodeMailAddressEvaluation EvaluateRecipientOrSenderAddress(
        string displayName,
        string emailAddress,
        bool providerSupportsSmtpUtf8)
    {
        if (string.IsNullOrWhiteSpace(emailAddress))
        {
            return new(false, false, string.Empty, string.Empty, string.Empty, false, "empty_email_address");
        }

        var normalizedAddress = emailAddress.Trim().Normalize(NormalizationForm.FormC);
        var atIndex = normalizedAddress.IndexOf('@');
        if (atIndex <= 0 || atIndex >= normalizedAddress.Length - 1)
        {
            return new(false, false, normalizedAddress, string.Empty, string.Empty, false, "malformed_email_address");
        }

        var localPart = normalizedAddress[..atIndex];
        var domainPart = normalizedAddress[(atIndex + 1)..];
        var requiresSmtpUtf8 = !IsAsciiOnly(localPart);

        string punycodeDomain;
        try
        {
            var idn = new IdnMapping();
            punycodeDomain = idn.GetAscii(domainPart);
        }
        catch (ArgumentException)
        {
            return new(false, requiresSmtpUtf8, normalizedAddress, string.Empty, string.Empty, true, "invalid_idn_domain");
        }

        var hasMixedScripts = HasMixedNonAsciiLatinAndOtherScripts(domainPart);
        var cleanDisplay = (displayName ?? string.Empty).Normalize(NormalizationForm.FormC).Trim();
        var isolatedDisplay = string.IsNullOrEmpty(cleanDisplay)
            ? $"{FirstStrongIsolate}{normalizedAddress}{PopDirectionalIsolate}"
            : $"{FirstStrongIsolate}{cleanDisplay}{PopDirectionalIsolate} <{FirstStrongIsolate}{normalizedAddress}{PopDirectionalIsolate}>";

        if (requiresSmtpUtf8 && !providerSupportsSmtpUtf8)
        {
            return new(
                CanSendOverProvider: false,
                RequiresSmtpUtf8: true,
                NormalizedAddress: normalizedAddress,
                PunycodeDomain: punycodeDomain,
                BidiIsolatedDisplayHeader: isolatedDisplay,
                HasMixedScriptOrConfusableRisk: hasMixedScripts,
                RefusalReason: "provider_lacks_smtputf8_eai_support");
        }

        return new(
            CanSendOverProvider: true,
            RequiresSmtpUtf8: requiresSmtpUtf8,
            NormalizedAddress: normalizedAddress,
            PunycodeDomain: punycodeDomain,
            BidiIsolatedDisplayHeader: isolatedDisplay,
            HasMixedScriptOrConfusableRisk: hasMixedScripts);
    }

    public TemporalZonePreservationSnapshot PreserveTimestampAndZone(
        DateTimeOffset originalTimestamp,
        string zoneId,
        int? addDaysForWallClockSchedule = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zoneId);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var utc = originalTimestamp.ToUniversalTime();
        DateTimeOffset? nextWall = null;
        if (addDaysForWallClockSchedule.HasValue)
        {
            var localWall = TimeZoneInfo.ConvertTime(originalTimestamp, tz);
            var targetUnspecified = DateTime.SpecifyKind(localWall.DateTime.AddDays(addDaysForWallClockSchedule.Value), DateTimeKind.Unspecified);
            var resolvedOffset = tz.GetUtcOffset(targetUnspecified);
            nextWall = new DateTimeOffset(targetUnspecified, resolvedOffset);
        }

        return new(
            OriginalInstantUtc: utc,
            IanaOrWindowsZoneId: tz.Id,
            OriginalUtcOffset: originalTimestamp.Offset,
            ReconstructedNextLocalWallTime: nextWall,
            PreservedOriginalOffsetAndZone: true);
    }

    private static bool IsAsciiOnly(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] > 0x7F) return false;
        }
        return true;
    }

    private static bool HasMixedNonAsciiLatinAndOtherScripts(string domain)
    {
        var hasAsciiLatin = false;
        var hasCyrillicOrGreek = false;
        for (var i = 0; i < domain.Length; i++)
        {
            var ch = domain[i];
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) hasAsciiLatin = true;
            else if (ch is (>= '\u0400' and <= '\u04FF') or (>= '\u0370' and <= '\u03FF')) hasCyrillicOrGreek = true;
        }

        return hasAsciiLatin && hasCyrillicOrGreek;
    }
}
