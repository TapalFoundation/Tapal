namespace Tapal.Release;

public enum ReleaseChannel
{
    Alpha,
    Beta,
    Stable
}

public enum PackagePlatform
{
    MacOs,
    Windows,
    Linux
}

public enum SigningStatus
{
    NotRequired,
    MissingCredentials,
    Ready
}

public sealed record PackageTarget(
    string Id,
    PackagePlatform Platform,
    string RuntimeIdentifier,
    string ArtifactKind,
    bool RequiresSigning,
    bool RequiresNotarization,
    IReadOnlyList<string> SigningEnvironmentVariables);

public sealed record AutoUpdateChannel(
    ReleaseChannel Channel,
    string FeedName,
    bool RequiresSignedArtifacts,
    string PromotionRule);

public sealed record PerformanceBudget(
    string Metric,
    string Target,
    int? MaxMilliseconds,
    int? MaxMegabytes,
    int? MinimumItemsPerMinute,
    string Measurement);

public sealed record SecurityReviewItem(
    string Area,
    string Control,
    string Evidence,
    bool RequiredForAlpha,
    bool RequiredForBeta,
    bool RequiredForStable)
{
    public bool IsRequiredFor(ReleaseChannel channel) =>
        channel switch
        {
            ReleaseChannel.Alpha => RequiredForAlpha,
            ReleaseChannel.Beta => RequiredForBeta,
            ReleaseChannel.Stable => RequiredForStable,
            _ => false
        };
}

public sealed record MigrationGuide(
    string Source,
    string DocumentPath,
    string Acceptance);

public sealed record ReleaseGate(
    string Name,
    bool Passed,
    string Evidence);

public sealed record ReleaseReadinessReport(
    ReleaseChannel Channel,
    int PackageTargetsWithSatisfiedPrerequisites,
    int PackageTargetsWithMissingPrerequisites,
    IReadOnlyList<ReleaseGate> Gates)
{
    public bool IsReady => Gates.All(gate => gate.Passed);

    public string Summary =>
        IsReady
            ? $"{Channel} release gates are ready across {PackageTargetsWithSatisfiedPrerequisites} package target(s)."
            : $"{Channel} release has {Gates.Count(gate => !gate.Passed)} unverified gate(s) and {PackageTargetsWithMissingPrerequisites} missing package prerequisite(s).";
}

public static class TapalReleasePlan
{
    public const string ProductVersion = "0.5.6";

    // Current desktop release candidates. Mobile distribution is governed by
    // the Android and Apple release trains, not this desktop package list.
    public static IReadOnlyList<PackageTarget> PackageTargets { get; } =
    [
        new(
            "macos-arm64",
            PackagePlatform.MacOs,
            "osx-arm64",
            ".app bundle inside DMG",
            RequiresSigning: true,
            RequiresNotarization: true,
            ["TAPAL_MACOS_CODESIGN_IDENTITY", "TAPAL_APPLE_ID", "TAPAL_APPLE_TEAM_ID", "TAPAL_APPLE_APP_PASSWORD"]),
        new(
            "macos-x64",
            PackagePlatform.MacOs,
            "osx-x64",
            ".app bundle inside DMG",
            RequiresSigning: true,
            RequiresNotarization: true,
            ["TAPAL_MACOS_CODESIGN_IDENTITY", "TAPAL_APPLE_ID", "TAPAL_APPLE_TEAM_ID", "TAPAL_APPLE_APP_PASSWORD"]),
        new(
            "windows-x64",
            PackagePlatform.Windows,
            "win-x64",
            "publish directory; signed MSIX or installer wrapper pending",
            RequiresSigning: true,
            RequiresNotarization: false,
            ["TAPAL_WINDOWS_CERT_PATH", "TAPAL_WINDOWS_CERT_PASSWORD"]),
        new(
            "windows-arm64",
            PackagePlatform.Windows,
            "win-arm64",
            "publish directory; signed MSIX or installer wrapper pending",
            RequiresSigning: true,
            RequiresNotarization: false,
            ["TAPAL_WINDOWS_CERT_PATH", "TAPAL_WINDOWS_CERT_PASSWORD"])
    ];

