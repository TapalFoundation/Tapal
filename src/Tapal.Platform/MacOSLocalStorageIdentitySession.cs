using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Default-off macOS desktop APFS identity session. No registrar,
/// provisioning, writable handle, blob generation or production selection is
/// supplied. Missing tails retain only their existing parent and an absence
/// observation; unproved native relations remain Unknown.
/// </summary>
internal sealed class MacOSLocalStorageIdentitySession : ILocalStorageEstablishedCatalogSession
{
    internal const string Provider = "macos-passwd-home-apfs";
    internal const string Policy = "macos-passwd-home-apfs-existing-v1";
    internal const string Anchor = "passwd-home-v1";
    private const string AuthorityLeaf = ".tapal-mail-storage-authority-v1";
    private const int MaximumCatalogBytes = 512 * 1024;
    private const int MaximumNodes = 512;
    private const int MaximumLocations = 64;
    private const int ChildMissing = 1;
    private const int ChildRegular = 2;
    private const int ChildDirectory = 3;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly object lifetime = new();
    private readonly List<Node> nodes = [];
    private readonly List<Resolution> locations = [];
    private ulong uid;
    private string homePath = "";
    private Node home = null!;
    private Node authority = null!;
    private Node witness = null!;
    private Node? catalogFile;
    private Resolution authorityResolution = null!;
    private Guid namespaceId;
    private bool disposed;
    private bool poisoned;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIdentity
    {
        public ulong Device, Inode, Owner, Mode, Kind, Length, Volume0, Volume1;
    }

    private sealed record Node(SafeFileHandle Handle, Node? Parent, string Component,
        bool Private, bool CheckDirectoryParent, NativeIdentity Identity, string Mount);
    private sealed class Resolution(MacOSLocalStorageIdentitySession owner, Node? leaf,
        Node? missingParent = null, ImmutableArray<string> missingTail = default,
        LocalStorageEntryKind expectedKind = LocalStorageEntryKind.Directory) : ILocalStorageResolvedLocation
    {
        internal MacOSLocalStorageIdentitySession Owner { get; } = owner;
        internal Node? Leaf { get; } = leaf;
        internal Node? MissingParent { get; } = missingParent;
        internal ImmutableArray<string> MissingTail { get; } = missingTail;
        internal LocalStorageEntryKind ExpectedKind { get; } = expectedKind;
    }

    private MacOSLocalStorageIdentitySession() { }

    /// <summary>
    /// Requires pre-established 0700 authority directory, 0600 authority.lock and
    /// namespace.v1 files, with no extended ACL entries. The exact witness format
    /// is ASCII TPLMSA01 followed by a nonzero lowercase N-format GUID (40 bytes).
    /// Missing state is never provisioned, recreated or treated as a new install.
    /// This session itself retains the existing exclusive authority gate; a future
    /// registrar must use this same gate, not acquire a second lock recursively.
    /// </summary>
    internal static MacOSLocalStorageIdentitySession OpenExisting(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("This storage identity policy requires macOS desktop.");
        cancellationToken.ThrowIfCancellationRequested();
        var session = new MacOSLocalStorageIdentitySession();
        try
        {
            session.Initialize(cancellationToken);
            return session;
        }
        catch
        {
            try { session.DisposeAsync().GetAwaiter().GetResult(); } catch { }
            throw;
        }
    }

    private void Initialize(CancellationToken ct)
    {
        (uid, homePath) = ReadUser();
        var components = ParseAbsoluteHome(homePath);
        var current = OpenRoot();
        foreach (var component in components)
        {
            ct.ThrowIfCancellationRequested();
            current = OpenChild(current, component, directory: true, privateNode: false, sameHomeMount: false);
        }
        home = current;
        if (home.Identity.Owner != uid) throw Unavailable();
        authority = OpenChild(home, AuthorityLeaf, directory: true, privateNode: true, sameHomeMount: true);
        var gate = OpenChild(authority, "authority.lock", directory: false, privateNode: true, sameHomeMount: true);
        RequireSuccess(WithDescriptor(gate.Handle, fd => LockNative(fd, uid))); // Existing fd only; no lock file creation.
        witness = OpenChild(authority, "namespace.v1", directory: false, privateNode: true, sameHomeMount: true);
        namespaceId = ReadWitness();
        authorityResolution = new Resolution(this, authority);
        locations.Add(authorityResolution);
        RevalidateCore(ct);
    }

