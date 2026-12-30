// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store;

public sealed partial class ProfileMutationDomain
{
    // Only the actual Data fresh-target creator can issue this scope. It borrows
    // already-held exact descriptors; it does not provision, reacquire, release,
    // select or reconstruct a Root from paths/parsed source metadata.
    private RuleProfileRootIoAdmission? originalRestoreRoot;

    internal static ProfileMutationDomain ConfigureOriginalSupportedRestore(
        RuleProfileRootIoAdmission actualRoot, string actualFreshProfileRoot)
    {
        actualRoot.RequireExactSupportedRestoreProfileControls(actualFreshProfileRoot);
        return new(actualRoot.SupportedRestoreApplicationRoot, actualFreshProfileRoot)
        {
            originalRestoreRoot = actualRoot,
            initialization = Task.CompletedTask // real exact Root controls supplied the existing protocol admission
        };
    }

    // Public UI composition can verify the Data-issued owner, but cannot mint
    // it. Ordinary selected domains and nominal callbacks cannot pass this
    // check or redirect a fresh-target service to another configuration root.
    public void RequireOriginalSupportedRestoreConfigDirectory(string actualConfigDirectory)
    {
        var root = originalRestoreRoot ??
            throw new InvalidOperationException("This domain was not issued by the original fresh-target creator.");
        root.RequireExactSupportedRestoreProfileControls(profileRoot);
        lock (gate)
        {
            if (closing || initialization?.IsCompletedSuccessfully != true ||
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(actualConfigDirectory)),
                    Path.Combine(profileRoot, "config"),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("The service does not belong to this original fresh target.");
        }
    }

    private bool HasOriginalRestoreExclusion(ProfileMutationProcessLease? ordinaryPhysical) =>
        originalRestoreRoot is { } root
            ? root.HoldsExactSupportedRestoreProfileControls(profileRoot)
            : ordinaryPhysical?.IsHeld == true;

    private bool TryBorrowOriginalRestoreExclusion(ProfilePhysicalResourceLoan actualChild)
    {
        if (originalRestoreRoot is not { } root) return false;
        root.RequireExactSupportedRestoreProfileControls(profileRoot);
        var parent = RuleProfileRootIoAdmission.CurrentPhysicalResources ??
            throw new InvalidOperationException("The original restore Root producer loan is unavailable.");
        parent.Retain(actualChild); // before any lower descriptor/parser/key producer
        return true;
    }

    private void RequireOriginalRestoreExecution() =>
        originalRestoreRoot?.RequireExactSupportedRestoreProfileControls(profileRoot);
}
