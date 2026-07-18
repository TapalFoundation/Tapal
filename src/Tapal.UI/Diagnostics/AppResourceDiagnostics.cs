using System.Diagnostics;
using System.Globalization;

namespace Tapal.App.Diagnostics;

internal static class AppResourceDiagnostics
{
    private const string EnabledEnvironmentVariable = "TAPAL_SMOKE_RESOURCE_TRACE";

    public static void WriteSnapshot(string stage, bool forceFullCollection = false)
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable(EnabledEnvironmentVariable),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (forceFullCollection)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }

            using var process = Process.GetCurrentProcess();
            process.Refresh();
            var gc = GC.GetGCMemoryInfo();
            AppStartupTrace.Write(
                "Resource snapshot: " +
                $"stage={stage}; " +
                $"forcedFullGc={forceFullCollection.ToString(CultureInfo.InvariantCulture)}; " +
                $"managedTotalBytes={Format(GC.GetTotalMemory(forceFullCollection: false))}; " +
                $"gcHeapBytes={Format(gc.HeapSizeBytes)}; " +
                $"gcCommittedBytes={Format(gc.TotalCommittedBytes)}; " +
                $"gcFragmentedBytes={Format(gc.FragmentedBytes)}; " +
                $"gcAvailableBytes={Format(gc.TotalAvailableMemoryBytes)}; " +
                $"workingSetBytes={Format(process.WorkingSet64)}; " +
                $"privateBytes={Format(process.PrivateMemorySize64)}; " +
                $"virtualBytes={Format(process.VirtualMemorySize64)}; " +
                $"threadCount={process.Threads.Count.ToString(CultureInfo.InvariantCulture)}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException("Resource snapshot failed", exception);
        }
    }

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