    public void RequireAuthority(Guid expectedNamespaceId, string identityPolicy, CancellationToken ct)
    {
        lock (lifetime)
        {
            RequireLive(ct);
            try
            {
                RevalidateCore(ct);
                if (expectedNamespaceId == Guid.Empty || namespaceId != expectedNamespaceId || identityPolicy != Policy)
                    throw Unavailable();
            }
            catch { poisoned = true; throw; }
        }
    }

    public ILocalStorageResolvedLocation ResolveAuthorityDirectory(CancellationToken ct)
    {
        lock (lifetime)
        {
            RequireLive(ct);
            try { RevalidateCore(ct); return authorityResolution; }
            catch { poisoned = true; throw; }
        }
    }

    public ILocalStorageResolvedLocation Resolve(LocalStorageLocation location, LocalStorageEntryKind kind,
        LocalStorageLeafPolicy leafPolicy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(location);
        lock (lifetime)
        {
            RequireLive(ct);
            try
            {
                if (location.Provider != Provider || location.IdentityPolicy != Policy || location.AnchorLocator != Anchor ||
                    !Enum.IsDefined(kind) || !Enum.IsDefined(leafPolicy) ||
                    (leafPolicy == LocalStorageLeafPolicy.FollowDirectoryAlias && kind != LocalStorageEntryKind.Directory) ||
                    locations.Count >= MaximumLocations) throw Unavailable();
                ValidateComponents(location.Components);
                if (location.Components.IsEmpty && kind != LocalStorageEntryKind.Directory) throw Unavailable();
                RevalidateCore(ct);
                var current = home;
                for (var index = 0; index < location.Components.Length; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var directory = index < location.Components.Length - 1 || kind == LocalStorageEntryKind.Directory;
                    var state = ProbeChild(current, location.Components[index]);
                    if (state == ChildMissing)
                    {
                        // The suffix is a logical claim under this retained parent.
                        // Only its first name can be probed until it is created;
                        // absent suffixes cannot prove a negative native relation.
                        var tail = ImmutableArray.CreateBuilder<string>(location.Components.Length - index);
                        for (var suffixIndex = index; suffixIndex < location.Components.Length; suffixIndex++)
                            tail.Add(location.Components[suffixIndex]);
                        var absent = new Resolution(this, null, current,
                            tail.MoveToImmutable(), kind);
                        locations.Add(absent);
                        RevalidateCore(ct);
                        return absent;
                    }
                    if (state != (directory ? ChildDirectory : ChildRegular)) throw Unavailable();
                    current = OpenChild(current, location.Components[index], directory,
                        privateNode: false, sameHomeMount: true);
                }
                // FollowDirectoryAlias permits only the supported ordinary case in
                // this policy. No symlink is followed, even for parent constraints.
                var result = new Resolution(this, current);
                locations.Add(result);
                RevalidateCore(ct);
                return result;
            }
            catch { poisoned = true; throw; }
        }
    }

    public LocalStorageLocationRelation Compare(ILocalStorageResolvedLocation first, ILocalStorageResolvedLocation second)
    {
        lock (lifetime)
        {
            RequireLive(CancellationToken.None);
            try
            {
                if (first is not Resolution left || second is not Resolution right ||
                    !ReferenceEquals(left.Owner, this) || !ReferenceEquals(right.Owner, this) ||
                    !locations.Contains(left) || !locations.Contains(right)) throw Unavailable();
                RevalidateCore(CancellationToken.None);
                var relation = Relation(left, right);
                RevalidateCore(CancellationToken.None);
                return relation;
            }
            catch { poisoned = true; throw; }
        }
    }

