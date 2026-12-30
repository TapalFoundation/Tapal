using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Tapal.Platform;

public sealed partial class LinuxSecretServiceSecretStore
{
    // Match the complete decoded helper document's two codec limits. A
    // historical UTF-32 BOM can need four wire bytes per UTF-16 code unit.
    private const int MaximumRegistryUtf16Units = 1_048_576;
    private const int MaximumRegistryUtf8Bytes = 1_048_576;
    private const int MaximumRegistryWireBytes = 4 * MaximumRegistryUtf16Units + 4;
    private const int MaximumRegistryToolDiagnosticBytes = 4 * 1024;
    private static readonly TimeSpan RegistryOperationDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RegistryCleanupDeadline = TimeSpan.FromSeconds(5);
    private static readonly SemaphoreSlim RegistryToolGate = new(1, 1);
    private static int registryToolPoisoned;
    private static readonly UTF8Encoding StrictRegistryUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictRegistryUtf16Le = new(false, false, true);
    private static readonly UnicodeEncoding StrictRegistryUtf16Be = new(true, false, true);
    private static readonly UTF32Encoding StrictRegistryUtf32Le = new(false, false, true);
    private static readonly UTF32Encoding StrictRegistryUtf32Be = new(true, false, true);

    private static bool IsFixedRegistryName(string name) =>
        string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal);

    private static bool IsFixedRegistryToolCommand(IReadOnlyList<string> arguments) =>
        arguments.Count != 0 && IsFixedRegistryName(arguments[arguments.Count - 1]) &&
        arguments[0] is "lookup" or "store" or "clear";

    // An injected runner has already materialized its result. This guard still
    // rejects unsupported values before the registry codec or its caller sees
    // them; the production runner below owns the earlier raw-pipe boundary.
    private static void RequireRegistryToolResultBounds(DesktopSecretToolResult result)
    {
        if (result.StandardError is null ||
            result.StandardError.Length > MaximumRegistryToolDiagnosticBytes ||
            result.StandardOutput is null) throw RegistryToolLimitFailure();
        RequireRegistryTextBounds(result.StandardOutput);
    }

    private static void RequireRegistryTextBounds(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > MaximumRegistryUtf16Units) throw RegistryTextLimitFailure();
        try
        {
            if (StrictRegistryUtf8.GetByteCount(value) > MaximumRegistryUtf8Bytes)
                throw RegistryTextLimitFailure();
        }
        catch (EncoderFallbackException) { throw RegistryTextLimitFailure(); }
    }

    private static void RequireRegistryToolAdmission()
    {
        if (Volatile.Read(ref registryToolPoisoned) != 0)
            throw RegistryToolUnconfirmed();
    }

    private static InvalidOperationException RegistryToolUnconfirmed() =>
        new("The Linux helper registry command outcome is unconfirmed; registry access is unavailable.");

    private sealed class RegistryToolNotStartedCancellation(CancellationToken cancellationToken)
        : OperationCanceledException("The Linux helper registry command was canceled before starting.",
            cancellationToken)
    {
    }

    private static InvalidDataException RegistryTextLimitFailure() =>
        new("The helper registry exceeds its supported text limit.");

    private static InvalidOperationException RegistryToolLimitFailure() =>
        new("The Linux helper registry command exceeded its supported output limit; outcome unconfirmed.");

    private static async Task<DesktopSecretToolResult> RunBoundedRegistryToolAsync(
        IReadOnlyList<string> arguments, string? input, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            throw new RegistryToolNotStartedCancellation(cancellationToken);
        if (input is not null) RequireRegistryTextBounds(input);
        try
        {
            await RegistryToolGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new RegistryToolNotStartedCancellation(cancellationToken);
        }
        try
        {
            RequireRegistryToolAdmission();
            if (cancellationToken.IsCancellationRequested)
                throw new RegistryToolNotStartedCancellation(cancellationToken);
            var mutation = arguments[0] is "store" or "clear";
            // A caller cancellation after store/clear starts cannot prove D-Bus
            // publication was undone. The fixed operation deadline still applies.
            using var deadline = new CancellationTokenSource(RegistryOperationDeadline);
            using var lookupCancellation = mutation ? null :
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var operationToken = mutation ? deadline.Token : lookupCancellation!.Token;
            var startInfo = new ProcessStartInfo("secret-tool")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input is not null,
                UseShellExecute = false
            };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

            try
            {
                using var process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Could not start secret-tool.");
                // Ownership begins as soon as Process.Start returns. Even a
                // subsequent stream accessor or task setup fault must settle it.
                Task<byte[]>? stdout = null;
                Task<byte[]>? stderr = null;
                Task stdin = Task.CompletedTask;
                Task exit = Task.CompletedTask;
                try
                {
                    var outputLimit = arguments[0] == "lookup"
                        ? MaximumRegistryWireBytes : MaximumRegistryToolDiagnosticBytes;
                    stdout = ReadBoundedRegistryPipeAsync(
                        process.StandardOutput.BaseStream, outputLimit, operationToken);
                    stderr = ReadBoundedRegistryPipeAsync(
                        process.StandardError.BaseStream, MaximumRegistryToolDiagnosticBytes, operationToken);
                    if (input is not null)
                        stdin = WriteRegistryInputAsync(process, input, operationToken);
                    exit = process.WaitForExitAsync(operationToken);
                    var pending = new List<Task> { stdout, stderr, stdin, exit };
                    // React to the first failed pipe/input/exit task; WhenAll by
                    // itself can wait forever while a child blocks on a full pipe.
                    while (pending.Count != 0)
                    {
                        var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                        await completed.ConfigureAwait(false);
                        pending.Remove(completed);
                    }
                    var outputBytes = await stdout.ConfigureAwait(false);
                    var errorBytes = await stderr.ConfigureAwait(false);
                    if (arguments[0] == "store" &&
                        (process.ExitCode != 0 || errorBytes.Length != 0))
                        Volatile.Write(ref registryToolPoisoned, 1);
                    if (arguments[0] == "clear" &&
                        (process.ExitCode is not (0 or 1) || outputBytes.Length != 0 ||
                            errorBytes.Length != 0))
                        Volatile.Write(ref registryToolPoisoned, 1);
                    var output = arguments[0] == "lookup" && process.ExitCode == 0 &&
                        errorBytes.Length == 0
                        ? DecodeRegistryOutput(outputBytes)
                        : outputBytes.Length == 0 ? string.Empty : "present";
                    return new DesktopSecretToolResult(process.ExitCode, output,
                        errorBytes.Length == 0 ? string.Empty : "present");
                }
                catch
                {
                    // A forced stop can race an already-submitted D-Bus mutation.
                    // Any unsettled lookup also retains unknown child/pipe work.
                    if (mutation) Volatile.Write(ref registryToolPoisoned, 1);
                    bool settled;
                    try
                    {
                        settled = await TrySettleRegistryChildAsync(
                            process, input is not null, stdout, stderr, stdin, exit).ConfigureAwait(false);
                    }
                    catch
                    {
                        settled = false;
                    }
                    if (!settled) Volatile.Write(ref registryToolPoisoned, 1);
                    if (!settled || mutation) throw RegistryToolUnconfirmed();
                    throw;
                }
            }
            catch (Win32Exception exception)
            {
                throw new InvalidOperationException(
                    "Linux production secrets require libsecret's secret-tool to be installed and unlocked.",
                    exception);
            }
        }
        finally
        {
            RegistryToolGate.Release();
        }
    }

    private static async Task<bool> TrySettleRegistryChildAsync(
        Process process, bool hasInput, Task? stdout, Task? stderr, Task? stdin, Task? exit)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // A failed Kill is not proof of child exit. The bounded wait below
            // decides whether the direct child actually settled.
        }

        var exited = false;
        using (var cleanupDeadline = new CancellationTokenSource(RegistryCleanupDeadline))
        {
            try
            {
                await process.WaitForExitAsync(cleanupDeadline.Token).ConfigureAwait(false);
                exited = true;
            }
            catch { }
        }
        // Closing redirected streams is required even if Kill or Wait failed:
        // it gives local read/write tasks a chance to finish without retaining
        // unbounded buffers. If they still do not finish, report unconfirmed.
        try { if (hasInput) process.StandardInput.Dispose(); } catch { }
        try { process.StandardOutput.Dispose(); } catch { }
        try { process.StandardError.Dispose(); } catch { }
        var admitted = new List<Task>(4);
        if (stdout is not null) admitted.Add(stdout);
        if (stderr is not null) admitted.Add(stderr);
        if (stdin is not null) admitted.Add(stdin);
        if (exit is not null) admitted.Add(exit);
        var all = Task.WhenAll(admitted);
        try { await all.WaitAsync(RegistryCleanupDeadline).ConfigureAwait(false); }
        catch { /* Task faults are observed below; timeout remains unconfirmed. */ }
        _ = all.ContinueWith(static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return exited && all.IsCompleted;
    }

    private static async Task WriteRegistryInputAsync(
        Process process, string input, CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken)
            .ConfigureAwait(false);
        process.StandardInput.Close();
    }

    private static async Task<byte[]> ReadBoundedRegistryPipeAsync(
        Stream source, int maximumBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4 * 1024];
        while (true)
        {
            var remainingPlusOne = maximumBytes - checked((int)buffer.Length) + 1;
            var count = await source.ReadAsync(
                chunk.AsMemory(0, Math.Min(chunk.Length, remainingPlusOne)), cancellationToken)
                .ConfigureAwait(false);
            if (count == 0) return buffer.ToArray();
            if (count > maximumBytes - buffer.Length) throw RegistryToolLimitFailure();
            buffer.Write(chunk.AsSpan(0, count));
        }
    }

    private static string DecodeRegistryOutput(byte[] wire, PlatformSecretReadOperation? operation = null)
    {
        ReadOnlySpan<byte> bytes = wire;
        Encoding encoding = StrictRegistryUtf8;
        var prefix = 0;
        var maximumWire = MaximumRegistryUtf8Bytes + 3;
        // Preserve StreamReader's valid historical BOM formats, but do not use
        // its BOM detection: that switches strict decoders to replacement.
        if (bytes.StartsWith<byte>([0xff, 0xfe, 0x00, 0x00]))
        {
            encoding = StrictRegistryUtf32Le;
            prefix = 4;
            maximumWire = MaximumRegistryWireBytes;
        }
        else if (bytes.StartsWith<byte>([0x00, 0x00, 0xfe, 0xff]))
        {
            encoding = StrictRegistryUtf32Be;
            prefix = 4;
            maximumWire = MaximumRegistryWireBytes;
        }
        else if (bytes.StartsWith<byte>([0xef, 0xbb, 0xbf])) prefix = 3;
        else if (bytes.StartsWith<byte>([0xff, 0xfe]))
        {
            encoding = StrictRegistryUtf16Le;
            prefix = 2;
            maximumWire = 2 * MaximumRegistryUtf16Units + 2;
        }
        else if (bytes.StartsWith<byte>([0xfe, 0xff]))
        {
            encoding = StrictRegistryUtf16Be;
            prefix = 2;
            maximumWire = 2 * MaximumRegistryUtf16Units + 2;
        }
        if (bytes.Length > maximumWire) throw RegistryTextLimitFailure();
        try
        {
            if (operation is { HasMutableCompletion: true })
            {
                var content = bytes[prefix..];
                var characters = encoding.GetCharCount(content);
                if (characters > MaximumRegistryUtf16Units) throw RegistryTextLimitFailure();
                operation.CompleteDecodedSecret(encoding, content);
                operation.RequireMutableDecodedByteBound(StrictRegistryUtf8, MaximumRegistryUtf8Bytes);
                return characters == 0 ? string.Empty : "present";
            }
            var value = encoding.GetString(bytes[prefix..]);
            RequireRegistryTextBounds(value);
            return value;
        }
        catch (DecoderFallbackException) { throw RegistryTextLimitFailure(); }
    }
}
