using System.Security.Cryptography;
using System.Text.Json;

namespace Tapal.App.Services;

internal enum AccountConfigurationExactSchema2ObservationStatus
{
    MissingUnproven,
    AuthenticatedSchema2,
    HeldForReview
}

internal readonly record struct AccountConfigurationExactSchema2Observation(
    AccountConfigurationExactSchema2ObservationStatus Status,
    string? DocumentRevision = null,
    string? PayloadDigest = null);

public sealed partial class AccountConfigurationStore
{
    // A credential registry may compare this exact digest later, but this
    // observation alone grants no selection, mutation, or removal authority.
    internal Task<AccountConfigurationExactSchema2Observation>
        ObserveExactAuthenticatedSchema2ForCredentialAuthorityAsync(
            CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveExactAuthenticatedSchema2ForCredentialAuthorityAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<AccountConfigurationExactSchema2Observation>
        ObserveExactAuthenticatedSchema2ForCredentialAuthorityAsyncProfileDocumentCore1(
            CancellationToken cancellationToken)
    {
        try
        {
            await mutationGate.WaitAsync(cancellationToken);
            try
            {
                await using var processLock = await AcquireProcessLockAsync(cancellationToken);
                try
                {
                    var observed = await accountArrayDocumentOwner
                        .ReadExactAuthenticatedSchema2DigestAsync(cancellationToken);
                    return observed is { } exact
                        ? new(AccountConfigurationExactSchema2ObservationStatus.AuthenticatedSchema2,
                            exact.Revision, exact.Digest)
                        : new(AccountConfigurationExactSchema2ObservationStatus.MissingUnproven);
                }
                catch (Exception documentBodyFailure)
                {
                    processLock.RecordBodyFailure(documentBodyFailure);
                    throw;
                }
            }
            finally
            {
                mutationGate.Release();
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or
            CryptographicException or IOException or UnauthorizedAccessException or
            TimeoutException or NotSupportedException)
        {
            return new(AccountConfigurationExactSchema2ObservationStatus.HeldForReview);
        }
    }
}
