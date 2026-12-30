using Relation = Tapal.Platform.LocalStorageLocationRelation;

namespace Tapal.Platform;

internal sealed partial class WindowsStorageRetainedPath
{
    // No lifetime-held method may acquire this gate. Comparison takes the gate
    // first, preventing A/B versus B/A lock inversion while Dispose/Observe each
    // take only their own lifetime lock. Waiting for a monitor is not cancellable.
    private static readonly object comparisonGate = new();

    internal Relation CompareTo(WindowsStorageRetainedPath other, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(other);
        cancellationToken.ThrowIfCancellationRequested();
        lock (comparisonGate)
        lock (lifetime)
        lock (other.lifetime)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RevalidateCore(cancellationToken);
            if (!ReferenceEquals(this, other)) other.RevalidateCore(cancellationToken);
            var relation = CompareRetainedCore(other);
            // Keep both handle sets alive through all comparisons and rechecks.
            // This still needs the cooperating authority gate; it is not an atomic
            // namespace snapshot against arbitrary external metadata changes.
            RevalidateCore(cancellationToken);
            if (!ReferenceEquals(this, other)) other.RevalidateCore(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return relation;
        }
    }

    private Relation CompareRetainedCore(WindowsStorageRetainedPath other)
    {
        // Volume GUID is an additional native scope guard, not a string-path
        // equality oracle. Different GUIDs do NOT prove disjointness here. This
        // also avoids conflating equal serial/file IDs from unverified volumes.
        var volume = RequireVolumeGuid(nodes[0].Metadata.FinalPath);
        var otherVolume = RequireVolumeGuid(other.nodes[0].Metadata.FinalPath);
        RequireCoherentChain(nodes, volume);
        RequireCoherentChain(other.nodes, otherVolume);
        if (volume != otherVolume) return Relation.Unknown;

        var last = nodes[^1];
        var otherLast = other.nodes[^1];
        var complete = missingIndex < 0;
        var otherComplete = other.missingIndex < 0;
        if (SameNode(last, otherLast))
        {
            if (complete && otherComplete) return Relation.Equal;
            if (complete) return last.Kind == LocalStorageEntryKind.Directory ? Relation.Ancestor : throw Unavailable();
            if (otherComplete) return otherLast.Kind == LocalStorageEntryKind.Directory ? Relation.Descendant : throw Unavailable();
            return CompareExactMissingTails(other);
        }

        if (complete && last.Kind == LocalStorageEntryKind.Directory && other.nodes.Any(node => SameNode(last, node)))
            return Relation.Ancestor;
        if (otherComplete && otherLast.Kind == LocalStorageEntryKind.Directory && nodes.Any(node => SameNode(node, otherLast)))
            return Relation.Descendant;

        var otherIndices = new Dictionary<WindowsStorageObjectIdentity, int>();
        for (var index = 0; index < other.nodes.Count; index++)
            otherIndices.Add(other.nodes[index].Metadata.Identity, index);
        var common = -1;
        var otherCommon = -1;
        for (var index = 0; index < nodes.Count; index++)
        {
            if (!otherIndices.TryGetValue(nodes[index].Metadata.Identity, out var matched)) continue;
            if (matched <= otherCommon || !SameNode(nodes[index], other.nodes[matched]) ||
                nodes[index].Kind != LocalStorageEntryKind.Directory) throw Unavailable();
            common = index;
            otherCommon = matched;
        }
        if (common < 0) return Relation.Unknown;
        if (common + 1 >= nodes.Count || otherCommon + 1 >= other.nodes.Count)
            return Relation.Unknown; // At least one immediate branch is still missing.

        // Two distinct existing immediate children of the same retained directory
        // establish separate branches. Merely having unequal arbitrary descendants
        // or different anchor labels would not establish this relationship.
        var branch = nodes[common + 1];
        var otherBranch = other.nodes[otherCommon + 1];
        if (SameNode(branch, otherBranch) ||
            (!complete && branch.Kind != LocalStorageEntryKind.Directory) ||
            (!otherComplete && otherBranch.Kind != LocalStorageEntryKind.Directory)) throw Unavailable();
        return Relation.Disjoint;
    }

    private Relation CompareExactMissingTails(WindowsStorageRetainedPath other)
    {
        var count = components.Length - missingIndex;
        var otherCount = other.components.Length - other.missingIndex;
        for (var index = 0; index < Math.Min(count, otherCount); index++)
            if (!string.Equals(components[missingIndex + index], other.components[other.missingIndex + index],
                    StringComparison.Ordinal)) return Relation.Unknown;
        // Exact names beneath the same verified parent establish a location or
        // prefix conflict even when that prefix was requested as a file. This is
        // not permission to use a protected file as a directory; Data rejects it.
        if (count == otherCount) return Relation.Equal;
        return count < otherCount ? Relation.Ancestor : Relation.Descendant;
    }

    private static bool SameNode(Node first, Node second)
    {
        if (first.Metadata.Identity != second.Metadata.Identity) return false;
        if (first.Kind != second.Kind || first.CaseSensitive != second.CaseSensitive) throw Unavailable();
        return true;
    }

    private static void RequireCoherentChain(List<Node> chain, Guid volume)
    {
        var seen = new HashSet<WindowsStorageObjectIdentity>();
        for (var index = 0; index < chain.Count; index++)
        {
            var node = chain[index];
            if (RequireVolumeGuid(node.Metadata.FinalPath) != volume || !seen.Add(node.Metadata.Identity) ||
                (index + 1 < chain.Count && node.Kind != LocalStorageEntryKind.Directory)) throw Unavailable();
        }
    }

    private static Guid RequireVolumeGuid(string finalPath)
    {
        const string prefix = @"\\?\Volume";
        if (finalPath.Length < prefix.Length + 39 || !finalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            finalPath[prefix.Length + 38] != '\\' ||
            !Guid.TryParseExact(finalPath.AsSpan(prefix.Length, 38), "B", out var volume) || volume == Guid.Empty)
            throw Unavailable();
        return volume;
    }
}
