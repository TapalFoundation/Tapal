using Tapal.Core.Domain;

namespace Tapal.Data.Store.Blob;

public enum ProviderBlobPublicationKind { RawMime, Attachment }

/// <summary>
/// Immutable provider file plan, to be durably journalled before publishing.
/// Ordinal zero is raw MIME; attachment occurrence N has ordinal N+1.
/// This is neither a local-import ownership receipt nor deletion authority.
/// </summary>
public sealed class ProviderBlobPublication
{
    internal ProviderBlobPublication(string fetchToken, ProviderBlobPublicationKind kind, int ordinal,
        string storageKey, int length, string sha256, AttachmentMetadata? attachment)
    {
        FetchToken = fetchToken;
        Kind = kind;
        Ordinal = ordinal;
        StorageKey = storageKey;
        Length = length;
        Sha256 = sha256;
        Attachment = attachment;
    }

    public string FetchToken { get; }
    public ProviderBlobPublicationKind Kind { get; }
    public int Ordinal { get; }
    public string StorageKey { get; }
    public int Length { get; }
    public string Sha256 { get; }
    public AttachmentMetadata? Attachment { get; }
}
