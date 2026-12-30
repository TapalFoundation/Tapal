using Tapal.Data.Store.Sqlite;

namespace Tapal.Platform.Android;

internal static class AndroidSqliteProvider
{
    private const string SqlCipherLibrary = "e_sqlcipher";
    private static readonly ProfileSetup ProfileProvider = new();

    public static void Configure() => SqliteRuntime.ConfigureProfileProvider(
        ProfileProvider.Initializer, ProfileProvider.Module);

    // The real setup receiver, module, delegate and resolver are rooted before
    // the first loader/Setup/owned-provider effect, including failed initialization.
    private sealed class ProfileSetup
    {
        internal readonly ProfileRecoveryEngineModule Module =
            ProfileRecoveryEngineModule.ReserveAndroid(typeof(SQLitePCL.SQLite3Provider_dynamic_cdecl).Assembly);
        internal readonly Action Initializer;
        private readonly NativeFunctionResolver resolver;
        private SQLitePCL.SQLite3Provider_dynamic_cdecl? provider;

        internal ProfileSetup()
        {
            resolver = new NativeFunctionResolver(Module);
            Initializer = Initialize;
        }

        private void Initialize()
        {
            Module.LoadAndroidLibrary();
            SQLitePCL.SQLite3Provider_dynamic_cdecl.Setup(SqlCipherLibrary, resolver);
            provider = new SQLitePCL.SQLite3Provider_dynamic_cdecl();
            SQLitePCL.raw.InstallAndFreezeProvider(provider);
        }
    }

    private sealed class NativeFunctionResolver(ProfileRecoveryEngineModule module) : SQLitePCL.IGetFunctionPointer
    {
        public nint GetFunctionPointer(string name) => module.GetAndroidFunctionPointer(name);
    }
}
