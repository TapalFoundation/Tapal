using System.Collections.Immutable;
using System.Security.Cryptography;

namespace Tapal.Data.Store;

/// <summary>
/// Bounded, role-specific bytes for the two ownership mirrors. This is only a
/// structural comparison format: it neither reads a native file nor proves its
/// placement, durability, owner, generation or authority to write a store.
/// </summary>
internal static class MailStorageOwnershipMirror
{
    internal enum Role { Database, Blobs }

    private static readonly byte[] DatabasePrefix =
        "{\"format\":1,\"role\":\"database\",\"binding\":"u8.ToArray();
    private static readonly byte[] BlobPrefix =
        "{\"format\":1,\"role\":\"blobs\",\"binding\":"u8.ToArray();
    internal const int MaximumBytes = 64 + MailStorageCatalog.MaximumBytes;

    // A mirror binds the stable registration identity, not the current catalog
    // revision or Pending/Registered phase. The same exact bytes therefore remain
    // comparable across the final catalog phase transition and later additions.
    internal static byte[] WriteExpected(MailStorageCatalog.Catalog catalog, Guid storeId, Role role)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (role is not (Role.Database or Role.Blobs)) throw Invalid();
        var validated = MailStorageCatalog.Write(catalog);
        CryptographicOperations.ZeroMemory(validated);

        var entry = catalog.Entries.FirstOrDefault(item => item.StoreId == storeId);
        if (entry is null) throw Invalid();
        var anchors = catalog.Anchors.Where(anchor =>
            anchor.Id == entry.Database.AnchorId || anchor.Id == entry.Blobs.AnchorId).ToImmutableArray();
        var binding = new MailStorageCatalog.Catalog(
            MailStorageCatalog.FormatVersion, catalog.NamespaceId, catalog.IdentityPolicy,
            1, anchors, [entry with { Phase = "Pending" }]);
        var payload = MailStorageCatalog.Write(binding);
        try
        {
            var prefix = role == Role.Database ? DatabasePrefix : BlobPrefix;
            var result = new byte[checked(prefix.Length + payload.Length + 1)];
            if (result.Length > MaximumBytes) throw Invalid();
            prefix.CopyTo(result, 0);
            payload.CopyTo(result.AsSpan(prefix.Length));
            result[^1] = (byte)'}';
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    // The registrar must read each mirror through its retained native location,
    // under the same authority gate, with this byte cap. Exact comparison rejects
    // alternate encodings and stale bindings; it does not authenticate the file.
    internal static void RequireExact(ReadOnlySpan<byte> observed,
        MailStorageCatalog.Catalog catalog, Guid storeId, Role role)
    {
        if (observed.Length is <= 0 or > MaximumBytes) throw Invalid();
        var expected = WriteExpected(catalog, storeId, role);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(observed, expected)) throw Invalid();
        }
        finally { CryptographicOperations.ZeroMemory(expected); }
    }

    private static InvalidDataException Invalid() =>
        new("The mailbox ownership mirror is malformed or does not match the registration.");
}
