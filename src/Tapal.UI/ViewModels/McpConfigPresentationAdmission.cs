using Tapal.Mcp;

namespace Tapal.App.ViewModels;

internal sealed class McpConfigPresentationHeldException : InvalidOperationException
{
    internal McpConfigPresentationHeldException()
        : base("The helper configuration result is too large or could not be confirmed. Review access and retry.") { }
}

// Own a finite, complete snapshot before any target status, formatted preview,
// approval ticket, rollback path, or credential-bearing manual entry is published.
// The producer has already returned by this point; its own allocations are separate.
internal static class McpConfigPresentationAdmission
{
    internal const int MaximumGeneratedCharacters = 512 * 1024;
    private const int MaximumTargets = 16;
    private const int MaximumOperationsPerTarget = 32;
    private const int MaximumOperations = 64;
    private const int MaximumNameCharacters = 256;
    private const int MaximumDetailCharacters = 4 * 1024;
    private const int MaximumPathCharacters = 4 * 1024;
    private const int MaximumOperationPreviewCharacters = 64 * 1024;
    private const int MaximumTicketCharacters = 128;
    private const int MaximumRollbackPaths = 64;

    internal static McpConfigApprovalPreview Admit(McpConfigApprovalPreview source) =>
        Guard(() =>
        {
            if (source is null) throw new McpConfigPresentationHeldException();
            var remaining = MaximumGeneratedCharacters;
            var previews = AdmitPreviews(source.Previews, ref remaining);
            var detail = AdmitText(source.Detail, MaximumDetailCharacters, ref remaining);
            var ticket = source.ApprovalTicket is null ? null :
                AdmitText(source.ApprovalTicket, MaximumTicketCharacters, ref remaining);
            return new McpConfigApprovalPreview(previews, ticket, detail);
        });

    internal static IReadOnlyList<McpConfigInstallResult> Admit(
        IReadOnlyList<McpConfigInstallResult> source) =>
        Guard(() =>
        {
            var count = AdmitCount(source, MaximumTargets);
            var result = new McpConfigInstallResult[count];
            var seen = new HashSet<McpConfigTarget>();
            var remaining = MaximumGeneratedCharacters;
            var operationCount = 0;
            for (var index = 0; index < count; index++)
            {
                var item = source[index] ?? throw new McpConfigPresentationHeldException();
                AdmitTarget(item.Target, seen);
                Debit(64, ref remaining); // formatting labels, punctuation and line endings
                var name = AdmitText(item.DisplayName, MaximumNameCharacters, ref remaining);
                var detail = AdmitText(item.Detail, MaximumDetailCharacters, ref remaining);
                var path = item.Path is null ? null : AdmitText(item.Path, MaximumPathCharacters, ref remaining);
                var operations = AdmitOperations(item.Operations, ref operationCount, ref remaining);
                result[index] = new McpConfigInstallResult(item.Target, name, item.IsInstalled,
                    detail, path, operations);
            }
            if (source.Count != count) throw new McpConfigPresentationHeldException();
            return result;
        });

    internal static McpConfigRollbackResult Admit(McpConfigRollbackResult source) =>
        Guard(() =>
        {
            if (source is null) throw new McpConfigPresentationHeldException();
            var remaining = MaximumGeneratedCharacters;
            var detail = AdmitText(source.Detail, MaximumDetailCharacters, ref remaining);
            var count = AdmitCount(source.Paths, MaximumRollbackPaths);
            var paths = new string[count];
            for (var index = 0; index < count; index++)
            {
                Debit(32, ref remaining);
                paths[index] = AdmitText(source.Paths[index], MaximumPathCharacters, ref remaining);
            }
            if (source.Paths.Count != count) throw new McpConfigPresentationHeldException();
            return new McpConfigRollbackResult(source.Succeeded, detail, paths);
        });

    internal static string AdmitManualEntry(string entry)
    {
        if (entry is null || entry.Length > MaximumGeneratedCharacters)
            throw new McpConfigPresentationHeldException();
        return entry;
    }

    private static McpConfigDryRunResult[] AdmitPreviews(
        IReadOnlyList<McpConfigDryRunResult> source, ref int remaining)
    {
        var count = AdmitCount(source, MaximumTargets);
        var result = new McpConfigDryRunResult[count];
        var seen = new HashSet<McpConfigTarget>();
        var operationCount = 0;
        for (var index = 0; index < count; index++)
        {
            var item = source[index] ?? throw new McpConfigPresentationHeldException();
            AdmitTarget(item.Target, seen);
            Debit(64, ref remaining);
            var name = AdmitText(item.DisplayName, MaximumNameCharacters, ref remaining);
            var detail = AdmitText(item.Detail, MaximumDetailCharacters, ref remaining);
            var path = item.Path is null ? null : AdmitText(item.Path, MaximumPathCharacters, ref remaining);
            if (item.Operations is null) throw new McpConfigPresentationHeldException();
            var operations = AdmitOperations(item.Operations, ref operationCount, ref remaining);
            result[index] = new McpConfigDryRunResult(item.Target, name, item.CanInstall,
                detail, path, operations);
        }
        if (source.Count != count) throw new McpConfigPresentationHeldException();
        return result;
    }

    private static McpConfigFileOperation[] AdmitOperations(
        IReadOnlyList<McpConfigFileOperation>? source, ref int total, ref int remaining)
    {
        if (source is null) return [];
        var count = AdmitCount(source, MaximumOperationsPerTarget);
        if (total > MaximumOperations - count) throw new McpConfigPresentationHeldException();
        total += count;
        var result = new McpConfigFileOperation[count];
        for (var index = 0; index < count; index++)
        {
            var operation = source[index] ?? throw new McpConfigPresentationHeldException();
            Debit(64, ref remaining);
            var path = AdmitText(operation.Path, MaximumPathCharacters, ref remaining);
            var preview = AdmitText(operation.SanitizedPreview,
                MaximumOperationPreviewCharacters, ref remaining);
            result[index] = new McpConfigFileOperation(path, operation.ExistedBefore, preview);
        }
        if (source.Count != count) throw new McpConfigPresentationHeldException();
        return result;
    }

    private static int AdmitCount<T>(IReadOnlyList<T>? source, int maximum)
    {
        if (source is null) throw new McpConfigPresentationHeldException();
        var count = source.Count;
        if (count < 0 || count > maximum) throw new McpConfigPresentationHeldException();
        return count;
    }

    private static void AdmitTarget(McpConfigTarget target, HashSet<McpConfigTarget> seen)
    {
        if (!Enum.IsDefined(target) || !seen.Add(target))
            throw new McpConfigPresentationHeldException();
    }

    private static string AdmitText(string? value, int maximum, ref int remaining)
    {
        if (value is null || value.Length > maximum)
            throw new McpConfigPresentationHeldException();
        Debit(value.Length, ref remaining);
        return value;
    }

    private static void Debit(int count, ref int remaining)
    {
        if (count < 0 || count > remaining) throw new McpConfigPresentationHeldException();
        remaining -= count;
    }

    private static T Guard<T>(Func<T> admission)
    {
        try { return admission(); }
        catch (Exception error) when (error is not McpConfigPresentationHeldException and
                                      not OperationCanceledException and not OutOfMemoryException)
        {
            // Foreign IReadOnlyList implementations may throw arbitrary text.
            throw new McpConfigPresentationHeldException();
        }
    }
}
