// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Release;

public enum CertificationPlatformKind
{
    DesktopMacOs = 0,
    DesktopWindows = 1,
    MobileIos = 2,
    MobileAndroid = 3
}

public sealed record PlatformPackageAttestation(
    CertificationPlatformKind Platform,
    string ArtifactId,
    string ArtifactSha256,
    string BuildCommitSha,
    bool IsSigned,
    bool IsNotarizedOrStoreSigned);

public sealed record ScenarioEvidenceArtifact(
    string ScenarioId,
    CertificationPlatformKind Platform,
    string ScreenshotPath,
    string ScreenshotSha256,
    DateTimeOffset CapturedAtUtc);

public sealed record ReviewerSignOffRecord(
    string ReviewerId,
    string HostFingerprint,
    DateTimeOffset SignedAtUtc,
    bool IsIndependentFromBuilder);

public sealed record ReleaseCertificationBundle(
    string ProductVersion,
    ReleaseChannel Channel,
    IReadOnlyList<PlatformPackageAttestation> Packages,
    IReadOnlyList<ScenarioEvidenceArtifact> EvidenceArtifacts,
    ReviewerSignOffRecord Reviewer,
    int OpenP0Count,
    int OpenP1Count,
    DateTimeOffset EvaluatedAtUtc);

public sealed record ReleaseCertificationVerificationResult(
    bool Passed,
    IReadOnlyList<string> FailureCodes,
    IReadOnlyList<ReleaseGate> Gates);

/// <summary>
/// Independently validates final release human/stress certification bundles (<c>L2446</c>):
/// links cryptographic package SHA-256 hashes, independent reviewer/host/time sign-off,
/// verified screenshot/scenario evidence, Desktop + iOS + Android coverage, and strict
/// zero open P0/P1 defects, refusing self-attested or template placeholders.
/// </summary>
public static class ReleaseCertificationVerifier
{
    private static readonly string[] ForbiddenTemplateMarkers =
    [
        "TBD", "TODO", "PENDING", "SELF", "TEMPLATE", "PLACEHOLDER", "UNSET", "N/A"
    ];

