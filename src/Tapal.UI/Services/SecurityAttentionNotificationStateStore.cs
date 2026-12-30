using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record SecurityAttentionNotificationCandidate(
    string MessageId,
    string AccountId,
    string SenderDisplayName,
    string Subject,
    DateTimeOffset MessageDateUtc);

public sealed record SecurityAttentionObservationResult(
    bool Persisted,
    bool BaselineCreated,
    IReadOnlyList<SecurityAttentionNotificationCandidate> Pending);

public sealed record SecurityAttentionNotificationState(
    string MessageFingerprint,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset UpdatedAtUtc);

public sealed record SecurityAttentionNotificationStateDocument(
    int SchemaVersion,
    bool IsInitialized,
    DateTimeOffset BaselineCutoffUtc,
    IReadOnlyList<SecurityAttentionNotificationState> States);

public sealed class SecurityAttentionNotificationStateStore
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

    public SecurityAttentionNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "security-attention-notifications.json");
    }

    public Task<SecurityAttentionObservationResult> ObserveAsync(
        IReadOnlyCollection<SecurityAttentionNotificationCandidate> candidates,
        bool isCompleteSnapshot,
        bool suppressNewCandidates,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveAsyncProfileDocumentCore1(candidates, isCompleteSnapshot, suppressNewCandidates, observedAtUtc, cancellationToken), cancellationToken);

    private async Task<SecurityAttentionObservationResult> ObserveAsyncProfileDocumentCore1(
        IReadOnlyCollection<SecurityAttentionNotificationCandidate> candidates,
        bool isCompleteSnapshot,
        bool suppressNewCandidates,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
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

            var pending = new List<SecurityAttentionNotificationCandidate>();
            foreach (var candidate in current)
            {
                var fingerprint = Fingerprint(candidate.MessageId);
                if (!states.TryGetValue(fingerprint, out var existing))
                {
                    var shouldNotify = !baseline && candidate.MessageDateUtc > baselineCutoffUtc;
                    states[fingerprint] = new SecurityAttentionNotificationState(
                        fingerprint,
                        IsPending: shouldNotify,
                        IsDelivered: !shouldNotify,
                        observedAtUtc.ToUniversalTime());
                    changed = true;
                    if (shouldNotify)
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
                }
                else if (existing.IsPending)
                {
                    pending.Add(candidate);
                }
            }

            var retained = states.Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ThenBy(state => state.MessageFingerprint, StringComparer.Ordinal)
                .Take(MaxStates)
                .ToArray();
            var retainedFingerprints = retained
                .Select(state => state.MessageFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var persisted = !changed || await TryWriteAsync(retained, baselineCutoffUtc, cancellationToken);
            return new SecurityAttentionObservationResult(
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

    public Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<SecurityAttentionNotificationCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredAsyncProfileDocumentCore2(delivered, deliveredAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> MarkDeliveredAsyncProfileDocumentCore2(
        IReadOnlyCollection<SecurityAttentionNotificationCandidate> delivered,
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
            foreach (var candidate in delivered)
            {
                var fingerprint = Fingerprint(candidate.MessageId);
                if (!states.TryGetValue(fingerprint, out var existing) || !existing.IsPending)
                {
                    return false;
                }
            }

            foreach (var candidate in delivered)
            {
                var fingerprint = Fingerprint(candidate.MessageId);
                states[fingerprint] = states[fingerprint] with
                {
                    IsPending = false,
                    IsDelivered = true,
                    UpdatedAtUtc = deliveredAtUtc.ToUniversalTime()
                };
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

    public Task<IReadOnlyList<SecurityAttentionNotificationState>> ListAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<SecurityAttentionNotificationState>> ListAsyncProfileDocumentCore3(
        CancellationToken cancellationToken) =>
        (await ReadCoreAsync(cancellationToken))?.States ?? [];

    private async Task<SecurityAttentionNotificationStateDocument?> ReadCoreAsync(
        CancellationToken cancellationToken)
    {
        var text = await NotificationStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        if (text is null) return null;
        try
        {
            var document = AppJsonSerializer.Deserialize<SecurityAttentionNotificationStateDocument>(text, JsonOptions);
            if (document is null || document.SchemaVersion != CurrentSchemaVersion || !document.IsInitialized ||
                document.States is null || document.States.Any(state => state is null ||
                    string.IsNullOrWhiteSpace(state.MessageFingerprint)))
                throw NotificationStateFileReader.Unavailable();
            return document;
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            throw NotificationStateFileReader.Unavailable();
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<SecurityAttentionNotificationState> states,
        DateTimeOffset baselineCutoffUtc,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new SecurityAttentionNotificationStateDocument(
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
