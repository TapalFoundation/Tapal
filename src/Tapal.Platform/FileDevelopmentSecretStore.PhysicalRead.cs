using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class FileDevelopmentSecretStore
{
    private const int MaximumSelectedPhysicalReads = 64;
    private readonly object selectedPhysicalReadGate = new();
    private readonly HashSet<PlatformSecretReadOperation> selectedPhysicalReads = new();

    internal PlatformSecretReadOperation ReservePhysicalRead(string name) => ReservePhysicalRead(name, null);

    internal PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new PlatformNotSupportedException("The fixed secret registry has no qualified selected transaction owner.");
        lock (selectedPhysicalReadGate)
        {
            if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The file selected secret read limit is held.");
            var actual = new PlatformSecretReadOperation(name, ReadPhysicalSecretAsync, ConfirmPhysicalReadRetirement, mutableBudget);
            selectedPhysicalReads.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalReadRetirement(PlatformSecretReadOperation actual, Task retained)
    {
        lock (selectedPhysicalReadGate)
        {
            actual.RequireActualProviderRetirement(retained);
            if (!selectedPhysicalReads.Contains(actual))
                throw new InvalidOperationException("The actual file secret retirement is unconfirmed.");
            selectedPhysicalReads.Remove(actual);
        }
    }

    private async Task<string?> ReadPhysicalSecretAsync(PlatformSecretReadOperation operation,
        string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nameBytes = operation.Reserve(ClearPhysicalSecretNameBytes);
        operation.ReserveMutableByteDestination(Encoding.UTF8.GetByteCount(name));
        operation.ReserveMutableControls(checked(16384L + 16L * Encoding.UTF8.GetByteCount(name) + 4L * rootDirectory.Length), 32);
        nameBytes.Bytes = Encoding.UTF8.GetBytes(name);
        var path = PathForUtf8Bytes(nameBytes.Bytes);
        try
        {
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            cancellationToken.ThrowIfCancellationRequested();
            // Each typed holder is strongly captured by its real slot before
            // its factory runs. A reader failure keeps the underlying file held.
            var readerOwner = new PhysicalSecretReader();
            var readerRetirement = operation.Reserve(_ => readerOwner.Retire());
            var fileOwner = new PhysicalSecretFile();
            operation.Reserve(_ => fileOwner.Retire(), readerRetirement);
            fileOwner.Stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            readerOwner.Reader = new StreamReader(fileOwner.Stream, encoding,
                detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
            cancellationToken.ThrowIfCancellationRequested();
            var charactersOwner = new PhysicalSecretCharacters();
            operation.Reserve(_ => charactersOwner.Retire());
            var capacity = readerOwner.Reader.CurrentEncoding.GetMaxCharCount(4096);
            PhysicalSecretText? textOwner = null;
            if (operation.HasMutableCompletion)
            {
                operation.ReserveMutableCharacterDestination(capacity);
                charactersOwner.ExplicitlyOwned = true;
                charactersOwner.Characters = new char[capacity];
            }
            else
            {
                charactersOwner.Pool = ArrayPool<char>.Shared;
                charactersOwner.Characters = charactersOwner.Pool.Rent(capacity);
                textOwner = new PhysicalSecretText();
                operation.Reserve(_ => textOwner.Retire());
                textOwner.Builder = new StringBuilder();
            }
            while (true)
            {
                int read = await readerOwner.Reader.ReadAsync(
                    new Memory<char>(charactersOwner.Characters), cancellationToken).ConfigureAwait(false);
                if (read == 0) return operation.HasMutableCompletion
                    ? operation.CompleteCollectedMutableSecret() : textOwner!.Builder!.ToString();
                if (operation.HasMutableCompletion)
                    operation.AppendMutableSecretCharacters(charactersOwner.Characters.AsSpan(0, read));
                else textOwner!.Builder!.Append(charactersOwner.Characters, 0, read);
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        // Cleanup starts only after the actual read producer observes its A.
        // The receiving loan joins the operation's cached physical retirement.
    }

    private static void ClearPhysicalSecretNameBytes(PlatformSecretReadOperation.Resource actual)
    {
        if (actual.Bytes is not null) CryptographicOperations.ZeroMemory(actual.Bytes);
    }

    private sealed class PhysicalSecretReader
    {
        internal StreamReader? Reader;

        internal void Retire()
        {
            Reader?.Dispose();
            Reader = null;
        }
    }

    private sealed class PhysicalSecretFile
    {
        internal FileStream? Stream;

        internal void Retire()
        {
            Stream?.Dispose();
            Stream = null;
        }
    }

    private sealed class PhysicalSecretCharacters
    {
        internal ArrayPool<char>? Pool;
        internal char[]? Characters;
        internal bool ExplicitlyOwned;

        internal void Retire()
        {
            if (Characters is null) return;
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(Characters.AsSpan()));
            if (Pool is { } actualPool) actualPool.Return(Characters);
            else if (!ExplicitlyOwned)
                throw new InvalidOperationException("The actual character buffer pool is unconfirmed.");
            Characters = null;
            Pool = null;
        }
    }

    private sealed class PhysicalSecretText
    {
        internal StringBuilder? Builder;

        internal void Retire()
        {
            // StringBuilder, reader/file internals and returned immutable text
            // cannot be securely wiped through their public framework APIs.
            Builder = null;
        }
    }
}
