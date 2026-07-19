using System.Runtime.InteropServices;
using Tapal.Data.Store.Sqlite;

namespace Tapal.Platform.Android;

internal static class AndroidSqliteProvider
{
    private const string SqlCipherLibrary = "sqlcipher";

    public static void Configure() => SqliteRuntime.ConfigureProvider(Initialize);

    private static void Initialize()
    {
        var providerAssembly = typeof(SQLitePCL.raw).Assembly;
        var handle = NativeLibrary.Load(SqlCipherLibrary, providerAssembly, null);
        var resolver = new NativeFunctionResolver(handle);

        SQLitePCL.SQLite3Provider_dynamic_cdecl.Setup(SqlCipherLibrary, resolver);
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_dynamic_cdecl());
    }

    private sealed class NativeFunctionResolver(nint handle) : SQLitePCL.IGetFunctionPointer
    {
        public nint GetFunctionPointer(string name) =>
            NativeLibrary.TryGetExport(handle, name, out var address) ? address : nint.Zero;
    }
}
