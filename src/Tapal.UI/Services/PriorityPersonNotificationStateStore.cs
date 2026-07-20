using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record PriorityPersonNotificationCandidate(
    string MessageId,
    string AccountId,
    string SenderEmail,
    string SenderDisplayName,
    string Subject,
    DateTimeOffset MessageDateUtc);

public sealed record PriorityPersonObservationResult(
    bool Persisted,
    bool BaselineCreated,
    IReadOnlyList<PriorityPersonNotificationCandidate> Pending);

public sealed record PriorityPersonNotificationState(
    string MessageFingerprint,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset UpdatedAtUtc);

public sealed record PriorityPersonNotificationStateDocument(
    int SchemaVersion,
    bool IsInitialized,
    DateTimeOffset BaselineCutoffUtc,
    IReadOnlyList<PriorityPersonNotificationState> States);

public sealed class PriorityPersonNotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxCandidates = 512;
    public const int MaxStates = 2_048;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public PriorityPersonNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "priority-person-notifications.json");
    }

    public async Task<PriorityPersonObservationResult> ObserveAsync(
        IReadOnlyCollection<PriorityPersonNotificationCandidate> candidates,
        bool isCompleteSnapshot,
        bool suppressNewCandidates,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var document = await ReadCoreAsync(cancellationToken);
            var baseline = document?.IsInitialized != true || suppressNewCandidates;
            var baselineCutoffUtc = document?.IsInitialized == true
                ? document.BaselineCutoffUtc
                : observedAtUtc.ToUniversalTime();
            var states = (document?.States ?? [])
                .GroupBy(state => state.MessageFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var current = candidates
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.MessageId))
                .GroupBy(candidate => candidate.MessageId, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(MaxCandidates)
                .ToArray();
            var currentFingerprints = current
                .Select(candidate => Fingerprint(candidate.MessageId))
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

            var pending = new List<PriorityPersonNotificationCandidate>();
            foreach (var candidate in current)
            {
                var fingerprint = Fingerprint(candidate.MessageId);
                if (!states.TryGetValue(fingerprint, out var existing))
                {
                    var shouldNotify = !baseline && candidate.MessageDateUtc > baselineCutoffUtc;
                    var state = new PriorityPersonNotificationState(
                        fingerprint,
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

                if (baseline && existing.IsPending)
                {
                    states[fingerprint] = existing with
                    {
                        IsPending = false,
                        IsDelivered = true,
                        UpdatedAtUtc = observedAtUtc.ToUniversalTime()
                    };
                    changed = true;
                    continue;
                }

                if (existing.IsPending)
                {
                    pending.Add(candidate);
                }
            }

            var retainedStates = states.Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ThenBy(state => state.MessageFingerprint, StringComparer.Ordinal)
                .Take(MaxStates)
                .ToArray();
            var retainedFingerprints = retainedStates
                .Select(state => state.MessageFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var persisted = !changed || await TryWriteAsync(retainedStates, baselineCutoffUtc, cancellationToken);
            return new PriorityPersonObservationResult(
                persisted,
                BaselineCreated: baseline,
                persisted
                    ? pending
                        .Where(candidate => retainedFingerprints.Contains(Fingerprint(candidate.MessageId)))
                        .ToArray()
                    : []);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<PriorityPersonNotificationCandidate> delivered,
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
                .GroupBy(state => state.MessageFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var matched = 0;
            foreach (var candidate in delivered)
            {
                var fingerprint = Fingerprint(candidate.MessageId);
                if (states.TryGetValue(fingerprint, out var existing) && existing.IsPending)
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
                    .ThenBy(state => state.MessageFingerprint, StringComparer.Ordinal)
                    .Take(MaxStates)
                    .ToArray(),
                document.BaselineCutoffUtc,
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<PriorityPersonNotificationState>> ListAsync(
        CancellationToken cancellationToken) =>
        (await ReadCoreAsync(cancellationToken))?.States ?? [];

    private async Task<PriorityPersonNotificationStateDocument?> ReadCoreAsync(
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

            var document = AppJsonSerializer.Deserialize<PriorityPersonNotificationStateDocument>(text, JsonOptions);
            return document?.SchemaVersion == CurrentSchemaVersion ? document : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<PriorityPersonNotificationState> states,
        DateTimeOffset baselineCutoffUtc,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new PriorityPersonNotificationStateDocument(
                CurrentSchemaVersion,
                IsInitialized: true,
                baselineCutoffUtc.ToUniversalTime(),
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

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
