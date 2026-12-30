// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Data.Store.Sqlite;

namespace Tapal.Platform.iOS;

internal static class IosSqliteProvider
{
    private static readonly ProfileSetup ProfileProvider = new();
    internal static void Configure() => SqliteRuntime.ConfigureProfileProvider(
        ProfileProvider.Initializer, ProfileProvider.Module);

    private sealed class ProfileSetup
    {
        internal readonly global::Tapal.Platform.ProfileRecoveryEngineModule Module =
            global::Tapal.Platform.ProfileRecoveryEngineModule.ReserveStaticIos(
                typeof(SQLitePCL.SQLite3Provider_internal).Assembly);
        internal readonly Action Initializer;
        private SQLitePCL.SQLite3Provider_internal? provider;
        internal ProfileSetup() => Initializer = Initialize;
        private void Initialize()
        {
            Module.PrepareStaticIosExports();
            provider = new SQLitePCL.SQLite3Provider_internal();
            SQLitePCL.raw.InstallAndFreezeProvider(provider);
        }
    }
}
