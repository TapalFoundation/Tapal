// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics.CodeAnalysis;
using Innvt.Framework.Platform.iOS.Storage;

namespace Tapal.Platform.iOS;

/// <summary>
/// Non-invasive Tapal bridge over Innvt Framework's compiled ABI 1 iOS static profile supplier.
/// Validates staged static archives fail-closed and forwards explicit P/Invoke operations.
/// </summary>
public static class IosProfileSupplierBridge
{
    public const string ExpectedLibraryFileName = IosProfileNativeSupplier.ExpectedLibraryFileName;
    public const string NativeLibraryName = IosProfileNativeSupplier.NativeLibraryName;
    public const string TargetDeviceRid = IosProfileNativeSupplier.TargetDeviceRid;
    public const string TargetSimulatorRid = IosProfileNativeSupplier.TargetSimulatorRid;
    public const string ExpectedMinimumOs = IosProfileNativeSupplier.ExpectedMinimumOs;
    public const int ExpectedExportCount = IosProfileNativeSupplier.ExpectedExportCount;
    public const uint ExpectedAbiVersion = IosProfileNativeSupplier.ExpectedAbiVersion;
    public const int ExpectedWireResultBytes = IosProfileNativeSupplier.ExpectedWireResultBytes;
    public const int MaxLeafBytes = IosProfileNativeSupplier.MaxLeafBytes;

    public const int ControlCompleted = IosProfileNativeSupplier.ControlCompleted;
    public const int ControlOutputInvalid = IosProfileNativeSupplier.ControlOutputInvalid;
    public const int ControlInputInvalid = IosProfileNativeSupplier.ControlInputInvalid;
    public const int ControlAbiUnsupported = IosProfileNativeSupplier.ControlAbiUnsupported;

    public const uint ProjectionNone = IosProfileNativeSupplier.ProjectionNone;
    public const uint ProjectionComplete = IosProfileNativeSupplier.ProjectionComplete;
    public const uint ProjectionNativeError = IosProfileNativeSupplier.ProjectionNativeError;
    public const uint ProjectionRangeUnavailable = IosProfileNativeSupplier.ProjectionRangeUnavailable;

    public static IReadOnlyList<string> ExpectedExports => IosProfileNativeSupplier.ExpectedExports;

    public static bool TryValidateStagedLibraryPath(
        string candidateLibraryPath,
        [NotNullWhen(true)] out string? exactLibraryPath,
        out string? errorMessage) =>
        IosProfileNativeSupplier.TryValidateStagedLibraryPath(
            candidateLibraryPath,
            out exactLibraryPath,
            out errorMessage);

    public static int GetUid(out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.GetUid(out result);

    public static int GetEffectiveUid(out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.GetEffectiveUid(out result);

    public static int OpenRootDirectory(out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.OpenRootDirectory(out result);

    public static int OpenChildDirectory(
        int parentFd,
        ReadOnlySpan<byte> terminatedLeaf,
        out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.OpenChildDirectory(parentFd, terminatedLeaf, out result);

    public static int StatDescriptor(int originalFd, out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.StatDescriptor(originalFd, out result);

    public static int StatChildWithoutFollowing(
        int parentFd,
        ReadOnlySpan<byte> terminatedLeaf,
        out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.StatChildWithoutFollowing(parentFd, terminatedLeaf, out result);

    public static int OpenExistingReadOnly(
        int parentFd,
        ReadOnlySpan<byte> terminatedLeaf,
        out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.OpenExistingReadOnly(parentFd, terminatedLeaf, out result);

    public static int OpenExistingSentinel(
        int parentFd,
        ReadOnlySpan<byte> terminatedLeaf,
        out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.OpenExistingSentinel(parentFd, terminatedLeaf, out result);

    public static int CreateSentinelExclusive(
        int parentFd,
        ReadOnlySpan<byte> terminatedLeaf,
        out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.CreateSentinelExclusive(parentFd, terminatedLeaf, out result);

    public static int TryExclusiveLock(int originalFd, out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.TryExclusiveLock(originalFd, out result);

    public static int CloseOnce(int originalFd, out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.CloseOnce(originalFd, out result);

    public static int FsyncParent(int originalParentFd, out IosProfileNativeResult result) =>
        IosProfileNativeSupplier.FsyncParent(originalParentFd, out result);
}
