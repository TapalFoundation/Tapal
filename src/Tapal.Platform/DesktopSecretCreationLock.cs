using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

// Cooperating desktop processes must use the same per-user directory and identity.
// Keep lock files in place: unlinking a held lock permits a second independent inode.
internal static partial class DesktopSecretCreationLock
{
    internal static async Task<FileStream> AcquireAsync(
        string backend, string service, string name, string? directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (directory is null)
        {
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localData))
            {
                throw new InvalidOperationException("The secure store creation lock directory is unavailable.");
            }

            directory = Path.Combine(localData, "Tapal", "secret-creation-locks-v1");
        }
        // Length prefixes avoid collisions between arbitrary service/name boundaries.
        var identity = $"{backend.Length}:{backend}{service.Length}:{service}{name.Length}:{name}";
        var fileName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".lock";
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = Path.Combine(directory, fileName);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                    BufferSize = 1
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                return new FileStream(path, options);
            }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(25, cancellationToken);
            }
            catch (IOException exception)
            {
                throw new InvalidOperationException("Could not acquire the secure store creation lock. Retry after other Tapal operations finish.", exception);
            }
        }
    }
}

internal sealed record DesktopSecretToolResult(int ExitCode, string StandardOutput, string StandardError);
