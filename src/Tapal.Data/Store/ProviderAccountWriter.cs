using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Data.Store;

public interface IProviderAccountWriterStore
{
    ProviderAccountWriter AccountWriter { get; }
}

/// <summary>One file ownership protocol for one concrete store's cooperating account workers.</summary>
/// <remarks>
/// Uses the store's admitted layout. Path rechecks reject observed link/layout
/// changes; they do not prove native identity against hostile filesystem changes.
/// Hard links, replacement of an in-use directory/file and older clients using a
/// different ownership protocol are unsupported. Never delete ownership files.
/// </remarks>
public sealed class ProviderAccountWriter
{
    private readonly object store;
    private readonly Func<string> admittedDatabasePath;
    private IProfileMutationParticipant? profileMutationParticipant;
    private readonly object profileBindingGate = new();

    public void BindProfileMutationParticipant(IProfileMutationParticipant participant)
    {
        ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
        lock (profileBindingGate)
        {
            if (profileMutationParticipant is not null)
                throw new InvalidOperationException("Account profile ownership is already configured.");
            profileMutationParticipant = participant;
        }
    }

    internal ProviderAccountWriter(object store, Func<string> admittedDatabasePath)
    {
        this.store = store;
        this.admittedDatabasePath = admittedDatabasePath;
    }

    public bool IsBoundTo(object candidate) => ReferenceEquals(store, candidate);

    public ProviderAccountWriterLease? TryAcquire(string accountId)
    {
        IProfileMutationWriter? intent;
        lock (profileBindingGate) intent = profileMutationParticipant?.ReserveWriter();
        if (intent is null) return TryAcquireCore(accountId, null, null);
        Exception? first = null;
        try
        {
            if (!intent.TryActivate())
            {
                intent.AbandonSynchronous();
                return null;
            }
            using var reservationExecution = intent.EnterExecution();
            var physical = new ProfileDatabaseLifecycleResourceSlot(intent.RecordRetirementFailure,
                ProfileMutationDomain.GetPhysicalResources(intent),
                () => ProfileMutationDomain.RetirePhysicalResourcesAsync(intent),
                () => ProfileMutationDomain.RetirePhysicalResourcesSynchronously(intent));
            intent.RetainPhysicalOwner(physical);
            var actual = TryAcquireCore(accountId, intent, physical);
            if (actual is not null) return actual;
        }
        catch (Exception error) { first = error; intent.RecordBodyFailure(error); }
        try { intent.AbandonSynchronous(); }
        catch (Exception error) { first ??= error; intent.RecordRetirementFailure(error); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return null;
    }

    private ProviderAccountWriterLease? TryAcquireCore(string accountId, IProfileMutationWriter? intent,
        ProfileDatabaseLifecycleResourceSlot? physical)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ||
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new PlatformNotSupportedException("Account ownership is unavailable on this platform.");
        var databasePath = admittedDatabasePath();
        var directory = databasePath + ".account-writers";
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accountId))) + ".lock");
        ValidateControlPath(directory, path, requireFile: false);
        FileStream stream;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                BufferSize = 1, Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            stream = new FileStream(path, options);
        }
        catch (IOException error) when (IsContention(error)) { return null; }
        try
        {
            physical?.RetainActual(stream);
            // FileStream's Unix flock is optional/best effort. Require a successful
            // native nonblocking exclusive lock even when the runtime disables it.
            if (!OperatingSystem.IsWindows())
            {
                var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                    ? FlockAppleMobile(stream.SafeFileHandle, 2 | 4)
                    : FlockUnix(stream.SafeFileHandle, 2 | 4);
                if (result != 0)
                    throw new IOException("Could not acquire mandatory account ownership.", Marshal.GetLastPInvokeError());
            }
            if (admittedDatabasePath() != databasePath)
                throw new IOException("The account ownership location changed during acquisition.");
            ValidateControlPath(directory, path, requireFile: true);
            return new ProviderAccountWriterLease(this, accountId, stream, intent, physical);
        }
        catch (IOException error) when (IsContention(error))
        {
            try { if (physical is null) stream.Dispose(); else physical.DisposeSynchronously(); }
            catch (Exception retirement)
            {
                intent?.RecordBodyFailure(error);
                intent?.RecordRetirementFailure(retirement);
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            return null;
        }
        catch (Exception error)
        {
            intent?.RecordBodyFailure(error);
            try { if (physical is null) stream.Dispose(); else physical.DisposeSynchronously(); }
            catch (Exception retirement) { intent?.RecordRetirementFailure(retirement); }
            throw;
        }
    }

    public async Task<ProviderAccountWriterLease> AcquireAsync(string accountId, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = TryAcquire(accountId);
            if (owner is not null)
            {
                if (!cancellationToken.IsCancellationRequested) return owner;
                try { await owner.DisposeAsync(); } catch { }
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (elapsed.Elapsed >= TimeSpan.FromMinutes(5))
                throw new TimeoutException("Tapal is still finishing work for this account. Wait for it to settle, then retry.");
            await Task.Delay(50, cancellationToken);
        }
    }

    private static void ValidateControlPath(string directory, string path, bool requireFile)
    {
        if (new DirectoryInfo(directory).LinkTarget is not null ||
            (File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("The account ownership directory is unavailable or linked.");
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("An account ownership file cannot be a symbolic link.");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The account ownership file is not a regular control file.");
        }
        catch (FileNotFoundException) when (!requireFile) { }
    }

    private static bool IsContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ? code == 35 : code == 11;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockUnix(SafeFileHandle file, int operation);

    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockAppleMobile(SafeFileHandle file, int operation);
}

