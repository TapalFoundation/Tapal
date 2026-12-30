using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Platform;

namespace Tapal.Import.AppleMail;

internal sealed record AppleMailObservedPlistXml(string Xml, string? AdmittedSourceSha256);

/// <summary>Base reader owns bounded admitted bytes. Overrides retain the historical injection seam.</summary>
public class AppleMailPlistTextReader
{
    private readonly AppleMailPlistReadLimits limits;

    public AppleMailPlistTextReader() : this(AppleMailPlistReadLimits.Default) { }

    public AppleMailPlistTextReader(AppleMailPlistReadLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        this.limits = limits with { };
    }

    public virtual Task<string> ReadXmlAsync(string file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        return Task.Run(async () => (await ReadCoreAsync(file, cancellationToken).ConfigureAwait(false)).Xml, cancellationToken);
    }

    internal Task<AppleMailObservedPlistXml> ReadWithSourceEvidenceAsync(string file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        // An injected override owns its admission policy. Its XML is still parsed,
        // but it cannot claim a hash of bytes admitted by this reader.
        if (GetType() != typeof(AppleMailPlistTextReader))
            return ReadOverrideAsync(file, cancellationToken);
        return Task.Run(() => ReadCoreAsync(file, cancellationToken), cancellationToken);
    }

    private async Task<AppleMailObservedPlistXml> ReadOverrideAsync(string file, CancellationToken cancellationToken) =>
        new(await ReadXmlAsync(file, cancellationToken).ConfigureAwait(false), null);

