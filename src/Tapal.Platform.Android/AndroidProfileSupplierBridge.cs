// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics.CodeAnalysis;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Platform.Android.Storage;

namespace Tapal.Platform.Android;

/// <summary>
/// Non-invasive Tapal bridge over Innvt Framework's compiled ABI 1 Android profile supplier.
/// Resolves packaged native libraries only under explicit caller control without implicit loads.
/// </summary>
public static class AndroidProfileSupplierBridge
{
    public const string ExpectedLibraryFileName = AndroidProfileNativeSupplier.ExpectedLibraryFileName;
    public const int ExpectedExportCount = AndroidProfileNativeSupplier.ExpectedExportCount;
    public const uint ExpectedAbiVersion = AndroidProfileNativeSupplier.ExpectedAbiVersion;
    public const int ExpectedWireResultBytes = AndroidProfileNativeSupplier.ExpectedWireResultBytes;

    public static bool TryResolvePackagedLibraryPath(
        global::Android.Content.Context applicationContext,
        [NotNullWhen(true)] out string? exactLibraryPath,
        out string? errorMessage) =>
        AndroidProfileNativeSupplier.TryResolvePackagedLibraryPath(
            applicationContext,
            out exactLibraryPath,
            out errorMessage);

    public static AndroidProfileNativeImageHandle CreateImageHandle(
        string exactAbsoluteLibraryPath,
        OperationLocalExceptionKeeper originalImageKeeper) =>
        AndroidProfileNativeSupplier.CreateImageHandle(exactAbsoluteLibraryPath, originalImageKeeper);

    public static bool TryCreatePackagedImageHandle(
        global::Android.Content.Context applicationContext,
        OperationLocalExceptionKeeper originalImageKeeper,
        [NotNullWhen(true)] out AndroidProfileNativeImageHandle? handle,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(originalImageKeeper);
        handle = null;

        if (!TryResolvePackagedLibraryPath(applicationContext, out var exactLibraryPath, out errorMessage))
            return false;

        handle = CreateImageHandle(exactLibraryPath, originalImageKeeper);
        return true;
    }
}
