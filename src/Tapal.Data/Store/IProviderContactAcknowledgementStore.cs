using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Publishes a provider contact result only while the exact reviewed local row remains current.</summary>
public interface IProviderContactAcknowledgementStore
{
    Task<bool> TryAcknowledgeProviderContactAsync(
        Contact expected, Contact updated, CancellationToken cancellationToken);
}
