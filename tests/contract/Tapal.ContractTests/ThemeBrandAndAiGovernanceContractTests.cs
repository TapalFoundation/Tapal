// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Tapal.ContractTests;

public sealed class ThemeBrandAndAiGovernanceContractTests
{
    private static string AppRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    [Fact]
    public void Theme_dictionary_has_unique_keys_neutral_dark_and_white_first_light_surfaces()
    {
        var themePath = Path.Combine(AppRoot(), "src", "Tapal.UI", "Styles", "TapalTheme.axaml");
        var content = File.ReadAllText(themePath);
        var keys = Regex.Matches(content, @"x:Key=""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .ToList();

        Assert.NotEmpty(keys);
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("TapalBrushBrandWhite", keys);
        Assert.Contains("TapalBrushBrandRust", keys);
        Assert.Contains("TapalBrushBrandUmber", keys);
        Assert.Contains("TapalAssistantBirdHostChrome", content, StringComparison.Ordinal);
        Assert.Contains("BoxShadow", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Redistributed_bird_brand_assets_preserve_vector_paths_palette_and_sha256_identity()
    {
        var svgPath = Path.Combine(AppRoot(), "src", "Tapal.UI", "Assets", "tapal-bird-logo.svg");
        var svgText = File.ReadAllText(svgPath);
        var doc = XDocument.Parse(svgText);
        Assert.NotNull(doc.Root);
        Assert.Contains("<path", svgText, StringComparison.OrdinalIgnoreCase);

        foreach (var expectedHex in new[] { "#451911", "#9E3A26", "#E35336", "#FFB0A1" })
        {
            Assert.Contains(expectedHex, svgText, StringComparison.OrdinalIgnoreCase);
        }

        var themePath = Path.Combine(AppRoot(), "src", "Tapal.UI", "Styles", "TapalTheme.axaml");
        Assert.Contains("#FEFEFE", File.ReadAllText(themePath), StringComparison.OrdinalIgnoreCase);

        var svgSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(svgPath))).ToLowerInvariant();
        Assert.Equal("7128b50a7cc9fcb416014d7d1beb29ee74437f406c635f1aa35cd3b4a24a33e0", svgSha);

        var pngPath = Path.Combine(AppRoot(), "src", "Tapal.UI", "Assets", "tapal-bird.png");
        var pngSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pngPath))).ToLowerInvariant();
        Assert.Equal("e60b1bba0c0438667e1a50b5c654db0116662214187fb222cfe5473f77c2d5a1", pngSha);
    }

    [Fact]
    public void Packaging_and_mcp_docs_specify_ditto_app_zip_and_local_loopback_scope()
    {
        var packagingDoc = File.ReadAllText(Path.Combine(AppRoot(), "docs", "release", "packaging.md"));
        var mcpDoc = File.ReadAllText(Path.Combine(AppRoot(), "docs", "mcp-auto-connect.md"));

        Assert.Contains("ditto -c -k --sequesterRsrc --keepParent", packagingDoc, StringComparison.Ordinal);
        Assert.Contains("__MACOSX", packagingDoc, StringComparison.Ordinal);
        Assert.Contains("TAPAL_MCP_TOKEN", mcpDoc, StringComparison.Ordinal);
    }
}
