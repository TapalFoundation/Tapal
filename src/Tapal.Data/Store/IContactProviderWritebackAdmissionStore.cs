namespace Tapal.Data.Store;

/// <summary>Observes local provider claims before any remote contact write.</summary>
public interface IContactProviderWritebackAdmissionStore
{
    Task<bool> HasGraphContactClaimAsync(string contactId, CancellationToken cancellationToken);
}
