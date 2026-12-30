namespace Tapal.Release;

public sealed record CrashDiagnosticEvent(
    string AppVersion,
    string BuildChannel,
    string OperatingSystem,
    string ExceptionType,
    string Message,
    string? StackTrace,
    IReadOnlyDictionary<string, string> Metadata);

public sealed record SanitizedCrashDiagnostic(
    string AppVersion,
    string BuildChannel,
    string OperatingSystem,
    string ExceptionType,
    string Message,
    string? StackTrace,
    IReadOnlyDictionary<string, string> Metadata);

public interface ICrashDiagnosticsSink
{
    Task RecordAsync(CrashDiagnosticEvent diagnosticEvent, CancellationToken cancellationToken);

    IReadOnlyList<SanitizedCrashDiagnostic> Snapshot();
}

public sealed class InMemoryCrashDiagnosticsSink : ICrashDiagnosticsSink
{
    private readonly List<SanitizedCrashDiagnostic> events = [];
    private readonly object gate = new();

    public Task RecordAsync(CrashDiagnosticEvent diagnosticEvent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sanitized = CrashDiagnosticsSanitizer.Sanitize(diagnosticEvent);
        lock (gate)
        {
            events.Add(sanitized);
            if (events.Count > 100)
            {
                events.RemoveAt(0);
            }
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<SanitizedCrashDiagnostic> Snapshot()
    {
        lock (gate)
        {
            return events.ToArray();
        }
    }
}

public static class CrashDiagnosticsSanitizer
{
    public static SanitizedCrashDiagnostic Sanitize(CrashDiagnosticEvent diagnosticEvent)
    {
        // Exception messages, stack frames, and caller-provided metadata can
        // contain unlabelled mail content. Pattern replacement cannot prove
        // that arbitrary prose is safe for a support export.
        return new SanitizedCrashDiagnostic(
            Tapal.Core.Domain.ProductionDefaults.CurrentProductVersion,
            "[redacted]",
            "[redacted]",
            "[redacted]",
            "[redacted]",
            diagnosticEvent.StackTrace is null ? null : "[redacted]",
            new Dictionary<string, string>());
    }
}
