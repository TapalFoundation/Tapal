// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics.CodeAnalysis;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Platform.Desktop.Storage.Darwin;

namespace Tapal.Platform;

public sealed record DarwinProfileImageVerification(
    string VerifiedImagePath,
    DarwinProfileNativeManifest Manifest);

/// <summary>
/// Non-invasive Tapal bridge over Innvt Framework's compiled ABI 1 Darwin profile supplier.
/// Preserves <see cref="MacOSLocalStorageIdentitySession"/> and <c>tapal_source</c> contracts intact.
/// </summary>
public static class DarwinProfileSupplierBridge
{
    public const string ExpectedLibraryFileName = DarwinProfileNativeSupplier.ExpectedLibraryFileName;
    public const string ManifestFileName = DarwinProfileNativeSupplier.ManifestFileName;
    public const string TargetRid = DarwinProfileNativeSupplier.TargetRid;
    public const int ExpectedExportCount = DarwinProfileNativeSupplier.ExpectedExportCount;

    public static bool TryVerifyStagedOrArtifactsImage(
        string? stagedOrArtifactsRoot,
        [NotNullWhen(true)] out DarwinProfileImageVerification? verification,
        out string? errorMessage)
    {
        verification = null;
        if (!DarwinProfileNativeSupplier.TryResolveVerifiedImagePath(
                stagedOrArtifactsRoot,
                out var verifiedImagePath,
                out var manifest,
                out errorMessage))
        {
            return false;
        }

        verification = new DarwinProfileImageVerification(verifiedImagePath, manifest);
        return true;
    }

    public static bool TryVerifyStagedOrArtifactsImage(
        string? stagedOrArtifactsRoot,
        [NotNullWhen(true)] out string? verifiedImagePath,
        [NotNullWhen(true)] out DarwinProfileNativeManifest? manifest,
        out string? errorMessage) =>
        DarwinProfileNativeSupplier.TryResolveVerifiedImagePath(
            stagedOrArtifactsRoot,
            out verifiedImagePath,
            out manifest,
            out errorMessage);

    public static DarwinDirectorySelection[] CreateRootWalkSegments(
        string absoluteRealProfileDirectory,
        DarwinOwnerSelection directoryOwner = DarwinOwnerSelection.RootOrEffectiveUser) =>
        DarwinProfileNativeSupplier.CreateRootWalkSegments(absoluteRealProfileDirectory, directoryOwner);

    public static DarwinProfileFrame CreateVerifiedProfileFrame(
        string verifiedImagePath,
        IDarwinOriginalProfileInterval originalInterval,
        object originalContext,
        string absoluteRealProfileDirectory,
        string sentinelLeaf,
        DarwinOwnerSelection anchorOwner,
        DarwinEntryIntent sentinelIntent,
        ReadOnlySpan<DarwinEntrySelection> dataEntries,
        int fundedHostCheckReceiptCapacity,
        int externalUseCapacity = 4,
        DarwinOwnerSelection directoryOwner = DarwinOwnerSelection.RootOrEffectiveUser) =>
        DarwinProfileNativeSupplier.CreateVerifiedProfileFrame(
            verifiedImagePath,
            originalInterval,
            originalContext,
            absoluteRealProfileDirectory,
            sentinelLeaf,
            anchorOwner,
            sentinelIntent,
            dataEntries,
            fundedHostCheckReceiptCapacity,
            externalUseCapacity,
            directoryOwner);

    public static IProfileLeaseAdmissionBinding CreateLeaseBinding(DarwinProfileFrame frame) =>
        DarwinProfileNativeSupplier.CreateLeaseBinding(frame);

    public static ProcessProfileLeaseProvider CreateLeaseProvider(DarwinProfileFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new ProcessProfileLeaseProvider(CreateLeaseBinding(frame));
    }

    public static ProcessProfileLeaseProvider CreateUnboundLeaseProvider() => new();
}
