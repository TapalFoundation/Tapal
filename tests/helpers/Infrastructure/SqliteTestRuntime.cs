using System.Runtime.CompilerServices;

namespace Tapal.Tests.Shared;

internal static class SqliteTestRuntime
{
    [ModuleInitializer]
    internal static void ConfigureProvider() =>
        Tapal.Platform.Desktop.DesktopSqliteProvider.Configure();
}
