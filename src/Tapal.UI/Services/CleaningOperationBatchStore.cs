using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum CleaningOperationBatchState
{
    Completed,
    Partial,
    Cancelled
}

public enum CleaningOperationItemState
{
    QueuedForProviderReplay,
    CompletedLocalOnly,
    Skipped,
    Failed,
    Cancelled
}

public sealed record CleaningOperationBatchItem(
    string MessageId,
    string AccountId,
    string OperationKind,
    CleaningOperationItemState State,
    string Detail,
    string? QueueOperationId);

public sealed record CleaningOperationBatchRecord(
    string Id,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string GroupId,
    string GroupTitle,
    string ActionKey,
    string ActionLabel,
    CleaningOperationBatchState State,
    int RequestedCount,
    int CompletedCount,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<CleaningOperationBatchItem> Items);

public sealed record CleaningOperationBatchDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningOperationBatchRecord> Batches);

public sealed class CleaningOperationBatchStore
{
    public const int CurrentSchemaVersion = 1;

    private const int MaxPersistedBatches = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleaningOperationBatchStore(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "cleaning-operation-batches.json"),
            "tapal.cleaning-operation-batches.key.v1",
            "Tapal.CleaningOperationBatches.v1");
    }

    public async Task<IReadOnlyList<CleaningOperationBatchRecord>> ListRecentAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningOperationBatchDocument>(
            AppJsonSerializer.TypeInfo<CleaningOperationBatchDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion && candidate.Batches is not null,
            cancellationToken);
        return document?.SchemaVersion == CurrentSchemaVersion
            ? document.Batches
                .OrderByDescending(batch => batch.CompletedAtUtc)
                .Take(MaxPersistedBatches)
                .ToArray()
            : [];
    }

    public async Task<CleaningOperationBatchRecord> SaveAsync(
        CleaningOperationBatchRecord batch,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var batches = (await ListRecentAsync(cancellationToken))
                .Where(existing => !string.Equals(existing.Id, batch.Id, StringComparison.Ordinal))
                .Prepend(batch)
                .OrderByDescending(existing => existing.CompletedAtUtc)
                .Take(MaxPersistedBatches)
                .ToArray();

            var document = new CleaningOperationBatchDocument(CurrentSchemaVersion, batches);
            await fileStore.SaveAsync(
                document,
                AppJsonSerializer.TypeInfo<CleaningOperationBatchDocument>(JsonOptions),
                cancellationToken);
            return batch;
        }
        finally
        {
            mutationGate.Release();
        }
    }
}
