using System.ComponentModel;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Platform.Desktop.Storage.Windows;
using Tapal.Core.Contracts;
using Tapal.Core.Mail;

namespace Tapal.Platform;

/// <summary>Physical long-length staging writer below the configured Store.</summary>
/// <remarks>This primitive issues no Store, input, SQL, archive or root authority.
/// The actual configured writer retains it before starting any operation. The
/// created descriptor stays owned through publication and the final SQL producer.
/// Production completion and full physical retirement are separate boundaries.</remarks>
public sealed class ProfileManagedBlobStagingWrite : IAsyncDisposable
{
    private readonly object gate = new();
    private static readonly AsyncLocal<Frame?> current = new();
    private readonly Action<Exception> observeBody, observeRetirement;
    private readonly Name root = null!, profileParent = null!, rootLeaf = null!, stage = null!, publicationNamespace = null!, final = null!;
    private readonly WindowsFileStagingBackend? windows;
    private readonly byte[] copy = new byte[65536];
    private GCHandle copyPin;
    private readonly bool attachment;
    private Receiver outputs = new() { ProfileParent = -1, Root = -1, Staging = -1,
        Category = -1, PublicationNamespace = -1, File = -1 };
    private readonly CloseSlot[] closes = [new(), new(), new(), new(), new(), new()];
    private Task? command, production, close, closeRunner;
    private Exception? bodyFailure, retirementFailure;
    private bool creating, created, productionFinished, nativeOutcomeUnknown, publishing;
    private long length;

    private ProfileManagedBlobStagingWrite(string configuredRoot, string stageLeaf,
        string finalStorageKey, Action<Exception> body, Action<Exception> retirement)
    {
        RequireSupportedBackend();
        var parts = finalStorageKey.Split('/');
        attachment = parts.Length == 3 && parts[0] == "attachments" && parts[2] == "content.blob";
        var raw = parts.Length == 2 && parts[0] == "raw";
        if (!attachment && !raw) throw Invalid();
        if (attachment && (!parts[1].StartsWith("generic-attachment-", StringComparison.Ordinal) ||
            parts[1].Length != 51 || !IsLowerHex(parts[1].AsSpan(19)))) throw Invalid();
        if (raw && (!parts[1].StartsWith("generic-raw-", StringComparison.Ordinal) ||
            !parts[1].EndsWith(".eml", StringComparison.Ordinal) || parts[1].Length != 48 ||
            !IsLowerHex(parts[1].AsSpan(12, 32)))) throw Invalid();
        observeBody = body; observeRetirement = retirement;
        if (OperatingSystem.IsWindows())
        {
            // Memory-only reservation; the original App command owns every actual operation.
            windows = WindowsFileStagingBackend.Reserve(configuredRoot, stageLeaf, parts, copy);
            return;
        }
        var exactRoot = configuredRoot.TrimEnd('/');
        if (exactRoot.Length == 0 || !Path.IsPathFullyQualified(exactRoot) ||
            exactRoot.Contains('\0') || exactRoot.Contains('\\')) throw Invalid();
        var parent = Path.GetDirectoryName(exactRoot) ?? throw Invalid();
        var leaf = Path.GetFileName(exactRoot); RequireLeaf(leaf); RequireLeaf(stageLeaf);
        root = new(exactRoot); profileParent = new(parent); rootLeaf = new(leaf);
        stage = new(stageLeaf); publicationNamespace = new(attachment ? parts[1] : "raw");
        final = new(attachment ? parts[2] : parts[1]);
    }

