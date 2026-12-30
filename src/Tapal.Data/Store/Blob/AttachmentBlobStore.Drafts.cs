using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Blob;

/// <summary>
/// Immutable internal plan, constructed only from a bounded ordinal attachment.
/// The plan records bytes and metadata, not permission to select or delete a file.
/// </summary>
internal sealed record DraftBlobPublication
{
    private DraftBlobPublication(string publicationToken, int ordinal, string fileName,
        string contentType, int length, string sha256)
    {
        PublicationToken = publicationToken;
        Ordinal = ordinal;
        Length = length;
        Sha256 = sha256;
        var identity = $"draft-publication-{publicationToken}-{ordinal.ToString(CultureInfo.InvariantCulture)}";
        // Persist one cross-platform key spelling; Windows also accepts '/'.
        StorageKey = $"attachments/{identity}/content.blob";
        Attachment = new AttachmentMetadata(identity, fileName, contentType, length, sha256, StorageKey);
    }

    internal string PublicationToken { get; }
    internal int Ordinal { get; }
    internal string StorageKey { get; }
    internal int Length { get; }
    internal string Sha256 { get; }
    internal AttachmentMetadata Attachment { get; }

    internal static DraftBlobPublication Create(string publicationToken, int ordinal,
        string fileName, string contentType, ReadOnlySpan<byte> content)
    {
        if (publicationToken is null || publicationToken.Length != 32 ||
            !Guid.TryParseExact(publicationToken, "N", out var token) ||
            !string.Equals(publicationToken, token.ToString("N"), StringComparison.Ordinal))
            throw new ArgumentException("A draft publication token must be a lowercase N-format GUID.", nameof(publicationToken));
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, 256);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(contentType);
        if (fileName.Length > 4096 || contentType.Length > 4096 || content.Length > 25 * 1024 * 1024)
            throw new InvalidDataException("The draft attachment exceeds the publication limits.");
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        // Match captured scalar text without normalizing names, trimming values,
        // or treating metadata as a filesystem component.
        var utf8 = new UTF8Encoding(false, true);
        _ = utf8.GetByteCount(fileName);
        _ = utf8.GetByteCount(contentType);
        return new DraftBlobPublication(publicationToken, ordinal, fileName, contentType,
            content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
    }
}

public sealed partial class AttachmentBlobStore
{
    internal static DraftBlobPublication PlanDraftAttachment(string publicationToken, int ordinal,
        string fileName, string contentType, ReadOnlySpan<byte> content) =>
        DraftBlobPublication.Create(publicationToken, ordinal, fileName, contentType, content);

    /// <summary>
    /// The caller must durably record every plan before publishing any attachment,
    /// then verify readback before selecting metadata. Existing final files are
    /// never replaced or adopted. Content is borrowed until this task completes;
    /// the shared publisher captures and clears its own byte snapshot.
    /// </summary>
    internal Task PublishDraftBlobAsync(DraftBlobPublication plan, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return PublishPlannedBlobAsync(plan.StorageKey, plan.Length, plan.Sha256, content, cancellationToken);
    }
}
