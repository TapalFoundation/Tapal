using System.Text.Json.Nodes;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class DevelopmentHomeIsolationAndMcpConfigTests
{
    [Fact]
    public void RequireIsolatedRootDirectory_refuses_blank_relative_and_default_storage_overlaps()
    {
        var defaults = DesktopPlatformServices.GetDefaultDataPaths(DesktopPlatformServices.DefaultAppName);
        var defaultRoot = Path.GetDirectoryName(defaults.ConfigDirectory)!;

        Assert.ThrowsAny<ArgumentException>(() => LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(string.Empty));
        Assert.ThrowsAny<ArgumentException>(() => LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory("   "));
        Assert.ThrowsAny<ArgumentException>(() => LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory("relative/tapal-dev"));

        var protectedCandidates = new List<string>
        {
            defaultRoot,
            defaults.ConfigDirectory,
            defaults.DataDirectory,
            defaults.CacheDirectory,
            defaults.LogsDirectory,
            defaultRoot + Path.DirectorySeparatorChar,
            Path.Combine(defaultRoot, "."),
            Path.Combine(defaultRoot, "child", ".."),
            Path.Combine(defaultRoot, "nested-dev"),
            Path.GetDirectoryName(defaultRoot)!
        };

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
        {
            protectedCandidates.Add(defaultRoot.ToUpperInvariant());
            protectedCandidates.Add(defaults.DataDirectory.ToLowerInvariant());
        }

        foreach (var candidate in protectedCandidates)
        {
            Assert.Throws<ArgumentException>(() => LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(candidate));
        }

        var tempParent = Directory.CreateTempSubdirectory("tapal-isolated-parent-");
        try
        {
            var siblingA = Path.Combine(tempParent.FullName, "Tapal-dev-smoke");
            var siblingB = Path.Combine(tempParent.FullName, "Tapal-dev-smoke-2");
            var services = new LocalDevelopmentPlatformServices(siblingA);
            Assert.Equal(Path.Combine(siblingA, "config"), services.Paths.ConfigDirectory);
            Assert.Equal(Path.Combine(siblingA, "data"), services.Paths.DataDirectory);
            Assert.Equal(Path.Combine(siblingA, "cache"), services.Paths.CacheDirectory);
            Assert.Equal(Path.Combine(siblingA, "logs"), services.Paths.LogsDirectory);
            LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(siblingB);
        }
        finally
        {
            Directory.Delete(tempParent.FullName, recursive: true);
        }
    }

    [Fact]
    public void McpConfigGenerator_emits_captured_development_home_with_escaping_and_defensive_copy()
    {
        var originalHome = Environment.GetEnvironmentVariable("TAPAL_HOME");
        Environment.SetEnvironmentVariable("TAPAL_HOME", "/tmp/other-ambient-home");
        try
        {
            var capturedHome = "/tmp/tapal \"quoted\" \\ back\\slash üñîçødê/home\tline";
            var mutableArgs = new List<string> { "--mcp-stdio", "--extra" };
            var options = new McpConfigGeneratorOptions(
                "/Applications/Tapal.app/Contents/MacOS/Tapal",
                mutableArgs,
                new Uri("http://127.0.0.1:17873/mcp/"))
            {
                DevelopmentRootDirectory = capturedHome
            };

            var generator = new McpConfigGenerator(options);
            mutableArgs[0] = "--tampered";
            mutableArgs.Add("--injected");

            var json = generator.Generate(McpConfigTarget.ClaudeDesktop, "tok_test_123");
            var node = JsonNode.Parse(json)!.AsObject();
            var server = node["mcpServers"]!["tapal"]!.AsObject();
            var args = server["args"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
            var env = server["env"]!.AsObject();
            Assert.Equal(new[] { "--mcp-stdio", "--extra" }, args);
            Assert.Equal("tok_test_123", env["TAPAL_MCP_TOKEN"]!.GetValue<string>());
            Assert.Equal(capturedHome, env["TAPAL_HOME"]!.GetValue<string>());

            var toml = generator.Generate(McpConfigTarget.CodexDesktop, "tok_test_123");
            Assert.Contains("TAPAL_MCP_TOKEN = \"tok_test_123\"", toml, StringComparison.Ordinal);
            Assert.Contains("TAPAL_HOME = \"/tmp/tapal \\\"quoted\\\" \\\\ back\\\\slash üñîçødê/home\\tline\"", toml, StringComparison.Ordinal);
            Assert.DoesNotContain("other-ambient-home", json, StringComparison.Ordinal);
            Assert.DoesNotContain("other-ambient-home", toml, StringComparison.Ordinal);

            var nullHomeGenerator = new McpConfigGenerator(
                new McpConfigGeneratorOptions(
                    "/Applications/Tapal.app/Contents/MacOS/Tapal",
                    ["--mcp-stdio"],
                    new Uri("http://127.0.0.1:17873/mcp/"))
                {
                    DevelopmentRootDirectory = null
                });
            Assert.DoesNotContain("TAPAL_HOME", nullHomeGenerator.Generate(McpConfigTarget.ClaudeDesktop, "tok_test_123"), StringComparison.Ordinal);
            Assert.DoesNotContain("TAPAL_HOME", nullHomeGenerator.Generate(McpConfigTarget.CodexDesktop, "tok_test_123"), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAPAL_HOME", originalHome);
        }
    }

    [Fact]
    public void McpConfigGenerator_refuses_blank_relative_nul_malformed_unicode_and_overbound_development_homes()
    {
        foreach (var badHome in new[]
        {
            string.Empty,
            "   ",
            "relative/home",
            "/tmp/bad\0home",
            "/tmp/bad-\uD800-surrogate",
            "/" + new string('a', 32_769)
        })
        {
            Assert.ThrowsAny<ArgumentException>(() => new McpConfigGenerator(
                new McpConfigGeneratorOptions(
                    "/Applications/Tapal.app/Contents/MacOS/Tapal",
                    ["--mcp-stdio"],
                    new Uri("http://127.0.0.1:17873/mcp/"))
                {
                    DevelopmentRootDirectory = badHome
                }));
        }
    }

    [Fact]
    public void RequireIsolatedRootDirectory_refuses_normalized_dot_trailing_separator_ancestor_descendant_and_preserves_isolated_siblings()
    {
        var defaults = DesktopPlatformServices.GetDefaultDataPaths(DesktopPlatformServices.DefaultAppName);
        var defaultRoot = Path.GetDirectoryName(defaults.ConfigDirectory)
            ?? throw new InvalidOperationException("Default storage root missing.");

        var normalizedDotDefault = Path.Combine(
            Path.GetDirectoryName(defaultRoot)!,
            "tmp-hop",
            "..",
            Path.GetFileName(defaultRoot));

        var forbiddenCandidates = new[]
        {
            Path.GetDirectoryName(defaultRoot)!,
            defaultRoot,
            defaultRoot + Path.DirectorySeparatorChar,
            defaultRoot + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar,
            normalizedDotDefault,
            defaults.ConfigDirectory,
            defaults.DataDirectory,
            defaults.CacheDirectory,
            defaults.LogsDirectory,
            Path.Combine(defaults.ConfigDirectory, "nested"),
            Path.Combine(defaults.DataDirectory, "profiles-v1", "nested"),
            Path.Combine(defaults.CacheDirectory, "nested"),
            Path.Combine(defaults.LogsDirectory, "nested")
        };

        foreach (var candidate in forbiddenCandidates)
        {
            Assert.Throws<ArgumentException>(() => LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(candidate));
        }

        if (global::System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                global::System.Runtime.InteropServices.OSPlatform.OSX) ||
            global::System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                global::System.Runtime.InteropServices.OSPlatform.Windows))
        {
            var casedVariant = Path.Combine(
                Path.GetDirectoryName(defaultRoot)!,
                Path.GetFileName(defaultRoot).ToUpperInvariant());
            Assert.Throws<ArgumentException>(() => LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(casedVariant));
        }

        var isolatedSibling = defaultRoot + "-isolated-sibling";
        LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(isolatedSibling);
        LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(defaultRoot + "-config-sibling");
    }

    [Fact]
    public void RequireExistingIsolatedRootDirectory_enforces_canonical_real_directory_without_reparse_links_or_trailing_separators()
    {
        var rawTemp = Directory.CreateTempSubdirectory("tapal-dev-home-canonical-");
        try
        {
            var canonicalRoot = ResolveCanonicalPath(rawTemp.FullName);
            LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(canonicalRoot);

            Assert.Throws<ArgumentException>(() =>
                LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(
                    canonicalRoot + Path.DirectorySeparatorChar));

            var parentDir = Path.GetDirectoryName(canonicalRoot)!;
            var folderName = Path.GetFileName(canonicalRoot);
            Assert.Throws<ArgumentException>(() =>
                LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(
                    Path.Combine(parentDir, ".", folderName)));

            var missingDir = Path.Combine(canonicalRoot, "does-not-exist");
            Assert.Throws<FileNotFoundException>(() =>
                LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(missingDir));

            var targetDir = Path.Combine(canonicalRoot, "real-target");
            var linkDir = Path.Combine(canonicalRoot, "symlink-home");
            Directory.CreateDirectory(targetDir);
            Directory.CreateSymbolicLink(linkDir, targetDir);
            Assert.Throws<ArgumentException>(() =>
                LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(linkDir));
        }
        finally
        {
            try { rawTemp.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void McpConfigGenerator_null_home_preserves_token_only_configs_even_under_ambient_TAPAL_HOME_and_isolation_uses_file_secrets()
    {
        var rawTemp = Directory.CreateTempSubdirectory("tapal-dev-home-layout-");
        var originalHome = Environment.GetEnvironmentVariable("TAPAL_HOME");
        try
        {
            var canonicalRoot = ResolveCanonicalPath(rawTemp.FullName);
            var platform = new LocalDevelopmentPlatformServices(canonicalRoot);

            Assert.Equal(Path.Combine(canonicalRoot, "config"), platform.Paths.ConfigDirectory);
            Assert.Equal(Path.Combine(canonicalRoot, "data"), platform.Paths.DataDirectory);
            Assert.Equal(Path.Combine(canonicalRoot, "cache"), platform.Paths.CacheDirectory);
            Assert.Equal(Path.Combine(canonicalRoot, "logs"), platform.Paths.LogsDirectory);
            Assert.IsType<FileDevelopmentSecretStore>(platform.SecretStore);

            Environment.SetEnvironmentVariable("TAPAL_HOME", "/tmp/ambient-home-must-not-leak");
            var nullHomeGenerator = new McpConfigGenerator(
                new McpConfigGeneratorOptions(
                    "/Applications/Tapal.app/Contents/MacOS/Tapal",
                    ["--mcp-stdio"],
                    new Uri("http://127.0.0.1:17873/mcp/"))
                {
                    DevelopmentRootDirectory = null
                });

            var claudeJson = nullHomeGenerator.Generate(McpConfigTarget.ClaudeDesktop, "tok_null_home_123");
            var codexToml = nullHomeGenerator.Generate(McpConfigTarget.CodexDesktop, "tok_null_home_123");

            Assert.Contains("tok_null_home_123", claudeJson, StringComparison.Ordinal);
            Assert.DoesNotContain("TAPAL_HOME", claudeJson, StringComparison.Ordinal);
            Assert.DoesNotContain("ambient-home-must-not-leak", claudeJson, StringComparison.Ordinal);
            Assert.Contains("tok_null_home_123", codexToml, StringComparison.Ordinal);
            Assert.DoesNotContain("TAPAL_HOME", codexToml, StringComparison.Ordinal);
            Assert.DoesNotContain("ambient-home-must-not-leak", codexToml, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAPAL_HOME", originalHome);
            try { rawTemp.Delete(recursive: true); } catch { }
        }
    }

    private static string ResolveCanonicalPath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return full;

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;
            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
    }
}