    public static void RequireSupportedBackend()
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsFileStagingBackend.RequireSupportedBackend();
            return;
        }
        if (IntPtr.Size != 8 || !(OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ||
            OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()))
            throw new PlatformNotSupportedException("The selected staged writer has no qualified native backend on this target.");
    }

    public static SupportedRestoreMailAssetNativeObservationKind SelectedNativeObservationKind
    {
        get
        {
            RequireSupportedBackend();
            return OperatingSystem.IsWindows() ? SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId :
                SupportedRestoreMailAssetNativeObservationKind.PosixStat;
        }
    }
    public SupportedRestoreMailAssetNativeObservationKind NativeObservationKind => windows is null
        ? SupportedRestoreMailAssetNativeObservationKind.PosixStat : SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId;

    /// <summary>Pure additional receiver credit for every generated restore destination.</summary>
    public static long AdditionalRestoreReservationByteCharge(string configuredRoot)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        RequireSupportedBackend();
        // These are the actual longest generated stage and final-key shapes.
        // The framework measures all retained UTF16 destinations from these exact names.
        return WindowsFileStagingBackend.GetReservationByteCharge(configuredRoot,
            "generic-publication-00000000000000000000000000000000.capture",
            ["attachments", "generic-attachment-00000000000000000000000000000000", "content.blob"]);
    }

    /// <summary>Memory-only reservation. Retain the returned owner before CreateAsync.</summary>
    public static ProfileManagedBlobStagingWrite Reserve(string configuredRoot, string generatedStageLeaf,
        string generatedFinalStorageKey, Action<Exception> rawBody, Action<Exception> physicalRetirement)
    {
        ArgumentNullException.ThrowIfNull(configuredRoot); ArgumentNullException.ThrowIfNull(generatedStageLeaf);
        ArgumentNullException.ThrowIfNull(generatedFinalStorageKey); ArgumentNullException.ThrowIfNull(rawBody);
        ArgumentNullException.ThrowIfNull(physicalRetirement);
        return new(configuredRoot, generatedStageLeaf, generatedFinalStorageKey, rawBody, physicalRetirement);
    }

    public long ObservedPhysicalLength { get { lock (gate) return windows?.ObservedPhysicalLength ?? length; } }
    public bool KnownPublished { get { lock (gate) return windows?.KnownPublished ?? outputs.Published != 0; } }

    /// <summary>Copies historical observations from this actual publisher, never an ownership token.</summary>
    public void CopyKnownPublicationObservation(Span<byte> destination)
    {
        lock (gate)
        {
            if (windows is not null)
            {
                var observed = windows.CopyKnownPublicationObservation();
                MailAssetRestoreOutcomeCodec.CopyWindowsObservation(new(observed.VolumeSerialNumber,
                    observed.FileIdLow, observed.FileIdHigh, observed.PhysicalLength, observed.Attributes, observed.Links), destination);
                return;
            }
            if (outputs.Published == 0 || destination.Length != 48) throw Invalid();
            BinaryPrimitives.WriteUInt64LittleEndian(destination, outputs.FileNode.Device);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], outputs.FileNode.Inode);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[16..], outputs.FileNode.Owner);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[24..], outputs.FileNode.Mode);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[32..], outputs.FileNode.Volume0);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[40..], outputs.FileNode.Volume1);
        }
    }

    public Task CreateAsync(CancellationToken token) => RunCommand(() =>
    {
        if (creating) throw Invalid(); creating = true;
        if (windows is not null)
        {
            WindowsCall(windows.Create);
            created = true;
            return;
        }
        root.Pin(); profileParent.Pin(); rootLeaf.Pin(); stage.Pin(); publicationNamespace.Pin(); final.Pin();
        copyPin = GCHandle.Alloc(copy, GCHandleType.Pinned);
        NativeCall(() => Native.OpenRoot(ref outputs, root.Pointer, profileParent.Pointer, rootLeaf.Pointer));
        // The early parent is a genuine independent output, physically retired
        // before input/crypto factories, never hidden inside native creation.
        CloseDescriptor(0, ref outputs.ProfileParent);
        if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
        NativeCall(() => Native.Create(ref outputs, stage.Pointer, attachment ? 1 : 0, publicationNamespace.Pointer));
        created = true;
    }, token);

    public Task WriteCopiedAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token)
    {
        if (borrowed.Length > copy.Length) throw Invalid();
        return RunCommand(() =>
        {
            if (!created || productionFinished || publishing) throw Invalid();
            borrowed.Span.CopyTo(copy); // No caller memory reaches native IO.
            var before = length;
            if (windows is not null)
            {
                WindowsCall(() => windows.WriteCopied(borrowed.Length, token));
                length = checked(before + borrowed.Length);
                return;
            }
            NativeCall(() => Native.Write(ref outputs, root.Pointer, stage.Pointer, attachment ? 1 : 0,
                publicationNamespace.Pointer, final.Pointer, copyPin.AddrOfPinnedObject(), borrowed.Length, before));
            length = checked(before + borrowed.Length);
        }, token);
    }

    /// <summary>Joins actual copied writes and durable production flush, retaining all native outputs.</summary>
    public Task FinishProductionAsync(CancellationToken token)
    {
        RequireNotCurrent();
        lock (gate)
        {
            if (production is not null) return production;
            if (!created || close is not null || retirementFailure is not null) throw Invalid();
            production = RunCommand(() =>
            {
                if (windows is not null)
                {
                    WindowsCall(() => windows.FinishProduction(length));
                    productionFinished = true;
                    return;
                }
                NativeCall(() => Native.Flush(ref outputs, root.Pointer, stage.Pointer, attachment ? 1 : 0,
                    publicationNamespace.Pointer, final.Pointer, length));
                productionFinished = true;
            }, token);
            return production;
        }
    }

    public Task PublishNoOverwriteAsync(CancellationToken token) => RunCommand(() =>
    {
        if (!productionFinished || production is not { IsCompletedSuccessfully: true } || publishing) throw Invalid();
        publishing = true;
        if (windows is not null)
        {
            WindowsCall(() => windows.PublishNoOverwrite(length));
            return;
        }
        NativeCall(() => Native.Publish(ref outputs, root.Pointer, stage.Pointer, attachment ? 1 : 0,
            publicationNamespace.Pointer, final.Pointer, length));
    }, token);

    private Task RunCommand(Action actualBody, CancellationToken token)
    {
        RequireNotCurrent(); token.ThrowIfCancellationRequested();
        TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (close is not null || retirementFailure is not null || bodyFailure is not null ||
                command is { IsCompleted: false } || command is { IsFaulted: true }) throw Invalid();
            var frame = new Frame(this, current.Value);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunActualAsync(frame, start.Task, actualBody, token);
            frame.Actual = actual; frame.Active = true; command = actual;
        }
        start.TrySetResult(); return actual;
    }

    private async Task RunActualAsync(Frame frame, Task start, Action body, CancellationToken token)
    {
        Exception? first = null;
        try { await start.ConfigureAwait(false); current.Value = frame; token.ThrowIfCancellationRequested(); body(); }
        catch (Exception error) { first = error; RecordBody(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void WindowsCall(Action actual)
    {
        nativeOutcomeUnknown = true;
        try { actual(); }
        finally { nativeOutcomeUnknown = windows!.HasUnknownNativeOutcome; }
    }

    private void NativeCall(Func<int> actual)
    {
        nativeOutcomeUnknown = true;
        int result = actual();
        nativeOutcomeUnknown = false; // Only actual return/output knowledge clears this exact uncertainty.
        if (outputs.BodyError != 0) RecordBody(NativeError(outputs.BodyError));
        if (outputs.AclError != 0) RecordRetirement(NativeError(outputs.AclError));
        if (bodyFailure is not null) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
        if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
        if (result != 0) throw NativeError(result);
    }

    public ValueTask DisposeAsync()
    {
        RequireNotCurrent(); // Linked self/ancestor check precedes the cached join.
        TaskCompletionSource? start = null; Task actual;
        lock (gate)
        {
            if (close is not null) return new(closeRunner ?? close);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame(this, current.Value);
            actual = CloseActualAsync(frame, start.Task, command, production);
            frame.Actual = actual; frame.Active = true; closeRunner = actual; close = actual;
        }
        start.TrySetResult(); return new(actual);
    }

    private async Task CloseActualAsync(Frame frame, Task start, Task? observedCommand, Task? observedProduction)
    {
        try
        {
            await start.ConfigureAwait(false); current.Value = frame;
            if (observedCommand is not null) try { await observedCommand.ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
            if (observedProduction is not null && !ReferenceEquals(observedProduction, observedCommand))
                try { await observedProduction.ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
            if (windows is not null)
            {
                windows.Close(RecordRetirement);
                if (!windows.IsFullyRetired || windows.HasUnknownNativeOutcome || nativeOutcomeUnknown)
                    RecordRetirement(new IOException("The actual Windows staging outputs did not fully retire."));
                if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
                CryptographicOperations.ZeroMemory(copy);
                return;
            }
            // Attempts are independent after the actual command settles. Failed
            // close means historical debt, never permission to use/retry that fd.
            CloseDescriptor(5, ref outputs.File); CloseDescriptor(4, ref outputs.PublicationNamespace);
            CloseDescriptor(3, ref outputs.Category); CloseDescriptor(2, ref outputs.Staging);
            CloseDescriptor(1, ref outputs.Root); CloseDescriptor(0, ref outputs.ProfileParent);
            if (nativeOutcomeUnknown) RecordRetirement(new IOException("The actual native call did not return a qualified output outcome."));
            if (outputs.AclPointer != 0 || outputs.AclError != 0)
                RecordRetirement(NativeError(outputs.AclError != 0 ? outputs.AclError : 5));
            if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
            CryptographicOperations.ZeroMemory(copy);
            if (copyPin.IsAllocated) copyPin.Free();
            root.Retire(); profileParent.Retire(); rootLeaf.Retire(); stage.Retire();
            publicationNamespace.Retire(); final.Retire();
        }
        catch (Exception error) { RecordRetirement(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { RecordRetirement(error); }
            frame.Active = false;
        }
        if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
    }

    private void CloseDescriptor(int index, ref int descriptor)
    {
        var slot = closes[index]; if (slot.Attempted != 0) { if (slot.Result != 0) RecordRetirement(NativeError(slot.Result)); return; }
        // Keep an unknown native close outcome rather than retry a reused fd.
        if (descriptor < 0) { slot.Attempted = 1; return; }
        try
        {
            var result = Native.CloseDescriptor(ref descriptor, ref slot.Attempted, ref slot.Result);
            if (result != 0) RecordRetirement(NativeError(result));
        }
        catch (Exception error) { slot.Attempted = 1; slot.Result = 5; RecordRetirement(error); }
    }

    private void RecordBody(Exception error)
    {
        bodyFailure ??= error;
        try { observeBody(error); } catch (Exception observer) { RecordRetirement(observer); }
    }
    private void RecordRetirement(Exception error)
    {
        retirementFailure ??= error;
        try { observeRetirement(error); } catch (Exception observer) { retirementFailure ??= observer; }
    }
    private void RequireNotCurrent()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (frame.Active && ReferenceEquals(frame.Owner, this)) throw Invalid();
    }
    private static void RequireLeaf(string name)
    { if (name.Length is < 1 or > 255 || name is "." or ".." || name.Contains('/') || name.Contains('\0')) throw Invalid(); }
    private static bool IsLowerHex(ReadOnlySpan<char> text)
    { foreach (var c in text) if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false; return text.Length == 32; }
    private static IOException Invalid() => new("The actual staged writer lifecycle is not admitted.");
    private static IOException NativeError(int error) => new("The staged native operation could not be confirmed.", new Win32Exception(error));
    private sealed class Frame(ProfileManagedBlobStagingWrite owner, Frame? parent)
    { internal readonly ProfileManagedBlobStagingWrite Owner = owner; internal readonly Frame? Parent = parent; internal Task? Actual; internal bool Active; }
    private sealed class CloseSlot { internal int Attempted, Result; }
    private sealed class Name
    {
        private readonly byte[] bytes; private GCHandle pin;
        internal Name(string text)
        {
            var encoding = new UTF8Encoding(false, true); bytes = new byte[checked(encoding.GetByteCount(text) + 1)];
            encoding.GetBytes(text, bytes); // Measured path + terminator; no arbitrary new path quota.
        }
        internal IntPtr Pointer => pin.IsAllocated ? pin.AddrOfPinnedObject() : throw Invalid();
        internal void Pin() { if (!pin.IsAllocated) pin = GCHandle.Alloc(bytes, GCHandleType.Pinned); }
        internal void Retire() { CryptographicOperations.ZeroMemory(bytes); if (pin.IsAllocated) pin.Free(); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Node { internal ulong Device, Inode, Owner, Mode, Volume0, Volume1; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Receiver
    {
        internal int ProfileParent, Root, Staging, Category, PublicationNamespace, File;
        internal int BodyError, AclError, AclAttempted, CreateAttempted, Created, PublishAttempted, Published;
        internal uint DirectoryAttempts, DirectoriesCreated, Reserved;
        internal long PhysicalLength, LastCompleted; internal ulong AclPointer;
        internal Node ProfileParentNode, RootNode, StagingNode, CategoryNode, NamespaceNode, FileNode;
    }
    private static class Native
    {
#if IOS
        private const string Library = "__Internal";
#else
        private const string Library = "tapal_source";
#endif
        [DllImport(Library, EntryPoint = "tapal_blob_stage_open_root_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int OpenRoot(ref Receiver r, IntPtr path, IntPtr parent, IntPtr leaf);
        [DllImport(Library, EntryPoint = "tapal_blob_stage_create_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Create(ref Receiver r, IntPtr stage, int attachment, IntPtr ns);
        [DllImport(Library, EntryPoint = "tapal_blob_stage_write_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Write(ref Receiver r, IntPtr root, IntPtr stage, int attachment, IntPtr ns, IntPtr final, IntPtr bytes, int count, long expected);
        [DllImport(Library, EntryPoint = "tapal_blob_stage_flush_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Flush(ref Receiver r, IntPtr root, IntPtr stage, int attachment, IntPtr ns, IntPtr final, long expected);
        [DllImport(Library, EntryPoint = "tapal_blob_stage_publish_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Publish(ref Receiver r, IntPtr root, IntPtr stage, int attachment, IntPtr ns, IntPtr final, long expected);
        [DllImport(Library, EntryPoint = "tapal_blob_stage_close_descriptor_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CloseDescriptor(ref int descriptor, ref int attempted, ref int result);
    }
}
