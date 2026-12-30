namespace Tapal.Core.Contracts;

/// <summary>Finite portable data, never a native receipt, restore permission or runnable queue.</summary>
public static class ProfileTransferEnvelopeLimits
{
    public const int Version = 1;
    public const int PlaintextChunkBytes = 64 * 1024;
    public const int MaximumManifestBytes = 16 * 1024 * 1024;
    public const long MaximumBundleBytes = 64L * 1024 * 1024 * 1024;
    public const long MaximumPayloadBytes = MaximumBundleBytes;
    public const int MaximumItems = 1_000_000;
    public const int MaximumChunks = 1_000_000;
    // The manifest and chunk limits are independent; their maximum combinations need not fit.
}

public enum ProfileTransferPayloadKind
{
    SourceSnapshotObservations = 1,
    LogicalMailboxData = 2,
    RawMessageContent = 3,
    AttachmentContent = 4,
    PrivateDocumentArchive = 5,
    WholeOriginalHistoryArchive = 6,
    NonRunnableProviderQueueArchive = 7,
    PlacementAndUndoArchive = 8,
    PortableConfigurationArchive = 9,
    PortableAssetPack = 10
}

/// <summary>Source binding is authenticated historical data; it is not target authority.</summary>
public sealed record ProfileTransferSourceBinding(
    string InstallationId, string ProfileFingerprint, string DatabaseEpoch,
    int SchemaCatalogVersion, long CapturedAtUnixMilliseconds);

/// <summary>Opaque lowercase hex ID, not a pathname; SHA256 covers the complete declared payload.</summary>
public sealed record ProfileTransferItem(
    string ItemId, ProfileTransferPayloadKind Kind, int PayloadSchemaVersion,
    long PlaintextLength, string PlaintextSha256);

public sealed class ProfileTransferManifest
{
    private readonly IReadOnlyList<ProfileTransferItem> items;
    public ProfileTransferManifest(ProfileTransferSourceBinding source,
        IEnumerable<ProfileTransferItem> orderedItems, bool usesTrackedSendSyntax = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(orderedItems);
        Source = source with { };
        UsesTrackedSendSyntax = usesTrackedSendSyntax;
        // A bounded enumerator avoids materializing an unbounded enumerable before validation.
        var copy = new List<ProfileTransferItem>();
        foreach (var item in orderedItems)
        {
            if (copy.Count == ProfileTransferEnvelopeLimits.MaximumItems)
                throw new InvalidDataException("The complete transfer manifest exceeds its item limit.");
            ArgumentNullException.ThrowIfNull(item);
            copy.Add(item with { });
        }
        items = copy.AsReadOnly();
    }
    // A format declared by the original capture, not a physical SQL catalogue upgrade.
    public bool UsesTrackedSendSyntax { get; }
    public ProfileTransferSourceBinding Source { get; }
    public IReadOnlyList<ProfileTransferItem> Items => items;
}
