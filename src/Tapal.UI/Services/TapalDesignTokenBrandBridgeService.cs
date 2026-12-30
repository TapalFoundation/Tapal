// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Core.Presentation;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer service for Wave 12I <see cref="DesignTokenBrandOverlayEvaluator"/> (<c>C1160</c>/<c>C1174</c>),
/// enforcing opaque 6-digit hex, WCAG &gt;= 4.5 contrast in both Light and Dark modes, canonical role integrity,
/// four-tag governance (<see cref="DesignFeatureReviewTag"/>), and SHA-256 baseline validation for Figma variable bridges.
/// </summary>
public sealed class TapalDesignTokenBrandBridgeService
{
    public const string DefaultBrandName = "Tapal";

    public const string FrameworkDesignTokensSha256Hex =
        "75f6e6a4ae973c4622d500d299fe78c7809448becfc717072b198aa8029176dd";

    /// <summary>Tapal bird-palette brand overlay passing unrounded WCAG &gt;= 4.5 AA contrast in both Light and Dark modes.</summary>
    public DesignBrandOverlayProfile CreateDefaultTapalBrandOverlay() =>
        new(
            SchemaVersion: 1,
            PaletteMode: DesignTokenBrandOverlayEvaluator.BrandOverlayModeV1,
            Accent: new DesignBrandColorPair(LightHex: "#0B57D0", DarkHex: "#7CACF8"),
            OnAccent: new DesignBrandColorPair(LightHex: "#FFFFFF", DarkHex: "#062E6F"),
            Name: DefaultBrandName,
            Description: "Tapal Light & Dark neutral-glass brand overlay preserving WCAG AA contrast.");

    public double ComputeContrastRatio(string foregroundHex, string backgroundHex) =>
        DesignTokenBrandOverlayEvaluator.ComputeOpaqueContrastRatio(foregroundHex, backgroundHex);

    public DesignBrandOverlayEvaluationResult EvaluateBrandOverlay(DesignBrandOverlayProfile? profile) =>
        DesignTokenBrandOverlayEvaluator.EvaluateBrandOverlay(profile);

    public DesignBrandOverlayEvaluationResult ParseAndValidateBrandOverlayJson(string json)
    {
        if (json is null)
        {
            return new DesignBrandOverlayEvaluationResult(false, 0, 0, "null_json");
        }

        return DesignTokenBrandOverlayEvaluator.ParseAndValidateBrandOverlayJson(Encoding.UTF8.GetBytes(json));
    }

    public IReadOnlySet<string> ParseCanonicalColorRolesJson(string canonicalTokensJson)
    {
        ArgumentNullException.ThrowIfNull(canonicalTokensJson);
        return DesignTokenBrandOverlayEvaluator.ParseCanonicalColorRolesJson(Encoding.UTF8.GetBytes(canonicalTokensJson));
    }

    public DesignFigmaBridgeValidationResult ValidateTapalFigmaVariableBridge(
        IReadOnlyList<DesignFigmaVariableBridgeEntry>? entries,
        IReadOnlySet<string>? canonicalColourRoles,
        string? expectedTokenSourceSha256Hex) =>
        DesignTokenBrandOverlayEvaluator.ValidateFigmaVariableBridge(
            entries,
            canonicalColourRoles,
            expectedTokenSourceSha256Hex);

    public static IReadOnlyList<string> CanonicalBirdPaletteHex { get; } =
        ["#FEFEFE", "#451911", "#9E3A26", "#E35336", "#FFB0A1"];

    public static IReadOnlyList<string> CanonicalBirdSvgFillHex { get; } =
        ["#451911", "#9E3A26", "#E35336", "#FFB0A1"];

    public const string BirdSvgSha256Hex =
        "7128b50a7cc9fcb416014d7d1beb29ee74437f406c635f1aa35cd3b4a24a33e0";

    public const string BirdPngSha256Hex =
        "e60b1bba0c0438667e1a50b5c654db0116662214187fb222cfe5473f77c2d5a1";

    public BrandAssetParityDecision EvaluateBrandAssetAndTokenParity(
        string? svgContent,
        string? appSvgSha256Hex,
        string? websiteSvgSha256Hex,
        string? appPngSha256Hex,
        string? websitePngSha256Hex,
        string lightSurfaceHex,
        string darkSurfaceHex,
        IReadOnlyList<string> functionalStatusPaletteHex)
    {
        ArgumentNullException.ThrowIfNull(functionalStatusPaletteHex);

        var hasAllPaletteHexes = !string.IsNullOrWhiteSpace(svgContent)
            && CanonicalBirdSvgFillHex.All(hex => svgContent.Contains(hex, StringComparison.OrdinalIgnoreCase));
        var hasVectorPaths = !string.IsNullOrWhiteSpace(svgContent)
            && svgContent.Contains("<path", StringComparison.OrdinalIgnoreCase);
        var assetParityVerified =
            string.Equals(appSvgSha256Hex, BirdSvgSha256Hex, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(websiteSvgSha256Hex, appSvgSha256Hex, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(appPngSha256Hex, BirdPngSha256Hex, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(websitePngSha256Hex, appPngSha256Hex, StringComparison.OrdinalIgnoreCase);
        var whiteFirstLight = string.Equals(lightSurfaceHex, "#FEFEFE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(lightSurfaceHex, "#FFFFFF", StringComparison.OrdinalIgnoreCase);
        var neutralDark = string.Equals(darkSurfaceHex, "#0A0B0E", StringComparison.OrdinalIgnoreCase)
            || string.Equals(darkSurfaceHex, "#111317", StringComparison.OrdinalIgnoreCase)
            || string.Equals(darkSurfaceHex, "#14161A", StringComparison.OrdinalIgnoreCase);
        var statusSeparated = functionalStatusPaletteHex.All(hex =>
            !string.Equals(hex, "#E35336", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(hex, "#9E3A26", StringComparison.OrdinalIgnoreCase));

        var isValid = hasAllPaletteHexes && hasVectorPaths && assetParityVerified &&
            whiteFirstLight && neutralDark && statusSeparated;
        return new BrandAssetParityDecision(
            IsValid: isValid,
            HasAllCanonicalPaletteHexes: hasAllPaletteHexes,
            HasVectorPaths: hasVectorPaths,
            HasAppWebsiteAssetParity: assetParityVerified,
            HasWhiteFirstLightAndNeutralDark: whiteFirstLight && neutralDark,
            HasFunctionalStatusSeparation: statusSeparated);
    }
}

public sealed record BrandAssetParityDecision(
    bool IsValid,
    bool HasAllCanonicalPaletteHexes,
    bool HasVectorPaths,
    bool HasAppWebsiteAssetParity,
    bool HasWhiteFirstLightAndNeutralDark,
    bool HasFunctionalStatusSeparation);
