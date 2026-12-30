using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Read-only, no-reparse Windows ancestry resolution from an already verified,
/// retained anchor. Partial native primitive, not an authority/identity session.
/// Directory aliases and missing-name equivalence are not supplied here.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsStorageRetainedPath : IDisposable
{
    private readonly object lifetime = new();
    private readonly List<Node> nodes = [];
    private readonly ImmutableArray<string> components;
    private readonly LocalStorageEntryKind leafKind;
    private int missingIndex = -1;
    private bool disposed;

    private sealed record Node(SafeFileHandle Handle, LocalStorageEntryKind Kind,
        WindowsStorageHandleMetadata Metadata, bool? CaseSensitive);

    // Observations are not transferable authority. They are meaningful only while
    // the owning resolution/session remains retained and appropriately revalidated.
    internal sealed record ExistingNode(WindowsStorageHandleMetadata Metadata, bool? CaseSensitive);
    internal sealed record Observation(ImmutableArray<ExistingNode> ExistingAncestry,
        ImmutableArray<string> RequestedComponents, ImmutableArray<string> MissingTail,
        LocalStorageEntryKind LeafKind);

    private WindowsStorageRetainedPath(ImmutableArray<string> components, LocalStorageEntryKind leafKind)
    {
        this.components = components;
        this.leafKind = leafKind;
    }

    // Anchor must already have verified authority/namespace and a no-delete-sharing
    // lifetime. DuplicateHandle preserves its access/share context; it does not
    // establish that context. Caller keeps the original alive during duplication.
    // No alias-following fallback is attempted. Matching this native lookup policy
    // to actual SQLite/FileStream/payload opens is a separate activation requirement.
    internal static WindowsStorageRetainedPath Resolve(
        SafeFileHandle anchor, ImmutableArray<string> components,
        LocalStorageEntryKind leafKind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (!OperatingSystem.IsWindows() || anchor.IsClosed || anchor.IsInvalid ||
            components.IsDefault || components.Length > 256 ||
            leafKind is not (LocalStorageEntryKind.RegularFile or LocalStorageEntryKind.Directory) ||
            (components.IsEmpty && leafKind != LocalStorageEntryKind.Directory)) throw Unavailable();
        ValidateComponents(components);
        cancellationToken.ThrowIfCancellationRequested();
        var result = new WindowsStorageRetainedPath(components, leafKind);
        try
        {
            var process = GetCurrentProcess();
            if (!DuplicateHandle(process, anchor, process, out var copy, 0, false, 2))
            {
                copy?.Dispose();
                throw Unavailable();
            }
            result.AddOwned(copy, LocalStorageEntryKind.Directory);
            for (var index = 0; index < components.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var kind = index == components.Length - 1 ? leafKind : LocalStorageEntryKind.Directory;
                var opened = OpenChild(result.nodes[^1], components[index], kind);
                if (opened.Outcome == WindowsStorageRelativeOpen.Outcome.NameNotFound)
                {
                    result.missingIndex = index;
                    break;
                }
                if (opened.Outcome != WindowsStorageRelativeOpen.Outcome.Opened || opened.Handle is null)
                {
                    opened.Handle?.Dispose();
                    throw Unavailable();
                }
                result.AddOwned(opened.Handle, kind);
            }
            result.Revalidate(cancellationToken);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal Observation Observe(CancellationToken cancellationToken)
    {
        lock (lifetime)
        {
            RevalidateCore(cancellationToken);
            return new Observation(nodes.Select(node => new ExistingNode(node.Metadata, node.CaseSensitive)).ToImmutableArray(),
                components, missingIndex < 0 ? [] : components.Skip(missingIndex).ToImmutableArray(), leafKind);
        }
    }

    internal void Revalidate(CancellationToken cancellationToken)
    {
        lock (lifetime) RevalidateCore(cancellationToken);
    }

    private void RevalidateCore(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        for (var index = 0; index < nodes.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = nodes[index];
            RequireSame(node, node.Handle);
            if (index == 0) continue;
            // Recheck the name-to-object edge, not only the still-open old object.
            var reopened = OpenChild(nodes[index - 1], components[index - 1], node.Kind);
            using var probe = reopened.Handle;
            if (reopened.Outcome != WindowsStorageRelativeOpen.Outcome.Opened || probe is null) throw Unavailable();
            RequireSame(node, probe);
        }
        if (missingIndex >= 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = missingIndex == components.Length - 1 ? leafKind : LocalStorageEntryKind.Directory;
            var probe = OpenChild(nodes[^1], components[missingIndex], kind);
            using var handle = probe.Handle;
            // A newly present child invalidates this observation, even if it looks
            // compatible. Re-resolve under the authority protocol before admission.
            if (probe.Outcome != WindowsStorageRelativeOpen.Outcome.NameNotFound) throw Unavailable();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void RequireSame(Node expected, SafeFileHandle handle)
    {
        var current = WindowsStorageHandleMetadata.ReadLocalNtfsObject(handle, expected.Kind, requireWritableFile: false);
        if (current.Identity != expected.Metadata.Identity || current.FinalPath != expected.Metadata.FinalPath ||
            current.FileSystem != expected.Metadata.FileSystem || current.FileSystemFlags != expected.Metadata.FileSystemFlags ||
            current.MaximumComponentLength != expected.Metadata.MaximumComponentLength) throw Unavailable();
        if (expected.CaseSensitive is { } sensitivity &&
            WindowsStorageHandleMetadata.ReadDirectoryCaseSensitivity(handle) != sensitivity) throw Unavailable();
    }

    private void AddOwned(SafeFileHandle handle, LocalStorageEntryKind kind)
    {
        try
        {
            var metadata = WindowsStorageHandleMetadata.ReadLocalNtfsObject(handle, kind, requireWritableFile: false);
            bool? sensitivity = kind == LocalStorageEntryKind.Directory
                ? WindowsStorageHandleMetadata.ReadDirectoryCaseSensitivity(handle) : null;
            if (nodes.Count != 0 && metadata.Identity.VolumeSerial != nodes[0].Metadata.Identity.VolumeSerial)
                throw Unavailable();
            nodes.Add(new Node(handle, kind, metadata, sensitivity));
        }
        catch { handle.Dispose(); throw; }
    }

    private static WindowsStorageRelativeOpen.Result OpenChild(Node parent, string component, LocalStorageEntryKind kind)
    {
        if (parent.CaseSensitive is not { } sensitivity) throw Unavailable();
        return WindowsStorageRelativeOpen.Open(parent.Handle, component,
            directory: kind == LocalStorageEntryKind.Directory, exclusive: false, writable: false,
            creationDescriptor: null, caseSensitive: sensitivity, metadataOnly: true);
    }

    private static void ValidateComponents(ImmutableArray<string> components)
    {
        var bytes = 0;
        foreach (var component in components)
        {
            if (string.IsNullOrEmpty(component) || component.Length > 32766 || component is "." or ".." ||
                component.EndsWith('.') || component.EndsWith(' ') ||
                component.IndexOfAny(['\\', '/', ':', '\0', '*', '?', '"', '<', '>', '|']) >= 0 ||
                component.Any(character => character < 32)) throw Unavailable();
            var stem = component.Split('.')[0];
            if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(stem[3])))
                throw Unavailable();
            try { bytes = checked(bytes + new UTF8Encoding(false, true).GetByteCount(component) + 1); }
            catch (Exception exception) when (exception is EncoderFallbackException or OverflowException) { throw Unavailable(); }
            if (bytes > 4096) throw Unavailable();
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            disposed = true;
            for (var index = nodes.Count - 1; index >= 0; index--) nodes[index].Handle.Dispose();
            nodes.Clear();
        }
    }

    private static IOException Unavailable() => new("The retained Windows storage location cannot be verified.");

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeFileHandle source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
