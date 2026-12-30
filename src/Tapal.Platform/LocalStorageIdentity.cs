using System.Collections.Immutable;

namespace Tapal.Platform;

/// <summary>
/// Logical location supplied to a trusted native adapter. Opaque anchor descriptors
/// must be verified against that adapter's OS authority before interpreting names.
/// This value alone is neither a native identity nor permission to open a path.
/// </summary>
public sealed record LocalStorageLocation(
    string Provider,
    string IdentityPolicy,
    string AnchorLocator,
    ImmutableArray<string> Components);

public enum LocalStorageEntryKind { RegularFile, Directory }

/// <summary>Only ordinary parent constraints may follow a stable directory alias at the leaf.</summary>
public enum LocalStorageLeafPolicy { RequireUnlinked, FollowDirectoryAlias }

/// <summary>Directed relation: Ancestor means the first location contains the second.</summary>
public enum LocalStorageLocationRelation { Unknown, Equal, Ancestor, Descendant, Disjoint }

/// <summary>
/// Opaque retained native resolution owned by exactly one live identity session.
/// Not an absolute path, serialized object ID, transferable lease or standalone proof.
/// </summary>
public interface ILocalStorageResolvedLocation { }

/// <summary>
/// Read-only native identity capability, supplied only by trusted platform composition.
/// No portable path-string fallback or default-success implementation is provided.
/// The caller separately owns the permanent authority gate while admitting claims.
/// </summary>
public interface ILocalStorageIdentitySession : IAsyncDisposable
{
    /// <summary>
    /// Verify the established OS-user/application-sandbox authority, its witness and
    /// exact policy against this catalog. Missing/uncertain binding fails; it must
    /// not establish a new authority, select a profile root or repair missing state.
    /// Identity policy must cover the entire session, including all named anchors.
    /// </summary>
    void RequireAuthority(Guid namespaceId, string identityPolicy, CancellationToken cancellationToken);

    /// <summary>
    /// Resolve the fixed trusted metadata directory, independent of caller paths,
    /// TAPAL_HOME and configurable app/profile names. Retain its native identity.
    /// All authority control files must live within this protected directory.
    /// </summary>
    ILocalStorageResolvedLocation ResolveAuthorityDirectory(CancellationToken cancellationToken);

    /// <summary>
    /// Read-only resolution of a durable location, including missing descendants.
    /// Retain existing ancestry; resolve supported stable directory aliases and
    /// actual filesystem case/normalization semantics across named anchors. Reject
    /// unsupported mounts, network/ambiguous identity, illegal native components,
    /// multiple-linked files and wrong native entry kinds. RequireUnlinked rejects
    /// linked/reparse leaves, including dangling links. FollowDirectoryAlias is
    /// valid only for Directory parent constraints and follows supported stable
    /// aliases exactly as when the same path is an ancestor of a protected leaf.
    /// A regular-file role must reject FIFO/device/socket objects before opening
    /// them as a stream. An absent protected file remains a location for ancestry
    /// comparisons; absence alone never establishes disjointness or drops a claim.
    /// A negative relation between absent first children requires verified native
    /// name semantics under their same retained parent.
    /// Zero components identify the anchor itself, permitted for parent constraints.
    /// This method must not create any filesystem entry or read payload/key bytes.
    /// </summary>
    ILocalStorageResolvedLocation Resolve(
        LocalStorageLocation location, LocalStorageEntryKind kind,
        LocalStorageLeafPolicy leafPolicy, CancellationToken cancellationToken);

    /// <summary>
    /// Compare complete native location/ancestry evidence, including missing path
    /// components under their verified filesystem name semantics. Different anchor
    /// labels, volume spellings or paths are not by themselves disjointness proof.
    /// Reject foreign/released handles; return Unknown when relation cannot be
    /// established. For live handles, directed comparisons must be reciprocal.
    /// </summary>
    LocalStorageLocationRelation Compare(ILocalStorageResolvedLocation first, ILocalStorageResolvedLocation second);

    /// <summary>
    /// Revalidate the authority and every retained resolution before admission.
    /// Changed/replaced or uncertain ancestry fails. Retain required native handles
    /// through the caller's operation; disposing this session rejects new work and
    /// drains admitted work before releasing handles. The caller still needs DB
    /// and blob operation leases and durable catalog publication. No power-loss or
    /// recovery generation guarantee follows from this identity capability.
    /// </summary>
    void Revalidate(CancellationToken cancellationToken);
}

/// <summary>
/// Optional observation of an already-established catalog under the same retained
/// native authority gate as an identity session. It cannot establish, publish,
/// roll back or repair a namespace, and the returned bytes confer no file or
/// storage-writer authority. Missing/uncertain catalog state must refuse.
/// </summary>
public interface ILocalStorageEstablishedCatalogSession : ILocalStorageIdentitySession
{
    /// <summary>
    /// Read the exact existing private catalog control file with a hard byte cap,
    /// while retaining its native identity. Repeat observations under the gate
    /// must agree; callers must still validate the decoded catalog and native
    /// reservations before considering it even an admitted snapshot.
    /// </summary>
    byte[] ReadEstablishedCatalogBytes(CancellationToken cancellationToken);
}
