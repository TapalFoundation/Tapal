using System.Security.Cryptography;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// Existing-only catalog observation under one retained native authority gate.
/// This does not establish an authority, publish Pending/Registered, verify
/// ownership mirrors, issue a lifecycle generation or grant a storage write.
/// </summary>
internal static class MailStorageEstablishedCatalogObservation
{
    internal static MailStorageCatalog.Catalog ReadAdmittedSnapshot(
        ILocalStorageEstablishedCatalogSession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? before = null;
        byte[]? after = null;
        try
        {
            before = session.ReadEstablishedCatalogBytes(cancellationToken);
            var catalog = MailStorageCatalog.Read(before);
            // The catalog-supplied namespace cannot mint authority. The native
            // session independently checks it against its retained OS witness.
            session.RequireAuthority(catalog.NamespaceId, catalog.IdentityPolicy, cancellationToken);
            MailStorageReservationAdmission.Validate(catalog, session, cancellationToken);
            after = session.ReadEstablishedCatalogBytes(cancellationToken);
            if (!before.AsSpan().SequenceEqual(after)) throw Incomplete();
            session.Revalidate(cancellationToken);
            session.RequireAuthority(catalog.NamespaceId, catalog.IdentityPolicy, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return catalog;
        }
        finally
        {
            if (before is not null) CryptographicOperations.ZeroMemory(before);
            if (after is not null) CryptographicOperations.ZeroMemory(after);
        }
    }

    private static InvalidDataException Incomplete() =>
        new("The established mailbox ownership catalog changed during native admission.");
}
