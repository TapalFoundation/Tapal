using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Admits an offline local queue request against a previously verified account
/// configuration and its current local lifetime. This is not remote authority:
/// provider replay must authenticate the selected credential before effects.
/// </summary>
public interface IQueueCreationIdentityIssuer
{
    Task<QueueCreationIdentity> CaptureCurrentAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>Requires the whole retained claim to equal a newly captured local claim.</summary>
    Task RequireSameCurrentAsync(QueueCreationIdentity expected, CancellationToken cancellationToken);
}

/// <summary>An issuer-owned snapshot of the selected account and its private credential generation.</summary>
public interface IQueueCreationIdentitySelection
{
    QueueCreationIdentity Identity { get; }
}

/// <summary>A live, issuer-owned account writer for one exact first queue write.</summary>
public interface IQueueCreationIdentityAdmission : IAsyncDisposable
{
    QueueCreationIdentity Identity { get; }
}

/// <summary>An issuer-private original draft selection with fresh IDs minted before its marker.</summary>
public interface IDraftPublicationCreationSelection
{
    QueueCreationIdentity Identity { get; }
    string OperationId { get; }
    string MessageId { get; }
}

/// <summary>A live writer bound to those exact original draft IDs.</summary>
public interface IDraftPublicationCreationAdmission : IAsyncDisposable
{
    QueueCreationIdentity Identity { get; }
    string OperationId { get; }
    string MessageId { get; }
}

/// <summary>Retains the verified account writer until a queue command settles.</summary>
public interface IRetainedQueueCreationIdentityIssuer : IQueueCreationIdentityIssuer
{
    Task<IQueueCreationIdentitySelection> CaptureCurrentSelectionAsync(
        string accountId, CancellationToken cancellationToken);

    Task<IQueueCreationIdentityAdmission> AcquireSameSelectedAdmissionAsync(
        IQueueCreationIdentitySelection selection, CancellationToken cancellationToken);

    Task<IQueueCreationIdentityAdmission> AcquireSameCurrentAdmissionAsync(
        QueueCreationIdentity expected, string selectedSecretName,
        string? selectedWriterGeneration, CancellationToken cancellationToken);

    IDisposable RetainOperation(IQueueCreationIdentityAdmission admission, string accountId);

    Task<IDraftPublicationCreationSelection> CaptureNewDraftSelectionAsync(
        string accountId, CancellationToken cancellationToken);

    Task<IDraftPublicationCreationAdmission> AcquireSameDraftAdmissionAsync(
        IDraftPublicationCreationSelection selection, CancellationToken cancellationToken);

    IDisposable RetainDraftOperation(IDraftPublicationCreationAdmission admission,
        string accountId, string operationId, string messageId);
}

/// <summary>Additive original-account capability. Old queue issuers/default callers retain their literal contract.</summary>
public interface IRetainedMailFutureRoutingObservationIssuer : IRetainedQueueCreationIdentityIssuer
{
    /// <summary>Retains the SAME selected writer, awaits the actual original provider operation/retirement,
    /// then awaits one Data consumer. No SQL transaction is open across provider work.</summary>
    Task<T> ObserveFutureRoutingUnderAdmissionAsync<T>(IQueueCreationIdentityAdmission admission,
        MailFutureListRoutingScope scope, MailFutureRoutingPageWindow? window,
        Func<IRetainedMailFutureRoutingObservation, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken);

    /// <summary>One consumption of this issuer's currently active private observation on its SAME store.</summary>
    void RequireOriginalFutureRoutingObservation(IQueueCreationIdentityAdmission admission,
        IRetainedMailFutureRoutingObservation observation, object actualMailStore, MailFutureListRoutingScope scope);

}
