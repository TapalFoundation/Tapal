// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.InteropServices;

namespace Tapal.Platform;

public sealed partial class ProfileRecoverySqlNamespace
{
    internal static class NamespaceMethods
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int RequireCurrentCallback(ulong context, ulong actualNamespace);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ChargeCallback(ulong context, ulong actualNamespace, ulong bytes);
        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct Exports
        {
            internal readonly ulong Open, Prepare, Close, CloseV2, Finalize, CreateFunction, UserData, ResultError;
            internal readonly ulong FindVfs, RegisterVfs, UnregisterVfs;
            internal Exports(ulong open, ulong prepare, ulong close, ulong closeV2, ulong finalize,
                ulong createFunction, ulong userData, ulong resultError, ulong find, ulong register, ulong unregister)
            {
                Open=open; Prepare=prepare; Close=close; CloseV2=closeV2; Finalize=finalize;
                CreateFunction=createFunction; UserData=userData; ResultError=resultError;
                FindVfs=find; RegisterVfs=register; UnregisterVfs=unregister;
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct Source
        {
            internal readonly ulong Context, RequireCurrent, Charge, Main, MainLength, Wal, WalLength;
            internal readonly int WalPresent, Reserved;
            internal Source(ulong context, ulong current, ulong charge, ulong main, ulong mainLength,
                ulong wal, ulong walLength, int walPresent)
            { Context=context; RequireCurrent=current; Charge=charge; Main=main; MainLength=mainLength;
              Wal=wal; WalLength=walLength; WalPresent=walPresent; Reserved=0; }
        }
        internal static int Measure(ref ulong bytes) => OperatingSystem.IsIOS()
            ? MeasureIos(ref bytes) : MeasureDynamic(ref bytes);
        [DllImport("tapal_source", EntryPoint="tapal_recovery_namespace_measure_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int MeasureDynamic(ref ulong bytes);
        [DllImport("__Internal", EntryPoint="tapal_recovery_namespace_measure_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int MeasureIos(ref ulong bytes);
        internal static int Reserve(ref Exports exports, ref Source source, ulong bytes, ref nint output) => OperatingSystem.IsIOS()
            ? ReserveIos(ref exports, ref source, bytes, ref output) : ReserveDynamic(ref exports, ref source, bytes, ref output);
        [DllImport("tapal_source", EntryPoint="tapal_recovery_namespace_reserve_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int ReserveDynamic(ref Exports exports, ref Source source, ulong bytes, ref nint output);
        [DllImport("__Internal", EntryPoint="tapal_recovery_namespace_reserve_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int ReserveIos(ref Exports exports, ref Source source, ulong bytes, ref nint output);
        internal static int Retire(nint actual) => OperatingSystem.IsIOS()
            ? RetireIos(actual) : RetireDynamic(actual);
        [DllImport("tapal_source", EntryPoint="tapal_recovery_namespace_retire_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int RetireDynamic(nint actual);
        [DllImport("__Internal", EntryPoint="tapal_recovery_namespace_retire_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int RetireIos(nint actual);
        internal static int Destroy(nint actual) => OperatingSystem.IsIOS()
            ? DestroyIos(actual) : DestroyDynamic(actual);
        [DllImport("tapal_source", EntryPoint="tapal_recovery_namespace_destroy_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int DestroyDynamic(nint actual);
        [DllImport("__Internal", EntryPoint="tapal_recovery_namespace_destroy_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int DestroyIos(nint actual);
        internal static int Names(nint actual, byte[] database, byte[] vfs) => OperatingSystem.IsIOS()
            ? NamesIos(actual, database, checked((uint)database.Length), vfs, checked((uint)vfs.Length))
            : NamesDynamic(actual, database, checked((uint)database.Length), vfs, checked((uint)vfs.Length));
        [DllImport("tapal_source", EntryPoint="tapal_recovery_namespace_names_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int NamesDynamic(nint actual, [Out] byte[] database, uint databaseCapacity, [Out] byte[] vfs, uint vfsCapacity);
        [DllImport("__Internal", EntryPoint="tapal_recovery_namespace_names_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int NamesIos(nint actual, [Out] byte[] database, uint databaseCapacity, [Out] byte[] vfs, uint vfsCapacity);
    }
}
