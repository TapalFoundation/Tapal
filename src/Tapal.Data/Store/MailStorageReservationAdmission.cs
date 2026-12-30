using Tapal.Platform;
using Role = Tapal.Data.Store.MailStorageReservationLayout.Role;
using Relation = Tapal.Platform.LocalStorageLocationRelation;

namespace Tapal.Data.Store;

/// <summary>
/// Mail-role policy over mandatory native location evidence. Currently unselected:
/// no native identity provider or durable registration orchestration is supplied.
/// A successful call alone is not a lease, catalog publication or recovery witness.
/// </summary>
internal static class MailStorageReservationAdmission
{
    private sealed record Resolved(
        MailStorageReservationLayout.Reservation Reservation,
        ILocalStorageResolvedLocation Native);

    // The registrar owns the authority gate before entry and retains it across
    // native revalidation and publication. The caller owns/disposes the session,
    // retaining necessary ancestry through the entire DB/blob operation.
    internal static void Validate(
        MailStorageCatalog.Catalog catalog,
        ILocalStorageIdentitySession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        var reservations = MailStorageReservationLayout.Derive(catalog);
        session.RequireAuthority(catalog.NamespaceId, catalog.IdentityPolicy, cancellationToken);
        var authority = session.ResolveAuthorityDirectory(cancellationToken) ?? throw Conflict();
        var anchors = catalog.Anchors.ToDictionary(anchor => anchor.Id);
        var resolved = new List<Resolved>(reservations.Length);
        var roles = new Dictionary<(Guid StoreId, Role Role), Resolved>();
        foreach (var reservation in reservations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var anchor = anchors[reservation.Location.AnchorId];
            var location = new LocalStorageLocation(anchor.Provider, anchor.IdentityPolicy,
                anchor.Locator, reservation.Location.Components);
            var native = session.Resolve(location, IsDirectory(reservation.Role)
                ? LocalStorageEntryKind.Directory : LocalStorageEntryKind.RegularFile,
                reservation.Role == Role.RequiredDirectory
                    ? LocalStorageLeafPolicy.FollowDirectoryAlias : LocalStorageLeafPolicy.RequireUnlinked,
                cancellationToken)
                ?? throw Conflict();
            var item = new Resolved(reservation, native);
            resolved.Add(item);
            if (reservation.Role != Role.RequiredDirectory)
                roles.Add((reservation.StoreId, reservation.Role), item);

            var authorityRelation = Compare(session, authority, native);
            // Ordinary parents may contain the authority; store claims themselves
            // cannot contain it, lie within it or alias it. No per-store override.
            if (reservation.Role == Role.RequiredDirectory)
            {
                if (authorityRelation is not (Relation.Disjoint or Relation.Descendant)) throw Conflict();
            }
            else if (authorityRelation != Relation.Disjoint) throw Conflict();
        }

        // Native resolution must preserve declared containment as well as exclude
        // unintended containment. Merely returning Disjoint for every pair cannot
        // satisfy the layout's own required control/mirror relationships.
        foreach (var entry in catalog.Entries)
        {
            RequireAncestor(entry.StoreId, Role.LifecycleContainer, Role.LifecycleDirectory);
            RequireAncestor(entry.StoreId, Role.LifecycleDirectory, Role.DatabaseMirror);
            RequireAncestor(entry.StoreId, Role.LifecycleContainer, Role.DatabaseMirror);
            RequireAncestor(entry.StoreId, Role.StagingContainer, Role.StagingDirectory);
        }

        for (var first = 0; first < resolved.Count; first++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var second = first + 1; second < resolved.Count; second++)
            {
                if ((second & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var left = resolved[first];
                var right = resolved[second];
                var relation = Compare(session, left.Native, right.Native);
                if (!Allows(left, right, relation, roles, session)) throw Conflict();
            }
        }
        // This covers every derived path, including absent leaves, both catalog
        // phases and authority metadata. No native result escapes as a reusable
        // authorization flag after the caller releases its session/gate.
        session.Revalidate(cancellationToken);
        session.RequireAuthority(catalog.NamespaceId, catalog.IdentityPolicy, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        void RequireAncestor(Guid store, Role parent, Role child)
        {
            if (Compare(session, roles[(store, parent)].Native, roles[(store, child)].Native) != Relation.Ancestor)
                throw Conflict();
        }
    }

    private static bool Allows(Resolved left, Resolved right, Relation relation,
        Dictionary<(Guid StoreId, Role Role), Resolved> roles, ILocalStorageIdentitySession session)
    {
        var leftRole = left.Reservation.Role;
        var rightRole = right.Reservation.Role;
        // Ordinary parent constraints may contain this container, but may not
        // name it or pass through its reserved account-gate subtree.
        if (leftRole == Role.AccountWriterContainer && rightRole == Role.RequiredDirectory)
            return relation is Relation.Disjoint or Relation.Descendant;
        if (rightRole == Role.AccountWriterContainer && leftRole == Role.RequiredDirectory)
            return relation is Relation.Disjoint or Relation.Ancestor;
        if (leftRole == Role.RequiredDirectory || rightRole == Role.RequiredDirectory)
        {
            // These constrain entry kinds, not ownership of an entire parent tree.
            // A protected file can be below a directory, never its equal/ancestor.
            if (!IsDirectory(leftRole)) return relation is Relation.Disjoint or Relation.Descendant;
            if (!IsDirectory(rightRole)) return relation is Relation.Disjoint or Relation.Ancestor;
            return true;
        }
        if (relation == Relation.Disjoint) return true;
        if (relation == Relation.Equal)
            return leftRole == rightRole && IsSharedContainer(leftRole);
        if (relation == Relation.Descendant)
            return AllowsDeclaredChild(right, left, roles, session);
        return AllowsDeclaredChild(left, right, roles, session);
    }

    private static bool AllowsDeclaredChild(Resolved parent, Resolved child,
        Dictionary<(Guid StoreId, Role Role), Resolved> roles, ILocalStorageIdentitySession session)
    {
        var parentRole = parent.Reservation.Role;
        var childRole = child.Reservation.Role;
        // The account writer directory claims its entire subtree, including
        // generated per-account gates. No other store role may be beneath it.
        if (parentRole == Role.AccountWriterContainer) return false;
        if (parentRole == Role.LifecycleDirectory && childRole == Role.DatabaseMirror)
            return parent.Reservation.StoreId == child.Reservation.StoreId;

        var expectedContainer = childRole switch
        {
            Role.LifecycleDirectory or Role.DatabaseMirror => Role.LifecycleContainer,
            Role.StagingDirectory => Role.StagingContainer,
            _ => (Role?)null
        };
        if (expectedContainer != parentRole) return false;
        // A shared container from another sibling store is allowed only when it
        // physically equals this child's declared same-purpose container. Merely
        // being somewhere beneath a similarly named container is insufficient.
        var ownContainer = roles[(child.Reservation.StoreId, parentRole)];
        return Compare(session, parent.Native, ownContainer.Native) == Relation.Equal;
    }

    private static bool IsSharedContainer(Role role) =>
        role is Role.LifecycleContainer or Role.StagingContainer or Role.RecoveryContainer;

    private static bool IsDirectory(Role role) => role is Role.Blobs or Role.AccountWriterContainer or Role.LifecycleContainer or
        Role.LifecycleDirectory or Role.StagingContainer or Role.StagingDirectory or
        Role.RecoveryContainer or Role.RequiredDirectory;

    private static Relation Compare(ILocalStorageIdentitySession session,
        ILocalStorageResolvedLocation first, ILocalStorageResolvedLocation second)
    {
        var forward = session.Compare(first, second);
        var reverse = session.Compare(second, first);
        var expectedReverse = forward switch
        {
            Relation.Equal => Relation.Equal,
            Relation.Ancestor => Relation.Descendant,
            Relation.Descendant => Relation.Ancestor,
            Relation.Disjoint => Relation.Disjoint,
            _ => Relation.Unknown
        };
        if (expectedReverse == Relation.Unknown || reverse != expectedReverse) throw Conflict();
        return forward;
    }

    private static InvalidDataException Conflict() =>
        new("Mailbox storage locations conflict or their native identities cannot be verified.");
}
