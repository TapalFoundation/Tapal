using Tapal.Data.Store;

namespace Tapal.App.Services;

// Borrows only a privately verified live execution's physical custody. This
// scope cannot admit a writer or create capture/restore authority.
internal sealed class ProfileDocumentPhysicalScope<T> : IDisposable, IAsyncDisposable where T : class, IDisposable
{
    private readonly ProfilePhysicalResourceScope<T>? resource;
    private Exception? resourceBodyFailure;
    private readonly T? adopted;
    private readonly IAsyncDisposable? adoptedRetirement;
    private Exception? adoptedBodyFailure;
    private readonly ProfilePhysicalResourceLoan? loan;
    private ProfileDocumentPhysicalScope(ProfilePhysicalResourceLoan? loan, Action? beforePhysicalRetirement)
    {
        this.loan = loan;
        resource = ProfilePhysicalResourceScope<T>.CreateDocumentFactorySlot(
            beforePhysicalRetirement, ObserveResourceRetirementFailure);
    }
    private ProfileDocumentPhysicalScope(T actual, ProfilePhysicalResourceLoan loan)
    {
        adopted = actual; this.loan = loan;
        adoptedRetirement = actual as IAsyncDisposable ??
            throw new InvalidOperationException("The already retained resource has no asynchronous retirement API.");
    }
    internal T Actual => adopted ?? resource?.DocumentActual ?? throw new InvalidOperationException("The physical resource is not established.");
    internal static ProfileDocumentPhysicalScope<T> FromAlreadyRetained(T actual, ProfilePhysicalResourceLoan loan)
        => new(actual, loan);

    internal static ProfileDocumentPhysicalScope<T> ReserveFactory(Action? beforePhysicalRetirement = null)
    {
        var loan = ProfileMutationDomain.CurrentPhysicalResources;
        var scope = new ProfileDocumentPhysicalScope<T>(loan, beforePhysicalRetirement);
        loan?.Retain(scope.resource!.ActualPhysicalOwner); // exact loan owns the canonical slot before native/file/helper creation
        return scope;
    }

    internal void EstablishActual(T actual)
    {
        if (resource is null)
            throw new InvalidOperationException("The document physical factory slot is already established.");
        resource.EstablishDocumentActual(actual);
    }

    internal static ProfileDocumentPhysicalScope<T> Acquire(Func<T> actualProducer, Action? beforePhysicalRetirement = null)
    {
        var scope = ReserveFactory(beforePhysicalRetirement);
        try { scope.EstablishActual(actualProducer()); }
        catch (Exception body)
        {
            // Constructor failure returned no native owner. Preserve that A if
            // retiring the reserved empty slot has an independent admission B.
            scope.RecordBodyFailure(body);
            if (scope.loan is not null)
            {
                try { scope.loan.RetireSynchronously(scope.resource!.ActualPhysicalOwner); }
                catch (Exception retirement)
                {
                    ProfileMutationDomain.RecordCurrentBodyFailure(body);
                    scope.loan.RecordRetirementFailure(retirement);
                    // Stop contention-filter retries. The encompassing actual
                    // writer still reports its raw first A and holds the real B.
                    throw new InvalidOperationException("The reserved document resource could not retire.", body);
                }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body).Throw(); throw;
        }
        return scope;
    }

    internal void RecordBodyFailure(Exception error)
    {
        if (resource is not null) resourceBodyFailure ??= error;
        else adoptedBodyFailure ??= error;
    }

    internal async Task CloseFailedAcquisitionAsync(Exception body, bool ordinaryCleanupWasIgnored = false)
    {
        RecordBodyFailure(body);
        try { await DisposeActualAsync().ConfigureAwait(false); }
        catch when (loan is null && ordinaryCleanupWasIgnored) { }
        catch (Exception retirement) when (loan is not null)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(body);
            loan.RecordRetirementFailure(retirement);
            // This distinct hold cannot be mistaken for another lock-contention
            // retry. The real loan already retains the first body and close debt.
            throw new InvalidOperationException("The actual document resource could not retire.", body);
        }
    }

    private Exception? FirstBodyFailure => resourceBodyFailure ?? adoptedBodyFailure;

    private void ObserveResourceRetirementFailure()
    {
        // Publish this same scope's first body error before the selected loan
        // records the independent physical retirement failure.
        if (loan is not null && resourceBodyFailure is { } body)
            ProfileMutationDomain.RecordCurrentBodyFailure(body);
    }

    private void DisposeActual()
    {
        if (adoptedRetirement is not null)
        {
            if (adoptedBodyFailure is { } body) ProfileMutationDomain.RecordCurrentBodyFailure(body);
            loan!.RetireSynchronously(adoptedRetirement);
        }
        else if (loan is null) resource!.DisposeDocumentOrdinary();
        else loan.RetireSynchronously(resource!.ActualPhysicalOwner);
    }

    private ValueTask DisposeActualAsync()
    {
        if (adoptedRetirement is not null)
        {
            if (adoptedBodyFailure is { } body) ProfileMutationDomain.RecordCurrentBodyFailure(body);
            return new ValueTask(loan!.RetireAsync(adoptedRetirement));
        }
        return loan is null ? resource!.DisposeDocumentOrdinaryAsync()
            : new ValueTask(loan.RetireAsync(resource!.ActualPhysicalOwner));
    }

    public void Dispose()
    {
        try { DisposeActual(); }
        catch (Exception retirement) when (loan is not null && FirstBodyFailure is not null)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(FirstBodyFailure);
            loan.RecordRetirementFailure(retirement);
            // Using cleanup preserves this scope's A; exact loan custody holds B,
            // including a failed retirement admission before native Dispose began.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await DisposeActualAsync().ConfigureAwait(false); }
        catch (Exception retirement) when (loan is not null && FirstBodyFailure is not null)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(FirstBodyFailure);
            loan.RecordRetirementFailure(retirement);
            // Using cleanup preserves this scope's A; exact loan custody holds B,
            // including a failed retirement admission before native Dispose began.
        }
    }


}

