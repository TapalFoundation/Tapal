using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;
using Tapal.Core.Domain;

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
    DateTimeOffset StartedAtUtc)
{
    public LocalImportSourcePolicy? SourcePolicy { get; init; }
}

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
    DateTimeOffset? RolledBackAtUtc = null)
{
    public LocalImportSourcePolicy? SourcePolicy { get; init; }
    public ImportRunMessageCounts? MessageCounts { get; init; }
}

public sealed record ImportRunOutcomeDocument(
    int SchemaVersion,
    IReadOnlyList<ImportRunOutcomeState> Runs);

public sealed partial class ImportRunOutcomeStore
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

    public Task<ImportRunHandle?> StartAsync(
        ImportRunKind kind,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => StartAsyncProfileDocumentCore1(kind, startedAtUtc, cancellationToken), cancellationToken);

    private Task<ImportRunHandle?> StartAsyncProfileDocumentCore1(
        ImportRunKind kind,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken) =>
        StartCoreAsync(kind, null, startedAtUtc, cancellationToken);

    private async Task<ImportRunHandle?> StartCoreAsync(
        ImportRunKind kind,
        LocalImportSourcePolicy? sourcePolicy,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return null;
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
                started)
            {
                SourcePolicy = sourcePolicy,
                MessageCounts = sourcePolicy is null ? null : ImportRunMessageCounts.Empty
            };

            return await TryWriteAsync(states.Values, cancellationToken)
                ? new ImportRunHandle(fingerprint, kind, started) { SourcePolicy = sourcePolicy }
                : null;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<bool> CompleteAsync(
        ImportRunHandle handle,
        ImportRunOutcome outcome,
        int importedCount,
        int skippedCount,
        int reviewCount,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CompleteAsyncProfileDocumentCore2(handle, outcome, importedCount, skippedCount, reviewCount, completedAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> CompleteAsyncProfileDocumentCore2(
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
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return false;
            if (!states.TryGetValue(handle.RunFingerprint, out var existing) ||
                !MatchesHandle(existing, handle) ||
                existing.Outcome != ImportRunOutcome.Running)
            {
                return false;
            }

            // Rich message runs must use the typed writer, which preserves exact
            // counter semantics and promotes nonzero review observations.
            if (existing.SourcePolicy is not null) return false;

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

    public Task<bool> CheckpointAsync(
        ImportRunHandle handle,
        int importedCount,
        int skippedCount,
        int reviewCount,
        DateTimeOffset checkpointAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CheckpointAsyncProfileDocumentCore3(handle, importedCount, skippedCount, reviewCount, checkpointAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> CheckpointAsyncProfileDocumentCore3(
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
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return false;
            if (!states.TryGetValue(handle.RunFingerprint, out var existing) ||
                !MatchesHandle(existing, handle) ||
                existing.Outcome != ImportRunOutcome.Running)
            {
                return false;
            }

            if (existing.SourcePolicy is not null) return false;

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

    public Task<int> RecoverInterruptedAsync(
        DateTimeOffset recoveredAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RecoverInterruptedAsyncProfileDocumentCore4(recoveredAtUtc, cancellationToken), cancellationToken);

    private async Task<int> RecoverInterruptedAsyncProfileDocumentCore4(
        DateTimeOffset recoveredAtUtc,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return 0;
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

    public Task<bool> InterruptAsync(
        ImportRunHandle handle,
        DateTimeOffset interruptedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => InterruptAsyncProfileDocumentCore5(handle, interruptedAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> InterruptAsyncProfileDocumentCore5(
        ImportRunHandle handle,
        DateTimeOffset interruptedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return false;
            if (!states.TryGetValue(handle.RunFingerprint, out var existing) ||
                !MatchesHandle(existing, handle) ||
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

    public Task<IReadOnlyList<ImportRunOutcomeCandidate>> ListPendingAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListPendingAsyncProfileDocumentCore6(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ImportRunOutcomeCandidate>> ListPendingAsyncProfileDocumentCore6(
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return [];
            return states.Values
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

    public Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<ImportRunOutcomeCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredAsyncProfileDocumentCore7(delivered, deliveredAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> MarkDeliveredAsyncProfileDocumentCore7(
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
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return false;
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

    public Task<IReadOnlyList<ImportRunOutcomeState>> ListAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore8(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ImportRunOutcomeState>> ListAsyncProfileDocumentCore8(
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return [];
            return states.Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ToArray();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<bool> MarkRolledBackAsync(
        string runFingerprint,
        DateTimeOffset rolledBackAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkRolledBackAsyncProfileDocumentCore9(runFingerprint, rolledBackAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> MarkRolledBackAsyncProfileDocumentCore9(
        string runFingerprint,
        DateTimeOffset rolledBackAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null) return false;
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

    // Null is unavailable history, never permission to publish a fresh empty file.
    private async Task<Dictionary<string, ImportRunOutcomeState>?> ReadStatesAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await ProfileDocumentPhysicalFile.ReadAllTextAsync(path, cancellationToken);
            var document = string.IsNullOrWhiteSpace(text)
                ? null
                : AppJsonSerializer.Deserialize<ImportRunOutcomeDocument>(text, JsonOptions);
            if (document?.SchemaVersion != CurrentSchemaVersion || document.Runs is null ||
                document.Runs.Count > MaxStates || document.Runs.Any(state => !IsValid(state)))
                return null;

            var states = new Dictionary<string, ImportRunOutcomeState>(StringComparer.Ordinal);
            foreach (var state in document.Runs)
                if (!states.TryAdd(state.RunFingerprint, state)) return null;
            return states;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Dictionary<string, ImportRunOutcomeState>(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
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

    private static bool IsValid(ImportRunOutcomeState? state)
    {
        if (state is null || state.RunFingerprint is null || state.RunFingerprint.Length != 24 ||
            state.RunFingerprint.Any(character => !char.IsAsciiHexDigit(character) || char.IsUpper(character)) ||
            !Enum.IsDefined(state.Kind) || !Enum.IsDefined(state.Outcome) ||
            state.ImportedCount < 0 || state.SkippedCount < 0 || state.ReviewCount < 0)
            return false;
        if (state.SourcePolicy is null) return state.MessageCounts is null;
        if (state.Kind is not (ImportRunKind.Mbox or ImportRunKind.Thunderbird) || state.MessageCounts is null)
            return false;
        try
        {
            state.SourcePolicy.Validate();
            state.MessageCounts.Validate();
            return state.ImportedCount == state.MessageCounts.LegacyImportedCount &&
                state.SkippedCount == state.MessageCounts.LegacySkippedCount &&
                state.ReviewCount == state.MessageCounts.LegacyReviewCount;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or OverflowException)
        {
            return false;
        }
    }

    private static bool MatchesHandle(ImportRunOutcomeState state, ImportRunHandle handle) =>
        state.Kind == handle.Kind && state.StartedAtUtc == handle.StartedAtUtc &&
        Equals(state.SourcePolicy, handle.SourcePolicy);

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
