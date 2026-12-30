using System.Collections.Concurrent;
using Tapal.Data.Store;

namespace Tapal.App.Services;

internal enum ReminderScheduleRoute
{
    Mail,
    Task
}

/// <summary>
/// Serializes cooperating reminder schedulers for one native route across Tapal
/// processes. The retained adjacent OS lock must not be deleted or replaced.
/// </summary>
internal sealed class ReminderSchedulerProcessLease : IAsyncDisposable
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim gate;
    private FileStream? stream;

    private ReminderSchedulerProcessLease(SemaphoreSlim gate, FileStream stream)
    {
        this.gate = gate;
        this.stream = stream;
    }

    internal static async Task<ReminderSchedulerProcessLease> AcquireAsync(
        string configDirectory, ReminderScheduleRoute route, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        var fileName = route switch
        {
            ReminderScheduleRoute.Mail => "tapal-mail-reminder-scheduler",
            ReminderScheduleRoute.Task => "tapal-task-reminder-scheduler",
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        var anchorPath = Path.GetFullPath(Path.Combine(configDirectory, fileName));
        var gate = Gates.GetOrAdd(anchorPath, static _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(LockTimeout, cancellationToken))
            throw new TimeoutException("Another Tapal reminder scheduler still owns this native route.");
        FileStream? stream = null;
        try
        {
            // LocalDatabaseLease retains an adjacent lock inode and requires
            // Unix flock or Windows sharing exclusion. The two route names
            // keep mail and task prefix operations independent.
            stream = await LocalDatabaseLease.AcquireAsync(anchorPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new ReminderSchedulerProcessLease(gate, stream);
        }
        catch
        {
            try { if (stream is not null) await stream.DisposeAsync(); }
            finally { gate.Release(); }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var held = Interlocked.Exchange(ref stream, null);
        if (held is null) return;
        try { await held.DisposeAsync(); }
        finally { gate.Release(); }
    }
}
