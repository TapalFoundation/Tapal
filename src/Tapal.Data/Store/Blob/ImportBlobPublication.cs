using Tapal.Core.Domain;

namespace Tapal.Data.Store.Blob;

/// <summary>An immutable blob plan to persist before attempting publication.</summary>
public sealed class ImportBlobPublication
{
    internal ImportBlobPublication(string storageKey, int length, string sha256, AttachmentMetadata? attachment)
    {
        StorageKey = storageKey;
        Length = length;
        Sha256 = sha256;
        Attachment = attachment;
    }

    public string StorageKey { get; }
    public int Length { get; }
    public string Sha256 { get; }
    public AttachmentMetadata? Attachment { get; }
}