/// <summary>Not reentrant. Dispose waits for an admitted provider operation to settle.</summary>
public sealed class ProviderAccountWriterLease : IAsyncDisposable
{
    private readonly ProviderAccountWriter writer;
    private readonly string accountId;
    private readonly FileStream stream;
    private readonly IProfileMutationWriter? profileIntent;
    private readonly ProfileDatabaseLifecycleResourceSlot? physical;
    private readonly object gate = new();
    private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool active;
    private bool closing;
    private Task? disposal;
    private OriginalNotificationRetirement? notificationRetirement;

    internal ProviderAccountWriterLease(ProviderAccountWriter writer, string accountId, FileStream stream,
        IProfileMutationWriter? profileIntent = null, ProfileDatabaseLifecycleResourceSlot? physical = null)
    {
        this.writer = writer; this.accountId = accountId; this.stream = stream;
        this.profileIntent = profileIntent; this.physical = physical; profileIntent?.RetainPhysicalOwner(this);
    }

    public void RequireOwner(ProviderAccountWriter expectedWriter, string expectedAccountId)
    {
        lock (gate)
        {
            if (closing || stream.SafeFileHandle.IsClosed || stream.SafeFileHandle.IsInvalid || !ReferenceEquals(writer, expectedWriter) || accountId != expectedAccountId)
                throw new InvalidOperationException("The account writer ownership is unavailable or does not match this operation.");
        }
    }

    internal OriginalNotificationRetirement PrepareOriginalNotificationRetirement(ProviderAccountWriter expectedWriter,string expectedAccountId)
    {
        lock(gate)
        {
            RequireOwner(expectedWriter,expectedAccountId);
            if(profileIntent is null || active || notificationRetirement is not null)
                throw new InvalidOperationException("Original notification retirement cannot be prepared.");
            return notificationRetirement=new();
        }
    }
    internal void CancelOriginalNotificationPreparation(OriginalNotificationRetirement prepared)
    {
        lock(gate)
        {
            if(closing || disposal is not null || !ReferenceEquals(notificationRetirement,prepared))
                throw new InvalidOperationException("Original retirement preparation is already entered or changed.");
            notificationRetirement=null;
        }
    }

