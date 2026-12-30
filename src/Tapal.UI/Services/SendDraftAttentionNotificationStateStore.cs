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

    public Task<SendDraftAttentionObservationResult> ObserveAsync(
        IReadOnlyCollection<QueuedMailOperation> operations,
        bool isCompleteSnapshot,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveAsyncProfileDocumentCore1(operations, isCompleteSnapshot, observedAtUtc, cancellationToken), cancellationToken);

    private async Task<SendDraftAttentionObservationResult> ObserveAsyncProfileDocumentCore1(
        IReadOnlyCollection<QueuedMailOperation> operations,
        bool isCompleteSnapshot,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken) =>
        await ObserveSummariesAsync(operations.Select(QueuedMailOperationSummary.FromOperation).ToArray(),
            isCompleteSnapshot, observedAtUtc, cancellationToken);

    public Task<SendDraftAttentionObservationResult> ObserveSummariesAsync(
        IReadOnlyCollection<QueuedMailOperationSummary> operations,
        bool isCompleteSnapshot,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveSummariesAsyncProfileDocumentCore2(operations, isCompleteSnapshot, observedAtUtc, cancellationToken), cancellationToken);

    private async Task<SendDraftAttentionObservationResult> ObserveSummariesAsyncProfileDocumentCore2(
        IReadOnlyCollection<QueuedMailOperationSummary> operations,
        bool isCompleteSnapshot,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var states = (await ListCoreAsync(cancellationToken))
                .GroupBy(state => state.OperationFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var outgoing = operations
                .Where(operation => operation.IdentityAvailable &&
                                    operation.Kind is (MessageOperationKind.Send or MessageOperationKind.SaveDraft))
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

    public Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<SendDraftAttentionNotificationCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredAsyncProfileDocumentCore3(delivered, deliveredAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> MarkDeliveredAsyncProfileDocumentCore3(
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
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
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

    public Task<IReadOnlyList<SendDraftAttentionNotificationState>> ListAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore4(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<SendDraftAttentionNotificationState>> ListAsyncProfileDocumentCore4(
        CancellationToken cancellationToken) =>
        (await ListCoreAsync(cancellationToken))
            .OrderByDescending(state => state.UpdatedAtUtc)
            .ToArray();

    public static SendDraftAttentionState? ResolveAttention(QueuedMailOperation operation)
        => ResolveAttention(QueuedMailOperationSummary.FromOperation(operation));

    public static SendDraftAttentionState? ResolveAttention(QueuedMailOperationSummary operation)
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
        // Only a genuinely absent document is first use. Inaccessible, linked,
        // malformed or unsupported state must retain its bytes and hold alerts.
        var text = await NotificationStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        if (text is null) return [];
        try
        {
            using var parsedOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(text));
            var parsed = parsedOwner.Actual;
            try
            {
                if (parsed.RootElement.ValueKind != JsonValueKind.Object ||
                    !parsed.RootElement.TryGetProperty("schemaVersion", out var schema) ||
                    schema.ValueKind != JsonValueKind.Number ||
                    !schema.TryGetInt32(out var version) ||
                    version != CurrentSchemaVersion ||
                    !parsed.RootElement.TryGetProperty("states", out var states) ||
                    states.ValueKind != JsonValueKind.Array ||
                    states.GetArrayLength() > MaxOperations ||
                    states.EnumerateArray().Any(state => !HasRequiredStateFields(state)))
                    throw NotificationStateFileReader.Unavailable();

                var document = AppJsonSerializer.Deserialize<SendDraftAttentionNotificationStateDocument>(text, JsonOptions);
                if (document is not { SchemaVersion: CurrentSchemaVersion, States: not null } ||
                    document.States.Count > MaxOperations ||
                    document.States.Any(state => state is null ||
                        string.IsNullOrWhiteSpace(state.OperationFingerprint) ||
                        !Enum.IsDefined(state.Kind) ||
                        state.LastObservedState is { } observed && !Enum.IsDefined(observed) ||
                        state.PendingState is { } pending && !Enum.IsDefined(pending) ||
                        state.DeliveredState is { } delivered && !Enum.IsDefined(delivered)))
                    throw NotificationStateFileReader.Unavailable();

                return document.States;
            }
            catch (Exception documentBodyFailure)
            {
                parsedOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            throw NotificationStateFileReader.Unavailable();
        }
    }

    private static bool HasRequiredStateFields(JsonElement state) =>
        state.ValueKind == JsonValueKind.Object &&
        state.TryGetProperty("operationFingerprint", out var fingerprint) &&
        fingerprint.ValueKind == JsonValueKind.String &&
        state.TryGetProperty("kind", out var kind) &&
        kind.ValueKind == JsonValueKind.String &&
        state.TryGetProperty("lastObservedState", out var observed) &&
        observed.ValueKind is JsonValueKind.String or JsonValueKind.Null &&
        state.TryGetProperty("pendingState", out var pending) &&
        pending.ValueKind is JsonValueKind.String or JsonValueKind.Null &&
        state.TryGetProperty("deliveredState", out var delivered) &&
        delivered.ValueKind is JsonValueKind.String or JsonValueKind.Null &&
        state.TryGetProperty("updatedAtUtc", out var updated) &&
        updated.ValueKind == JsonValueKind.String &&
        updated.TryGetDateTimeOffset(out _);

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
