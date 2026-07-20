using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum SendDraftAttentionState
{
    OutcomeUncertain,
    RemoteConflict
}

public sealed record SendDraftAttentionNotificationCandidate(
    string OperationId,
    string AccountId,
    MessageOperationKind Kind,
    SendDraftAttentionState State);

public sealed record SendDraftAttentionObservationResult(
    bool Persisted,
    IReadOnlyList<SendDraftAttentionNotificationCandidate> Pending);

public sealed record SendDraftAttentionNotificationState(
    string OperationFingerprint,
    MessageOperationKind Kind,
    SendDraftAttentionState? LastObservedState,
    SendDraftAttentionState? PendingState,
    SendDraftAttentionState? DeliveredState,
    DateTimeOffset UpdatedAtUtc);

public sealed record SendDraftAttentionNotificationStateDocument(
    int SchemaVersion,
    IReadOnlyList<SendDraftAttentionNotificationState> States);

public sealed class SendDraftAttentionNotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxOperations = 512;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public SendDraftAttentionNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "send-draft-attention-notifications.json");
    }

    public async Task<SendDraftAttentionObservationResult> ObserveAsync(
        IReadOnlyCollection<QueuedMailOperation> operations,
        bool isCompleteSnapshot,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = (await ListCoreAsync(cancellationToken))
                .GroupBy(state => state.OperationFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var outgoing = operations
                .Where(operation => operation.Kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft)
                .GroupBy(operation => operation.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();
            var observedFingerprints = outgoing
                .Select(operation => Fingerprint(operation.Id))
                .ToHashSet(StringComparer.Ordinal);
            var changed = states.Count > MaxOperations;

            if (isCompleteSnapshot)
            {
                foreach (var removed in states.Keys.Where(key => !observedFingerprints.Contains(key)).ToArray())
                {
                    states.Remove(removed);
                    changed = true;
                }
            }

            var pending = new List<SendDraftAttentionNotificationCandidate>();
            foreach (var operation in outgoing)
            {
                if (string.IsNullOrWhiteSpace(operation.Id) || string.IsNullOrWhiteSpace(operation.AccountId))
                {
                    continue;
                }

                var fingerprint = Fingerprint(operation.Id);
                states.TryGetValue(fingerprint, out var existing);
                var attention = ResolveAttention(operation);
                var deliveredState = existing?.DeliveredState;
                SendDraftAttentionState? pendingState;
                if (attention is not null)
                {
                    pendingState = existing?.PendingState == attention || deliveredState != attention
                        ? attention
                        : null;
                }
                else
                {
                    pendingState = null;
                    deliveredState = null;
                }

                var stateChanged = existing is null ||
                                   existing.Kind != operation.Kind ||
                                   existing.LastObservedState != attention ||
                                   existing.PendingState != pendingState ||
                                   existing.DeliveredState != deliveredState;
                changed |= stateChanged;
                states[fingerprint] = new SendDraftAttentionNotificationState(
                    fingerprint,
                    operation.Kind,
                    attention,
                    pendingState,
                    deliveredState,
                    stateChanged ? observedAtUtc.ToUniversalTime() : existing!.UpdatedAtUtc);
                if (pendingState is not null)
                {
                    pending.Add(new SendDraftAttentionNotificationCandidate(
                        operation.Id,
                        operation.AccountId,
                        operation.Kind,
                        pendingState.Value));
                }
            }

            var retainedStates = states.Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ThenBy(state => state.OperationFingerprint, StringComparer.Ordinal)
                .Take(MaxOperations)
                .ToArray();
            var retainedFingerprints = retainedStates
                .Select(state => state.OperationFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var persisted = !changed || await TryWriteAsync(retainedStates, cancellationToken);
            return new SendDraftAttentionObservationResult(
                persisted,
                persisted
                    ? pending
                        .Where(candidate => retainedFingerprints.Contains(Fingerprint(candidate.OperationId)))
                        .ToArray()
                    : []);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<SendDraftAttentionNotificationCandidate> delivered,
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
            var states = (await ListCoreAsync(cancellationToken))
                .GroupBy(state => state.OperationFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var matched = 0;
            foreach (var candidate in delivered)
            {
                var fingerprint = Fingerprint(candidate.OperationId);
                if (states.TryGetValue(fingerprint, out var existing) &&
                    existing.Kind == candidate.Kind &&
                    existing.PendingState == candidate.State)
                {
                    matched++;
                    states[fingerprint] = existing with
                    {
                        PendingState = null,
                        DeliveredState = candidate.State,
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
                    .ThenBy(state => state.OperationFingerprint, StringComparer.Ordinal)
                    .Take(MaxOperations)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<SendDraftAttentionNotificationState>> ListAsync(
        CancellationToken cancellationToken) =>
        (await ListCoreAsync(cancellationToken))
            .OrderByDescending(state => state.UpdatedAtUtc)
            .ToArray();

    public static SendDraftAttentionState? ResolveAttention(QueuedMailOperation operation)
    {
        if (operation.Kind is not (MessageOperationKind.Send or MessageOperationKind.SaveDraft))
        {
            return null;
        }

        if (operation.RequiresReview)
        {
            return SendDraftAttentionState.OutcomeUncertain;
        }

        return operation.HasConflict ? SendDraftAttentionState.RemoteConflict : null;
    }

    private async Task<IReadOnlyList<SendDraftAttentionNotificationState>> ListCoreAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            var document = AppJsonSerializer.Deserialize<SendDraftAttentionNotificationStateDocument>(text, JsonOptions);
            return document?.SchemaVersion == CurrentSchemaVersion ? document.States : [];
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return [];
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<SendDraftAttentionNotificationState> states,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new SendDraftAttentionNotificationStateDocument(CurrentSchemaVersion, states);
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
