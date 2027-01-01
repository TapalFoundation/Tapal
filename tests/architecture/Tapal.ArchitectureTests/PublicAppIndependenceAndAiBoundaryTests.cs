// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tapal.ArchitectureTests;

public sealed class PublicAppIndependenceAndAiBoundaryTests
{
    private static readonly string[] PrivateSiblingNames =
        ["Requirements", "Deployment", "Brand", "Logo", "Archive", "Server"];

    [Fact]
    public void Public_app_projects_have_zero_references_to_private_workspace_folders()
    {
        var projects = Directory.GetFiles(RepositoryFiles.FullPath("src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(RepositoryFiles.FullPath("tests"), "*.csproj", SearchOption.AllDirectories));

        foreach (var csproj in projects)
        {
            var doc = File.ReadAllText(csproj);
            foreach (var sibling in PrivateSiblingNames)
            {
                Assert.DoesNotContain($"/{sibling}/", doc, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain($"\\{sibling}\\", doc, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("/Users/", doc, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Public_source_pin_manifest_preserves_valid_framework_contract_digest()
    {
        var jsonPath = RepositoryFiles.FullPath("scripts/public-source.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;

        Assert.Equal("tapal", root.GetProperty("consumerId").GetString());
        var fwSha = root.GetProperty("frameworkControlSha256").GetString();
        Assert.NotNull(fwSha);
        Assert.Matches("^[0-9a-f]{64}$", fwSha);

        foreach (var checker in root.GetProperty("checkers").EnumerateArray())
        {
            var rel = checker.GetProperty("path").GetString();
            Assert.False(string.IsNullOrWhiteSpace(rel));
            Assert.True(File.Exists(RepositoryFiles.FullPath(rel!)), $"Missing checker script {rel}");
        }
    }

    [Fact]
    public void Public_app_source_contains_zero_embedded_model_weights_or_direct_model_downloads()
    {
        var srcRoot = RepositoryFiles.FullPath("src");
        var modelWeightExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".gguf", ".onnx", ".safetensors", ".pt", ".pth", ".ckpt", ".tflite", ".mlmodelc"
        };

        var weightFiles = Directory.GetFiles(srcRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => modelWeightExts.Contains(Path.GetExtension(path)))
            .ToArray();
        Assert.Empty(weightFiles);

        var csFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories);
        var huggingFacePattern = new Regex(@"https://huggingface\.co/", RegexOptions.IgnoreCase);
        foreach (var cs in csFiles)
        {
            var text = File.ReadAllText(cs);
            Assert.False(huggingFacePattern.IsMatch(text), $"Unexpected direct model download URL in {cs}");
        }
    }

    [Fact]
    public void Directory_packages_props_pins_patched_System_Security_Cryptography_Pkcs_10_0_16()
    {
        var props = File.ReadAllText(RepositoryFiles.FullPath("Directory.Packages.props"));
        Assert.Contains("Include=\"System.Security.Cryptography.Pkcs\"", props, StringComparison.Ordinal);
        Assert.Contains("Version=\"[10.0.16]\"", props, StringComparison.Ordinal);
    }

    [Fact]
    public void Public_app_never_references_private_claude_local_settings()
    {
        var files = Directory.GetFiles(RepositoryFiles.FullPath("src"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(RepositoryFiles.FullPath("src"), "*.csproj", SearchOption.AllDirectories));

        foreach (var path in files)
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("settings.local.json", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("mcp__apple-mail__", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