    private async Task<AppleMailObservedPlistXml> ReadCoreAsync(string file, CancellationToken cancellationToken)
    {
        var source = RegularFileSource.OpenRead(file, limits.MaximumSourceBytes, cancellationToken,
            SourceDirectoryLinkPolicy.Reject);
        byte[]? snapshot = null;
        var failed = false;
        try { snapshot = await ReadBoundedAsync(source, limits.MaximumSourceBytes, "source bytes", cancellationToken).ConfigureAwait(false); }
        catch { failed = true; throw; }
        finally
        {
            try { await source.DisposeAsync().ConfigureAwait(false); }
            catch when (failed) { }
            catch { if (snapshot is not null) CryptographicOperations.ZeroMemory(snapshot); throw; }
        }

        byte[]? converted = null;
        try
        {
            // Hash the exact admitted source bytes, before binary-plist conversion.
            // No observation escapes if conversion, XML validation, or disposal fails.
            var admittedSourceSha256 = Convert.ToHexString(SHA256.HashData(snapshot)).ToLowerInvariant();
            if (snapshot.AsSpan().StartsWith("bplist"u8))
                converted = await ConvertBinaryAsync(snapshot, cancellationToken).ConfigureAwait(false);
            var xml = converted ?? snapshot;
            if (xml.Length > limits.MaximumXmlBytes) throw new InvalidDataException("Apple plist XML byte limit exceeded.");
            using var stream = new MemoryStream(xml, writable: false);
            // XmlReader interprets the actual byte encoding/BOM/declaration.
            var document = AppleMailPlistXml.ReadDocument(stream, limits, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var text = document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            if (text.Length > limits.MaximumXmlCharacters) throw new InvalidDataException("Apple plist XML character limit exceeded.");
            cancellationToken.ThrowIfCancellationRequested();
            return new AppleMailObservedPlistXml(text, admittedSourceSha256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(snapshot);
            if (converted is not null) CryptographicOperations.ZeroMemory(converted);
        }
    }

    private async Task<byte[]> ConvertBinaryAsync(byte[] snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ownedInput = snapshot.ToArray();
        Task? inputLifetime = null;
        byte[]? outputCandidate = null;
        Exception? primaryFailure = null;
        try
        {
            if (!OperatingSystem.IsMacOS())
                throw new IOException("Binary Apple Mail plist conversion requires macOS plutil.");
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("/usr/bin/plutil")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            try
            {
                foreach (var argument in new[] { "-convert", "xml1", "-o", "-", "--", "-" })
                    process.StartInfo.ArgumentList.Add(argument);
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!process.Start()) throw new IOException("Could not start Apple plist conversion.");
                }
                catch (Win32Exception error) { throw new IOException("Apple plist converter is unavailable.", error); }

                using var deadline = new CancellationTokenSource(limits.ConversionTimeout);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                var operationToken = operation.Token;
                void CancelOperation()
                {
                    try { operation.Cancel(); }
                    catch (ObjectDisposedException) { /* A late pipe task may finish after bounded cleanup. */ }
                }
                Exception? firstFailure = null;
                Exception? terminationFailure = null;
                void Kill()
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
                    {
                        try { if (!process.HasExited) process.Kill(); }
                        catch (Exception fallback) when (fallback is InvalidOperationException or Win32Exception or NotSupportedException)
                        { Interlocked.Exchange(ref terminationFailure, fallback); }
                    }
                }
                using var killRegistration = operationToken.Register(Kill);
                async Task<T> Guard<T>(Func<Task<T>> work)
                {
                    try { return await work().ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        Interlocked.CompareExchange(ref firstFailure, error, null);
                        CancelOperation();
                        throw;
                    }
                }
                var outputTask = Guard(() => ReadBoundedAsync(process.StandardOutput.BaseStream,
                    limits.MaximumXmlBytes, "converter stdout bytes", operationToken));
                var errorTask = Guard(() => ReadBoundedAsync(process.StandardError.BaseStream,
                    limits.MaximumErrorBytes, "converter stderr bytes", operationToken));
                var inputTask = Guard(async () =>
                {
                    try
                    {
                        for (var offset = 0; offset < ownedInput.Length;)
                        {
                            operationToken.ThrowIfCancellationRequested();
                            var count = Math.Min(32768, ownedInput.Length - offset);
                            await process.StandardInput.BaseStream.WriteAsync(ownedInput.AsMemory(offset, count), operationToken).ConfigureAwait(false);
                            offset += count;
                        }
                        await process.StandardInput.BaseStream.FlushAsync(operationToken).ConfigureAwait(false);
                        return true;
                    }
                    finally { process.StandardInput.Close(); }
                });
                inputLifetime = inputTask;
                var exitTask = Guard(async () => { await process.WaitForExitAsync(operationToken).ConfigureAwait(false); return true; });
                var all = Task.WhenAll((Task)outputTask, errorTask, inputTask, exitTask);
                try
                {
                    // Cancellation also interrupts supervision if a native pipe task is slow to observe it.
                    await all.WaitAsync(operationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException("Apple plist conversion exceeded its time limit.");
                    if (process.ExitCode != 0 || outputTask.Result.Length == 0)
                        throw new IOException("Apple plist conversion failed or returned no XML; private converter output was not published.");
                    outputCandidate = outputTask.Result;
                    return outputCandidate;
                }
                catch (Exception error)
                {
                    var primary = cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken) :
                        deadline.IsCancellationRequested ? new TimeoutException("Apple plist conversion exceeded its time limit.", firstFailure ?? error) :
                        firstFailure is not OperationCanceledException && firstFailure is not null ? firstFailure : error;
                    primaryFailure = primary;
                    CancelOperation();
                    Kill();
                    if (terminationFailure is { } killFailure) primary.Data["PlistTerminationCleanup"] = killFailure.GetType().Name;
                    // Closing our pipe ends bounds drain ownership if a child retained a pipe.
                    try { process.StandardInput.Close(); } catch (Exception cleanup) { primary.Data["PlistStdinCleanup"] = cleanup.GetType().Name; }
                    try { process.StandardOutput.Close(); } catch (Exception cleanup) { primary.Data["PlistStdoutCleanup"] = cleanup.GetType().Name; }
                    try { process.StandardError.Close(); } catch (Exception cleanup) { primary.Data["PlistStderrCleanup"] = cleanup.GetType().Name; }
                    try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch (Exception cleanup) { primary.Data["PlistReapCleanup"] = cleanup.GetType().Name; }
                    try { await all.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch (Exception cleanup) { primary.Data["PlistDrainCleanup"] = cleanup.GetType().Name; }
                    ExceptionDispatchInfo.Capture(primary).Throw();
                    throw;
                }
                finally
                {
                    // Also observe late completion after the bounded cleanup window; successful
                    // owned arrays are cleared even if an OS operation could not finish promptly.
                    _ = all.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        if (outputTask.IsCompletedSuccessfully && !ReferenceEquals(outputTask.Result, outputCandidate))
                            CryptographicOperations.ZeroMemory(outputTask.Result);
                        if (errorTask.IsCompletedSuccessfully) CryptographicOperations.ZeroMemory(errorTask.Result);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            catch (Exception error)
            {
                primaryFailure ??= error;
                throw;
            }
        }
        catch (Exception error)
        {
            // Transfer succeeds only when all using-scope disposal has completed.
            // If disposal aborts the return, the caller never owned this array.
            if (outputCandidate is not null) CryptographicOperations.ZeroMemory(outputCandidate);
            if (primaryFailure is not null && !ReferenceEquals(primaryFailure, error))
            {
                primaryFailure.Data["PlistDisposalCleanup"] = error.GetType().Name;
                ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            }
            throw;
        }
        finally
        {
            // A timed-out native pipe write may finish after supervision returns.
            // Its private copy remains intact until that exact task completes.
            if (inputLifetime is null || inputLifetime.IsCompleted)
                CryptographicOperations.ZeroMemory(ownedInput);
            else
                _ = inputLifetime.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    CryptographicOperations.ZeroMemory(ownedInput);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, string label, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var buffer = new byte[checked(maximum + 1)];
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(length, Math.Min(32768, buffer.Length - length)), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0) return buffer.AsSpan(0, length).ToArray();
                length += read;
                if (length > maximum) throw new InvalidDataException($"Apple plist {label} limit exceeded.");
            }
            throw new InvalidDataException($"Apple plist {label} limit exceeded.");
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
