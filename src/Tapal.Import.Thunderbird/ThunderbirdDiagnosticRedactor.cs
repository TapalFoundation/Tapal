// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;

namespace Tapal.Import.Thunderbird;

public sealed record RedactedThunderbirdDiagnosticEntry(
    ThunderbirdDiscoveryCode Code,
    string PathToken,
    string ServerToken,
    bool RequiresReview);

public sealed record RedactedThunderbirdRuleReviewEntry(
    string RuleHashToken,
    string DispositionCode);

/// <summary>
/// Produces privacy-safe redacted Thunderbird support diagnostic projections by hashing
/// filesystem paths, server keys, and raw rule strings before Support export exposure.
/// </summary>
public static class ThunderbirdDiagnosticRedactor
{
    public static IReadOnlyList<RedactedThunderbirdDiagnosticEntry> RedactDiscovery(
        ThunderbirdMailboxDiscoveryResult discovery)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        if (discovery.Diagnostics.Count == 0)
            return [];

        var result = new List<RedactedThunderbirdDiagnosticEntry>(discovery.Diagnostics.Count);
        foreach (var diag in discovery.Diagnostics)
        {
            var pathToken = string.IsNullOrWhiteSpace(diag.Path)
                ? "path-none"
                : "path-sha256:" + ShortHash(diag.Path);
            var serverToken = string.IsNullOrWhiteSpace(diag.ServerKey)
                ? "server-none"
                : "server-sha256:" + ShortHash(diag.ServerKey);

            result.Add(new RedactedThunderbirdDiagnosticEntry(
                diag.Code,
                pathToken,
                serverToken,
                diag.RequiresReview));
        }

        return result;
    }

    public static RedactedThunderbirdRuleReviewEntry RedactRuleReview(
        string ruleName,
        string reason,
        string dispositionCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dispositionCode);
        var material = (ruleName ?? string.Empty) + "\n" + (reason ?? string.Empty);
        return new RedactedThunderbirdRuleReviewEntry(
            "rule-sha256:" + ShortHash(material),
            dispositionCode.Trim());
    }

    private static string ShortHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12].ToLowerInvariant();
}
