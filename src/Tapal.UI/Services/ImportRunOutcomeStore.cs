using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum ImportRunKind
{
    Eml,
    Mbox,
    VCard,
    AppleMail,
    Thunderbird
}

public enum ImportRunOutcome
{
    Running,
    Completed,
    NeedsReview,
    Failed,
    Interrupted
}

public sealed record ImportRunHandle(
    string RunFingerprint,
    ImportRunKind Kind,
    DateTimeOffset StartedAtUtc);

public sealed record ImportRunOutcomeCandidate(
    string RunFingerprint,
    ImportRunKind Kind,
    ImportRunOutcome Outcome,
    int ImportedCount,
    int SkippedCount,
    int ReviewCount,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record ImportRunOutcomeState(
    string RunFingerprint,
    ImportRunKind Kind,
    ImportRunOutcome Outcome,
    int ImportedCount,
    int SkippedCount,
    int ReviewCount,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? RolledBackAtUtc = null);

public sealed record ImportRunOutcomeDocument(
    int SchemaVersion,
    IReadOnlyList<ImportRunOutcomeState> Runs);

public sealed class ImportRunOutcomeStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxStates = 256;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public ImportRunOutcomeStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "import-run-outcomes.json");
    }

    public async Task<ImportRunHandle?> StartAsync(
        ImportRunKind kind,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            var fingerprint = Fingerprint(Guid.NewGuid().ToString("N"));
            var started = startedAtUtc.ToUniversalTime();
            states[fingerprint] = new ImportRunOutcomeState(
                fingerprint,
                kind,
                ImportRunOutcome.Running,
                ImportedCount: 0,
                SkippedCount: 0,
                ReviewCount: 0,
                IsPending: false,
                IsDelivered: false,
                started,
                started);

            return await TryWriteAsync(states.Values, cancellationToken)
                ? new ImportRunHandle(fingerprint, kind, started)
                : null;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> CompleteAsync(
        ImportRunHandle handle,
        ImportRunOutcome outcome,
        int importedCount,
        int skippedCount,
        int reviewCount,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (outcome is not (ImportRunOutcome.Completed or ImportRunOutcome.NeedsReview or ImportRunOutcome.Failed))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "A terminal import outcome is required.");
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            if (!states.TryGetValue(handle.RunFingerprint, out var existing) ||
                existing.Kind != handle.Kind ||
                existing.Outcome != ImportRunOutcome.Running)
            {
                return false;
            }

            states[handle.RunFingerprint] = existing with
            {
                Outcome = outcome,
                ImportedCount = Math.Max(0, importedCount),
                SkippedCount = Math.Max(0, skippedCount),
                ReviewCount = Math.Max(0, reviewCount),
                IsPending = true,
                IsDelivered = false,
                UpdatedAtUtc = completedAtUtc.ToUniversalTime()
            };
            return await TryWriteAsync(states.Values, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> CheckpointAsync(
        ImportRunHandle handle,
        int importedCount,
        int skippedCount,
        int reviewCount,
        DateTimeOffset checkpointAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            if (!states.TryGetValue(handle.RunFingerprint, out var existing) ||
                existing.Kind != handle.Kind ||
                existing.Outcome != ImportRunOutcome.Running)
            {
                return false;
            }

            states[handle.RunFingerprint] = existing with
            {
                ImportedCount = Math.Max(0, importedCount),
                SkippedCount = Math.Max(0, skippedCount),
                ReviewCount = Math.Max(0, reviewCount),
                UpdatedAtUtc = checkpointAtUtc.ToUniversalTime()
            };
            return await TryWriteAsync(states.Values, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<int> RecoverInterruptedAsync(
        DateTimeOffset recoveredAtUtc,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            var running = states.Values
                .Where(state => state.Outcome == ImportRunOutcome.Running)
                .ToArray();
            if (running.Length == 0)
            {
                return 0;
            }

            var recoveredAt = recoveredAtUtc.ToUniversalTime();
            foreach (var state in running)
            {
                states[state.RunFingerprint] = state with
                {
                    Outcome = ImportRunOutcome.Interrupted,
                    IsPending = true,
                    IsDelivered = false,
                    UpdatedAtUtc = recoveredAt
                };
            }

            return await TryWriteAsync(states.Values, cancellationToken) ? running.Length : 0;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> InterruptAsync(
        ImportRunHandle handle,
        DateTimeOffset interruptedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            if (!states.TryGetValue(handle.RunFingerprint, out var existing) ||
                existing.Kind != handle.Kind ||
                existing.Outcome != ImportRunOutcome.Running)
            {
                return false;
            }

            states[handle.RunFingerprint] = existing with
            {
                Outcome = ImportRunOutcome.Interrupted,
                IsPending = true,
                IsDelivered = false,
                UpdatedAtUtc = interruptedAtUtc.ToUniversalTime()
            };
            return await TryWriteAsync(states.Values, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<ImportRunOutcomeCandidate>> ListPendingAsync(
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadStatesAsync(cancellationToken)).Values
                .Where(state => state.IsPending && IsNotifiable(state.Outcome))
                .OrderBy(state => state.UpdatedAtUtc)
                .Select(ToCandidate)
                .ToArray();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<ImportRunOutcomeCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
    {
        if (delivered.Count == 0)
        {
            return true;
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            foreach (var candidate in delivered)
            {
                if (!states.TryGetValue(candidate.RunFingerprint, out var existing) ||
                    !existing.IsPending ||
                    existing.Kind != candidate.Kind ||
                    existing.Outcome != candidate.Outcome)
                {
                    return false;
                }
            }

            var deliveredAt = deliveredAtUtc.ToUniversalTime();
            foreach (var candidate in delivered)
            {
                states[candidate.RunFingerprint] = states[candidate.RunFingerprint] with
                {
                    IsPending = false,
                    IsDelivered = true,
                    UpdatedAtUtc = deliveredAt
                };
            }

            return await TryWriteAsync(states.Values, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<ImportRunOutcomeState>> ListAsync(
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadStatesAsync(cancellationToken)).Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ToArray();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> MarkRolledBackAsync(
        string runFingerprint,
        DateTimeOffset rolledBackAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            if (!states.TryGetValue(runFingerprint, out var existing) ||
                existing.Outcome == ImportRunOutcome.Running ||
                existing.RolledBackAtUtc is not null)
            {
                return false;
            }

            var rolledBackAt = rolledBackAtUtc.ToUniversalTime();
            states[runFingerprint] = existing with
            {
                IsPending = false,
                IsDelivered = false,
                UpdatedAtUtc = rolledBackAt,
                RolledBackAtUtc = rolledBackAt
            };
            return await TryWriteAsync(states.Values, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<Dictionary<string, ImportRunOutcomeState>> ReadStatesAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, ImportRunOutcomeState>(StringComparer.Ordinal);
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            var document = string.IsNullOrWhiteSpace(text)
                ? null
                : AppJsonSerializer.Deserialize<ImportRunOutcomeDocument>(text, JsonOptions);
            if (document?.SchemaVersion != CurrentSchemaVersion)
            {
                return new Dictionary<string, ImportRunOutcomeState>(StringComparer.Ordinal);
            }

            return document.Runs
                .Where(IsValid)
                .GroupBy(state => state.RunFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new Dictionary<string, ImportRunOutcomeState>(StringComparer.Ordinal);
        }
    }

    private async Task<bool> TryWriteAsync(
        IEnumerable<ImportRunOutcomeState> states,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var retained = states
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ThenByDescending(state => state.IsPending)
                .ThenBy(state => state.RunFingerprint, StringComparer.Ordinal)
                .Take(MaxStates)
                .ToArray();
            var document = new ImportRunOutcomeDocument(CurrentSchemaVersion, retained);
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
                cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static ImportRunOutcomeCandidate ToCandidate(ImportRunOutcomeState state) =>
        new(
            state.RunFingerprint,
            state.Kind,
            state.Outcome,
            state.ImportedCount,
            state.SkippedCount,
            state.ReviewCount,
            state.StartedAtUtc,
            state.UpdatedAtUtc);

    private static bool IsValid(ImportRunOutcomeState state) =>
        state.RunFingerprint.Length == 24 &&
        state.ImportedCount >= 0 &&
        state.SkippedCount >= 0 &&
        state.ReviewCount >= 0;

    private static bool IsNotifiable(ImportRunOutcome outcome) =>
        outcome is ImportRunOutcome.Completed or
            ImportRunOutcome.NeedsReview or
            ImportRunOutcome.Failed or
            ImportRunOutcome.Interrupted;

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