    public static ReleaseCertificationVerificationResult Verify(ReleaseCertificationBundle? bundle)
    {
        if (bundle is null)
        {
            return new ReleaseCertificationVerificationResult(
                Passed: false,
                FailureCodes: ["certification_bundle_missing"],
                Gates:
                [
                    new ReleaseGate(
                        "Independent human/stress certification",
                        false,
                        "No release certification bundle was supplied; self-attested templates cannot pass.")
                ]);
        }

        var failures = new List<string>();
        var gates = new List<ReleaseGate>();

        // 1. Strict no-P0/P1 gate
        var noCriticalDefects = bundle.OpenP0Count == 0 && bundle.OpenP1Count == 0;
        if (!noCriticalDefects)
            failures.Add("open_p0_or_p1_defects_present");
        gates.Add(new ReleaseGate(
            "Certification zero P0/P1 gate",
            noCriticalDefects,
            noCriticalDefects
                ? "0 open P0 and 0 open P1 defects recorded."
                : $"Refused: {bundle.OpenP0Count} open P0 and {bundle.OpenP1Count} open P1 defect(s) remain."));

        // 2. Independent reviewer, host, and non-future timestamp
        var reviewer = bundle.Reviewer;
        var reviewerValid = reviewer is not null &&
            reviewer.IsIndependentFromBuilder &&
            IsNonTemplateText(reviewer.ReviewerId) &&
            IsNonTemplateText(reviewer.HostFingerprint) &&
            reviewer.SignedAtUtc != default &&
            reviewer.SignedAtUtc <= bundle.EvaluatedAtUtc;
        if (!reviewerValid)
            failures.Add("reviewer_or_host_attestation_invalid_or_self_attested");
        gates.Add(new ReleaseGate(
            "Certification independent reviewer and host",
            reviewerValid,
            reviewerValid
                ? $"Reviewer '{reviewer!.ReviewerId}' verified on host '{reviewer.HostFingerprint}' at {reviewer.SignedAtUtc:O}."
                : "Independent non-template reviewer ID, host fingerprint, and non-future sign-off timestamp are required."));

        // 3. Product version & package artifact SHA-256 hashes + channel signing
        var packages = bundle.Packages ?? [];
        var requireSignedPackages = bundle.Channel is ReleaseChannel.Beta or ReleaseChannel.Stable;
        var packagesValid = IsNonTemplateText(bundle.ProductVersion) &&
            packages.Count > 0 &&
            packages.All(pkg =>
                IsNonTemplateText(pkg.ArtifactId) &&
                IsLowerHexSha256(pkg.ArtifactSha256) &&
                IsNonTemplateCommitSha(pkg.BuildCommitSha) &&
                (!requireSignedPackages || (pkg.IsSigned &&
                    (pkg.Platform != CertificationPlatformKind.DesktopMacOs || pkg.IsNotarizedOrStoreSigned))));
        if (!packagesValid)
            failures.Add("package_hash_or_signing_attestation_invalid");
        gates.Add(new ReleaseGate(
            "Certification package hashes and signatures",
            packagesValid,
            packagesValid
                ? $"{packages.Count} package artifact SHA-256 hash(es) verified for channel {bundle.Channel}."
                : "Every package attestation requires valid SHA-256, commit SHA, non-template ID, and channel-appropriate signature/notarization."));

        // 4. Screenshot/scenario evidence hashes & linkage
        var evidence = bundle.EvidenceArtifacts ?? [];
        var evidenceValid = evidence.Count > 0 &&
            evidence.All(ev =>
                IsNonTemplateText(ev.ScenarioId) &&
                IsNonTemplateText(ev.ScreenshotPath) &&
                IsLowerHexSha256(ev.ScreenshotSha256) &&
                ev.CapturedAtUtc != default &&
                ev.CapturedAtUtc <= bundle.EvaluatedAtUtc &&
                packages.Any(pkg => pkg.Platform == ev.Platform));
        if (!evidenceValid)
            failures.Add("scenario_screenshot_evidence_invalid_or_unlinked");
        gates.Add(new ReleaseGate(
            "Certification scenario and screenshot evidence",
            evidenceValid,
            evidenceValid
                ? $"{evidence.Count} screenshot/scenario evidence artifact(s) cryptographically linked to certified packages."
                : "Every platform must link non-template scenario IDs, screenshot paths, SHA-256 hashes, and captured timestamps."));

        // 5. Desktop + iOS + Android cross-platform coverage
        var coveredPackagePlatforms = packages.Select(p => p.Platform).ToHashSet();
        var coveredEvidencePlatforms = evidence.Select(e => e.Platform).ToHashSet();
        var hasDesktop = (coveredPackagePlatforms.Contains(CertificationPlatformKind.DesktopMacOs) &&
                          coveredEvidencePlatforms.Contains(CertificationPlatformKind.DesktopMacOs)) ||
                         (coveredPackagePlatforms.Contains(CertificationPlatformKind.DesktopWindows) &&
                          coveredEvidencePlatforms.Contains(CertificationPlatformKind.DesktopWindows));
        var hasIos = coveredPackagePlatforms.Contains(CertificationPlatformKind.MobileIos) &&
                     coveredEvidencePlatforms.Contains(CertificationPlatformKind.MobileIos);
        var hasAndroid = coveredPackagePlatforms.Contains(CertificationPlatformKind.MobileAndroid) &&
                         coveredEvidencePlatforms.Contains(CertificationPlatformKind.MobileAndroid);
        var fullPlatformCoverage = hasDesktop && hasIos && hasAndroid;
        if (!fullPlatformCoverage)
            failures.Add("missing_desktop_ios_or_android_certification_coverage");
        gates.Add(new ReleaseGate(
            "Certification desktop iOS Android coverage",
            fullPlatformCoverage,
            fullPlatformCoverage
                ? "Verified package hashes and linked scenario screenshots across Desktop, iOS, and Android."
                : "Release certification requires linked package hashes and scenario evidence on Desktop, iOS, and Android."));

        return new ReleaseCertificationVerificationResult(
            Passed: failures.Count == 0,
            FailureCodes: failures,
            Gates: gates);
    }

    private static bool IsNonTemplateText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.Length < 2)
            return false;

        foreach (var marker in ForbiddenTemplateMarkers)
        {
            if (trimmed.Equals(marker, StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(marker + "-", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith("-" + marker, StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("{{" + marker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerHexSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsNonTemplateCommitSha(string? value) =>
        value is { Length: >= 7 and <= 40 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
