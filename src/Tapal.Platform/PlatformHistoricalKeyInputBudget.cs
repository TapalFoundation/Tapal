// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Platform;

/// <summary>Actual Registry-owned logical copy/control credit. This selects no
/// source, credential, native module or key and grants no read permission.</summary>
public sealed class PlatformHistoricalKeyInputBudget
{
    private readonly ProfileExportOutputRegistry? registry;
    private readonly Action<long, int>? reserveTargetOwnership;
    private readonly ISecretStore store;
    private readonly string name;
    private readonly object gate = new();
    private bool operationReserved;
    internal PlatformHistoricalKeyInputBudget(ProfileExportOutputRegistry actualRegistry,
        ISecretStore actualStore, string actualConfiguredName)
    { registry = actualRegistry; store = actualStore; name = actualConfiguredName; }
    internal static long RestoreReceiverAllowance =>
        checked(16384L + 256L * IntPtr.Size + 1048576L + 8192L * IntPtr.Size + 65536L);
    // Allocation credit only. The original mutable read still requires the
    // actual supported store and exact configured name; this callback supplies
    // no key selection, credential, provider or imported authority.
    internal PlatformHistoricalKeyInputBudget(ISecretStore actualStore,
        string actualConfiguredName, Action<long, int> actualTargetReservation)
    { ArgumentNullException.ThrowIfNull(actualTargetReservation);
        store = actualStore; name = actualConfiguredName; reserveTargetOwnership = actualTargetReservation; }
    private void ReserveActualOwnership(long bytes, int references)
    {
        if (registry is { } original) original.ReserveHistoricalSourceOwnership(bytes, references);
        else (reserveTargetOwnership ?? throw Invalid())(bytes, references);
    }
    internal void ReserveActualOperation(ISecretStore actualStore, string actualConfiguredName)
    {
        lock (gate)
        {
            if (operationReserved || !ReferenceEquals(store, actualStore) ||
                !string.Equals(name, actualConfiguredName, StringComparison.Ordinal)) throw Invalid();
            // One producer/borrow/result/task/resource roster graph; external
            // framework/JVM/OS/secret-tool private heap is a supported dependency.
            ReserveActualOwnership(16384, 256);
            operationReserved = true;
        }
    }
    internal void RequireActualOperationReservation()
    { lock (gate) if (!operationReserved) throw Invalid(); }
    internal void ReserveOwnedBytes(int elements)
    {
        if (elements < 0 || elements > Array.MaxLength) throw Invalid();
        ReserveKnownControls(elements, 1);
    }
    internal void ReserveOwnedCharacters(int elements)
    {
        if (elements < 0 || elements > Array.MaxLength) throw Invalid();
        ReserveKnownControls(checked(2L * elements), 1);
    }
    internal void ReserveKnownControls(long bytes, int references)
    {
        RequireActualOperationReservation();
        if (bytes < 0 || references < 0) throw Invalid();
        ReserveActualOwnership(bytes, references);
        // Persistent actual source credit includes old/replacement overlap and
        // remains until Registry retirement; no GC/private-runtime heap promise.
    }
    private static InvalidOperationException Invalid() =>
        new("The historical key input ownership or operation capacity is unavailable.");
}
