using System.Diagnostics;

namespace Tapal.App.Diagnostics;

public static class AppStartupTrace
{
    private static readonly object SyncRoot = new();
    private static string? logPath;

    public static Action<string>? DiagnosticSink { get; set; }

    public static void Initialize(string? rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) &&
            !string.Equals(Environment.GetEnvironmentVariable("TAPAL_STARTUP_TRACE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var baseDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Tapal")
            : rootDirectory;
        var logsDirectory = Path.Combine(baseDirectory, "logs");
        Directory.CreateDirectory(logsDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                logsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        logPath = Path.Combine(logsDirectory, "startup.log");
        lock (SyncRoot)
        {
            File.WriteAllText(
                logPath,
                $"[{DateTimeOffset.UtcNow:O}] pid={Environment.ProcessId} Tapal startup trace initialized.{Environment.NewLine}");
            RestrictLogPermissions(logPath);
        }
    }

    public static void Write(string stage)
    {
        try
        {
            DiagnosticSink?.Invoke(stage);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Tapal startup trace sink failed: {exception.Message}");
        }

        var path = logPath;
        if (path is null)
        {
            return;
        }

        try
        {
            lock (SyncRoot)
            {
                File.AppendAllText(
                    path,
                    $"[{DateTimeOffset.UtcNow:O}] {stage}{Environment.NewLine}");
                RestrictLogPermissions(path);
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Tapal startup trace write failed: {exception.Message}");
        }
    }

    public static void WriteException(string stage, Exception exception) =>
        Write($"{stage}: {exception.GetType().Name}: {exception.Message}");

    private static void RestrictLogPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