internal static class ProfileDocumentPhysicalFile
{
    internal static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken token, ProfileDocumentBufferScope? returnedBufferOwner = null)
        => ProfileMutationDomain.CurrentPhysicalResources is null
            ? File.ReadAllBytesAsync(path, token) : ReadSelectedBytesAsync(path, token, returnedBufferOwner);

    internal static Task<string> ReadAllTextAsync(string path, CancellationToken token)
        => ProfileMutationDomain.CurrentPhysicalResources is null
            ? File.ReadAllTextAsync(path, token) : ReadSelectedTextAsync(path, token);

    internal static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken token)
        => ProfileMutationDomain.CurrentPhysicalResources is null
            ? File.WriteAllBytesAsync(path, bytes, token) : WriteSelectedBytesAsync(path, bytes, token);

    internal static Task WriteAllTextAsync(string path, string text, CancellationToken token)
        => ProfileMutationDomain.CurrentPhysicalResources is null
            ? File.WriteAllTextAsync(path, text, token) : WriteSelectedTextAsync(path, text, token);

    private static async Task WriteSelectedBytesAsync(string path, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var file = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
            new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        try { await file.Actual.WriteAsync(bytes, token).ConfigureAwait(false); }
        catch (Exception body) { file.RecordBodyFailure(body); throw; }
    }

    private static async Task WriteSelectedTextAsync(string path, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            bytes = buffers is null ? new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text)
                : buffers.Produce(() => new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
            await WriteSelectedBytesAsync(path, bytes, token).ConfigureAwait(false);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally
        {
            if (bytes is not null)
            {
                if (buffers is null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
                else buffers.Clear(bytes);
            }
        }
    }

    private static async Task<byte[]> ReadSelectedBytesAsync(string path, CancellationToken token, ProfileDocumentBufferScope? returnedBufferOwner)
    {
        token.ThrowIfCancellationRequested();
        await using var file = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        try
        {
            using var output = ProfileDocumentPhysicalScope<SelectedReadMemory>.Acquire(() => new SelectedReadMemory());
            try
            {
                output.Actual.Create();
                await file.Actual.CopyToAsync(output.Actual.Stream, token).ConfigureAwait(false);
                return returnedBufferOwner is null ? output.Actual.Stream.ToArray()
                    : returnedBufferOwner.Produce(() => output.Actual.Stream.ToArray());
            }
            catch (Exception body) { output.RecordBodyFailure(body); returnedBufferOwner?.RecordBodyFailure(body); throw; }
        }
        catch (Exception body) { file.RecordBodyFailure(body); throw; }
    }

    private static async Task<string> ReadSelectedTextAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var file = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        try
        {
            // Match the existing ordinary UTF8/BOM reader behavior. Pure capture
            // separately uses strict raw byte parsing and never this normal reader.
            using var reader = ProfileDocumentPhysicalScope<StreamReader>.Acquire(() =>
                new StreamReader(file.Actual, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                    bufferSize: 1_024, leaveOpen: true));
            try { return await reader.Actual.ReadToEndAsync(token).ConfigureAwait(false); }
            catch (Exception body) { reader.RecordBodyFailure(body); throw; }
        }
        catch (Exception body) { file.RecordBodyFailure(body); throw; }
    }
    private sealed class SelectedReadMemory : IDisposable
    {
        private MemoryStream? stream;
        private byte[]? backing;
        internal MemoryStream Stream => stream ?? throw new InvalidOperationException("The actual read memory stream is not established.");
        internal void Create() => stream = new MemoryStream();
        public void Dispose()
        {
            if (stream is null) return;
            backing ??= stream.GetBuffer(); // retain the actual backing array before zero begins
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(backing);
            stream.Dispose(); // uncertain zero retains both array and stream
            backing = null; stream = null;
        }
    }

}
