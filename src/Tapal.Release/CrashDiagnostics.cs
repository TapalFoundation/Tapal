using System.Text.RegularExpressions;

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

public static partial class CrashDiagnosticsSanitizer
{
    private const int MaxTextLength = 512;

    private static readonly HashSet<string> SensitiveMetadataKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "authorization",
            "bcc",
            "body",
            "cc",
            "cookie",
            "from",
            "html",
            "message",
            "mime",
            "password",
            "raw_mime",
            "rawmime",
            "recipient",
            "recipients",
            "refresh_token",
            "sender",
            "snippet",
            "subject",
            "text",
            "to"
        };

    public static SanitizedCrashDiagnostic Sanitize(CrashDiagnosticEvent diagnosticEvent)
    {
        var metadata = diagnosticEvent.Metadata
            .ToDictionary(
                pair => SanitizeKey(pair.Key),
                pair => IsSensitiveMetadataKey(pair.Key) ? "[redacted]" : SanitizeText(pair.Value),
                StringComparer.OrdinalIgnoreCase);

        return new SanitizedCrashDiagnostic(
            SanitizeText(diagnosticEvent.AppVersion),
            SanitizeText(diagnosticEvent.BuildChannel),
            SanitizeText(diagnosticEvent.OperatingSystem),
            SanitizeText(diagnosticEvent.ExceptionType),
            SanitizeText(diagnosticEvent.Message),
            diagnosticEvent.StackTrace is null ? null : SanitizeText(diagnosticEvent.StackTrace),
            metadata);
    }

    public static string SanitizeText(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sanitized = EmailRegex().Replace(value, "[email]");
        sanitized = TokenRegex().Replace(sanitized, "[token]");
        sanitized = HomePathRegex().Replace(sanitized, "$1[user]");
        sanitized = sanitized.Replace('\r', ' ').Replace('\n', ' ');

        return sanitized.Length <= MaxTextLength
            ? sanitized
            : sanitized[..MaxTextLength] + "...";
    }

    private static string SanitizeKey(string key) =>
        key.Trim().Length == 0 ? "metadata" : key.Trim();

    private static bool IsSensitiveMetadataKey(string key)
    {
        var normalized = key.Replace("-", "_", StringComparison.Ordinal).Trim();
        return SensitiveMetadataKeys.Contains(normalized)
            || normalized.Contains("token", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("oauth", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)(bearer\s+)?[a-z0-9_\-]{24,}|ya29\.[a-z0-9_\-]+")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"(/Users/)[^/\s]+")]
    private static partial Regex HomePathRegex();
}