    private static LocalStorageLocationRelation Relation(Resolution left, Resolution right)
    {
        if (left.Leaf is { } leftLeaf && right.Leaf is { } rightLeaf)
            return Relation(leftLeaf, rightLeaf);

        // An absent suffix remains beneath its retained existing parent. This
        // proves positive containment by a retained directory in that parent's
        // checked ancestry, without interpreting the absent component names.
        if (left.Leaf is { } leftDirectory && leftDirectory.Identity.Kind == 2 &&
            right.MissingParent is { } rightParent &&
            Contains(rightParent, leftDirectory))
            return LocalStorageLocationRelation.Ancestor;
        if (right.Leaf is { } rightDirectory && rightDirectory.Identity.Kind == 2 &&
            left.MissingParent is { } leftParent &&
            Contains(leftParent, rightDirectory))
            return LocalStorageLocationRelation.Descendant;
        // An existing checked branch beneath the absent location's retained
        // parent cannot occupy that absent first child. Re-probe the missing
        // edge here as well as in the surrounding whole-session revalidations;
        // no comparison of different absent spellings or future names is made.
        if (left.Leaf is { } leftExisting && right.MissingParent is { } rightMissing &&
            MissingIsDisjointFromExisting(right, rightMissing, leftExisting))
            return LocalStorageLocationRelation.Disjoint;
        if (right.Leaf is { } rightExisting && left.MissingParent is { } leftMissing &&
            MissingIsDisjointFromExisting(left, leftMissing, rightExisting))
            return LocalStorageLocationRelation.Disjoint;
        if (left.MissingParent is { } leftMissingParent &&
            right.MissingParent is { } rightMissingParent &&
            SameObject(leftMissingParent.Identity, rightMissingParent.Identity))
        {
            if (!left.MissingTail.IsDefaultOrEmpty && !right.MissingTail.IsDefaultOrEmpty &&
                !string.Equals(left.MissingTail[0], right.MissingTail[0], StringComparison.Ordinal))
                return AbsentSiblingsDisjoint(leftMissingParent,
                    left.MissingTail[0], right.MissingTail[0])
                    ? LocalStorageLocationRelation.Disjoint : LocalStorageLocationRelation.Unknown;
            return RelationExactMissingTails(left, right);
        }
        return LocalStorageLocationRelation.Unknown;
    }

    private static bool AbsentSiblingsDisjoint(Node parent, string first, string second)
    {
        var result = WithDescriptor(parent.Handle, fd =>
        {
            var error = AbsentSiblingsNative(fd, first, second, out var disjoint);
            return (Error: error, Disjoint: disjoint);
        });
        RequireSuccess(result.Error);
        if (result.Disjoint is not (0 or 1)) throw Unavailable();
        return result.Disjoint == 1;
    }

    private static bool MissingIsDisjointFromExisting(
        Resolution missing, Node parent, Node existing)
    {
        if (missing.MissingTail.IsDefaultOrEmpty || parent.Identity.Kind != 2)
            return false;
        var branch = existing;
        while (branch.Parent is { } branchParent)
        {
            if (branch.Identity.Kind == 2 && !branch.CheckDirectoryParent)
                return false;
            if (SameObject(branchParent.Identity, parent.Identity))
                return ProbeChild(parent, missing.MissingTail[0]) == ChildMissing;
            branch = branchParent;
        }
        return false;
    }

    private static LocalStorageLocationRelation RelationExactMissingTails(
        Resolution left, Resolution right)
    {
        var leftTail = left.MissingTail;
        var rightTail = right.MissingTail;
        if (leftTail.IsDefaultOrEmpty || rightTail.IsDefaultOrEmpty)
            return LocalStorageLocationRelation.Unknown;
        for (var index = 0; index < Math.Min(leftTail.Length, rightTail.Length); index++)
            if (!string.Equals(leftTail[index], rightTail[index], StringComparison.Ordinal))
                return LocalStorageLocationRelation.Unknown;
        // Identical validated inputs under the same native parent replay the
        // same lookups. Other spelling differences remain Unknown unless the
        // separate native absent-sibling proof admitted them. A strict prefix
        // can contain a descendant only when its requested terminal is a directory.
        if (leftTail.Length == rightTail.Length) return LocalStorageLocationRelation.Equal;
        if (leftTail.Length < rightTail.Length)
            return left.ExpectedKind == LocalStorageEntryKind.Directory
                ? LocalStorageLocationRelation.Ancestor : LocalStorageLocationRelation.Unknown;
        return right.ExpectedKind == LocalStorageEntryKind.Directory
            ? LocalStorageLocationRelation.Descendant : LocalStorageLocationRelation.Unknown;
    }