    // Linux source and local publishing stay available for development. These
    // targets are not counted by Evaluate or shown as current release targets.
    public static IReadOnlyList<PackageTarget> DevelopmentPublishTargets { get; } =
    [
        new(
            "linux-x64",
            PackagePlatform.Linux,
            "linux-x64",
            "publish directory; AppImage/deb/rpm wrapper pending",
            RequiresSigning: false,
            RequiresNotarization: false,
            []),
        new(
            "linux-arm64",
            PackagePlatform.Linux,
            "linux-arm64",
            "publish directory; AppImage/deb/rpm wrapper pending",
            RequiresSigning: false,
            RequiresNotarization: false,
            [])
    ];

    public static IReadOnlyList<AutoUpdateChannel> AutoUpdateChannels { get; } =
    [
        new(ReleaseChannel.Alpha, "alpha", RequiresSignedArtifacts: false, "Manual promotion after smoke testing one real account."),
        new(ReleaseChannel.Beta, "beta", RequiresSignedArtifacts: true, "Promote only signed artifacts with provider and MCP smoke coverage."),
        new(ReleaseChannel.Stable, "stable", RequiresSignedArtifacts: true, "Promote only signed artifacts from beta after security and agent-access sign-off.")
    ];

    public static IReadOnlyList<PerformanceBudget> PerformanceBudgets { get; } =
    [
        new("Cold launch", "Open the shell and local store", MaxMilliseconds: 2500, MaxMegabytes: null, MinimumItemsPerMinute: null, "Measured from process start to first interactive window."),
        new("Mailbox switch", "Render a different folder from local cache", MaxMilliseconds: 250, MaxMegabytes: null, MinimumItemsPerMinute: null, "Measured against a 50k message local fixture."),
        new("Search latency", "Return first page of FTS results", MaxMilliseconds: 150, MaxMegabytes: null, MinimumItemsPerMinute: null, "Measured against subject, sender, recipients, body preview, and attachment names."),
        new("Sync throughput", "Import provider message headers", MaxMilliseconds: null, MaxMegabytes: null, MinimumItemsPerMinute: 1000, "Measured through provider contract gateways without network sleeps."),
        new("Memory ceiling", "Stay responsive with 50k messages", MaxMilliseconds: null, MaxMegabytes: 512, MinimumItemsPerMinute: null, "Measured after mailbox load, search, and one sync replay pass.")
    ];

