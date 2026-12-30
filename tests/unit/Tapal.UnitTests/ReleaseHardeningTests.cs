using System.Text.Json;
using Tapal.Release;

namespace Tapal.UnitTests;

public sealed class ReleaseHardeningTests
{
    [Fact]
    public void Release_plan_defines_signed_desktop_package_targets()
    {
        Assert.Equal("0.5.1", TapalReleasePlan.ProductVersion);
        Assert.Contains(
            TapalReleasePlan.PackageTargets,
            target => target.Platform == PackagePlatform.MacOs && target.RequiresSigning && target.RequiresNotarization);
        Assert.Contains(
            TapalReleasePlan.PackageTargets,
            target => target.Platform == PackagePlatform.Windows && target.RequiresSigning);
        Assert.DoesNotContain(
            TapalReleasePlan.PackageTargets,
            target => target.Platform == PackagePlatform.Linux);
        Assert.Contains(
            TapalReleasePlan.DevelopmentPublishTargets,
            target => target.Platform == PackagePlatform.Linux &&
                      target.ArtifactKind.Contains("publish directory", StringComparison.Ordinal) &&
                      target.ArtifactKind.Contains("AppImage", StringComparison.Ordinal));
    }

    [Fact]
    public void Release_readiness_blocks_when_signing_credentials_are_missing()
    {
        var report = TapalReleasePlan.Evaluate(ReleaseChannel.Beta, new Dictionary<string, string?>());

        Assert.False(report.IsReady);
        Assert.True(report.PackageTargetsWithMissingPrerequisites > 0);
        Assert.Contains(report.Gates, gate => !gate.Passed && gate.Name.Contains("macos", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Release_readiness_passes_package_gates_when_signing_credentials_are_present()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["TAPAL_MACOS_CODESIGN_IDENTITY"] = "Developer ID Application",
            ["TAPAL_APPLE_ID"] = "release@example.com",
            ["TAPAL_APPLE_TEAM_ID"] = "ABCDE12345",
            ["TAPAL_APPLE_APP_PASSWORD"] = "app-password",
            ["TAPAL_WINDOWS_CERT_PATH"] = "/secure/tapal.pfx",
            ["TAPAL_WINDOWS_CERT_PASSWORD"] = "cert-password"
        };

        var report = TapalReleasePlan.Evaluate(ReleaseChannel.Beta, environment);

        Assert.False(report.IsReady);
        Assert.All(
            report.Gates.Where(gate => gate.Name.StartsWith("Packaging prerequisites ", StringComparison.Ordinal)),
            gate => Assert.True(gate.Passed));
        Assert.Equal(TapalReleasePlan.PackageTargets.Count, report.PackageTargetsWithSatisfiedPrerequisites);
        Assert.Equal(0, report.PackageTargetsWithMissingPrerequisites);
    }

    [Fact]
    public void Crash_diagnostics_sanitizer_removes_mail_content_addresses_tokens_and_user_paths()
    {
        var diagnostic = new CrashDiagnosticEvent(
            "1.0.0",
            "alpha",
            "macOS",
            "InvalidOperationException",
            "Failed to send to ada@example.com with token ya29abcdefghijklmnopqrstuvwxyz0123456789",
            "at Tapal.App.Compose in /Users/jp/Mail/PrivateSubject.cs:line 42",
            new Dictionary<string, string>
            {
                ["subject"] = "Board deck and salary notes",
                ["from"] = "ceo@example.com",
                ["access_token"] = "ya29abcdefghijklmnopqrstuvwxyz0123456789",
                ["feature"] = "compose",
                ["messageId"] = "message-123"
            });

        var sanitized = CrashDiagnosticsSanitizer.Sanitize(diagnostic);

        Assert.DoesNotContain("ada@example.com", sanitized.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ya29", sanitized.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Users/jp", sanitized.StackTrace, StringComparison.Ordinal);
        Assert.Equal("[redacted]", sanitized.Message);
        Assert.Equal("[redacted]", sanitized.StackTrace);
        Assert.Empty(sanitized.Metadata);
    }

    [Fact]
    public void Performance_budget_covers_launch_search_sync_and_memory()
    {
        Assert.Contains(TapalReleasePlan.PerformanceBudgets, budget => budget.Metric == "Cold launch" && budget.MaxMilliseconds <= 2500);
        Assert.Contains(TapalReleasePlan.PerformanceBudgets, budget => budget.Metric == "Search latency" && budget.MaxMilliseconds <= 150);
        Assert.Contains(TapalReleasePlan.PerformanceBudgets, budget => budget.Metric == "Sync throughput" && budget.MinimumItemsPerMinute >= 1000);
        Assert.Contains(TapalReleasePlan.PerformanceBudgets, budget => budget.Metric == "Memory ceiling" && budget.MaxMegabytes <= 512);
    }

    [Fact]
    public void Production_control_plane_has_honest_provider_ui_and_stress_gates()
    {
        var root = RepositoryRoot();
        var providerScript = File.ReadAllText(Path.Combine(root, "scripts", "provider-matrix.sh"));
        var uiScript = File.ReadAllText(Path.Combine(root, "scripts", "ui-human-smoke.sh"));
        var stressScript = File.ReadAllText(Path.Combine(root, "scripts", "stress-security-suite.sh"));
        var readinessScript = File.ReadAllText(Path.Combine(root, "scripts", "release-readiness.sh"));
        var themeScript = File.ReadAllText(Path.Combine(root, "scripts", "check-theme-contract.sh"));

        Assert.Contains("--certified-real-accounts", providerScript, StringComparison.Ordinal);
        Assert.Contains("approved live certification is missing", providerScript, StringComparison.Ordinal);
        Assert.Contains("--certified", uiScript, StringComparison.Ordinal);
        Assert.Contains("strict certification requires kind=evidence", uiScript, StringComparison.Ordinal);
        Assert.Contains("eight-hour-soak", stressScript, StringComparison.Ordinal);
        Assert.Contains("--release", stressScript, StringComparison.Ordinal);
        Assert.Contains("check-core.sh\" --release-baseline", readinessScript, StringComparison.Ordinal);
        Assert.Contains("provider-matrix.sh", readinessScript, StringComparison.Ordinal);
        Assert.Contains("ui-human-smoke.sh", readinessScript, StringComparison.Ordinal);
        Assert.Contains("stress-security-suite.sh", readinessScript, StringComparison.Ordinal);
        Assert.Contains("check-theme-contract.sh", readinessScript, StringComparison.Ordinal);
        Assert.Contains("contrast_pairs", themeScript, StringComparison.Ordinal);
        Assert.Contains("approved_shadow_colors", themeScript, StringComparison.Ordinal);
        Assert.Contains("\"TapalBrushSurfaceCanvas\": \"#F2F4F7\"", themeScript, StringComparison.Ordinal);
        Assert.Contains("\"#10000000\"", themeScript, StringComparison.Ordinal);
        Assert.Contains("MainWindow.axaml contains a raw hex color", themeScript, StringComparison.Ordinal);

        using var matrix = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            root,
            "docs",
            "release",
            "provider-action-certification.json")));
        var providers = matrix.RootElement.GetProperty("providers");
        var requiredActions = matrix.RootElement.GetProperty("requiredActionGroups")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        var strictCoreActions = matrix.RootElement.GetProperty("strictCoreActionGroups")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();

        Assert.True(providers.GetArrayLength() >= 10);
        Assert.True(requiredActions.Length >= 9);
        Assert.True(strictCoreActions.Length >= 7);
        Assert.All(providers.EnumerateArray(), provider =>
        {
            var actions = provider.GetProperty("actions");
            Assert.All(requiredActions, action => Assert.True(actions.TryGetProperty(action!, out _)));
            if (provider.GetProperty("releaseAdvertised").GetBoolean())
            {
                Assert.Equal("missing", provider.GetProperty("liveCertification").GetProperty("status").GetString());
            }
        });
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
