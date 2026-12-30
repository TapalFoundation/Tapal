namespace Tapal.Data.Store.Documents;

/// <summary>Runs exact storage producers under their genuine product path-owner binding.</summary>
/// <remarks>This adapter grants no participant, capture, restore or physical authority.</remarks>
public interface IPrivateDocumentMutationAdmission
{
    Task<T> RunAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken);

    Task RunAsync(Func<Task> actualProducer, CancellationToken cancellationToken);
}
