using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Dedicated cooperating desktop domain. No caller lock path or helper namespace.
/// Do not unlink/replace/hard-link the retained lock/root; raw writers, network
/// filesystems and hostile path replacement are outside this cooperating lease.
/// The empty lock file is exclusion only, never continuity/enrollment authority.
/// </summary>
internal sealed class RulesContinuityDesktopExclusion : IAsyncDisposable
{
    private FileStream? stream;
    private string directory = string.Empty;
    private string path = string.Empty;
    private readonly PlatformPhysicalResourceCustody helpers = new();
    private readonly PlatformPhysicalResourceCustody streamResources = new();
    private readonly object closeGate = new();
    private readonly TaskCompletionSource<bool> closeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? close;
    private Task? actualCloseRunner;
    private Exception? firstRetirementFailure;
    private int closing;
    private RulesContinuityDesktopExclusion() { }
    internal bool IsHeld => Volatile.Read(ref closing) == 0 &&
        stream is { SafeFileHandle.IsClosed: false, SafeFileHandle.IsInvalid: false };

    internal static async Task<RulesContinuityDesktopExclusion> AcquireAsync(
        RuleContinuityProfileBinding binding, CancellationToken cancellationToken,
        RuleContinuityNativeAcquisitionCustody custody)
    {
        var actual = new RulesContinuityDesktopExclusion();
        custody.AttachActualExclusion(actual);
        await actual.AcquireActualAsync(binding, cancellationToken).ConfigureAwait(false);
        return actual;
    }

    private async Task AcquireActualAsync(RuleContinuityProfileBinding binding,
        CancellationToken cancellationToken)
    {
        RuleContinuityNativeLeaseOwner.RequireBinding(binding);
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()))
            throw new PlatformNotSupportedException("Rules native continuity has no desktop fallback on this platform.");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) throw new IOException("Rules local ownership root is unavailable.");
        directory = Path.Combine(local, "Tapal", "rules-continuity-locks-v1");
        Directory.CreateDirectory(directory);
        RejectAlias(directory, directoryExpected: true);
        RequireLocalVolume(directory);
        if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // DB epoch is deliberately excluded: restore cannot split one native
        // installation/profile namespace into two independent exclusion files.
        byte[]? identity = null;
        byte[]? hash = null;
        var identitySlot = helpers.Reserve();
        identitySlot.AdoptCleanup(() => { if (identity is not null) CryptographicOperations.ZeroMemory(identity); });
        var hashSlot = helpers.Reserve();
        hashSlot.AdoptCleanup(() => { if (hash is not null) CryptographicOperations.ZeroMemory(hash); });
        identity = Encoding.ASCII.GetBytes(binding.InstallationId + "/" + binding.ProfileFingerprint);
        hash = SHA256.HashData(identity);
        path = Path.Combine(directory, Convert.ToHexStringLower(hash) + ".lock");
        // Acquisition helpers are higher than the actual exclusion descriptor.
        // Their real close must finish before the first lock factory can run.
        await helpers.DisposeAsync().ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectAlias(path, directoryExpected: false, allowMissing: true);
            FileStream? opened = null;
            Exception? first = null;
            Exception? retirement = null;
            var openedSlot = streamResources.Reserve();
            // Capture this field before FileStream/native flock, so a failed
            // close retains the exact stream rather than only its path.
            openedSlot.AdoptAsync(new RuleContinuityNativeAsyncCleanup(async () =>
            {
                if (opened is null) return;
                await opened.DisposeAsync().ConfigureAwait(false);
                if (ReferenceEquals(stream, opened)) stream = null;
                opened = null;
            }));
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 1,
                    Options = FileOptions.Asynchronous };
                if (OperatingSystem.IsMacOS()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                opened = new FileStream(path, options);
                if (OperatingSystem.IsMacOS() && flock(opened.SafeFileHandle, 2 | 4) != 0)
                    throw new IOException("Rules native ownership is busy.", Marshal.GetLastPInvokeError());
                cancellationToken.ThrowIfCancellationRequested();
                stream = opened;
                Validate();
                return;
            }
            catch (Exception error) { first = error; }
            try { await openedSlot.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                retirement = cleanup;
                firstRetirementFailure ??= cleanup;
            }
            // A busy body does not authorize another attempt after an uncertain
            // actual close. The acquisition registry retains this exact owner.
            if (retirement is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first ?? retirement).Throw();
            var code = first is IOException io ? io.HResult & 0xffff : -1;
            var busy = OperatingSystem.IsWindows() ? code is 32 or 33 : code == 35;
            if (!busy) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first!).Throw();
            if (timer.Elapsed >= TimeSpan.FromSeconds(30)) throw new TimeoutException("Rules native ownership is busy.", first);
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }
    internal void Validate()
    {
        if (!IsHeld) throw new IOException("Rules native exclusion is no longer held.");
        RejectAlias(directory, directoryExpected: true); RejectAlias(path, directoryExpected: false);
    }
    private static void RejectAlias(string path, bool directoryExpected, bool allowMissing = false)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directoryExpected)
                throw new IOException("Rules ownership path has unsupported alias/type.");
        }
        catch (FileNotFoundException) when (allowMissing) { }
    }
    private void RequireLocalVolume(string directory)
    {
        if (OperatingSystem.IsMacOS())
        {
            var drive = new DriveInfo(directory);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat.ToLowerInvariant() is not
                ("apfs" or "hfs" or "hfs+" or "hfsplus" or "hfsx"))
                throw new NotSupportedException("Rules exclusion requires a supported local filesystem.");
            return;
        }
        SafeFileHandle? handle = null;
        var handleSlot = helpers.Reserve();
        handleSlot.AdoptCleanup(() => handle?.Dispose());
        Exception? first = null;
        try
        {
            handle = CreateFileW(directory, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Rules ownership volume cannot be inspected.", Marshal.GetLastPInvokeError());
            var final = new StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
            if (length == 0 || length >= final.Capacity) throw new IOException("Rules ownership path is unavailable.");
            var volume = new StringBuilder(32768);
            if (!GetVolumePathNameW(final.ToString(), volume, (uint)volume.Capacity) || GetDriveTypeW(volume.ToString()) != 3)
                throw new NotSupportedException("Rules exclusion requires a local fixed volume.");
        }
        catch (Exception error) { first = error; }
        try { handleSlot.DisposeSynchronous(); }
        catch (Exception cleanup) { firstRetirementFailure ??= cleanup; first ??= cleanup; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    public ValueTask DisposeAsync()
    {
        var start = false;
        Task retained;
        lock (closeGate)
        {
            if (close is null)
            {
                Interlocked.Exchange(ref closing, 1);
                close = closeCompletion.Task;
                start = true;
            }
            retained = close;
        }
        if (start) actualCloseRunner = CloseActualAsync();
        return new(retained);
    }

    private async Task CloseActualAsync()
    {
        try
        {
            // A failed higher helper keeps the actual lower descriptor held.
            await helpers.DisposeAsync().ConfigureAwait(false);
            await streamResources.DisposeAsync().ConfigureAwait(false);
            closeCompletion.TrySetResult(true);
        }
        catch (Exception error)
        {
            firstRetirementFailure ??= error;
            closeCompletion.TrySetException(firstRetirementFailure);
        }
    }
    [DllImport("libc", SetLastError = true)] private static extern int flock(SafeFileHandle file, int operation);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumePathNameW(string path, StringBuilder volume, uint capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);
}