    public static IReadOnlyList<SecurityReviewItem> SecurityReviewItems { get; } =
    [
        new(
            "OAuth storage",
            "Provider access and refresh tokens live only in OS secure storage.",
            "Tapal.Platform secure-store abstraction and provider bearer-token clients.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true),
        new(
            "Database encryption",
            "Local mail store initializes encrypted-at-rest by default and keeps keys outside the database.",
            "TapalStoreOptions.EncryptAtRest and platform secret-store key path.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true),
        new(
            "HTML rendering sandbox",
            "HTML mail is sanitized before display and cannot execute scripts or load local files.",
            "SafeHtmlRenderer tests remove scripts, event handlers, and file references.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true),
        new(
            "Attachment handling",
            "Attachment blobs use content hashes and safe file names to block path traversal.",
            "Tapal.Data attachment blob store and local store tests.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true),
        new(
            "MCP token model",
            "Loopback HTTP binds only to local interfaces and clients use scoped revocable tokens.",
            "LoopbackBindingPolicy, SecretStoreMcpClientRegistry, and policy tests.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true),
        new(
            "Destructive operation policy",
            "Send and destructive actions require explicit user or per-agent policy approval.",
            "AgentAccessPolicy, MCP executor gates, and desktop confirmation flow.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true),
        new(
            "Crash diagnostics",
            "Crash events must not include mail content, raw MIME, addresses, tokens, or local user paths.",
            "CrashDiagnosticsSanitizer redacts sensitive metadata and stack text.",
            RequiredForAlpha: true,
            RequiredForBeta: true,
            RequiredForStable: true)
    ];

    public static IReadOnlyList<MigrationGuide> MigrationGuides { get; } =
    [
        new("Legacy Tapal MCP", "docs/migration/legacy-mcp.md", "Map old TypeScript MCP behavior to the new app and MCP policy model.")
    ];

    public static ReleaseReadinessReport Evaluate(
        ReleaseChannel channel,
        IReadOnlyDictionary<string, string?> environment)
    {
        // Environment values can show whether signing is configured, but cannot
        // prove that any artifact was built, signed, notarized, or certified.
        var gates = new List<ReleaseGate>();
        var readyTargets = 0;
        var blockedTargets = 0;

        foreach (var target in PackageTargets)
        {
            var signingStatus = GetSigningStatus(target, environment);
            var passed = signingStatus is SigningStatus.Ready or SigningStatus.NotRequired;
            if (passed)
            {
                readyTargets++;
            }
            else
            {
                blockedTargets++;
            }

            gates.Add(new ReleaseGate(
                $"Packaging prerequisites {target.Id}",
                passed,
                passed
                    ? $"Signing configuration: {signingStatus}. Artifact build, signature, and notarization remain unverified."
                    : $"Missing signing credentials: {string.Join(", ", MissingSigningVariables(target, environment))}."));
        }

        foreach (var securityItem in SecurityReviewItems.Where(item => item.IsRequiredFor(channel)))
        {
            gates.Add(new ReleaseGate(
                $"Security review: {securityItem.Area}",
                false,
                $"Independent release review is not evidenced by this environment. Plan reference: {securityItem.Evidence}"));
        }

        foreach (var guide in MigrationGuides)
        {
            gates.Add(new ReleaseGate(
                $"Migration acceptance: {guide.Source}",
                false,
                $"Acceptance evidence is not supplied. Plan reference: {guide.DocumentPath} - {guide.Acceptance}"));
        }

        var updateChannel = AutoUpdateChannels.Single(item => item.Channel == channel);
        gates.Add(new ReleaseGate(
            "Auto-update promotion",
            false,
            $"No verified release artifact or feed evidence is supplied. {updateChannel.PromotionRule}"));

        return new ReleaseReadinessReport(channel, readyTargets, blockedTargets, gates);
    }

    /// <summary>
    /// Evaluates package prerequisites together with an independent human/stress certification
    /// bundle (<c>L2446</c>). Fails closed unless every package target, independent certification
    /// gate, and auto-update promotion requirement is independently verified.
    /// </summary>
    public static ReleaseReadinessReport Evaluate(
        ReleaseChannel channel,
        IReadOnlyDictionary<string, string?> environment,
        ReleaseCertificationBundle? certification)
    {
        var baseReport = Evaluate(channel, environment);
        var certResult = ReleaseCertificationVerifier.Verify(certification);
        var combinedGates = new List<ReleaseGate>(baseReport.Gates.Count + certResult.Gates.Count);

        foreach (var gate in baseReport.Gates)
        {
            if (certResult.Passed && gate.Name.StartsWith("Security review:", StringComparison.Ordinal))
            {
                combinedGates.Add(gate with
                {
                    Passed = true,
                    Evidence = $"Verified via independent certification bundle by '{certification!.Reviewer.ReviewerId}' at {certification.Reviewer.SignedAtUtc:O}."
                });
            }
            else
            {
                combinedGates.Add(gate);
            }
        }

        combinedGates.AddRange(certResult.Gates);
        return new ReleaseReadinessReport(
            channel,
            baseReport.PackageTargetsWithSatisfiedPrerequisites,
            baseReport.PackageTargetsWithMissingPrerequisites,
            combinedGates);
    }

    public static SigningStatus GetSigningStatus(
        PackageTarget target,
        IReadOnlyDictionary<string, string?> environment)
    {
        if (!target.RequiresSigning)
        {
            return SigningStatus.NotRequired;
        }

        return MissingSigningVariables(target, environment).Any()
            ? SigningStatus.MissingCredentials
            : SigningStatus.Ready;
    }

    public static IReadOnlyDictionary<string, string?> CurrentEnvironment()
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            if (item.Key is string key)
            {
                values[key] = item.Value as string;
            }
        }

        return values;
    }

    private static IEnumerable<string> MissingSigningVariables(
        PackageTarget target,
        IReadOnlyDictionary<string, string?> environment)
    {
        foreach (var variable in target.SigningEnvironmentVariables)
        {
            if (!environment.TryGetValue(variable, out var value) || string.IsNullOrWhiteSpace(value))
            {
                yield return variable;
            }
        }
    }
}
