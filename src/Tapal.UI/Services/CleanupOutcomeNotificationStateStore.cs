using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum CleanupOutcomeNotificationKind
{
    InProgress,
    Completed,
    NeedsReview,
    Cancelled
}

public sealed record CleanupOutcomeNotificationCandidate(
    string BatchId,
    string GroupTitle,
    string ActionLabel,
    CleanupOutcomeNotificationKind Outcome,
    int RequestedCount,
    int ResolvedCount,
    int AttentionCount,
    IReadOnlyList<string>? AccountIds = null);

public sealed record CleanupOutcomeObservationResult(
    bool Persisted,
    bool BaselineCreated,
    IReadOnlyList<CleanupOutcomeNotificationCandidate> Pending);

public sealed record CleanupOutcomeNotificationState(
    string BatchFingerprint,
    CleanupOutcomeNotificationKind LastOutcome,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset UpdatedAtUtc);

public sealed record CleanupOutcomeNotificationStateDocument(
    int SchemaVersion,
    bool IsInitialized,
    IReadOnlyList<CleanupOutcomeNotificationState> States);

public sealed class CleanupOutcomeNotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxCandidates = 128;
    public const int MaxStates = 512;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleanupOutcomeNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "cleanup-outcome-notifications.json");
    }

    public async Task<CleanupOutcomeObservationResult> ObserveAsync(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> candidates,
        bool isCompleteSnapshot,
        bool suppressNotifications,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var document = await ReadCoreAsync(cancellationToken);
            var baseline = document?.IsInitialized != true || suppressNotifications;
            var states = (document?.States ?? [])
                .GroupBy(state => state.BatchFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var current = candidates
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.BatchId))
                .GroupBy(candidate => candidate.BatchId, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(MaxCandidates)
                .ToArray();
            var currentFingerprints = current
                .Select(candidate => Fingerprint(candidate.BatchId))
                .ToHashSet(StringComparer.Ordinal);
            var changed = document?.IsInitialized != true || states.Count > MaxStates;

            if (isCompleteSnapshot)
            {
                foreach (var missing in states
                             .Where(pair => pair.Value.IsPending && !currentFingerprints.Contains(pair.Key))
                             .Select(pair => pair.Key)
                             .ToArray())
                {
                    states.Remove(missing);
                    changed = true;
                }
            }

            var pending = new List<CleanupOutcomeNotificationCandidate>();
            foreach (var candidate in current)
            {
                var fingerprint = Fingerprint(candidate.BatchId);
                if (!states.TryGetValue(fingerprint, out var existing))
                {
                    var shouldNotify = !baseline && IsNotifiable(candidate.Outcome);
                    var state = new CleanupOutcomeNotificationState(
                        fingerprint,
                        candidate.Outcome,
                        IsPending: shouldNotify,
                        IsDelivered: !shouldNotify,
                        observedAtUtc.ToUniversalTime());
                    states[fingerprint] = state;
                    changed = true;
                    if (state.IsPending)
                    {
                        pending.Add(candidate);
                    }

                    continue;
                }

                if (existing.LastOutcome != candidate.Outcome || baseline && existing.IsPending)
                {
                    var shouldNotify = !baseline && IsNotifiable(candidate.Outcome);
                    states[fingerprint] = existing with
                    {
                        LastOutcome = candidate.Outcome,
                        IsPending = shouldNotify,
                        IsDelivered = !shouldNotify,
                        UpdatedAtUtc = observedAtUtc.ToUniversalTime()
                    };
                    changed = true;
                    if (shouldNotify)
                    {
                        pending.Add(candidate);
                    }

                    continue;
                }

                if (existing.IsPending)
                {
                    pending.Add(candidate);
                }
            }

            var retainedStates = states.Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ThenBy(state => state.BatchFingerprint, StringComparer.Ordinal)
                .Take(MaxStates)
                .ToArray();
            var retainedFingerprints = retainedStates
                .Select(state => state.BatchFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var persisted = !changed || await TryWriteAsync(retainedStates, cancellationToken);
            return new CleanupOutcomeObservationResult(
                persisted,
                BaselineCreated: baseline,
                persisted
                    ? pending
                        .Where(candidate => retainedFingerprints.Contains(Fingerprint(candidate.BatchId)))
                        .ToArray()
                    : []);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> delivered,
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
            var document = await ReadCoreAsync(cancellationToken);
            if (document?.IsInitialized != true)
            {
                return false;
            }

            var states = document.States
                .GroupBy(state => state.BatchFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var matched = 0;
            foreach (var candidate in delivered)
            {
                var fingerprint = Fingerprint(candidate.BatchId);
                if (states.TryGetValue(fingerprint, out var existing) &&
                    existing.IsPending &&
                    existing.LastOutcome == candidate.Outcome)
                {
                    matched++;
                    states[fingerprint] = existing with
                    {
                        IsPending = false,
                        IsDelivered = true,
                        UpdatedAtUtc = deliveredAtUtc.ToUniversalTime()
                    };
                }
            }

            if (matched != delivered.Count)
            {
                return false;
            }

            return await TryWriteAsync(
                states.Values
                    .OrderByDescending(state => state.UpdatedAtUtc)
                    .ThenBy(state => state.BatchFingerprint, StringComparer.Ordinal)
                    .Take(MaxStates)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<CleanupOutcomeNotificationState>> ListAsync(
        CancellationToken cancellationToken) =>
        (await ReadCoreAsync(cancellationToken))?.States ?? [];

    private async Task<CleanupOutcomeNotificationStateDocument?> ReadCoreAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var document = AppJsonSerializer.Deserialize<CleanupOutcomeNotificationStateDocument>(text, JsonOptions);
            return document?.SchemaVersion == CurrentSchemaVersion ? document : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<CleanupOutcomeNotificationState> states,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new CleanupOutcomeNotificationStateDocument(
                CurrentSchemaVersion,
                IsInitialized: true,
                states);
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

    private static bool IsNotifiable(CleanupOutcomeNotificationKind outcome) =>
        outcome is CleanupOutcomeNotificationKind.Completed or CleanupOutcomeNotificationKind.NeedsReview;

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
