// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

internal sealed partial class ProfileRecoveryEngineModule
{
    private nint actualVfsFind, actualVfsRegister, actualVfsUnregister;
    private bool vfsExportsAttempted, vfsExportsReturned;
    private Exception? vfsExportsFailure;
    internal ProfileRecoveryEngineInitialization RequireActualObservedInitialization()
    {
        lock (producerGate)
        {
            var actual = observedInitialization ?? throw UnavailableRecovery();
            if (!initializationCompleted || initializerInFlight || !actualProbeReturned || actualProbeFailure is not null ||
                actualProbedProvider is null || !actual.ObservationCompleted || actual.ObservationFailure is not null)
                throw UnavailableRecovery();
            return actual;
        }
    }
    internal ProfileRecoverySqlNamespace.NamespaceMethods.Exports RequireActualRecoveryNamespaceExports()
    {
        object actualProvider;
        lock (producerGate) actualProvider = actualProbedProvider ?? throw UnavailableRecovery();
        var members = RequireActualRecoveryExports(actualProvider);
        lock (producerGate)
        {
            if (!vfsExportsAttempted)
            {
                vfsExportsAttempted = true;
                try
                {
                    ReadVfs("sqlite3_vfs_find", ref actualVfsFind);
                    ReadVfs("sqlite3_vfs_register", ref actualVfsRegister);
                    ReadVfs("sqlite3_vfs_unregister", ref actualVfsUnregister);
                    vfsExportsReturned = true;
                }
                catch (Exception failure) { vfsExportsFailure = failure; throw; }
            }
            if (vfsExportsFailure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
            if (!vfsExportsReturned) throw UnavailableRecovery();
            return new(members.Address(0), members.Address(1), members.Address(2), members.Address(3),
                members.Address(4), members.Address(5), members.Address(6), members.Address(7),
                unchecked((ulong)(nuint)actualVfsFind), unchecked((ulong)(nuint)actualVfsRegister),
                unchecked((ulong)(nuint)actualVfsUnregister));
        }
    }
    private void ReadVfs(string name, ref nint actualOutput)
    {
        ReadActualRecoveryExport(name, ref actualOutput);
    }
}
