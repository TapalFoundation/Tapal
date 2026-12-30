namespace Tapal.Application.Persistence;

/// <summary>Typed private-document persistence with the supplied schema validation.</summary>
/// <remarks>This port grants no profile, capture, restore or physical ownership.</remarks>
public interface IPrivateJsonDocumentStore<T> where T : class
{
    Task<T?> LoadAsync(Func<T, bool> validator, CancellationToken cancellationToken);

    Task SaveAsync(T value, CancellationToken cancellationToken);
}