    private static LocalStorageLocationRelation Relation(Node left, Node right)
    {
        if (SameObject(left.Identity, right.Identity)) return LocalStorageLocationRelation.Equal;
        if (left.Identity.Kind == 2 && Contains(right.Parent, left)) return LocalStorageLocationRelation.Ancestor;
        if (right.Identity.Kind == 2 && Contains(left.Parent, right)) return LocalStorageLocationRelation.Descendant;
        // Distinct retained single-link ordinary files cannot contain each other.
        if (left.Identity.Kind == 1 && right.Identity.Kind == 1)
            return LocalStorageLocationRelation.Disjoint;
        // Distinct existing direct children of the same retained native parent
        // are disjoint under this APFS-only policy. Every directory child must
        // have passed the descriptor-relative parent-edge check at open and
        // again during the surrounding revalidations. A regular-file leaf is
        // single-link. No name spelling or missing-tail inference is involved.
        if (left.Parent is not null && right.Parent is not null &&
            SameObject(left.Parent.Identity, right.Parent.Identity) &&
            (left.Identity.Kind != 2 || left.CheckDirectoryParent) &&
            (right.Identity.Kind != 2 || right.CheckDirectoryParent))
            return LocalStorageLocationRelation.Disjoint;
        // Walk retained *existing* ancestry to a common native parent. If the
        // first children below it are distinct and every directory edge down
        // both branches has passed its descriptor-relative `..` check, neither
        // branch can contain the other. This extends the direct-sibling proof
        // without treating matching mount strings or different path spellings
        // as evidence. Missing tails never enter this method.
        if (CheckedBranchesDiverge(left, right))
            return LocalStorageLocationRelation.Disjoint;
        // A matching mount observation by itself does not establish a negative
        // relation through an unchecked alias, firmlink or missing component.
        return LocalStorageLocationRelation.Unknown;
    }

    private static bool CheckedBranchesDiverge(Node left, Node right)
    {
        // Each step toward the common parent includes the child below that
        // parent. Once an unchecked directory edge is reached, every higher
        // candidate would include it too and cannot prove disjointness.
        Node? leftChild = left;
        while (leftChild is not null && leftChild.Parent is { } leftParent)
        {
            if (leftChild.Identity.Kind == 2 && !leftChild.CheckDirectoryParent) break;
            Node? rightChild = right;
            while (rightChild is not null && rightChild.Parent is { } rightParent)
            {
                if (rightChild.Identity.Kind == 2 && !rightChild.CheckDirectoryParent) break;
                if (SameObject(leftParent.Identity, rightParent.Identity) &&
                    !SameObject(leftChild.Identity, rightChild.Identity)) return true;
                rightChild = rightParent;
            }
            leftChild = leftParent;
        }
        return false;
    }

    private static bool Contains(Node? chain, Node sought)
    {
        for (var node = chain; node is not null; node = node.Parent)
            if (SameObject(node.Identity, sought.Identity)) return true;
        return false;
    }

    public void Revalidate(CancellationToken ct)
    {
        lock (lifetime)
        {
            RequireLive(ct);
            try { RevalidateCore(ct); }
            catch { poisoned = true; throw; }
        }
    }

