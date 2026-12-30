namespace Tapal.Core.Contracts;

/// <summary>
/// Optional diagnostic capability, separate from generic save contracts. Does not
/// publish, retry, resolve paths, check live references, or grant native ownership.
/// Implementations may perform their normal store initialization before reading.
/// </summary>
public interface IGenericBlobPublicationObserver
{
    /// <summary>
    /// Reads one complete retained operation under an exact account scope. A null
    /// receipt denotes scoped absence only. Malformed/unsupported matching evidence
    /// must throw rather than become absence or a retry instruction. Historical
    /// Committed is not evidence that its content is still selected or present.
    /// </summary>
    Task<GenericBlobPublicationObservation> ObserveGenericBlobPublicationAsync(
        string accountId, string operationId, CancellationToken cancellationToken);
}
