using System.Text.Json.Serialization.Metadata;
using Tapal.Application.Persistence;

namespace Tapal.Data.Store.Documents;

/// <summary>One typed adapter over the canonical encrypted private-file implementation.</summary>
public class PrivateJsonDocumentStore<T> : IPrivateJsonDocumentStore<T> where T : class
{
    private readonly EncryptedPrivateJsonStorage storage;
    private readonly JsonTypeInfo<T> jsonTypeInfo;
    private readonly Action<ReadOnlyMemory<byte>>? rawJsonValidator;

    public PrivateJsonDocumentStore(
        EncryptedPrivateJsonStorage storage,
        JsonTypeInfo<T> jsonTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        this.storage = storage;
        this.jsonTypeInfo = jsonTypeInfo;
    }

    public PrivateJsonDocumentStore(
        EncryptedPrivateJsonStorage storage,
        JsonTypeInfo<T> jsonTypeInfo,
        Action<ReadOnlyMemory<byte>> rawJsonValidator)
        : this(storage, jsonTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(rawJsonValidator);
        this.rawJsonValidator = rawJsonValidator;
    }

    public static IPrivateJsonDocumentStore<T> Create(
        EncryptedPrivateJsonStorage storage,
        JsonTypeInfo<T> jsonTypeInfo) => new PrivateJsonDocumentStore<T>(storage, jsonTypeInfo);

    public static IPrivateJsonDocumentStore<T> Create(
        EncryptedPrivateJsonStorage storage,
        JsonTypeInfo<T> jsonTypeInfo,
        Action<ReadOnlyMemory<byte>> rawJsonValidator) => new PrivateJsonDocumentStore<T>(storage, jsonTypeInfo, rawJsonValidator);

    public Task<T?> LoadAsync(Func<T, bool> validator, CancellationToken cancellationToken) =>
        rawJsonValidator is null
            ? storage.LoadAsync(jsonTypeInfo, validator, cancellationToken)
            : storage.LoadAsync(jsonTypeInfo, validator, legacyMigration: null,
                cancellationToken, maximumFileBytes: null, rawJsonValidator: rawJsonValidator);

    public Task SaveAsync(T value, CancellationToken cancellationToken) =>
        storage.SaveAsync(value, jsonTypeInfo, cancellationToken);
}
