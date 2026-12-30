namespace Tapal.Core.Contracts;

/// <summary>
/// Optional pre-file intent capability. Does not capture a stream, publish or
/// adopt files, reserve a physical namespace, resume an interrupted producer or
/// grant cleanup authority. Current generic save callers do not select it.
/// </summary>
public interface IGenericBlobPublicationPreparer
{
    Task<GenericBlobPreparationResult> PrepareGenericBlobPublicationAsync(
        GenericBlobPublicationPreparation preparation, CancellationToken cancellationToken);
}
