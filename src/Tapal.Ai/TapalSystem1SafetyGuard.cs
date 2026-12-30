// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Text;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;

namespace Tapal.Ai;

/// <summary>
/// Tapal System-1 safety guard composing Framework's <see cref="AvaSystem1BaselineSafetyGuard"/>
/// with linear-time phishing/credential-harvesting detection and communication PII redaction
/// across email, calendar, and chat payloads.
/// </summary>
public sealed class TapalSystem1SafetyGuard : IAiSystem1SafetyGuard
{
    private static readonly string[] PhishingAndHarvestingPhrases =
    [
        "verify your password immediately",
        "confirm your banking credentials",
        "wire transfer urgently",
        "click here to unlock your account",
        "reset your mfa token now",
        "urgent gift card purchase",
        "send your otp code",
        "share your one-time passcode",
        "update your payroll bank details immediately",
        "enter your master password to prevent suspension",
    ];

    private static readonly string[] MailAuthSecretPrefixes =
    [
        "Authorization: ",
        "X-OAuth-Token: ",
        "APP_PASSWORD=",
        "IMAP_PASSWORD=",
        "SMTP_PASSWORD=",
        "OAUTH_REFRESH_TOKEN=",
    ];

    private readonly IAiSystem1SafetyGuard _baselineGuard;

    public TapalSystem1SafetyGuard(IAiSystem1SafetyGuard? baselineGuard = null)
    {
        _baselineGuard = baselineGuard ?? AvaSystem1BaselineSafetyGuard.Instance;
    }

    public static TapalSystem1SafetyGuard Instance { get; } = new();

    public async Task<AiSafetyDecision> EvaluateAsync(AiSafetyCheckRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var baseline = await _baselineGuard.EvaluateAsync(request, ct).ConfigureAwait(false);
        if (baseline.Action == AiSafetyAction.Block)
            return baseline;

        if (ContainsMailCredentialLine(request.Content))
        {
            return new AiSafetyDecision(
                Action: AiSafetyAction.Block,
                RiskCategories: baseline.RiskCategories | AiSafetyRiskCategory.CredentialLeak,
                AllowsCloudEgress: false,
                RedactedContent: null,
                Spans: ImmutableArray<AiPiiSpan>.Empty,
                DiagnosticCode: "tapal_mail_credential_blocked",
                Reason: "Mail/auth credential material detected; blocked fail-closed by Tapal System-1 guard.");
        }

        if (request.Direction is AiSafetyDirection.InboundPrompt or AiSafetyDirection.ToolResult &&
            ContainsPhishingLure(request.Content))
        {
            return new AiSafetyDecision(
                Action: AiSafetyAction.Block,
                RiskCategories: baseline.RiskCategories | AiSafetyRiskCategory.PromptInjection | AiSafetyRiskCategory.PolicyRefusal,
                AllowsCloudEgress: false,
                RedactedContent: null,
                Spans: ImmutableArray<AiPiiSpan>.Empty,
                DiagnosticCode: "tapal_phishing_lure_blocked",
                Reason: "Potential phishing or credential-harvesting lure detected; blocked by Tapal System-1 guard.");
        }

        var baselineSpans = baseline.Spans.IsDefault ? ImmutableArray<AiPiiSpan>.Empty : baseline.Spans;
        var phoneSpans = CollectNonOverlappingPhoneSpans(request.Content, baselineSpans);
        if (phoneSpans.IsEmpty)
            return baseline;

        var mergedSpans = MergeSortedSpans(baselineSpans, phoneSpans);
        if (request.TargetBackend == AiBackendKind.CloudProvider)
        {
            if (request.AllowRedaction)
            {
                var redacted = ApplyRedactions(request.Content, mergedSpans);
                return new AiSafetyDecision(
                    Action: AiSafetyAction.RedactAndAllow,
                    RiskCategories: baseline.RiskCategories | AiSafetyRiskCategory.PiiExposure,
                    AllowsCloudEgress: true,
                    RedactedContent: redacted,
                    Spans: mergedSpans,
                    DiagnosticCode: "pii_redacted_for_cloud",
                    Reason: $"Redacted {mergedSpans.Length} PII span(s) prior to cloud egress.");
            }

            return new AiSafetyDecision(
                Action: AiSafetyAction.RouteLocalOnly,
                RiskCategories: baseline.RiskCategories | AiSafetyRiskCategory.PiiExposure,
                AllowsCloudEgress: false,
                RedactedContent: null,
                Spans: mergedSpans,
                DiagnosticCode: "pii_requires_local_routing",
                Reason: $"Detected {mergedSpans.Length} PII span(s); cloud redaction disabled, route locally.");
        }

        return new AiSafetyDecision(
            Action: baseline.Action == AiSafetyAction.Unspecified ? AiSafetyAction.Allow : baseline.Action,
            RiskCategories: baseline.RiskCategories | AiSafetyRiskCategory.PiiExposure,
            AllowsCloudEgress: false,
            RedactedContent: null,
            Spans: mergedSpans,
            DiagnosticCode: string.IsNullOrEmpty(baseline.DiagnosticCode) || baseline.DiagnosticCode == "clean"
                ? "pii_kept_local"
                : baseline.DiagnosticCode,
            Reason: baseline.Reason ?? "PII permitted for local-only execution.");
    }