    private void RevalidateCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var user = ReadUser();
        if (user.Uid != uid || user.Home != homePath) throw Unavailable();
        VerifyNodes(ct);
        VerifyMissing(ct);
        if (ReadWitness() != namespaceId) throw Unavailable();
        VerifyNodes(ct);
        VerifyMissing(ct);
        ct.ThrowIfCancellationRequested();
    }

    private void VerifyMissing(CancellationToken ct)
    {
        foreach (var location in locations)
        {
            ct.ThrowIfCancellationRequested();
            if (location.MissingParent is not { } parent) continue;
            if (location.Leaf is not null || location.MissingTail.IsDefaultOrEmpty ||
                !Enum.IsDefined(location.ExpectedKind) ||
                ProbeChild(parent, location.MissingTail[0]) != ChildMissing) throw Unavailable();
        }
    }

    private void VerifyNodes(CancellationToken ct)
    {
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            var observed = Observe(node.Handle, node.Private);
            if (!SameObservation(node, observed.Identity, observed.Mount)) throw Unavailable();
            // Reopen every exact name edge while all original ancestors remain
            // alive. A retained inode alone cannot prove its current name binding.
            using var edge = node.Parent is null ? OpenRootHandle() : OpenChildHandle(node.Parent, node.Component, node.Identity.Kind == 2);
            var actual = Observe(edge, node.Private);
            if (!SameObservation(node, actual.Identity, actual.Mount)) throw Unavailable();
            if (node.CheckDirectoryParent)
            {
                if (node.Parent is not { } parent || node.Identity.Kind != 2) throw Unavailable();
                RequireDirectoryParent(parent.Handle, node.Handle);
                RequireDirectoryParent(parent.Handle, edge);
            }
        }
    }

    private Node OpenRoot()
    {
        var handle = OpenRootHandle();
        try
        {
            var observed = Observe(handle, privateNode: false);
            if (observed.Identity.Kind != 2) throw Unavailable();
            var node = new Node(handle, null, "", false, false, observed.Identity, observed.Mount);
            nodes.Add(node);
            return node;
        }
        catch { handle.Dispose(); throw; }
    }

    private Node OpenChild(Node parent, string component, bool directory, bool privateNode, bool sameHomeMount)
    {
        if (nodes.Count >= MaximumNodes) throw Unavailable();
        var handle = OpenChildHandle(parent, component, directory);
        try
        {
            var observed = Observe(handle, privateNode);
            if (observed.Identity.Kind != (directory ? 2UL : 1UL)) throw Unavailable();
            if (sameHomeMount && (observed.Identity.Device != home.Identity.Device ||
                observed.Identity.Volume0 != home.Identity.Volume0 || observed.Identity.Volume1 != home.Identity.Volume1 ||
                observed.Mount != home.Mount)) throw Unavailable();
            if (directory)
                for (Node? ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
                    if (SameObject(ancestor.Identity, observed.Identity)) throw Unavailable();
            // Only descendants below the already retained home anchor use this
            // additional one-way native edge check. The OS home path itself may
            // cross a system firmlink; this does not pretend to authorize that
            // traversal or a negative relation between divergent branches.
            var checkDirectoryParent = sameHomeMount && directory;
            if (checkDirectoryParent) RequireDirectoryParent(parent.Handle, handle);
            var node = new Node(handle, parent, component, privateNode,
                checkDirectoryParent, observed.Identity, observed.Mount);
            nodes.Add(node);
            return node;
        }
        catch { handle.Dispose(); throw; }
    }

    private (NativeIdentity Identity, string Mount) Observe(SafeFileHandle handle, bool privateNode)
    {
        var mount = new byte[1024];
        var result = WithDescriptor(handle, fd =>
        {
            var error = ObserveNative(fd, uid, privateNode ? 1 : 0, out var identity, mount, mount.Length);
            return (Error: error, Identity: identity);
        });
        RequireSuccess(result.Error);
        return (result.Identity, DecodeTerminated(mount));
    }

    private Guid ReadWitness()
    {
        // Namespace metadata only; never read database/blob/key payloads. Extra,
        // truncated, malformed or changed bytes refuse authority; no repair.
        if (Observe(witness.Handle, privateNode: true).Identity.Length != 40) throw Unavailable();
        Span<byte> bytes = stackalloc byte[41];
        var read = 0;
        while (read < bytes.Length)
        {
            var count = RandomAccess.Read(witness.Handle, bytes[read..], read);
            if (count == 0) break;
            read += count;
        }
        if (read != 40 || !bytes[..8].SequenceEqual("TPLMSA01"u8)) throw Unavailable();
        foreach (var valueByte in bytes.Slice(8, 32))
            if (valueByte is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) throw Unavailable();
        var text = Encoding.ASCII.GetString(bytes.Slice(8, 32));
        if (!Guid.TryParseExact(text, "N", out var value) || value == Guid.Empty) throw Unavailable();
        return value;
    }

    public byte[] ReadEstablishedCatalogBytes(CancellationToken ct)
    {
        lock (lifetime)
        {
            RequireLive(ct);
            byte[]? first = null;
            byte[]? second = null;
            try
            {
                RevalidateCore(ct);
                // The authority's existing gate is already held by this exact
                // session. Never synthesize an empty catalog or follow a link.
                var file = catalogFile ??= OpenChild(authority, "catalog.v1", directory: false,
                    privateNode: true, sameHomeMount: true);
                RevalidateCore(ct);
                first = ReadCatalogOnce(file, ct);
                RevalidateCore(ct);
                second = ReadCatalogOnce(file, ct);
                if (!first.AsSpan().SequenceEqual(second)) throw Unavailable();
                RevalidateCore(ct);
                var accepted = first;
                first = null;
                return accepted;
            }
            catch { poisoned = true; throw; }
            finally
            {
                if (first is not null) CryptographicOperations.ZeroMemory(first);
                if (second is not null) CryptographicOperations.ZeroMemory(second);
            }
        }
    }

    private byte[] ReadCatalogOnce(Node file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var length = Observe(file.Handle, privateNode: true).Identity.Length;
        if (length is 0 or > MaximumCatalogBytes) throw Unavailable();
        var bytes = new byte[checked((int)length)];
        Span<byte> probe = stackalloc byte[1];
        try
        {
            var read = 0;
            while (read < bytes.Length)
            {
                ct.ThrowIfCancellationRequested();
                var count = RandomAccess.Read(file.Handle, bytes.AsSpan(read), read);
                if (count == 0) throw Unavailable();
                read += count;
            }
            ct.ThrowIfCancellationRequested();
            if (RandomAccess.Read(file.Handle, probe, bytes.Length) != 0) throw Unavailable();
            ct.ThrowIfCancellationRequested();
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
        finally { probe.Clear(); }
    }

    private static (ulong Uid, string Home) ReadUser()
    {
        var bytes = new byte[1024];
        RequireSuccess(UserNative(out var value, bytes, bytes.Length));
        if (value == 0) throw Unavailable();
        return (value, DecodeTerminated(bytes));
    }

    private static ImmutableArray<string> ParseAbsoluteHome(string path)
    {
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.EndsWith('/')) throw Unavailable();
        var result = path[1..].Split('/').ToImmutableArray();
        ValidateComponents(result);
        if (result.IsEmpty) throw Unavailable();
        return result;
    }

    private static void ValidateComponents(ImmutableArray<string> components)
    {
        if (components.IsDefault || components.Length > 64) throw Unavailable();
        var total = 0;
        foreach (var component in components)
        {
            if (string.IsNullOrEmpty(component) || component is "." or ".." || component.Contains('/') || component.Contains('\0')) throw Unavailable();
            int length;
            try { length = Utf8.GetByteCount(component); } catch (EncoderFallbackException) { throw Unavailable(); }
            if (length > 255 || (total += length + 1) > 4096) throw Unavailable();
        }
    }

    private static string DecodeTerminated(byte[] bytes)
    {
        var end = Array.IndexOf(bytes, (byte)0);
        if (end <= 0) throw Unavailable();
        try { return Utf8.GetString(bytes, 0, end); } catch (DecoderFallbackException) { throw Unavailable(); }
    }

    private static bool SameObject(NativeIdentity left, NativeIdentity right) =>
        left.Device == right.Device && left.Inode == right.Inode &&
        left.Volume0 == right.Volume0 && left.Volume1 == right.Volume1 && left.Kind == right.Kind;

    private static bool SameObservation(Node original, NativeIdentity current, string mount) =>
        SameObject(original.Identity, current) && original.Identity.Owner == current.Owner &&
        original.Identity.Mode == current.Mode && original.Mount == mount;

    private static SafeFileHandle OpenRootHandle()
    {
        var fd = OpenRootNative(out var error, out _);
        return Own(fd, error);
    }

    private static SafeFileHandle OpenChildHandle(Node parent, string component, bool directory)
    {
        var result = WithDescriptor(parent.Handle, fd =>
        {
            var child = OpenAtNative(fd, component, directory ? 1 : 0, 0, out var error, out _);
            return (Descriptor: child, Error: error);
        });
        return Own(result.Descriptor, result.Error);
    }

    private static int ProbeChild(Node parent, string component)
    {
        var result = WithDescriptor(parent.Handle, fd =>
        {
            var error = ProbeChildNative(fd, component, out var state);
            return (Error: error, State: state);
        });
        RequireSuccess(result.Error);
        if (result.State is < ChildMissing or > 5) throw Unavailable();
        return result.State;
    }

    private static void RequireDirectoryParent(SafeFileHandle parent, SafeFileHandle child)
    {
        var result = WithDescriptor(parent, parentFd =>
            WithDescriptor(child, childFd => DirectoryParentNative(parentFd, childFd)));
        RequireSuccess(result);
    }

    private static SafeFileHandle Own(int fd, int error)
    {
        if (fd < 0) throw Unavailable();
        SafeFileHandle? handle = null;
        try
        {
            handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
            if (error != 0) throw Unavailable();
            return handle;
        }
        catch
        {
            // Native open has already transferred this descriptor. Allocation
            // failure before a SafeHandle exists must still attempt one close.
            // Never retry a close error against a possibly reused descriptor.
            try
            {
                if (handle is not null) handle.Dispose();
                else _ = CloseNative(fd);
            }
            catch { /* Preserve the primary admission/allocation failure. */ }
            throw;
        }
    }

    private static T WithDescriptor<T>(SafeFileHandle handle, Func<int, T> operation)
    {
        var retained = false;
        try
        {
            handle.DangerousAddRef(ref retained);
            return operation(checked((int)handle.DangerousGetHandle()));
        }
        finally { if (retained) handle.DangerousRelease(); }
    }
    private static void RequireSuccess(int error) { if (error != 0) throw Unavailable(); }
    private static IOException Unavailable() => new("The existing macOS storage authority or location cannot be verified under the supported policy.");
    private void RequireLive(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (poisoned) throw Unavailable();
        ct.ThrowIfCancellationRequested();
    }

    public ValueTask DisposeAsync()
    {
        lock (lifetime)
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            Exception? failure = null;
            // Synchronous operations hold this same mutex. No admitted native
            // work survives disposal. Reverse close releases the existing gate
            // after its witness, while retaining all namespace ancestors.
            for (var index = nodes.Count - 1; index >= 0; index--)
                try { nodes[index].Handle.Dispose(); } catch (Exception error) { failure ??= error; }
            nodes.Clear(); locations.Clear();
            if (failure is not null) throw Unavailable();
            return ValueTask.CompletedTask;
        }
    }

    [DllImport("tapal_source", EntryPoint = "tapal_storage_mac_user_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int UserNative(out ulong uid, [Out] byte[] home, int capacity);
    [DllImport("tapal_source", EntryPoint = "tapal_storage_mac_observe_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ObserveNative(int fd, ulong uid, int privateNode, out NativeIdentity identity, [Out] byte[] mount, int capacity);
    [DllImport("tapal_source", EntryPoint = "tapal_storage_mac_probe_child_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ProbeChildNative(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string component,
        out int state);
    [DllImport("tapal_source", EntryPoint = "tapal_storage_mac_absent_siblings_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AbsentSiblingsNative(int parent,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string first,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string second, out int disjoint);
    [DllImport("tapal_source", EntryPoint = "tapal_storage_mac_directory_parent_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int DirectoryParentNative(int parent, int child);
    [DllImport("tapal_source", EntryPoint = "tapal_storage_mac_lock_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int LockNative(int fd, ulong uid);
    [DllImport("tapal_source", EntryPoint = "tapal_source_open_root_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenRootNative(out int error, out int reason);
    [DllImport("tapal_source", EntryPoint = "tapal_source_open_at_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenAtNative(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string component,
        int directory, int followLinks, out int error, out int reason);
    [DllImport("tapal_source", EntryPoint = "tapal_source_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int CloseNative(int fd);
}
