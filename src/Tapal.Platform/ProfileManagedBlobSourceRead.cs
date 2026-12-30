using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Innvt.Framework.Platform.Desktop.Storage.Windows.WindowsStorageNative;

namespace Tapal.Platform;

/// <summary>Actual existing-file custody below one configured managed root.</summary>
/// <remarks>
/// Physical custody only. The configured Store/read supplies source selection;
/// names, metadata and missing observations grant no profile or catalog authority.
/// Ancestor aliases in the configured root retain their OS lookup meaning. All
/// descendants are opened relative to that retained root without following links.
/// This is no immutable snapshot, native-call deadline or external-writer lock.
/// </remarks>
public sealed partial class ProfileManagedBlobSourceRead : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Node[] nodes;
    private readonly Action<Exception> observeBody, observeRetirement;
    private static readonly AsyncLocal<Frame?> current = new();
    private Task? producer, close, closeRunner;
    private FileStream? source;
    private SafeFileHandle? borrowedHandle;
    private ValueTask streamRetirement;
    private Exception? firstBody, firstRetirement;

    private ProfileManagedBlobSourceRead(Node[] nodes, Action<Exception> body, Action<Exception> retirement)
    { this.nodes = nodes; observeBody = body; observeRetirement = retirement; }

    /// <summary>Memory-only reservation; retain the actual object before starting it.</summary>
    public static ProfileManagedBlobSourceRead Reserve(string existingManagedRoot,
        IReadOnlyList<string> exactRelativeComponents, Action<Exception> rawBodyObserver,
        Action<Exception> physicalRetirementObserver)
    {
        ArgumentNullException.ThrowIfNull(exactRelativeComponents);
        ArgumentNullException.ThrowIfNull(rawBodyObserver);
        ArgumentNullException.ThrowIfNull(physicalRetirementObserver);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS() &&
            !OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) throw Unsupported();
        if (IntPtr.Size != 8 || (OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10)))
            throw Unsupported();
        if (existingManagedRoot is null || existingManagedRoot.Length is < 1 or > 32760 ||
            !Path.IsPathFullyQualified(existingManagedRoot) || exactRelativeComponents.Count is < 1 or > 4096)
            throw Invalid();
        ValidateText(existingManagedRoot);
        var root = existingManagedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows())
        {
            root = root.Replace('/', '\\');
            if (root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\') throw Invalid();
            foreach (var component in root[3..].Split('\\')) ValidateComponent(component);
            root = "\\\\?\\" + root;
        }
        else
        {
            if (!root.StartsWith('/') || root.StartsWith("//", StringComparison.Ordinal)) throw Invalid();
            foreach (var component in root[1..].Split('/')) ValidateComponent(component);
        }
        var names = new Node[checked(exactRelativeComponents.Count + 1)];
        names[0] = new(root, directory: true, root: true);
        for (var i = 0; i < exactRelativeComponents.Count; i++)
        {
            var name = exactRelativeComponents[i]; ValidateComponent(name);
            names[i + 1] = new(name, directory: i + 1 < exactRelativeComponents.Count);
        }
        return new(names, rawBodyObserver, physicalRetirementObserver);
    }

    public Task<T?> RunExistingReadAsync<T>(Func<FileStream, CancellationToken, Task<T>> actualConsumer,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(actualConsumer); RequireNotCurrentProducer();
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource start; Task<T?> actual;
        lock (gate)
        {
            if (producer is not null || close is not null) throw Invalid();
            var frame = new Frame(this, current.Value);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = ProduceAsync(frame, start.Task, actualConsumer, cancellationToken);
            frame.Actual = actual; frame.Active = true; producer = actual;
        }
        start.TrySetResult(); return actual;
    }

    private async Task<T?> ProduceAsync<T>(Frame frame, Task start,
        Func<FileStream, CancellationToken, Task<T>> consumer, CancellationToken token) where T : class
    {
        Exception? first = null; T? result = null;
        try
        {
            await start.ConfigureAwait(false); current.Value = frame;
            if (OpenExisting(token))
            {
                var leaf = nodes[^1];
                borrowedHandle = new SafeFileHandle(OperatingSystem.IsWindows() ? leaf.Windows : new IntPtr(leaf.Unix), ownsHandle: false);
                // A one-byte setting selects the unbuffered managed strategy;
                // all actual payload destinations belong to the capture owner.
                source = new FileStream(borrowedHandle, FileAccess.Read, bufferSize: 1, isAsync: false);
                var expectedLength = OperatingSystem.IsWindows() ? leaf.Snapshot.Length : checked((long)leaf.UnixSnapshot.Length);
                if (source.Length != expectedLength) throw Invalid();
                var actual = consumer(source, token); frame.Consumer = actual;
                ArgumentNullException.ThrowIfNull(actual);
                result = await actual.ConfigureAwait(false);
                VerifyExisting(token); // Same descriptors/name edges, never a payload path reopen.
            }
            else VerifyExisting(token);
        }
        catch (Exception error) { first = error; RecordBody(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            lock (gate) frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private bool OpenExisting(CancellationToken token)
    {
        for (var i = 0; i < nodes.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var node = nodes[i];
            node.PinName(); // Real pin is held before the first native use.
            if (OperatingSystem.IsWindows())
            {
                var status = OpenWindows(i, node);
                if (status is unchecked((int)0xC0000034) or unchecked((int)0xC000003A))
                {
                    if (i == 0 || node.Windows != IntPtr.Zero) throw Invalid();
                    return false; // Exact rooted lookup absence, not an exception-type inference.
                }
                if (status == 0x103)
                {
                    var pending = NativeStatus(status);
                    RecordRetirement(pending); // Unexpected actual native pending acquisition cannot settle physically.
                    throw pending;
                }
                if (status != 0 || node.Windows == IntPtr.Zero || node.Windows == new IntPtr(-1)) throw NativeStatus(status);
                node.Snapshot = ObserveWindows(node, token);
                if (i == 0) RequireLocalWindowsVolume(node);
                if (i > 0 && node.Snapshot.Volume != nodes[0].Snapshot.Volume) throw Unsupported();
            }
            else
            {
                var parent = i == 0 ? -1 : nodes[i - 1].Unix;
                var error = OperatingSystem.IsIOS()
                    ? OpenUnixIos(parent, node.NamePointer, node.Directory ? 1 : 0, i == 0 ? 1 : 0, ref node.Unix, ref node.UnixSnapshot)
                    : OpenUnix(parent, node.NamePointer, node.Directory ? 1 : 0, i == 0 ? 1 : 0, ref node.Unix, ref node.UnixSnapshot);
                if (error == 2 && node.Unix < 0 && i > 0) return false; // ENOENT, never root absence.
                if (error != 0 || node.Unix < 0) throw NativeError(error);
                if (i > 0 && (node.UnixSnapshot.Device != nodes[0].UnixSnapshot.Device ||
                    node.UnixSnapshot.Volume0 != nodes[0].UnixSnapshot.Volume0 ||
                    node.UnixSnapshot.Volume1 != nodes[0].UnixSnapshot.Volume1)) throw Unsupported();
            }
        }
        return true;
    }

    private void VerifyExisting(CancellationToken token)
    {
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i]; token.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows())
            {
                if (node.Windows == IntPtr.Zero || node.Windows == new IntPtr(-1)) break;
                var observed = ObserveWindows(node, token);
                if (observed.Volume != node.Snapshot.Volume || observed.IdLow != node.Snapshot.IdLow ||
                    observed.IdHigh != node.Snapshot.IdHigh || observed.Directory != node.Snapshot.Directory ||
                    (!node.Directory && observed != node.Snapshot)) throw Invalid();
                // No FILE_SHARE_DELETE was granted. The actual retained parent
                // and descendants cannot be moved/replaced while this chain lives.
            }
            else
            {
                if (node.Unix < 0) break;
                var error = OperatingSystem.IsIOS()
                    ? VerifyUnixIos(i == 0 ? -1 : nodes[i - 1].Unix, node.NamePointer, node.Unix, i == 0 ? 1 : 0, in node.UnixSnapshot)
                    : VerifyUnix(i == 0 ? -1 : nodes[i - 1].Unix, node.NamePointer, node.Unix, i == 0 ? 1 : 0, in node.UnixSnapshot);
                if (error != 0) throw NativeError(error);
            }
        }
    }

    private int OpenWindows(int index, Node node)
    {
        if (index == 0)
        {
            node.Windows = CreateFileW(node.NamePointer, 0x00100000u | 0x80u | 0x20u, 3, IntPtr.Zero, 3,
                0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
            var error = Marshal.GetLastWin32Error();
            if (node.Windows == new IntPtr(-1)) throw NativeError(error);
            return 0;
        }
        var parent = nodes[index - 1];
        if (!GetDirectoryCaseInformation(parent.Windows, 23, out var caseFlags, sizeof(uint)) || (caseFlags & ~1u) != 0)
            throw NativeError(Marshal.GetLastWin32Error());
        node.UnicodePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var text = new UnicodeString { Length = checked((ushort)(node.NameBytes.Length - 2)),
            MaximumLength = checked((ushort)node.NameBytes.Length), Buffer = node.NamePointer };
        Marshal.StructureToPtr(text, node.UnicodePointer, false);
        var attributes = new ObjectAttributes { Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
            RootDirectory = parent.Windows, ObjectName = node.UnicodePointer,
            Attributes = 0x1000u | (caseFlags == 0 ? 0x40u : 0u) };
        return NtOpenFileRaw(ref node.Windows, 0x00100000u | 0x80u | (node.Directory ? 0x20u : 1u),
            ref attributes, out node.IoStatus, node.Directory ? 3u : 1u,
            0x20u | 0x00400000u | 0x00200000u | (node.Directory ? 1u : 0x40u));
    }

    private static WindowsObservation ObserveWindows(Node node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (GetFileType(node.Windows) != 1 || !GetFileInformationByHandle(node.Windows, out var info) ||
            !GetAttributeTagInformation(node.Windows, 9, out var tag, 8) ||
            !GetFileIdInformation(node.Windows, 18, out var identity, 24)) throw NativeError(Marshal.GetLastWin32Error());
        var attributes = info.Attributes | tag.Attributes;
        if ((attributes & (0x400u | 0x40u | 0x1000u | 0x40000u | 0x400000u)) != 0 || tag.Tag != 0 ||
            ((attributes & 0x10) != 0) != node.Directory || (!node.Directory && info.Links != 1)) throw Unsupported();
        node.PinVolumeName();
        if (!GetVolumeInformationByHandleW(node.Windows, IntPtr.Zero, 0, out _, out _, out _,
            node.VolumePointer, 16) ||
            node.VolumeName[0] != 'N' || node.VolumeName[1] != 0 || node.VolumeName[2] != 'T' || node.VolumeName[3] != 0 ||
            node.VolumeName[4] != 'F' || node.VolumeName[5] != 0 || node.VolumeName[6] != 'S' || node.VolumeName[7] != 0 ||
            node.VolumeName[8] != 0 || node.VolumeName[9] != 0) throw Unsupported();
        var length = checked((long)(((ulong)info.SizeHigh << 32) | info.SizeLow));
        return new(identity.Volume, identity.Low, identity.High, node.Directory, node.Directory ? 0 : length,
            info.Links, ((ulong)info.WriteHigh << 32) | info.WriteLow, ((ulong)info.CreateHigh << 32) | info.CreateLow);
    }

    private static void RequireLocalWindowsVolume(Node root)
    {
        root.PinFinalPath();
        var length = GetFinalPathNameByHandleW(root.Windows, root.FinalPointer, 32768, 1);
        if (length < 49 || length >= 32768) throw Unsupported();
        const string prefix = "\\\\?\\Volume{";
        for (var i = 0; i < prefix.Length; i++) if (root.FinalCharacter(i) != prefix[i]) throw Unsupported();
        for (var i = 11; i < 47; i++)
        {
            var c = root.FinalCharacter(i);
            if (i is 19 or 24 or 29 or 34 ? c != '-' : !Uri.IsHexDigit(c)) throw Unsupported();
        }
        if (root.FinalCharacter(47) != '}' || root.FinalCharacter(48) != '\\') throw Unsupported();
        root.FinalPath[98] = root.FinalPath[99] = 0;
        if (GetDriveTypeW(root.FinalPointer) != 3) throw Unsupported();
    }

    public ValueTask DisposeAsync()
    {
        RequireNotCurrentProducer(); TaskCompletionSource admitted; Task? actual; Frame frame;
        lock (gate)
        {
            if (close is not null) return new(close);
            frame = new(this, current.Value) { Active = true };
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = producer;
            close = admitted.Task;
        }
        try { closeRunner = CloseAsync(actual, frame, admitted); }
        catch (Exception error) { RecordRetirement(error); admitted.TrySetException(error); }
        return new(admitted.Task);
    }
    private async Task CloseAsync(Task? actual, Frame frame, TaskCompletionSource completion)
    {
        Exception? first = null;
        try
        {
            current.Value = frame;
            if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Raw A stored; not physical B. */ }
            lock (gate) if (firstRetirement is { } known) ExceptionDispatchInfo.Capture(known).Throw();
            if (source is { } opened)
            {
                streamRetirement = opened.DisposeAsync();
                await streamRetirement.ConfigureAwait(false);
                source = null;
            }
            borrowedHandle?.Dispose(); borrowedHandle = null;
            for (var i = nodes.Length - 1; i >= 0; i--)
            {
                var node = nodes[i];
                if (OperatingSystem.IsWindows())
                {
                    if (node.Windows != IntPtr.Zero && node.Windows != new IntPtr(-1))
                    {
                        if (!CloseHandle(node.Windows)) throw NativeError(Marshal.GetLastWin32Error());
                        node.Windows = IntPtr.Zero; // Only after the sole real close succeeds.
                    }
                }
                else if (node.Unix >= 0)
                {
                    var error = OperatingSystem.IsIOS() ? CloseUnixIos(node.Unix) : CloseUnix(node.Unix);
                    if (error != 0) throw NativeError(error); node.Unix = -1;
                }
            }
            // A failed file/native close never reaches dependent pin/array release.
            foreach (var node in nodes) node.CloseMemory();
            lock (gate) first = firstRetirement;
        }
        catch (Exception error) { RecordRetirement(error); lock (gate) first = firstRetirement ?? error; }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            frame.Active = false;
        }
        if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
    }

    private void RecordBody(Exception error)
    { lock (gate) firstBody ??= error; try { observeBody(error); } catch { } }
    private void RecordRetirement(Exception error)
    { lock (gate) firstRetirement ??= error; try { observeRetirement(error); } catch { } }
    private void RequireNotCurrentProducer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (frame.Active && ReferenceEquals(frame.Owner, this)) throw Invalid();
    }
    private sealed class Frame(ProfileManagedBlobSourceRead owner, Frame? parent)
    { internal readonly ProfileManagedBlobSourceRead Owner = owner; internal readonly Frame? Parent = parent;
      internal bool Active; internal Task? Actual, Consumer; }
    private sealed class Node
    {
        internal readonly byte[] NameBytes, VolumeName = new byte[32], FinalPath;
        internal readonly bool Directory;
        private GCHandle namePin, volumePin, finalPin;
        internal IntPtr Windows, UnicodePointer;
        internal int Unix = -1;
        internal UnixObservation UnixSnapshot;
        internal WindowsObservation Snapshot;
        internal IoStatusBlock IoStatus;
        internal Node(string name, bool directory, bool root = false)
        {
            Directory = directory;
            FinalPath = root && OperatingSystem.IsWindows() ? new byte[65536] : [];
            var encoding = OperatingSystem.IsWindows() ? (Encoding)new UnicodeEncoding(false, false, true) : new UTF8Encoding(false, true);
            var count = encoding.GetByteCount(name); NameBytes = new byte[checked(count + (OperatingSystem.IsWindows() ? 2 : 1))];
            encoding.GetBytes(name.AsSpan(), NameBytes);
        }
        internal void PinName() { if (!namePin.IsAllocated) namePin = GCHandle.Alloc(NameBytes, GCHandleType.Pinned); }
        internal IntPtr NamePointer => namePin.AddrOfPinnedObject();
        internal void PinVolumeName() { if (!volumePin.IsAllocated) volumePin = GCHandle.Alloc(VolumeName, GCHandleType.Pinned); }
        internal IntPtr VolumePointer => volumePin.AddrOfPinnedObject();
        internal void PinFinalPath() { if (!finalPin.IsAllocated) finalPin = GCHandle.Alloc(FinalPath, GCHandleType.Pinned); }
        internal IntPtr FinalPointer => finalPin.AddrOfPinnedObject();
        internal char FinalCharacter(int index) => (char)(FinalPath[2 * index] | FinalPath[2 * index + 1] << 8);
        internal void CloseMemory()
        {
            if (UnicodePointer != IntPtr.Zero) { Marshal.FreeHGlobal(UnicodePointer); UnicodePointer = IntPtr.Zero; }
            if (finalPin.IsAllocated) finalPin.Free(); if (volumePin.IsAllocated) volumePin.Free(); if (namePin.IsAllocated) namePin.Free();
            CryptographicOperations.ZeroMemory(NameBytes); CryptographicOperations.ZeroMemory(VolumeName); CryptographicOperations.ZeroMemory(FinalPath);
        }
    }
    private static void ValidateText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        { var value = text[i]; if (value == '\0' || char.IsLowSurrogate(value)) throw Invalid();
          if (char.IsHighSurrogate(value) && (++i >= text.Length || !char.IsLowSurrogate(text[i]))) throw Invalid(); }
    }
    private static void ValidateComponent(string name)
    {
        if (name is null || name.Length == 0 || name is "." or ".." || name.Contains('/')) throw Invalid();
        ValidateText(name);
        if (!OperatingSystem.IsWindows())
        { if (new UTF8Encoding(false, true).GetByteCount(name) > 255) throw Invalid(); return; }
        if (name.Length > 32766 || name[^1] is '.' or ' ' || name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || name.Any(char.IsControl)) throw Invalid();
        var dot = name.IndexOf('.'); var stem = dot < 0 ? name : name[..dot];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             stem[3] is >= '1' and <= '9' or '¹' or '²' or '³')) throw Invalid();
    }
    private static IOException Invalid() => new("The actual managed blob source or retained dependency is unavailable.");
    private static PlatformNotSupportedException Unsupported() => new("This managed blob source layout or native target is unsupported.");
    private static IOException NativeError(int error) => new("The managed blob native source operation could not be confirmed.", new Win32Exception(error));
    private static IOException NativeStatus(int status) => new($"The managed blob native source open returned NTSTATUS 0x{unchecked((uint)status):X8}.");

    [StructLayout(LayoutKind.Sequential)] private struct UnixObservation
    { internal ulong Device, Inode, Kind, Links, Length, ModifiedSeconds, ModifiedNanos, ChangedSeconds, ChangedNanos, Volume0, Volume1; }
    private readonly record struct WindowsObservation(ulong Volume, ulong IdLow, ulong IdHigh, bool Directory,
        long Length, uint Links, ulong Written, ulong Created);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_source_open_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int OpenUnix(int parent, IntPtr name, int directory, int root, ref int descriptor, ref UnixObservation observation);
    [DllImport("__Internal", EntryPoint = "tapal_blob_source_open_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int OpenUnixIos(int parent, IntPtr name, int directory, int root, ref int descriptor, ref UnixObservation observation);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_source_verify_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int VerifyUnix(int parent, IntPtr name, int descriptor, int root, in UnixObservation observation);
    [DllImport("__Internal", EntryPoint = "tapal_blob_source_verify_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int VerifyUnixIos(int parent, IntPtr name, int descriptor, int root, in UnixObservation observation);
    [DllImport("tapal_source", EntryPoint = "tapal_source_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int CloseUnix(int descriptor);
    [DllImport("__Internal", EntryPoint = "tapal_source_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int CloseUnixIos(int descriptor);
}