    internal async Task DisposeOriginalNotificationReturnAsync(ProviderAccountWriter expectedWriter,string expectedAccountId)
    {
        OriginalNotificationRetirement original;
        lock(gate)
        {
            if(!ReferenceEquals(writer,expectedWriter) || accountId!=expectedAccountId)
                throw new InvalidOperationException("The original account does not match.");
            original=notificationRetirement ?? throw new InvalidOperationException("Original retirement is not prepared.");
        }
        Exception? first=null;
        try{await DisposeAsync().ConfigureAwait(false);}catch(Exception error){first=error;}
        try{await original.Producer.ConfigureAwait(false);}
        catch(Exception later)
        {
            profileIntent?.RecordRetirementFailure(later);
            first=OriginalSubscriptionAccountCaptureContext.AppendFailure(first,later);
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
    }

    // Internal original-origin check only, after the SAME cached disposal.
    // This cannot be supplied as a public Task/boolean or used to admit work.
    internal void RequireOriginalCompletionRetired(ProviderAccountWriter expectedWriter,string expectedAccountId)
    {
        lock(gate)
            if(!ReferenceEquals(writer,expectedWriter) || accountId!=expectedAccountId ||
                profileIntent is null || !closing || active || disposal is not {IsCompletedSuccessfully:true} ||
                notificationRetirement?.Producer is not {IsCompletedSuccessfully:true})
                throw new InvalidOperationException("The original account return remains held.");
    }

    // Negative-result working custody only. A completed bodyA is distinct
    // from cleanupB on the exact original writer and its actual physical loan.
    // This does not satisfy the successful positive retirement check above.
    internal bool HasReturnedOriginalCompletionWorkingRetirement(ProviderAccountWriter expectedWriter,string expectedAccountId)
    {
        lock(gate)
            if(!ReferenceEquals(writer,expectedWriter) || accountId!=expectedAccountId || profileIntent is null ||
                !closing || active || disposal is not {IsCompleted:true} ||
                notificationRetirement?.Producer is not {IsCompleted:true})return false;
        return !ProfileMutationDomain.HasOriginalRetirementDebt(profileIntent);
    }

    // A long-running bridge retains one operation across provider read and
    // local commit. Its nested store calls verify that same active operation
    // rather than attempting a second, non-reentrant retain.
    public void RequireRetainedOperation(ProviderAccountWriter expectedWriter, string expectedAccountId)
    {
        lock (gate)
        {
            RequireOwner(expectedWriter, expectedAccountId);
            if (!active)
                throw new InvalidOperationException("The account writer operation is not retained.");
        }
    }

    public IDisposable RetainOperation(ProviderAccountWriter expectedWriter, string expectedAccountId)
    {
        lock (gate)
        {
            RequireOwner(expectedWriter, expectedAccountId);
            if (active) throw new InvalidOperationException("Concurrent or nested provider operations cannot share an account writer.");
            var operation = new Operation(this);
            var execution = profileIntent?.EnterExecution();
            operation.ActualExecution = execution;
            active = true;
            return operation;
        }
    }

    private sealed class Operation(ProviderAccountWriterLease owner) : IDisposable
    {
        internal IProfileMutationExecution? ActualExecution;
        private ProviderAccountWriterLease? current = owner;
        public void Dispose()
        {
            var lease = Interlocked.Exchange(ref current, null);
            if (lease is null) return;
            lock (lease.gate)
            {
                lease.active = false;
                if (lease.closing) lease.settled.TrySetResult();
            }
            ActualExecution?.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (profileIntent is not null) ProfileMutationDomain.RequireNotCurrentExecution(profileIntent);
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (disposal is not null) return new ValueTask(disposal);
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = true;
            if (!active) settled.TrySetResult();
            disposal = admitted.Task;
        }
        if(notificationRetirement is { } observed)
        {
            var actual=CompleteDisposeAsync(admitted,observed.Start);
            observed.Publish(actual);
        }
        else _ = CompleteDisposeAsync(admitted); // Original unarmed behavior.
        return new ValueTask(admitted.Task);
    }

    private async Task CompleteDisposeAsync(TaskCompletionSource completion,Task? originalNotificationStart=null)
    {
        if(originalNotificationStart is not null)await originalNotificationStart.ConfigureAwait(false);
        try { await DisposeCoreAsync().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task DisposeCoreAsync()
    {
        await settled.Task;
        if (profileIntent is null) { await stream.DisposeAsync(); return; }
        Exception? first = null;
        try { await profileIntent.DrainAsync().ConfigureAwait(false); }
        catch (Exception error) { first = error; profileIntent.RecordRetirementFailure(error); }
        try { if (physical is null) await stream.DisposeAsync().ConfigureAwait(false);
            else await physical.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= profileIntent.FirstFailure ?? error; profileIntent.RecordRetirementFailure(error); }
        try { await profileIntent.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= profileIntent.FirstFailure ?? error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
