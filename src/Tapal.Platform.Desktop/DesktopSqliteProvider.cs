// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Data.Store.Sqlite;

namespace Tapal.Platform.Desktop;

internal static class DesktopSqliteProvider
{
    private static readonly ProfileSetup ProfileProvider = new();
    internal static void Configure() => SqliteRuntime.ConfigureProfileProvider(
        ProfileProvider.Initializer, ProfileProvider.Module);

    private sealed class ProfileSetup
    {
        // Preserve the genuine e_sqlcipher provider assembly/resolver anchor.
        internal readonly global::Tapal.Platform.ProfileRecoveryEngineModule Module =
            global::Tapal.Platform.ProfileRecoveryEngineModule.ReserveDesktop(
                typeof(SQLitePCL.SQLite3Provider_e_sqlcipher).Assembly);
        internal readonly Action Initializer;
        private SQLitePCL.SQLite3Provider_e_sqlcipher? provider;
        internal ProfileSetup() => Initializer = Initialize;
        private void Initialize()
        {
            provider = new SQLitePCL.SQLite3Provider_e_sqlcipher();
            SQLitePCL.raw.InstallAndFreezeProvider(provider);
        }
    }
}
