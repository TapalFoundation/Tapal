// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Tapal.Platform;

internal sealed partial class ProfileRecoveryEngineModule
{
    private StaticExportReceiver? staticExports;

    internal void PrepareStaticIosExports()
    {
        lock (producerGate)
        {
            if (hostKind != HostKind.StaticIos || !initializerInFlight ||
                initializationThread != Environment.CurrentManagedThreadId)
                throw UnavailableRecovery();
            staticExports ??= new StaticExportReceiver(); // Exact output receiver before the native call.
            staticExports.ProduceActual();
        }
    }

    private void ReadActualRecoveryExport(string name, ref nint actualOutput)
    {
        actualOutput = 0;
        if (hostKind == HostKind.StaticIos)
        {
            actualOutput = (staticExports ?? throw UnavailableRecovery()).Address(name, actualProbeVersion);
            return;
        }
        if (loadState != LoadState.Succeeded || nativeLibraryHandle == 0 ||
            !NativeLibrary.TryGetExport(nativeLibraryHandle, name, out actualOutput) || actualOutput == 0)
            throw UnavailableRecovery();
    }

    private sealed class StaticExportReceiver
    {
        private const uint AbiVersion = 1, AddressCount = 19, StructBytes = 168;
        private bool attempted, returned;
        private int actualResult;
        private Exception? failure;
        private ActualExports output;

        internal void ProduceActual()
        {
            if (attempted)
            {
                if (failure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                if (!returned) throw UnavailableRecovery();
                return;
            }
            attempted = true;
            try
            {
                actualResult = Produce(AbiVersion, StructBytes, AddressCount, out output);
                if (actualResult != 1 || output.AbiVersion != AbiVersion || output.StructBytes != StructBytes ||
                    output.AddressCount != AddressCount || output.SqliteHeaderVersion == 0 ||
                    output.OpenV2 == 0 || output.PrepareV3 == 0 || output.Close == 0 || output.CloseV2 == 0 ||
                    output.FinalizeStatement == 0 || output.CreateFunctionV2 == 0 || output.UserData == 0 || output.ResultError == 0 ||
                    output.VfsFind == 0 || output.VfsRegister == 0 || output.VfsUnregister == 0 ||
                    output.LibversionNumber == 0 || output.Limit == 0 || output.DbConfig == 0 || output.ProgressHandler == 0 ||
                    output.ColumnDouble == 0 || output.ColumnBlob == 0 || output.ColumnBytes == 0 || output.ColumnText == 0)
                    throw UnavailableRecovery();
                returned = true;
            }
            catch (Exception error) { failure = error; throw; }
        }
        internal void RequireActual(int actualProviderVersion)
        {
            if (failure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
            if (!attempted || !returned || actualResult != 1 || actualProviderVersion <= 0 ||
                output.SqliteHeaderVersion != (uint)actualProviderVersion)
                throw UnavailableRecovery();
        }
        internal nint Address(string name, int actualProviderVersion)
        {
            RequireActual(actualProviderVersion);
            ulong value = name switch
            {
                "sqlite3_open_v2" => output.OpenV2, "sqlite3_prepare_v3" => output.PrepareV3,
                "sqlite3_close" => output.Close, "sqlite3_close_v2" => output.CloseV2,
                "sqlite3_finalize" => output.FinalizeStatement, "sqlite3_create_function_v2" => output.CreateFunctionV2,
                "sqlite3_user_data" => output.UserData, "sqlite3_result_error" => output.ResultError,
                "sqlite3_vfs_find" => output.VfsFind, "sqlite3_vfs_register" => output.VfsRegister,
                "sqlite3_vfs_unregister" => output.VfsUnregister, _ => throw UnavailableRecovery()
            };
            if (IntPtr.Size == 4 && value > uint.MaxValue) throw UnavailableRecovery();
            return unchecked((nint)(nuint)value);
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ActualExports
        {
            internal uint AbiVersion, StructBytes, AddressCount, SqliteHeaderVersion;
            internal ulong OpenV2, PrepareV3, Close, CloseV2, FinalizeStatement, CreateFunctionV2, UserData, ResultError;
            internal ulong VfsFind, VfsRegister, VfsUnregister;
            internal ulong LibversionNumber, Limit, DbConfig, ProgressHandler;
            internal ulong ColumnDouble, ColumnBlob, ColumnBytes, ColumnText;
        }
        // __Internal names the actual statically linked function, never an invented
        // NativeLibrary handle. Linker/SDK and same-provider compatibility are END gates.
        [DllImport("__Internal", EntryPoint = "innvt_sqlite_static_exports_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Produce(uint abiVersion, uint structBytes, uint addressCount, out ActualExports actualOutput);
    }
}
