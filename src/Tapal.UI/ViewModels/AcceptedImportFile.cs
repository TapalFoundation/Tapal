using System.Globalization;
using System.Runtime.ExceptionServices;
using Avalonia.Platform.Storage;

namespace Tapal.App.ViewModels;

internal enum AcceptedImportFileFormat { Eml, Mbox, VCard }

internal enum AcceptedImportFileTakeResult
{
    Ready,
    StaleSelection,
    StaleSelectionCleanupFailed,
    IncompatibleFormat,
    AlreadyTaken
}

/// <summary>
/// Owns one picker-granted file while a selection is pending. The name is display
/// metadata, never a path or read authority. The caller transfers the grant to
/// this owner at construction and must not dispose or reuse that same item.
/// </summary>
internal sealed class AcceptedImportFile : IDisposable
{
    private IStorageFile? pendingFile;

    public AcceptedImportFile(IStorageFile file, long sourceGeneration)
    {
        ArgumentNullException.ThrowIfNull(file);
        var accepted = false;
        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sourceGeneration);
            var name = file.Name;
            var format = ClassifyName(name);
            Name = name;
            Format = format;
            SourceGeneration = sourceGeneration;
            pendingFile = file;
            accepted = true;
        }
        finally
        {
            if (!accepted)
            {
                try { file.Dispose(); }
                catch { /* Preserve the admission failure; the grant cannot be used. */ }
            }
        }
    }

    public string Name { get; }

    public AcceptedImportFileFormat Format { get; }

    public long SourceGeneration { get; }

    /// <summary>
    /// Moves the pending grant into one active import before its first await.
    /// A stale or incompatible command cannot open the file. Disposing a pending
    /// owner after a successful take cannot close the active import's grant.
    /// </summary>
    public AcceptedImportFileTakeResult TryTake(long currentGeneration,
        AcceptedImportFileFormat requestedFormat, out ActiveAcceptedImportFile? active)
    {
        active = null;
        if (currentGeneration != SourceGeneration)
        {
            // This owner's selection can never become current again. Retire its
            // grant now rather than relying on an unrelated later replacement.
            // A provider Dispose failure cannot turn a stale selection into an
            // untyped import failure. Dispose exchanges the grant first, so
            // cleanup is attempted at most once even when it throws.
            try
            {
                Dispose();
                return AcceptedImportFileTakeResult.StaleSelection;
            }
            catch (Exception)
            {
                return AcceptedImportFileTakeResult.StaleSelectionCleanupFailed;
            }
        }
        if (requestedFormat != Format) return AcceptedImportFileTakeResult.IncompatibleFormat;
        var file = Interlocked.Exchange(ref pendingFile, null);
        if (file is null) return AcceptedImportFileTakeResult.AlreadyTaken;
        try
        {
            active = new ActiveAcceptedImportFile(file, Name, Format, SourceGeneration);
            return AcceptedImportFileTakeResult.Ready;
        }
        catch
        {
            try { file.Dispose(); }
            catch { /* Preserve the transfer failure. */ }
            throw;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref pendingFile, null)?.Dispose();

    private static AcceptedImportFileFormat ClassifyName(string? name)
    {
        const int maximumNameCharacters = 4096;
        if (name is null || name.Length == 0 || name.Length > maximumNameCharacters ||
            string.IsNullOrWhiteSpace(name) ||
            !string.Equals(name, name.Trim(), StringComparison.Ordinal) ||
            name.EndsWith(".", StringComparison.Ordinal) ||
            HasUnsafeNameCharacter(name))
            throw new ArgumentException("The selected import file name is not safe for this route.", nameof(name));

        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".eml" => AcceptedImportFileFormat.Eml,
            ".mbox" or ".mbx" => AcceptedImportFileFormat.Mbox,
            ".vcf" or ".vcard" => AcceptedImportFileFormat.VCard,
            _ => throw new NotSupportedException("The selected import file type is not supported by this route.")
        };
    }

    private static bool HasUnsafeNameCharacter(string name)
    {
        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= name.Length || !char.IsLowSurrogate(name[index + 1]) ||
                    CharUnicodeInfo.GetUnicodeCategory(name, index) == UnicodeCategory.Format)
                    return true;
                index++; // Consume the valid low surrogate as part of this scalar.
                continue;
            }
            if (char.IsLowSurrogate(character) || char.IsControl(character) ||
                CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format ||
                character is '/' or '\\' or ':' or '|' or '?' or '*' or '<' or '>' or '"')
                return true;
        }
        return false;
    }
}

/// <summary>
/// Owns a taken grant and its one opened stream. Import readers borrow the
/// returned stream; they must not dispose it. The active import must await
/// disposal in its finally, after readers finish and any cancellation settles.
/// Disposal attempts both resources and surfaces the first cleanup exception.
/// A caller with an earlier import failure should preserve that primary failure
/// when its finally also observes a cleanup failure; plain await using can mask it.
/// </summary>
internal sealed class ActiveAcceptedImportFile : IAsyncDisposable
{
    private readonly object gate = new();
    private IStorageFile? file;
    private Stream? stream;
    private bool openAttempted;
    private bool disposed;

    internal ActiveAcceptedImportFile(IStorageFile file, string name,
        AcceptedImportFileFormat format, long sourceGeneration)
    {
        this.file = file;
        Name = name;
        Format = format;
        SourceGeneration = sourceGeneration;
    }

    public string Name { get; }

    public AcceptedImportFileFormat Format { get; }

    public long SourceGeneration { get; }

    /// <summary>Opens the exact granted item once; the returned stream is borrowed.</summary>
    public async Task<Stream> OpenReadOnceAsync(CancellationToken cancellationToken)
    {
        IStorageFile toOpen;
        lock (gate)
        {
            if (disposed || file is null) throw new ObjectDisposedException(nameof(ActiveAcceptedImportFile));
            if (openAttempted) throw new InvalidOperationException("The selected import file was already opened.");
            openAttempted = true;
            toOpen = file;
        }

        Stream? opened = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            opened = await toOpen.OpenReadAsync()
                ?? throw new IOException("The selected import file stream is unavailable.");
            cancellationToken.ThrowIfCancellationRequested();
            if (!opened.CanRead) throw new IOException("The selected import file stream is not readable.");

            Stream result = opened;
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(nameof(ActiveAcceptedImportFile));
                stream = result;
                opened = null;
            }
            return result;
        }
        catch
        {
            if (opened is not null)
            {
                try { await opened.DisposeAsync(); }
                catch { /* Preserve the open/readiness failure. */ }
            }
            try { await DisposeAsync(); }
            catch { /* Preserve the open/readiness failure. */ }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stream? ownedStream;
        IStorageFile? ownedFile;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ownedStream = stream;
            ownedFile = file;
            stream = null;
            file = null;
        }

        Exception? failure = null;
        try { if (ownedStream is not null) await ownedStream.DisposeAsync(); }
        catch (Exception error) { failure = error; }
        try { ownedFile?.Dispose(); }
        catch (Exception error) { failure ??= error; }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
