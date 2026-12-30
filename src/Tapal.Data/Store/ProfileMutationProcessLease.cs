using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Data.Store;

// A cooperating-process protocol. It does not cover older clients, arbitrary
// SQLite tools, hard-link aliases or replacement of a control file while in use.
// Control files are never deleted. The retained descriptors, not their paths,
// supply actual exclusion through retirement.
internal sealed class ProfileMutationProcessLease : IAsyncDisposable
{
    private const int Shared = 1, Exclusive = 2, NonBlocking = 4;
    private static readonly object resourceGate = new();
    private static readonly HashSet<Resource> resources = new(ReferenceEqualityComparer.Instance);
    private sealed class Resource
    {
        internal FileStream? Actual;
        internal Exception? RetirementFailure;
        internal TaskCompletionSource? Retirement;
    }
    private static Resource ReserveResource()
    {
        lock (resourceGate)
        {
            if (resources.Count >= 1024) throw new IOException("The process exclusion resource budget is full.");
            var owner = new Resource(); resources.Add(owner); return owner;
        }
    }
    private static void Retire(FileStream actual)
    {
        Resource owner; TaskCompletionSource admitted;
        lock (resourceGate)
        {
            owner = resources.Single(x => ReferenceEquals(x.Actual, actual));
            if (owner.Retirement is { } existing)
            {
                if (!existing.Task.IsCompleted)
                    throw new InvalidOperationException("The exact protocol retirement is still running.");
                existing.Task.GetAwaiter().GetResult(); return;
            }
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); owner.Retirement = admitted;
        }
        try { actual.Dispose(); lock (resourceGate) resources.Remove(owner); admitted.TrySetResult(); }
        catch (Exception error) { owner.RetirementFailure = error; admitted.TrySetException(error); throw; }
    }
    private static Task RetireAsync(FileStream actual)
    {
        Resource owner; TaskCompletionSource admitted;
        lock (resourceGate)
        {
            owner = resources.Single(x => ReferenceEquals(x.Actual, actual));
            if (owner.Retirement is { } existing) return existing.Task;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); owner.Retirement = admitted;
        }
        _ = CompleteRetirementAsync(actual, owner, admitted); return admitted.Task;
    }
    private static async Task CompleteRetirementAsync(FileStream actual, Resource owner, TaskCompletionSource completion)
    {
        try
        {
            await actual.DisposeAsync().ConfigureAwait(false);
            lock (resourceGate) resources.Remove(owner);
            completion.TrySetResult();
        }
        catch (Exception error) { owner.RetirementFailure = error; completion.TrySetException(error); }
    }
    private readonly FileStream applicationIo;
    private readonly FileStream profile;
    private Task? close;
    private readonly object gate = new();
    private ProfileMutationProcessLease(FileStream applicationIo, FileStream profile)
    { this.applicationIo = applicationIo; this.profile = profile; }

    internal bool IsHeld => !applicationIo.SafeFileHandle.IsClosed && !profile.SafeFileHandle.IsClosed;

    internal static async Task ProvisionAsync(string applicationRoot, string profileRoot,
        CancellationToken cancellationToken)
    {
        FileStream? application = null, profile = null; Exception? first = null;
        var retirement = new List<Exception>();
        try
        {
            application = await OpenAsync(applicationRoot, "application-io", exclusive: true,
                create: true, cancellationToken).ConfigureAwait(false);
            profile = await OpenAsync(profileRoot, "profile", exclusive: true,
                create: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (profile is not null) try { await RetireAsync(profile).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; retirement.Add(error); }
            if (application is not null) try { await RetireAsync(application).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; retirement.Add(error); }
        }
        if (retirement.Count != 0) throw new ProfileMutationRetirementException(first!, retirement);
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    internal static async Task<ProfileMutationProcessLease> AcquireAsync(string applicationRoot,
        string profileRoot, bool exclusive, CancellationToken cancellationToken)
    {
        FileStream? application = null, profile = null; Exception? first = null;
        var retirement = new List<Exception>();
        try
        {
            application = await OpenAsync(applicationRoot, "application-io", exclusive,
                create: false, cancellationToken).ConfigureAwait(false);
            profile = await OpenAsync(profileRoot, "profile", exclusive,
                create: false, cancellationToken).ConfigureAwait(false);
            return new ProfileMutationProcessLease(application, profile);
        }
        catch (Exception error) { first = error; }
        if (profile is not null) try { await RetireAsync(profile).ConfigureAwait(false); }
            catch (Exception error) { retirement.Add(error); }
        if (application is not null) try { await RetireAsync(application).ConfigureAwait(false); }
            catch (Exception error) { retirement.Add(error); }
        if (retirement.Count != 0) throw new ProfileMutationRetirementException(first!, retirement);
        ExceptionDispatchInfo.Capture(first!).Throw(); throw first!;
    }

    internal static ProfileMutationProcessLease? TryAcquire(string applicationRoot, string profileRoot)
    {
        FileStream? application = null, profile = null;
        try
        {
            application = TryOpen(applicationRoot, "application-io", exclusive: false, create: false);
            if (application is null) return null;
            profile = TryOpen(profileRoot, "profile", exclusive: false, create: false);
            if (profile is null) { Retire(application); return null; }
            return new ProfileMutationProcessLease(application, profile);
        }
        catch (Exception first)
        {
            var retirement = new List<Exception>();
            if (profile is not null) try { Retire(profile); } catch (Exception error) { retirement.Add(error); }
            if (application is not null) try { Retire(application); } catch (Exception error) { retirement.Add(error); }
            if (retirement.Count != 0) throw new ProfileMutationRetirementException(first, retirement);
            ExceptionDispatchInfo.Capture(first).Throw(); throw;
        }
    }

    private static async Task<FileStream> OpenAsync(string root, string purpose,
        bool exclusive, bool create, CancellationToken cancellationToken,
        Action<FileStream>? retainActual = null, Action<FileStream>? confirmRetired = null)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actual = TryOpen(root, purpose, exclusive, create, retainActual, confirmRetired);
            if (actual is not null) return actual;
            if (started.Elapsed >= TimeSpan.FromSeconds(30))
                throw new TimeoutException("The profile mutation ownership is busy.");
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    private static FileStream? TryOpen(string root, string purpose, bool exclusive, bool create,
        Action<FileStream>? retainActual = null, Action<FileStream>? confirmRetired = null)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ||
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new PlatformNotSupportedException("Profile mutation exclusion is unavailable.");
        var directory = Path.GetFullPath(root);
        RequireDirectory(directory);
        var path = Path.Combine(directory, ".tapal-profile-mutation." + purpose + ".v1.lock");
        RequireControl(path, allowMissing: create);
        var expected = Encoding.ASCII.GetBytes("TAPAL-MUTATION-1\n" + purpose + "\n");
        FileStream? stream = null;
        var owner = ReserveResource();
        try
        {
            var options = new FileStreamOptions
            {
                Mode = create ? FileMode.OpenOrCreate : FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = OperatingSystem.IsWindows() ? (exclusive ? FileShare.None : FileShare.ReadWrite) : FileShare.ReadWrite,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough, BufferSize = 1
            };
            if (create && !OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            stream = new FileStream(path, options);
            owner.Actual = stream; // retained before native/header callbacks
            retainActual?.Invoke(stream);
            if (!OperatingSystem.IsWindows())
            {
                var flags = (exclusive ? Exclusive : Shared) | NonBlocking;
                var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                    ? FlockAppleMobile(stream.SafeFileHandle, flags) : FlockUnix(stream.SafeFileHandle, flags);
                if (result != 0) throw new IOException("Profile mutation exclusion is busy.", Marshal.GetLastPInvokeError());
            }
            RequireDirectory(directory); RequireControl(path, allowMissing: false);
            if (create && stream.Length == 0)
            {
                stream.Write(expected); stream.Flush(flushToDisk: true);
            }
            if (stream.Length != expected.Length) throw new InvalidDataException("The mutation protocol header is invalid.");
            var actual = new byte[expected.Length];
            try
            {
                stream.Position = 0; stream.ReadExactly(actual);
                if (!actual.AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("The mutation protocol purpose or version is unsupported.");
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(actual); }
            return stream;
        }
        catch (Exception error)
        {
            // Contention may be retried only after confirmed retirement. If
            // retirement fails, keep the raw acquisition error and stop retrying.
            if (stream is not null)
                try { Retire(stream); confirmRetired?.Invoke(stream); }
                catch (Exception cleanup) { throw new ProfileMutationRetirementException(error, new[] { cleanup }); }
            if (error is IOException io && IsContention(io)) return null;
            ExceptionDispatchInfo.Capture(error).Throw(); throw;
        }
        finally
        {
            if (stream is null) lock (resourceGate) resources.Remove(owner);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(expected);
        }
    }

    // Independently configured root creators own this object before the first
    // descriptor/native callback. It is not issued from a selected-store roster.
    internal sealed class RootControl : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly string root, purpose;
        private readonly RootControl? application;
        private FileStream? actual;
        private Task? acquisition, close;

        internal RootControl(string root, RootControl? actualApplication = null)
        {
            this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); application = actualApplication;
            purpose = application is null ? "application-io" : "profile";
            if (application is not null &&
                !this.root.StartsWith(application.root + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("The profile control is outside its configured application root.");
        }

        internal bool IsExactHeldProfileControl(string expectedProfileRoot, RootControl expectedApplication)
        {
            if (!ReferenceEquals(application, expectedApplication) || purpose != "profile" ||
                !string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedProfileRoot)),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            try { expectedApplication.RequireHeld(); RequireHeld(); return true; }
            catch (InvalidOperationException) { return false; }
        }

        internal void RequireHeld()
        {
            lock (resourceGate)
                if (actual is not { } file || file.SafeFileHandle.IsClosed ||
                    !resources.Any(owner => ReferenceEquals(owner.Actual, file) && owner.Retirement is null))
                    throw new InvalidOperationException("The actual application/profile control is no longer held.");
        }

        internal Task AcquireAsync(bool exclusive, bool allowProvision, CancellationToken token)
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (close is not null) throw new InvalidOperationException("Root control admission is closed.");
                if (acquisition is not null) return acquisition;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                acquisition = admitted.Task;
            }
            _ = AcquireActualAsync(exclusive, allowProvision, token, admitted);
            return admitted.Task;
        }

        private async Task AcquireActualAsync(bool exclusive, bool allowProvision, CancellationToken token,
            TaskCompletionSource completion)
        {
            try
            {
                application?.RequireHeld();
                var path = Path.Combine(root, ".tapal-profile-mutation." + purpose + ".v1.lock");
                if (allowProvision && !File.Exists(path))
                {
                    await OpenAsync(root, purpose, true, true, token, RetainActual, ConfirmRetired).ConfigureAwait(false);
                    await RetireAsync(actual!).ConfigureAwait(false);
                    ConfirmRetired(actual!);
                }
                await OpenAsync(root, purpose, exclusive, false, token, RetainActual, ConfirmRetired).ConfigureAwait(false);
                application?.RequireHeld();
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }

        private void RetainActual(FileStream file)
        {
            lock (gate)
            {
                if (actual is not null) throw new InvalidOperationException("A root control already retains an actual descriptor.");
                actual = file;
            }
        }
        private void ConfirmRetired(FileStream file)
        {
            lock (gate)
            {
                if (!ReferenceEquals(actual, file)) throw new InvalidOperationException("A different control cannot be retired.");
                actual = null; // called only after the real cached retirement succeeded
            }
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted; Task? producer;
            lock (gate)
            {
                if (close is not null) return new(close);
                producer = acquisition;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
            }
            _ = CloseActualAsync(producer, admitted); return new(admitted.Task);
        }
        private async Task CloseActualAsync(Task? producer, TaskCompletionSource completion)
        {
            try
            {
                if (producer is not null) try { await producer.ConfigureAwait(false); }
                    catch (Exception) { /* Acquisition A does not confirm or erase actual retirement debt. */ }
                if (actual is { } file) { await RetireAsync(file).ConfigureAwait(false); ConfirmRetired(file); }
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
    }

    private static void RequireDirectory(string directory)
    {
        if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null ||
            (File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("The mutation ownership directory is unavailable or linked.");
    }

    private static void RequireControl(string path, bool allowMissing)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new IOException("A mutation control cannot be linked.");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The mutation control is not a regular file.");
        }
        catch (FileNotFoundException) when (allowMissing) { }
    }

    private static bool IsContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ? code == 35 : code == 11;
    }

    internal void DisposeSynchronously()
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null)
            {
                if (!close.IsCompleted) throw new InvalidOperationException("Asynchronous exclusion retirement is running.");
                close.GetAwaiter().GetResult(); return;
            }
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
        }
        Exception? first = null;
        try { Retire(profile); } catch (Exception error) { first = error; }
        try { Retire(applicationIo); } catch (Exception error) { first ??= error; }
        if (first is null) admitted.TrySetResult(); else admitted.TrySetException(first);
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null) return new ValueTask(close);
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
        }
        _ = CompleteCloseAsync(admitted); return new ValueTask(admitted.Task);
    }
    private async Task CompleteCloseAsync(TaskCompletionSource completion)
    {
        try { await CloseAsync().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }
    private async Task CloseAsync()
    {
        Exception? first = null;
        try { await RetireAsync(profile).ConfigureAwait(false); } catch (Exception error) { first = error; }
        try { await RetireAsync(applicationIo).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockUnix(SafeFileHandle file, int operation);
    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockAppleMobile(SafeFileHandle file, int operation);
}

internal sealed class ProfileMutationRetirementException(Exception first, IReadOnlyList<Exception> retirements)
    : IOException("Mutation ownership retirement is uncertain.", first)
{
    internal IReadOnlyList<Exception> RetirementFailures { get; } = retirements;
}
