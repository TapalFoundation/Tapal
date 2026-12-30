using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

public sealed partial class FileDevelopmentSecretStore
{
    private readonly object physicalCreationGate = new();
    private readonly HashSet<PlatformSecretCreationOperation> physicalCreations = new();

    internal PlatformSecretCreationOperation ReservePhysicalCreation(string name)
    {
        DesktopSecretCreationLock.RequirePhysicalPlatform();
        lock (physicalCreationGate)
        {
            if (physicalCreations.Count == 64) throw new InvalidOperationException("The file selected creation limit is held.");
            var actual = new PlatformSecretCreationOperation(name, CreatePhysicalSecretAsync, ConfirmPhysicalCreation);
            physicalCreations.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalCreation(PlatformSecretCreationOperation actual)
    {
        lock (physicalCreationGate)
            if (!physicalCreations.Remove(actual)) throw new InvalidOperationException("The actual file creation owner is unconfirmed.");
    }

    private async Task<string> CreatePhysicalSecretAsync(PlatformSecretCreationOperation operation,
        string name, string candidate, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        var actualLock = new DesktopSecretCreationLock.PhysicalLock(operation,
            "file", string.Empty, name, Path.Combine(rootDirectory, ".creation-locks"));
        operation.RetainActual(actualLock, lower: true);
        await actualLock.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var receiver = new CreationReadReceiver();
        var read = operation.Reserve(_ => receiver.Actual is null ? ValueTask.CompletedTask : receiver.Actual.DisposeAsync());
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (selectedPhysicalReadGate)
        {
            if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The file selected secret read limit is held.");
            receiver.Actual = new PlatformSecretReadOperation(name, async (actual, accountName, token) =>
            {
                var value = await ReadPhysicalSecretAsync(actual, accountName, token).ConfigureAwait(false);
                if (value is not null) operation.ObserveProduced(value);
                return value;
            }, ConfirmPhysicalReadRetirement);
            selectedPhysicalReads.Add(receiver.Actual);
        }
        Exception? first = null;
        string? existing = null;
        try { existing = await receiver.Actual.ReadAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
        try { await read.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { operation.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (existing is not null) return existing;
        await WritePhysicalSecretAsync(operation, name, candidate, cancellationToken).ConfigureAwait(false);
        return candidate;
    }

    private async Task WritePhysicalSecretAsync(PlatformSecretCreationOperation operation,
        string name, string candidate, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        EnsurePrivateDirectory();
        var nameBytes = operation.Reserve(DesktopSecretCreationLock.ClearBytes);
        nameBytes.Bytes = new byte[Encoding.UTF8.GetByteCount(name)];
        Encoding.UTF8.GetBytes(name, nameBytes.Bytes);
        var path = PathForUtf8Bytes(nameBytes.Bytes);
        var state = new PhysicalTemporaryState($"{path}.{Guid.NewGuid():N}.tmp");
        var io = new PhysicalFileIo();
        var ioBarrier = operation.Reserve(_ => io.DisposeAsync());
        var writer = operation.Reserve(async actual =>
        {
            if (actual.Actual is StreamWriter value) await value.DisposeAsync().ConfigureAwait(false);
        }, ioBarrier);
        var file = operation.Reserve(async actual =>
        {
            if (actual.Actual is FileStream value) await value.DisposeAsync().ConfigureAwait(false);
        }, writer);
        var borrowedHandle = operation.Reserve(actual =>
        {
            ((SafeFileHandle?)actual.Actual)?.Dispose(); return ValueTask.CompletedTask;
        }, file);
        state.Native = new DesktopSecretCreationLock.NativeFile(Path.GetFullPath(state.Path),
            writeOnly: true, createNew: true, writeThrough: true, prerequisite: borrowedHandle);
        var native = operation.RetainActual(state.Native);
        var publication = operation.Reserve(_ => ValueTask.CompletedTask, native);
        var temporary = operation.Reserve(_ =>
        {
            // The original path is cleaned only after its actual native/stream
            // custody joins. No failed constructor's null value grants deletion.
            if (!state.Published && state.Native.ActualCreated) File.Delete(state.Path);
            return ValueTask.CompletedTask;
        }, publication);
        var earlyRetirement = new[] { writer, file, borrowedHandle, native };
        Exception? first = null;
        try
        {
            state.Native.Open();
            var actualHandle = borrowedHandle.ProduceManaged(state.Native.BorrowActualHandle);
            var actualFile = file.ProduceSdk(() => new FileStream(actualHandle, FileAccess.Write, bufferSize: 4096, isAsync: OperatingSystem.IsWindows()));
            var actualWriter = writer.ProduceManaged(() => new StreamWriter(actualFile,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true));
            await RunPhysicalFileTaskAsync(operation, io, () => actualWriter.WriteAsync(candidate.AsMemory(), cancellationToken)).ConfigureAwait(false);
            await RunPhysicalFileTaskAsync(operation, io, () => actualWriter.FlushAsync(cancellationToken)).ConfigureAwait(false);
            await RunPhysicalFileTaskAsync(operation, io, () => actualFile.FlushAsync(cancellationToken)).ConfigureAwait(false);
            actualFile.Flush(flushToDisk: true);
        }
        catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
        foreach (var actual in earlyRetirement)
            try { await actual.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { operation.RecordRetirementFailure(error); first ??= error; }
        if (first is null)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                publication.ProduceSdk(() =>
                {
                    File.Move(state.Path, path, overwrite: false);
                    state.Published = true;
                    operation.ObserveProduced(candidate);
                    return state;
                });
            }
            catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
        }
        try { await temporary.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            // Keep the ordinary ignored cleanup classes in the public source.
            // Selected cleanup remains actual B and keeps the exact path/lock.
            operation.RecordRetirementFailure(error); first ??= error;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static async Task RunPhysicalFileTaskAsync(PlatformSecretCreationOperation operation, PhysicalFileIo io, Func<Task> actualFactory)
    {
        var actual = operation.Reserve(async resource =>
        {
            if (resource.Actual is Task running)
                try { await running.ConfigureAwait(false); } catch (Exception) { /* Historical task body A; stream/native closes remain separate. */ }
        });
        io.Retain(actual); // before SDK task/IO factory starts
        var task = actual.ProduceSdk(actualFactory);
        try { await task.ConfigureAwait(false); }
        catch (Exception error) { operation.RecordBodyFailure(error); throw; }
    }

    private sealed class CreationReadReceiver { internal PlatformSecretReadOperation? Actual; }
    private sealed class PhysicalFileIo : IAsyncDisposable
    {
        private readonly PlatformSecretCreationOperation.Resource?[] actual = new PlatformSecretCreationOperation.Resource?[3];
        private int count;

        internal void Retain(PlatformSecretCreationOperation.Resource resource)
        {
            if (count == actual.Length) throw new InvalidOperationException("The actual temporary file IO roster is full.");
            actual[count++] = resource;
        }

        public async ValueTask DisposeAsync()
        {
            Exception? first = null;
            for (var index = count - 1; index >= 0; index--)
                try { await actual[index]!.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
    private sealed class PhysicalTemporaryState(string path)
    {
        internal readonly string Path = path;
        internal DesktopSecretCreationLock.NativeFile Native = null!;
        internal bool Published;
    }
}
