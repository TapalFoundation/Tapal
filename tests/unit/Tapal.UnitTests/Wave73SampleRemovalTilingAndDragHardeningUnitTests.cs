// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Release;

namespace Tapal.UnitTests;

public sealed class Wave73SampleRemovalTilingAndDragHardeningUnitTests
{
    private const string Wave381PublicSourceSha256 =
        "59d52adb616d3544bdea894c5c1a2620cb8e591f0023890d19fe2a4d0b71ca13";

    [Fact]
    public void Wave73_Version058_Wave381Lockstep_And_TilingSafeDefaults_Hold()
    {
        Assert.Equal("0.5.8", ProductionDefaults.ProductVersion);
        Assert.Equal("0.5.8", TapalReleasePlan.ProductVersion);

        var repoRoot = RepositoryRoot();
        var publicSourceJson = Path.Combine(repoRoot, "scripts", "public-source.json");
        using (var doc = JsonDocument.Parse(File.ReadAllText(publicSourceJson)))
        {
            Assert.Equal(
                Wave381PublicSourceSha256,
                doc.RootElement.GetProperty("frameworkControlSha256").GetString());
        }

        var siblingFrameworkPublicSource = Path.GetFullPath(Path.Combine(repoRoot, "..", "..", "..", "Framework", "eng", "PublicSource.json"));
        if (File.Exists(siblingFrameworkPublicSource))
        {
            var actualSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(siblingFrameworkPublicSource)));
            Assert.Equal(Wave381PublicSourceSha256, actualSha);
        }

        var appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Tapal.UI", "App.axaml.cs"));
        Assert.Contains("InnvtWindowChrome.ApplyDesktopWindowDefaults(", appCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MinWidth = 1180", appCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MinHeight = 760", appCs, StringComparison.Ordinal);

        var mainWindowCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml.cs"));
        Assert.Contains("InnvtOverlayDragHelper.IsFromInteractiveDescendant(", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("InnvtOverlayDragHelper.MaxVisualAncestorDepth", mainWindowCs, StringComparison.Ordinal);
        Assert.DoesNotContain("(current.GetVisualParent() as Control) ?? current.Parent as Control", mainWindowCs, StringComparison.Ordinal);
    }

    [Fact]
    public void Wave73_ProductionSource_And_NativeAxPatch_ContainZeroSampleMailWalkthroughOrSeeders()
    {
        var repoRoot = RepositoryRoot();
        var srcRoot = Path.Combine(repoRoot, "src");

        Assert.False(File.Exists(Path.Combine(srcRoot, "Tapal.UI", "Services", "SampleMailboxSeeder.cs")));
        Assert.False(Directory.Exists(Path.Combine(srcRoot, "Tapal.UI", "Features", "Welcome", "SampleWalkthrough")));

        var forbiddenMarkers = new[]
        {
            "Try Sample Mail",
            "ExploreSampleMailButton",
            "SampleMailboxSeeder",
            "OpenSampleMailbox",
            "SampleCleanupWalkthrough",
            "SampleWalkthroughReplayButton",
            "TapalSetAvaloniaNativeAccessibilitySampleWalkthroughState",
        };

        foreach (var file in Directory.GetFiles(srcRoot, "*.*", SearchOption.AllDirectories)
                     .Where(static p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                                        p.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)))
        {
            var body = File.ReadAllText(file);
            foreach (var marker in forbiddenMarkers)
            {
                Assert.DoesNotContain(marker, body, StringComparison.Ordinal);
            }
        }

        var nativeAxPatch = File.ReadAllText(Path.Combine(repoRoot, "patches", "avalonia-native", "macos-accessibility-application-windows.patch"));
        foreach (var marker in new[]
                 {
                     "Try Sample Mail",
                     "welcome-sample-mail",
                     "home-sample-mail",
                     "sample-walkthrough-",
                     "TapalSetAvaloniaNativeAccessibilitySampleWalkthroughState",
                 })
        {
            Assert.DoesNotContain(marker, nativeAxPatch, StringComparison.Ordinal);
        }

        Assert.Contains("[super initWithWindow:window original:original]", nativeAxPatch, StringComparison.Ordinal);
        Assert.Contains("NSArray *superNames = [super accessibilityAttributeNames];", nativeAxPatch, StringComparison.Ordinal);
        Assert.Contains("return [super accessibilityAttributeValue:attribute];", nativeAxPatch, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx above AppContext.BaseDirectory.");
    }
}