    private static bool ContainsPhishingLure(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var phrase in PhishingAndHarvestingPhrases)
        {
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool ContainsMailCredentialLine(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var prefix in MailAuthSecretPrefixes)
        {
            var idx = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var boundaryOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
                if (boundaryOk && CountNonWhitespaceValueChars(text, idx + prefix.Length) >= 8)
                    return true;
            }
        }

        return false;
    }

    private static int CountNonWhitespaceValueChars(string text, int start)
    {
        var count = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n')
                break;
            if (!char.IsWhiteSpace(c))
                count++;
        }

        return count;
    }

    private static ImmutableArray<AiPiiSpan> CollectNonOverlappingPhoneSpans(
        string text,
        ImmutableArray<AiPiiSpan> existingSpans)
    {
        if (string.IsNullOrEmpty(text))
            return ImmutableArray<AiPiiSpan>.Empty;

        var results = ImmutableArray.CreateBuilder<AiPiiSpan>();
        var i = 0;
        while (i < text.Length)
        {
            if (TryMatchPhoneAt(text, i, out var length))
            {
                if (!OverlapsExisting(existingSpans, i, length) &&
                    !OverlapsExisting(results, i, length))
                {
                    results.Add(new AiPiiSpan("phone", i, length, "[REDACTED_PHONE]"));
                }

                i += length;
                continue;
            }

            i++;
        }

        return results.ToImmutable();
    }

    private static bool TryMatchPhoneAt(string text, int start, out int length)
    {
        length = 0;
        if (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '.'))
            return false;

        var ch = text[start];
        if (ch == '+')
        {
            if (start + 1 >= text.Length || !char.IsAsciiDigit(text[start + 1]))
                return false;

            var pos = start + 1;
            var digits = 0;
            var separators = 0;
            var lastWasSep = false;
            while (pos < text.Length && pos - start < 24)
            {
                var c = text[pos];
                if (char.IsAsciiDigit(c))
                {
                    digits++;
                    lastWasSep = false;
                    pos++;
                }
                else if (c is '-' or ' ' or '(' or ')' && !lastWasSep)
                {
                    if (c is '-' or ' ')
                        separators++;
                    lastWasSep = true;
                    pos++;
                }
                else
                {
                    break;
                }
            }

            while (pos > start && text[pos - 1] is ' ' or '-')
                pos--;

            if (digits is < 9 or > 15 || separators < 2)
                return false;

            if (pos < text.Length && char.IsLetterOrDigit(text[pos]))
                return false;

            length = pos - start;
            return true;
        }

        if (ch == '(' &&
            start + 13 < text.Length &&
            char.IsAsciiDigit(text[start + 1]) &&
            char.IsAsciiDigit(text[start + 2]) &&
            char.IsAsciiDigit(text[start + 3]) &&
            text[start + 4] == ')')
        {
            var pos = start + 5;
            if (pos < text.Length && text[pos] == ' ')
                pos++;
            if (pos + 7 < text.Length &&
                IsAsciiDigits(text, pos, 3) &&
                text[pos + 3] is '-' or ' ' &&
                IsAsciiDigits(text, pos + 4, 4))
            {
                var end = pos + 8;
                if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '-'))
                    return false;

                length = end - start;
                return true;
            }
        }

        if (char.IsAsciiDigit(ch) &&
            start + 12 <= text.Length &&
            IsAsciiDigits(text, start, 3) &&
            text[start + 3] == '-' &&
            IsAsciiDigits(text, start + 4, 3) &&
            text[start + 7] == '-' &&
            IsAsciiDigits(text, start + 8, 4))
        {
            var end = start + 12;
            if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '-'))
                return false;

            length = 12;
            return true;
        }

        return false;
    }

    private static bool IsAsciiDigits(string text, int start, int count)
    {
        if (start + count > text.Length)
            return false;

        for (var i = 0; i < count; i++)
        {
            if (!char.IsAsciiDigit(text[start + i]))
                return false;
        }

        return true;
    }

    private static bool OverlapsExisting(IEnumerable<AiPiiSpan> existing, int start, int length)
    {
        var end = start + length;
        foreach (var span in existing)
        {
            if (start < span.Start + span.Length && end > span.Start)
                return true;
        }

        return false;
    }

    private static ImmutableArray<AiPiiSpan> MergeSortedSpans(
        ImmutableArray<AiPiiSpan> first,
        ImmutableArray<AiPiiSpan> second)
    {
        var merged = new List<AiPiiSpan>(first.Length + second.Length);
        merged.AddRange(first);
        merged.AddRange(second);
        merged.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return [.. merged];
    }

    private static string ApplyRedactions(string text, ImmutableArray<AiPiiSpan> sortedSpans)
    {
        var sb = new StringBuilder(text.Length + sortedSpans.Length * 16);
        var cursor = 0;
        foreach (var span in sortedSpans)
        {
            if (span.Start > cursor)
                sb.Append(text, cursor, span.Start - cursor);
            sb.Append(span.ReplacementToken);
            cursor = span.Start + span.Length;
        }

        if (cursor < text.Length)
            sb.Append(text, cursor, text.Length - cursor);

        return sb.ToString();
    }
}
