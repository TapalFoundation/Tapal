using System.Collections.Immutable;

namespace Tapal.Data.Store;

/// <summary>
/// Pure candidate transitions. These do not acquire ownership or publish anything.
/// A registrar must hold the native authority gate, resolve all resource conflicts,
/// verify mirrors and durably publish before treating a candidate as committed.
/// </summary>
internal static class MailStorageCatalogTransitions
{
    internal sealed record Candidate(
        MailStorageCatalog.Catalog Before,
        MailStorageCatalog.Catalog After,
        MailStorageCatalog.Entry Entry,
        bool PublicationRequired);

    // requestedAnchors contains exactly the anchors referenced by the requested
    // DB/blob pair. It cannot edit, rebind or discard previously registered anchors.
    // Native resolution must first map alias-equivalent requests to existing logical
    // locations. Exact component equality below cannot discover physical aliases.
    internal static Candidate PreparePending(
        MailStorageCatalog.Catalog current,
        Guid expectedNamespaceId,
        long expectedRevision,
        MailStorageCatalog.Location database,
        MailStorageCatalog.Location blobs,
        MailStorageCatalog.Configuration configuration,
        ImmutableArray<MailStorageCatalog.Anchor> requestedAnchors)
    {
        RequireExpected(current, expectedNamespaceId, expectedRevision);
        var requested = new MailStorageCatalog.Entry(Guid.NewGuid(), "Pending",
            MailStorageCatalog.LayoutVersion, database, blobs, configuration);
        // Validate the request independently before comparing it with existing data.
        // This temporary record is never an authority bootstrap or publication.
        _ = MailStorageCatalog.Write(new MailStorageCatalog.Catalog(
            MailStorageCatalog.FormatVersion, current.NamespaceId, current.IdentityPolicy,
            1, requestedAnchors, [requested]));

        var mergedAnchors = current.Anchors.ToBuilder();
        foreach (var anchor in requestedAnchors)
        {
            var existing = current.Anchors.FirstOrDefault(item => item.Id == anchor.Id);
            if (existing is not null)
            {
                if (existing != anchor) throw Conflict();
            }
            else
            {
                // The same exact native descriptor cannot acquire a second ID.
                // Nonidentical aliases must still be reconciled by native admission.
                if (current.Anchors.Any(item => item.Provider == anchor.Provider &&
                    item.IdentityPolicy == anchor.IdentityPolicy && item.Locator == anchor.Locator))
                    throw Conflict();
                mergedAnchors.Add(anchor);
            }
        }

        var prior = current.Entries.FirstOrDefault(entry => SameLocation(entry.Database, database));
        if (prior is not null)
        {
            if (!SameBinding(prior, requested)) throw Conflict();
            // Both phases resume the original StoreId. The registrar still checks
            // all native identities and the appropriate Pending/Registered mirrors.
            return new Candidate(current, current, prior, false);
        }

        if (current.Entries.Length == MailStorageCatalog.MaximumEntries ||
            mergedAnchors.Count > MailStorageCatalog.MaximumAnchors) throw Conflict();
        var next = current with
        {
            Revision = NextRevision(current.Revision),
            Anchors = mergedAnchors.ToImmutable(),
            Entries = current.Entries.Add(requested)
        };
        _ = MailStorageCatalog.Write(next); // Includes whole-record size and cross-role exact reuse.
        return new Candidate(current, next, requested, true);
    }

    // Call only after Pending is durable and both ownership mirrors have been
    // verified/published durably. This method itself supplies no such evidence.
    internal static Candidate PrepareRegistered(
        MailStorageCatalog.Catalog current,
        Guid expectedNamespaceId,
        long expectedRevision,
        MailStorageCatalog.Entry expectedPending)
    {
        RequireExpected(current, expectedNamespaceId, expectedRevision);
        if (expectedPending is null || expectedPending.Phase != "Pending") throw Conflict();
        var index = -1;
        for (var i = 0; i < current.Entries.Length; i++)
            if (current.Entries[i].StoreId == expectedPending.StoreId) { index = i; break; }
        if (index < 0) throw Conflict();
        var prior = current.Entries[index];
        if (!SameBinding(prior, expectedPending)) throw Conflict();
        // Publication may have completed before its acknowledgement was observed.
        // Native reconciliation still checks the registered mirrors before use.
        if (prior.Phase == "Registered") return new Candidate(current, current, prior, false);

        var registered = prior with { Phase = "Registered" };
        var next = current with
        {
            Revision = NextRevision(current.Revision),
            Entries = current.Entries.SetItem(index, registered)
        };
        _ = MailStorageCatalog.Write(next);
        return new Candidate(current, next, registered, true);
    }

    private static void RequireExpected(MailStorageCatalog.Catalog current, Guid expectedNamespaceId, long expectedRevision)
    {
        _ = MailStorageCatalog.Write(current);
        if (current.NamespaceId != expectedNamespaceId || current.Revision != expectedRevision) throw Conflict();
    }

    private static bool SameBinding(MailStorageCatalog.Entry first, MailStorageCatalog.Entry second) =>
        first.Layout == second.Layout && first.Configuration == second.Configuration &&
        SameLocation(first.Database, second.Database) && SameLocation(first.Blobs, second.Blobs);

    private static bool SameLocation(MailStorageCatalog.Location first, MailStorageCatalog.Location second) =>
        first is not null && second is not null && first.AnchorId == second.AnchorId &&
        !first.Components.IsDefault && !second.Components.IsDefault &&
        first.Components.SequenceEqual(second.Components, StringComparer.Ordinal);

    private static long NextRevision(long revision) => revision < long.MaxValue ? revision + 1 : throw Conflict();

    private static InvalidDataException Conflict() =>
        new("The mailbox ownership catalog changed or conflicts with the requested registration.");
}
