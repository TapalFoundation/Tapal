namespace Tapal.Core.Contracts;

// Inert parsed framing only. Real completed-record/material/source-coordinate
// membership and the existing full graph checks remain with the actual caller.
public sealed class ProfileTransferPhotoScopedSyntaxRead
{
    internal ProfileTransferPhotoScopedSyntaxRead(ProfileTransferPhotoScopedArchiveData data, long encodedLength)
    { Data = data; EncodedLength = encodedLength; }
    public ProfileTransferPhotoScopedArchiveData Data { get; }
    public long EncodedLength { get; }
}
public sealed class ProfileTransferPhotoControlSyntaxRead
{
    internal ProfileTransferPhotoControlSyntaxRead(ProfileTransferPhotoControlArchiveData data, long encodedLength)
    { Data = data; EncodedLength = encodedLength; }
    public ProfileTransferPhotoControlArchiveData Data { get; }
    public long EncodedLength { get; }
}
