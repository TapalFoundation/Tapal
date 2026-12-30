using System.Collections.Immutable;
using System.Text;

namespace Tapal.Data.Store;

/// <summary>
/// Pure version-1 logical reservations. These are neither filesystem identities
/// nor ownership admission. Native relation and role policy checks remain required.
/// </summary>
internal static class MailStorageReservationLayout
{
    // Keep derived locations within the catalog's version-1 location bounds.
    // Native providers must additionally enforce their own component/path limits.
    private const int MaximumComponents = 256;
    private const int MaximumLocationBytes = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal enum Role
    {
        Database,
        DatabaseWal,
        DatabaseShm,
        DatabaseJournal,
        DatabaseGate,
        AccountWriterContainer,
        Blobs,
        LifecycleContainer,
        LifecycleDirectory,
        DatabaseMirror,
        StagingContainer,
        StagingDirectory,
        RecoveryContainer,
        BlobMirror,
        BlobLeaseBase,
        BlobLeaseWal,
        BlobLeaseShm,
        BlobLeaseGate,
        RequiredDirectory
    }

    internal sealed record Reservation(Guid StoreId, Role Role, MailStorageCatalog.Location Location);

    internal static ImmutableArray<Reservation> Derive(MailStorageCatalog.Catalog catalog)
    {
        // Validate the whole catalog, including its encoded bound. Do not derive
        // a valid-looking subset from an invalid or partially decoded catalog.
        _ = MailStorageCatalog.Write(catalog);
        var result = ImmutableArray.CreateBuilder<Reservation>();
        foreach (var entry in catalog.Entries)
        {
            var start = result.Count;
            var database = entry.Database;
            var blobs = entry.Blobs;
            var parent = Parent(database);
            var storeComponent = entry.StoreId.ToString("N");
            var lifecycleContainer = Child(parent, ".tapal-mail-lifecycle");
            var lifecycleDirectory = Child(lifecycleContainer, storeComponent);
            var stagingContainer = Child(parent, ".tapal-mail-staging");
            var blobLeaseBase = Suffix(blobs, ".tapal-ownership");

            Add(Role.Database, database);
            Add(Role.DatabaseWal, Suffix(database, "-wal"));
            Add(Role.DatabaseShm, Suffix(database, "-shm"));
            Add(Role.DatabaseJournal, Suffix(database, "-journal"));
            Add(Role.DatabaseGate, Suffix(database, ".lifecycle.lock"));
            // This permanent directory reserves every per-account .lock child;
            // account IDs are unbounded and must not become catalog entries.
            Add(Role.AccountWriterContainer, Suffix(database, ".account-writers"));
            Add(Role.Blobs, blobs);
            Add(Role.LifecycleContainer, lifecycleContainer);
            Add(Role.LifecycleDirectory, lifecycleDirectory);
            Add(Role.DatabaseMirror, Child(lifecycleDirectory, "ownership.json"));
            Add(Role.StagingContainer, stagingContainer);
            Add(Role.StagingDirectory, Child(stagingContainer, storeComponent));
            Add(Role.RecoveryContainer, Child(parent, "recovery"));
            Add(Role.BlobMirror, Suffix(blobs, ".tapal-ownership.json"));
            // LocalDatabaseLease checks the synthetic base/WAL/SHM even though
            // only its .lifecycle.lock is opened. Reserve all touched locations.
            Add(Role.BlobLeaseBase, blobLeaseBase);
            Add(Role.BlobLeaseWal, Suffix(blobLeaseBase, "-wal"));
            Add(Role.BlobLeaseShm, Suffix(blobLeaseBase, "-shm"));
            Add(Role.BlobLeaseGate, Suffix(blobLeaseBase, ".lifecycle.lock"));

            // Required parents are nonexclusive type constraints. Keep them per
            // store, so policy can distinguish intended own-control containment.
            // An empty component sequence here denotes the anchor root directory;
            // it is never introduced as a database or blob payload location.
            var end = result.Count;
            var parents = new HashSet<string>(StringComparer.Ordinal);
            for (var index = start; index < end; index++)
            {
                var required = Parent(result[index].Location);
                var exactKey = required.AnchorId.ToString("N") + "/" + string.Join("/", required.Components);
                if (parents.Add(exactKey)) Add(Role.RequiredDirectory, required);
            }

            void Add(Role role, MailStorageCatalog.Location location)
            {
                ValidateDerived(location, allowRoot: role == Role.RequiredDirectory);
                result.Add(new Reservation(entry.StoreId, role, location));
            }
        }
        return result.ToImmutable();
    }

    private static MailStorageCatalog.Location Parent(MailStorageCatalog.Location location)
    {
        if (location.Components.IsDefaultOrEmpty) throw Invalid();
        return new MailStorageCatalog.Location(location.AnchorId,
            location.Components.RemoveAt(location.Components.Length - 1));
    }

    private static MailStorageCatalog.Location Child(MailStorageCatalog.Location parent, string component) =>
        new(parent.AnchorId, parent.Components.Add(component));

    private static MailStorageCatalog.Location Suffix(MailStorageCatalog.Location location, string suffix)
    {
        if (location.Components.IsDefaultOrEmpty) throw Invalid();
        var last = location.Components.Length - 1;
        return new MailStorageCatalog.Location(location.AnchorId,
            location.Components.SetItem(last, location.Components[last] + suffix));
    }

    private static void ValidateDerived(MailStorageCatalog.Location location, bool allowRoot)
    {
        if (location.AnchorId == Guid.Empty || location.Components.IsDefault ||
            location.Components.Length > MaximumComponents || (!allowRoot && location.Components.IsEmpty))
            throw Invalid();
        var bytes = 0;
        foreach (var component in location.Components)
        {
            // Preserve legal nonempty whitespace, backslash and colon spellings;
            // platform-specific separator/stream/alias rejection is native work.
            if (string.IsNullOrEmpty(component) || component is "." or ".." ||
                component.Contains('\0') || component.Contains('/')) throw Invalid();
            try { bytes = checked(bytes + StrictUtf8.GetByteCount(component) + 1); }
            catch (EncoderFallbackException) { throw Invalid(); }
            catch (OverflowException) { throw Invalid(); }
            if (bytes > MaximumLocationBytes) throw Invalid();
        }
    }

    private static InvalidDataException Invalid() =>
        new("The mailbox ownership layout is unsupported or exceeds its location bounds.");
}
