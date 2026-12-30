using Tapal.Data.Store;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record HelperAccessPreferences(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] bool AllowHelpers);

public sealed class HelperAccessPreferenceService : IHelperAccessPreferences
{
    public const string FileName = "helper-access-preferences.json";
    public static PreferenceContract<HelperAccessPreferences> Contract { get; } = new(
        "helper-access", new(1, false), PreferenceScope.Workspace,
        PreferenceCommitMode.ExplicitApply, PreferencePersistenceKind.OwnerOnlyLocal,
        PreferenceSynchronization.LocalOnly, PreferenceTransferPolicy.NotAvailable,
        PreferenceAuditPolicy.ContentFree, PreferencePlatformAvailability.AllDeclaredHosts,
        PreferenceLifecycleCapability.CurrentValue | PreferenceLifecycleCapability.Apply |
        PreferenceLifecycleCapability.Restart | PreferenceLifecycleCapability.Audit |
        PreferenceLifecycleCapability.RedactedSupport,
        "Helper access changed", PreferenceDataKind.HelperAuthorization);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private readonly string path;

    public HelperAccessPreferenceService(IPlatformServices platformServices)
    {
        path = Path.GetFullPath(Path.Combine(platformServices.Paths.ConfigDirectory, FileName));
    }

    public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<HelperAccessPermission> ReadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        try
        {
            await using var lease = await AcquireAsync(cancellationToken);
            try
            {
                return await ReadCoreAsync(cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                lease.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return HelperAccessPermission.Unavailable;
        }
    }

    public Task<HelperAccessSaveResult> SaveAsync(bool allowHelpers, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(allowHelpers, cancellationToken), cancellationToken);

    private async Task<HelperAccessSaveResult> SaveAsyncProfileDocumentCore2(bool allowHelpers, CancellationToken cancellationToken)
    {
        try
        {
            await using var lease = await AcquireAsync(cancellationToken);
            try
            {
                try
                {
                    await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                        path, AppJsonSerializer.Serialize(new HelperAccessPreferences(1, allowHelpers), JsonOptions),
                        cancellationToken);
                    return new(allowHelpers ? HelperAccessPermission.Allowed : HelperAccessPermission.Paused, true);
                }
                catch (Exception exception) when (IsStorageFailure(exception) || exception is OperationCanceledException)
                {
                    // Atomic rename may already have succeeded before chmod or cancellation failed.
                    // Reconcile while still owning the lock, without reusing a canceled token.
                    var actual = await ReadCoreAsync(CancellationToken.None);
                    return new(actual, false);
                }
            }
            catch (Exception documentBodyFailure)
            {
                lease.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(HelperAccessPermission.Unavailable, false);
        }
    }

    private async Task<HelperAccessPermission> ReadCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var text = await ProfileDocumentPhysicalFile.ReadAllTextAsync(path, cancellationToken);
            var value = AppJsonSerializer.Deserialize<HelperAccessPreferences>(text, JsonOptions);
            return value?.SchemaVersion == 1
                ? value.AllowHelpers ? HelperAccessPermission.Allowed : HelperAccessPermission.Paused
                : HelperAccessPermission.Unavailable;
        }
        catch (FileNotFoundException)
        {
            return HelperAccessPermission.Paused;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return HelperAccessPermission.Unavailable;
        }
    }

    // Keep the lock inode stable across instances/processes. Never unlink it on release.
    private async Task<ProfileDocumentPhysicalScope<FileStream>> AcquireAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lockPath = path + ".lock";
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectLinks(path, lockPath);
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite,
                    Share = FileShare.None, Options = FileOptions.Asynchronous, BufferSize = 1
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(lockPath, options),
                    beforePhysicalRetirement: ProfileMutationDomain.CaptureCurrentLowerPhysicalRetirementGuard());
                var stream = streamOwner.Actual;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RejectLinks(path, lockPath);
                    return streamOwner;
                }
                catch (Exception body)
                {
                    await streamOwner.CloseFailedAcquisitionAsync(body);
                    throw;
                }
            }
            catch (IOException exception) when (IsContention(exception) && elapsed.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(25, cancellationToken);
            }
        }
    }

    private static bool IsContention(IOException exception)
    {
        var code = exception.HResult & 0xFFFF;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                ? code == 35 : code == 11;
    }

    private static void RejectLinks(string path, string lockPath)
    {
        if (new FileInfo(path).LinkTarget is not null || new FileInfo(lockPath).LinkTarget is not null)
        {
            throw new IOException("Helper access settings cannot use symbolic links.");
        }
    }

    private static bool IsStorageFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException;
}
