using System.Globalization;
using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    public static ProviderBlobPublication PlanProviderRaw(string fetchToken, ReadOnlySpan<byte> content)
    {
        ValidateProviderPublicationToken(fetchToken);
        if (content.Length > ProviderContentPayloadLimits.MaximumRawBytes)
            throw new InvalidDataException("Provider raw content exceeds the publication limit.");
        return new ProviderBlobPublication(fetchToken, ProviderBlobPublicationKind.RawMime, 0,
            $"raw/provider-content-{fetchToken}.eml", content.Length,
            Convert.ToHexStringLower(SHA256.HashData(content)), attachment: null);
    }

    public static ProviderBlobPublication PlanProviderAttachment(string fetchToken, int attachmentOrdinal,
        string fileName, string contentType, AttachmentMimeMetadata mimeMetadata, ReadOnlySpan<byte> content)
    {
        ValidateProviderPublicationToken(fetchToken);
        ArgumentOutOfRangeException.ThrowIfNegative(attachmentOrdinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
            attachmentOrdinal, ProviderContentPayloadLimits.MaximumAttachments);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(mimeMetadata);
        if (content.Length > ProviderContentPayloadLimits.MaximumAttachmentBytes)
            throw new InvalidDataException("Provider attachment content exceeds the publication limit.");
        if (fileName.Length > ProviderContentPayloadLimits.MaximumProjectedTextCharacters ||
            contentType.Length > ProviderContentPayloadLimits.MaximumProjectedTextCharacters ||
            (mimeMetadata.ContentId?.Length ?? 0) > ProviderContentPayloadLimits.MaximumProjectedTextCharacters ||
            (mimeMetadata.Disposition?.Length ?? 0) > ProviderContentPayloadLimits.MaximumProjectedTextCharacters)
            throw new InvalidDataException("Provider attachment metadata exceeds the publication limit.");
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

        var blobNamespace = $"provider-content-{fetchToken}-{attachmentOrdinal.ToString(CultureInfo.InvariantCulture)}";
        // Display filenames are metadata, never path components. The fixed leaf
        // also keeps very long/duplicate/non-native filenames faithfully usable.
        var storageKey = $"attachments/{blobNamespace}/content.blob";
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        var attachment = new AttachmentMetadata(blobNamespace, fileName, contentType,
            content.Length, hash, storageKey) { MimeMetadata = mimeMetadata };
        return new ProviderBlobPublication(fetchToken, ProviderBlobPublicationKind.Attachment,
            attachmentOrdinal + 1, storageKey, content.Length, hash, attachment);
    }

    /// <summary>
    /// Publishes the exact planned bytes without replacing or adopting an existing
    /// final file. The caller must first persist the plan and later verify readback;
    /// returning here is not acknowledgement of a metadata transaction. Failure
    /// preserves uncertain final files and never grants cleanup authority.
    /// </summary>
    public async Task PublishProviderBlobAsync(ProviderBlobPublication plan,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await PublishPlannedBlobAsync(plan.StorageKey, plan.Length, plan.Sha256, content,
            cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateProviderPublicationToken(string fetchToken)
    {
        if (!Guid.TryParseExact(fetchToken, "N", out var token) ||
            !string.Equals(fetchToken, token.ToString("N"), StringComparison.Ordinal))
            throw new ArgumentException("A provider fetch token must be a lowercase N-format GUID.", nameof(fetchToken));
    }
}
