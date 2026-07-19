using System.Runtime.CompilerServices;
using Tapal.Data.Store.Sqlite;

namespace Tapal.Tests.Shared;

internal static class SqliteTestRuntime
{
    [ModuleInitializer]
    internal static void ConfigureProvider() =>
        SqliteRuntime.ConfigureProvider(SQLitePCL.Batteries_V2.Init);
}
