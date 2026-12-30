using System.Diagnostics;

namespace Tapal.App.Diagnostics;

public static class AppStartupTrace
{
    public static Action<string>? DiagnosticSink { get; set; }

    public static bool IsExplicitlyEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("TAPAL_STARTUP_TRACE"), "1", StringComparison.Ordinal);

    public static void Initialize(string? rootDirectory)
    {
        // A configured path is not an admitted private diagnostics root. Keep
        // the host entry point, but do not create files before a separately
        // retained, validated writer exists.
        _ = rootDirectory;
    }

    public static void Write(string stage)
    {
        if (!IsExplicitlyEnabled) return;
        try
        {
            DiagnosticSink?.Invoke(stage);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Tapal startup trace sink failed: {exception.GetType().Name}");
        }
    }

    public static void WriteException(string stage, Exception exception) =>
        Write($"{stage}: {exception.GetType().Name}");
}
