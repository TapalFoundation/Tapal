// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.InteropServices;

namespace Tapal.Platform;

public sealed partial class ProfileRecoverySqlNamespace
{
    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct Exports
        {
            internal readonly ulong Open, Prepare, Close, CloseV2, Finalize, CreateFunction, UserData, ResultError;
            internal Exports(ulong open, ulong prepare, ulong close, ulong closeV2,
                ulong finalize, ulong createFunction, ulong userData, ulong resultError)
            { Open = open; Prepare = prepare; Close = close; CloseV2 = closeV2;
              Finalize = finalize; CreateFunction = createFunction; UserData = userData; ResultError = resultError; }
        }
        internal static int Measure(uint databases, uint statements, ref ulong bytes) => OperatingSystem.IsIOS()
            ? MeasureIos(databases, statements, ref bytes) : MeasureDynamic(databases, statements, ref bytes);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_measure_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int MeasureDynamic(uint databases, uint statements, ref ulong bytes);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_measure_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int MeasureIos(uint databases, uint statements, ref ulong bytes);
        internal static int Reserve(ref Exports exports, nint actualNamespace, uint databases, uint statements, ulong bytes, ref nint output) => OperatingSystem.IsIOS()
            ? ReserveIos(ref exports, actualNamespace, databases, statements, bytes, ref output) : ReserveDynamic(ref exports, actualNamespace, databases, statements, bytes, ref output);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_reserve_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ReserveDynamic(ref Exports exports, nint actualNamespace, uint databases, uint statements, ulong bytes, ref nint output);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_reserve_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ReserveIos(ref Exports exports, nint actualNamespace, uint databases, uint statements, ulong bytes, ref nint output);
        internal static int Admit(nint actual, uint member, uint parent, ulong parentGeneration, ref ulong generation) => OperatingSystem.IsIOS()
            ? AdmitIos(actual, member, parent, parentGeneration, ref generation) : AdmitDynamic(actual, member, parent, parentGeneration, ref generation);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_admit_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AdmitDynamic(nint actual, uint member, uint parent, ulong parentGeneration, ref ulong generation);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_admit_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AdmitIos(nint actual, uint member, uint parent, ulong parentGeneration, ref ulong generation);
        internal static int Enter(nint actual) => OperatingSystem.IsIOS()
            ? EnterIos(actual) : EnterDynamic(actual);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_enter_sdk_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int EnterDynamic(nint actual);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_enter_sdk_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int EnterIos(nint actual);
        internal static int Leave(nint actual) => OperatingSystem.IsIOS()
            ? LeaveIos(actual) : LeaveDynamic(actual);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_leave_sdk_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int LeaveDynamic(nint actual);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_leave_sdk_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int LeaveIos(nint actual);
        internal static int Open(nint actual, uint member, ulong generation, nint filename, nint vfs, int flags, ref ulong raw, ref int result) => OperatingSystem.IsIOS()
            ? OpenIos(actual, member, generation, filename, vfs, flags, ref raw, ref result) : OpenDynamic(actual, member, generation, filename, vfs, flags, ref raw, ref result);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_open_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int OpenDynamic(nint actual, uint member, ulong generation, nint filename, nint vfs, int flags, ref ulong raw, ref int result);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_open_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int OpenIos(nint actual, uint member, ulong generation, nint filename, nint vfs, int flags, ref ulong raw, ref int result);
        internal static int Prepare(nint actual, uint member, ulong generation, nint sql, int bytes, uint flags, ref ulong raw, ref int result, ref int tail) => OperatingSystem.IsIOS()
            ? PrepareIos(actual, member, generation, sql, bytes, flags, ref raw, ref result, ref tail) : PrepareDynamic(actual, member, generation, sql, bytes, flags, ref raw, ref result, ref tail);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_prepare_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int PrepareDynamic(nint actual, uint member, ulong generation, nint sql, int bytes, uint flags, ref ulong raw, ref int result, ref int tail);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_prepare_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int PrepareIos(nint actual, uint member, ulong generation, nint sql, int bytes, uint flags, ref ulong raw, ref int result, ref int tail);
        internal static int Close(nint actual, uint member, ulong generation, int closeV2, ref int result) => OperatingSystem.IsIOS()
            ? CloseIos(actual, member, generation, closeV2, ref result) : CloseDynamic(actual, member, generation, closeV2, ref result);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int CloseDynamic(nint actual, uint member, ulong generation, int closeV2, ref int result);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int CloseIos(nint actual, uint member, ulong generation, int closeV2, ref int result);
        internal static int RequireDestroyed(nint actual, uint member, ulong generation) => OperatingSystem.IsIOS()
            ? RequireDestroyedIos(actual, member, generation) : RequireDestroyedDynamic(actual, member, generation);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_require_destroyed_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int RequireDestroyedDynamic(nint actual, uint member, ulong generation);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_require_destroyed_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int RequireDestroyedIos(nint actual, uint member, ulong generation);
        internal static int Consume(nint actual, uint member, ulong generation) => OperatingSystem.IsIOS()
            ? ConsumeIos(actual, member, generation) : ConsumeDynamic(actual, member, generation);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_consume_storage_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ConsumeDynamic(nint actual, uint member, ulong generation);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_consume_storage_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ConsumeIos(nint actual, uint member, ulong generation);
        internal static int CloseLedger(nint actual) => OperatingSystem.IsIOS()
            ? CloseLedgerIos(actual) : CloseLedgerDynamic(actual);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_close_ledger_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int CloseLedgerDynamic(nint actual);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_close_ledger_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int CloseLedgerIos(nint actual);
        internal static int Destroy(nint actual) => OperatingSystem.IsIOS()
            ? DestroyIos(actual) : DestroyDynamic(actual);
        [DllImport("tapal_source", EntryPoint = "tapal_recovery_members_destroy_ledger_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int DestroyDynamic(nint actual);
        [DllImport("__Internal", EntryPoint = "tapal_recovery_members_destroy_ledger_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int DestroyIos(nint actual);
    }
}
