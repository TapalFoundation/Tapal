using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.Data.Store;

/// <summary>
/// Bounded persistence format for one authority's complete mail ownership catalog.
/// Structural validation only: no filesystem identity, publication, registration,
/// recovery authorization or production selection is supplied by this codec.
/// </summary>
internal static partial class MailStorageCatalog
{
    internal const int FormatVersion = 1;
    internal const int LayoutVersion = 1;
    internal const int MaximumBytes = 512 * 1024;
    internal const int MaximumEntries = 128;
    internal const int MaximumAnchors = 256;
    private const int MaximumTextBytes = 4096;
    private const int MaximumComponents = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly CatalogJsonContext Context = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    });

    // Empty/missing bytes are never an empty authority. Establishment, witness
    // matching and interrupted initial publication belong to the native provider.
    internal static Catalog Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumBytes) throw Invalid();
        try
        {
            var catalog = JsonSerializer.Deserialize(bytes, Context.Catalog) ?? throw Invalid();
            Validate(catalog);
            return catalog;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // JSON exceptions may include path/namespace values. Do not expose them.
            throw Invalid();
        }
    }

    internal static byte[] Write(Catalog catalog)
    {
        Validate(catalog);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, Context.Catalog);
        if (bytes.Length > MaximumBytes) throw Invalid();
        return bytes;
    }

    internal static void Validate(Catalog catalog)
    {
        if (catalog is null || catalog.Format != FormatVersion || catalog.NamespaceId == Guid.Empty ||
            catalog.Revision < 0 || catalog.Anchors.IsDefault || catalog.Entries.IsDefault ||
            catalog.Anchors.Length > MaximumAnchors || catalog.Entries.Length > MaximumEntries)
            throw Invalid();
        RequireText(catalog.IdentityPolicy);
        // Revision zero is reserved for a genuinely empty bootstrap record.
        // An empty registered history must never be synthesized by dropping claims.
        if ((catalog.Revision == 0) != (catalog.Entries.Length == 0) ||
            catalog.Revision < catalog.Entries.Length) throw Invalid();

        var anchors = new HashSet<Guid>();
        var descriptors = new HashSet<(string Provider, string Policy, string Locator)>();
        foreach (var anchor in catalog.Anchors)
        {
            if (anchor is null || anchor.Id == Guid.Empty || !anchors.Add(anchor.Id)) throw Invalid();
            RequireText(anchor.Provider);
            RequireText(anchor.IdentityPolicy);
            RequireText(anchor.Locator);
            if (!descriptors.Add((anchor.Provider, anchor.IdentityPolicy, anchor.Locator))) throw Invalid();
        }

        var usedAnchors = new HashSet<Guid>();
        var storeIds = new HashSet<Guid>();
        var databases = new HashSet<string>(StringComparer.Ordinal);
        var blobs = new HashSet<string>(StringComparer.Ordinal);
        var minimumRevision = catalog.Entries.Length;
        foreach (var entry in catalog.Entries)
        {
            if (entry is null || entry.StoreId == Guid.Empty || !storeIds.Add(entry.StoreId) ||
                entry.Phase is not ("Pending" or "Registered") || entry.Layout != LayoutVersion ||
                entry.Configuration is null) throw Invalid();
            if (entry.Phase == "Registered") minimumRevision++;
            ValidateLocation(entry.Database, anchors, usedAnchors);
            ValidateLocation(entry.Blobs, anchors, usedAnchors);
            var databaseKey = ExactLocationKey(entry.Database);
            var blobKey = ExactLocationKey(entry.Blobs);
            if (databaseKey == blobKey || !databases.Add(databaseKey) || !blobs.Add(blobKey)) throw Invalid();

            var configuration = entry.Configuration;
            RequireText(configuration.DatabaseKeyName);
            RequireText(configuration.BlobKeyName);
            RequireText(configuration.CipherPolicy);
            if (configuration.Secrets is null) throw Invalid();
            RequireText(configuration.Secrets.Provider);
            RequireText(configuration.Secrets.IdentityPolicy);
            RequireText(configuration.Secrets.Namespace);
        }
        // Catch exact cross-role reuse even before native alias/ancestry admission.
        if (databases.Overlaps(blobs) || usedAnchors.Count != anchors.Count ||
            catalog.Revision < minimumRevision) throw Invalid();
    }

    private static void ValidateLocation(Location location, HashSet<Guid> anchors, HashSet<Guid> usedAnchors)
    {
        if (location is null || !anchors.Contains(location.AnchorId) || location.Components.IsDefault ||
            location.Components.Length is <= 0 or > MaximumComponents) throw Invalid();
        var bytes = 0;
        foreach (var component in location.Components)
        {
            RequireText(component, allowWhitespace: true);
            // Components preserve exact spelling. No host Path APIs, case fold,
            // Unicode normalization or drive parsing may rewrite persisted names.
            // Backslash/colon can be legal Unix names: each native provider must
            // reject any component that it interprets as a separator/root/stream.
            if (component is "." or ".." || component.Contains('/')) throw Invalid();
            bytes = checked(bytes + StrictUtf8.GetByteCount(component) + 1);
            if (bytes > MaximumTextBytes) throw Invalid();
        }
        usedAnchors.Add(location.AnchorId);
    }

    private static string ExactLocationKey(Location location) =>
        location.AnchorId.ToString("N") + "/" + string.Join("/", location.Components);

    private static void RequireText(string value, bool allowWhitespace = false)
    {
        if (string.IsNullOrEmpty(value) || (!allowWhitespace && string.IsNullOrWhiteSpace(value)) ||
            value.Contains('\0')) throw Invalid();
        try
        {
            if (StrictUtf8.GetByteCount(value) > MaximumTextBytes) throw Invalid();
        }
        catch (EncoderFallbackException) { throw Invalid(); }
    }

    private static InvalidDataException Invalid() =>
        new("The mailbox ownership catalog is malformed, incompatible or incomplete.");

    // Immutable collections prevent a decoded claim changing after validation.
    // Equality of these records is NOT native location/configuration equivalence:
    // native admission must resolve every anchor and compare complete resource roles.
    internal sealed record Catalog(
        [property: JsonRequired] int Format,
        [property: JsonRequired] Guid NamespaceId,
        [property: JsonRequired] string IdentityPolicy,
        [property: JsonRequired] long Revision,
        [property: JsonRequired] ImmutableArray<Anchor> Anchors,
        [property: JsonRequired] ImmutableArray<Entry> Entries);

    // Opaque provider locator is resolved against that provider's trusted roots;
    // it is never passed directly to filesystem APIs by this codec. Different
    // anchor IDs do not establish disjoint volumes or directory namespaces.
    internal sealed record Anchor(
        [property: JsonRequired] Guid Id,
        [property: JsonRequired] string Provider,
        [property: JsonRequired] string IdentityPolicy,
        [property: JsonRequired] string Locator);

    internal sealed record Location(
        [property: JsonRequired] Guid AnchorId,
        [property: JsonRequired] ImmutableArray<string> Components);

    internal sealed record Entry(
        [property: JsonRequired] Guid StoreId,
        [property: JsonRequired] string Phase,
        [property: JsonRequired] int Layout,
        [property: JsonRequired] Location Database,
        [property: JsonRequired] Location Blobs,
        [property: JsonRequired] Configuration Configuration);

    // No current key bytes, access tokens, FTS flag or absolute container UUID.
    // Namespace must identify the actual secret backend domain, not a caller label.
    internal sealed record Configuration(
        [property: JsonRequired] bool EncryptAtRest,
        [property: JsonRequired] string DatabaseKeyName,
        [property: JsonRequired] string BlobKeyName,
        [property: JsonRequired] string CipherPolicy,
        [property: JsonRequired] SecretNamespace Secrets);

    internal sealed record SecretNamespace(
        [property: JsonRequired] string Provider,
        [property: JsonRequired] string IdentityPolicy,
        [property: JsonRequired] string Namespace);

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(Catalog))]
    private sealed partial class CatalogJsonContext : JsonSerializerContext;
}
