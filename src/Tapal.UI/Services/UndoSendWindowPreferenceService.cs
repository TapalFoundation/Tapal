using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Platform;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed record UndoSendWindowPreferences(int SchemaVersion, int Seconds);

public sealed record UndoSendWindowResetResult(
    UndoSendWindowPreferences Preferences,
    string? RetainedPreviousPath);

public sealed class UndoSendWindowRepairHoldException : IOException
{
    public UndoSendWindowRepairHoldException(string settingPath, string journalPath,
        string? retainedPreviousPath = null, Exception? innerException = null)
        : base("Undo Send setting repair is incomplete; its journal was retained for inspection.", innerException)
    {
        SettingPath = settingPath;
        JournalPath = journalPath;
        RetainedPreviousPath = retainedPreviousPath;
    }

    public string SettingPath { get; }
    public string JournalPath { get; }
    public string? RetainedPreviousPath { get; }
}

public sealed class UndoSendWindowOversizedRepairHoldException : IOException
{
    public UndoSendWindowOversizedRepairHoldException(string settingPath, int maximumBytes)
        : base($"The Undo Send setting exceeds the {maximumBytes}-byte automatic repair limit and was left unchanged.")
    {
        SettingPath = settingPath;
        MaximumBytes = maximumBytes;
    }

    public string SettingPath { get; }
    public int MaximumBytes { get; }
}

public sealed class UndoSendWindowPreferenceService
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultSeconds = 10;
    public static bool IsAllowed(int seconds) => seconds is 5 or 10 or 20 or 30;

    public static PreferenceContract<UndoSendWindowPreferences> Contract { get; } = new(
        "undo-send-window", Defaults(), PreferenceScope.Device,
        PreferenceCommitMode.ExplicitApply, PreferencePersistenceKind.EncryptedLocal,
        PreferenceSynchronization.LocalOnly, PreferenceTransferPolicy.NotAvailable,
        PreferenceAuditPolicy.ContentFree, PreferencePlatformAvailability.AllDeclaredHosts,
        PreferenceLifecycleCapability.CurrentValue | PreferenceLifecycleCapability.Preview |
        PreferenceLifecycleCapability.Apply | PreferenceLifecycleCapability.Reset |
        PreferenceLifecycleCapability.Restart | PreferenceLifecycleCapability.Audit |
        PreferenceLifecycleCapability.RedactedSupport, "Undo Send window reset");

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const int MaximumFileBytes = 4096;
    private const int MaximumRepairSourceBytes = 64 * 1024;
    private readonly string path;
    private readonly string journalPath;
    private readonly EncryptedPrivateJsonFileStore privateStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public UndoSendWindowPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "undo-send-window-preferences.json");
        journalPath = path + ".reset-pending";
        privateStore = new EncryptedPrivateJsonFileStore(platformServices,
            path,
            "tapal.undo-send-window-preferences.key.v1",
            "tapal.undo-send-window-preferences.v1",
            actualProfileOwner: this);
        ProfileDocumentMutationOwnership.BindConstructedPrivatePreference(platformServices, this);
    }

    public static UndoSendWindowPreferences Defaults() =>
        new(CurrentSchemaVersion, DefaultSeconds);

    public Task<UndoSendWindowPreferences> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    internal Task<UndoSendWindowPreferences> LoadObservedAsync(CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement originalSettlement)
        => ProfileDocumentMutationOwnership.RunObservedAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken, originalSettlement);

    private async Task<UndoSendWindowPreferences> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await using var processLock = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(path, this, cancellationToken);
        try
        {
            return await ReadCoreAsync(cancellationToken);
        }
        catch (Exception bodyFailure)
        {
            processLock.RecordBodyFailure(bodyFailure);
            throw;
        }
    }

    private async Task<UndoSendWindowPreferences> ReadCoreAsync(CancellationToken cancellationToken)
    {
        RequireNoInterruptedRepair();
        var observed = await privateStore.LoadAuthenticatedAsync(
            AppJsonSerializer.TypeInfo<UndoSendWindowPreferences>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion && IsAllowed(candidate.Seconds),
            cancellationToken, MaximumFileBytes,
            UndoSendWindowJsonValidator.ValidateEnvelope,
            UndoSendWindowJsonValidator.ValidatePayload,
            classifyUnavailableKeyRead: true);
        RequireNoInterruptedRepair();
        if (observed is not null) return observed;
        // A true first use has neither a journal nor a file. A brief missing
        // target during repair or an uncoordinated replacement is never default.
        try { _ = File.GetAttributes(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Defaults();
        }
        throw new InvalidDataException("The Undo Send setting changed during its read and was left unchanged.");
    }

    private void RequireNoInterruptedRepair()
    {
        try { _ = File.GetAttributes(journalPath); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return; }
        throw new UndoSendWindowRepairHoldException(path, journalPath);
    }

    // LocalDatabaseLease retains an adjacent lock inode and requires native Unix
    // flock or Windows sharing exclusion. Every preference operation uses it.
    // Raw file writers and parent-directory replacement are outside this
    // cooperating-process contract; source content is rechecked during repair.

    public Task<UndoSendWindowPreferences> SaveAsync(int seconds, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(seconds, cancellationToken), cancellationToken);

    internal Task<UndoSendWindowPreferences> SaveObservedAsync(int seconds, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement originalSettlement)
        => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => SaveAsyncProfileDocumentCore2(seconds, cancellationToken), cancellationToken, originalSettlement);

    private async Task<UndoSendWindowPreferences> SaveAsyncProfileDocumentCore2(int seconds, CancellationToken cancellationToken)
    {
        if (!IsAllowed(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(path, this, cancellationToken);
            try
            {
                // A missing file is the only implicit default. Invalid/corrupt state
                // remains held until the owner explicitly repairs or resets it.
                _ = await ReadCoreAsync(cancellationToken);
                return await WriteAsync(seconds, cancellationToken);
            }
            catch (Exception bodyFailure)
            {
                processLock.RecordBodyFailure(bodyFailure);
                throw;
            }
        }
        finally { mutationGate.Release(); }
    }

    public Task<UndoSendWindowResetResult> ResetAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResetAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    internal Task<UndoSendWindowResetResult> ResetObservedAsync(CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement originalSettlement)
        => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => ResetAsyncProfileDocumentCore3(cancellationToken), cancellationToken, originalSettlement);

    private async Task<UndoSendWindowResetResult> ResetAsyncProfileDocumentCore3(CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await ResetAsyncProfileDocumentCore3WithOwnedBuffers(cancellationToken, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(path, this, cancellationToken);
            try
            {
                var needsRepair = false;
                try { _ = await ReadCoreAsync(cancellationToken); }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    needsRepair = true;
                }
                if (!needsRepair)
                    return new(await WriteAsync(DefaultSeconds, cancellationToken), null);
                // Confirm that the exact bytes proposed for retention are still
                // rejected by the authenticated reader. A non-cooperating writer
                // that changes the file after the first rejection cannot be reset
                // on the strength of that older observation.
                var observedDigest = await HashRegularFileAsync(path, cancellationToken);
                try
                {
                    var stillRejected = false;
                    try { _ = await ReadCoreAsync(cancellationToken); }
                    catch (Exception exception) when (exception is InvalidDataException or JsonException)
                    {
                        stillRejected = true;
                    }
                    if (!stillRejected)
                        throw new InvalidDataException("The Undo Send setting changed during reset and was left unchanged.");
                    var verifiedDigest = await HashRegularFileAsync(path, cancellationToken);
                    try
                    {
                        if (!CryptographicOperations.FixedTimeEquals(observedDigest, verifiedDigest))
                            throw new InvalidDataException("The rejected Undo Send setting changed during reset and was left unchanged.");
                    }
                    finally { CryptographicOperations.ZeroMemory(verifiedDigest); }
                    return await RepairResetAsync(observedDigest, cancellationToken);
                }
                finally { CryptographicOperations.ZeroMemory(observedDigest); }
            }
            catch (Exception bodyFailure)
            {
                processLock.RecordBodyFailure(bodyFailure);
                throw;
            }
        }
        finally { mutationGate.Release(); }
    }

    private async Task<UndoSendWindowPreferences> WriteAsync(int seconds, CancellationToken cancellationToken)
    {
        var preferences = new UndoSendWindowPreferences(CurrentSchemaVersion, seconds);
        await privateStore.SaveAsync(preferences,
            AppJsonSerializer.TypeInfo<UndoSendWindowPreferences>(JsonOptions),
            cancellationToken, MaximumFileBytes);
        return preferences;
    }

    private async Task<UndoSendWindowResetResult> RepairResetAsync(
        byte[] observedDigest, CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await RepairResetAsyncWithOwnedBuffers(observedDigest, cancellationToken, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        // The caller hashed and rejected these exact bytes under the lease.
        // The retained entry must still contain them after the move.
        RequireNoInterruptedRepair();
        var preferences = Defaults();
        var typeInfo = AppJsonSerializer.TypeInfo<UndoSendWindowPreferences>(JsonOptions);
        var encrypted = await privateStore.EncryptToUtf8JsonAsync(preferences, typeInfo, cancellationToken);
        var temporaryPath = path + ".reset-new-" + Guid.NewGuid().ToString("N");
        var retainedPath = path + ".reset-held-" + Guid.NewGuid().ToString("N");
        var journalCreated = false;
        var originalMoved = false;
        var originalMoveAttempted = false;
        var replacementPublished = false;
        var retainedVerified = false;
        try
        {
            if (encrypted.Length > MaximumFileBytes)
                throw new InvalidDataException("The repaired Undo Send setting exceeds its supported size.");
            // OwnerOnlyFileWriter establishes 0600 or a protected owner-only
            // Windows DACL before the encrypted bytes reach disk.
            await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                temporaryPath, encrypted, cancellationToken);
            var journalBytes = Encoding.UTF8.GetBytes(retainedPath);
            try
            {
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    journalPath, journalBytes, cancellationToken);
                journalCreated = true;
            }
            finally { CryptographicOperations.ZeroMemory(journalBytes); }
            cancellationToken.ThrowIfCancellationRequested();
            RejectNonRegularFile(path);
            originalMoveAttempted = true;
            File.Move(path, retainedPath, overwrite: false);
            originalMoved = true;
            // Once the journal exists, cancellation must not interrupt repair
            // between its two directory moves. A crash still leaves the hold.
            var retainedDigest = await HashRegularFileAsync(retainedPath, CancellationToken.None);
            if (!CryptographicOperations.FixedTimeEquals(observedDigest, retainedDigest))
                throw new InvalidDataException("The Undo Send setting changed during repair; its journal was retained.");
            retainedVerified = true;
            // File.Move keeps the prepared file's own private ACL/mode. It
            // cannot inherit a damaged original Windows DACL like ReplaceFile.
            File.Move(temporaryPath, path, overwrite: false);
            replacementPublished = true;
            // A last retained-byte check prevents a non-cooperating replacement
            // during publication from being reported as a successful repair.
            retainedDigest = await HashRegularFileAsync(retainedPath, CancellationToken.None);
            if (!CryptographicOperations.FixedTimeEquals(observedDigest, retainedDigest))
            {
                retainedVerified = false;
                throw new InvalidDataException("The retained Undo Send setting changed during repair; its journal was retained.");
            }
            File.Delete(journalPath);
            journalCreated = false;
            return new(preferences, retainedPath);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // If publication did not occur, restore the old path when possible.
            // An unconfirmed rollback leaves the journal to block all reads.
            if (originalMoved && retainedVerified && !replacementPublished)
            {
                try
                {
                    // Recheck before rollback too: an uncooperative writer
                    // could have changed the retained entry after validation.
                    var rollbackDigest = await HashRegularFileAsync(retainedPath, CancellationToken.None);
                    try
                    {
                        if (CryptographicOperations.FixedTimeEquals(observedDigest, rollbackDigest))
                        {
                            File.Move(retainedPath, path, overwrite: false);
                            originalMoved = false;
                        }
                        else retainedVerified = false;
                    }
                    finally { CryptographicOperations.ZeroMemory(rollbackDigest); }
                }
                catch (Exception) { retainedVerified = false; }
            }
            if (journalCreated && !originalMoveAttempted && !originalMoved && !replacementPublished)
            {
                try
                {
                    // Clear the marker only after proving the original path
                    // exists and the retained path does not. A move can have
                    // succeeded even when its caller did not record the flag.
                    _ = File.GetAttributes(path);
                    try { _ = File.GetAttributes(retainedPath); }
                    catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
                    {
                        File.Delete(journalPath);
                        journalCreated = false;
                    }
                }
                catch (Exception) { }
            }
            if (journalCreated)
                throw new UndoSendWindowRepairHoldException(path, journalPath,
                    originalMoved && retainedVerified ? retainedPath : null, failure);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            try { File.Delete(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void RejectNonRegularFile(string candidatePath)
    {
        if (new FileInfo(candidatePath).LinkTarget is not null ||
            (File.GetAttributes(candidatePath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("The Undo Send setting path is not a regular file and was left unchanged.");
    }

    private static async Task<byte[]> HashRegularFileAsync(string candidatePath, CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            using var temporary = ProfileDocumentBufferScope.ReserveOptional() ??
                throw new InvalidOperationException("The actual selected hash producer has no private physical custody.");
            try { return await HashRegularFileAsyncWithOwnedBuffers(candidatePath, cancellationToken, temporary, returnedBufferOwner); }
            catch (Exception body) { temporary.RecordBodyFailure(body); returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        RejectNonRegularFile(candidatePath);
        await using var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(candidatePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        var stream = streamOwner.Actual;
        try
        {
            // Reset can repair a modestly oversized setting but never scans an
            // arbitrary-size file. The one-byte probe catches growth during read.
            var length = stream.Length;
            if (length > MaximumRepairSourceBytes)
                throw new UndoSendWindowOversizedRepairHoldException(candidatePath, MaximumRepairSourceBytes);
            if (length <= 0)
                throw new InvalidDataException("The Undo Send setting became empty during repair and was left unchanged.");
            var bytes = new byte[checked((int)length)];
            try
            {
                await stream.ReadExactlyAsync(bytes, cancellationToken);
                var extra = new byte[1];
                if (await stream.ReadAsync(extra, cancellationToken) != 0)
                    throw new InvalidDataException("The Undo Send setting grew during repair and was left unchanged.");
                RejectNonRegularFile(candidatePath);
                return SHA256.HashData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception documentBodyFailure)
        {
            streamOwner.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public static TimeSpan CapturedWindow(int? seconds) => seconds switch
    {
        null => TimeSpan.FromSeconds(DefaultSeconds), // historical held row only
        5 or 10 or 20 or 30 => TimeSpan.FromSeconds(seconds.Value),
        _ => throw new InvalidDataException("The retained Undo Send window is invalid.")
    };
    private async Task<UndoSendWindowResetResult> ResetAsyncProfileDocumentCore3WithOwnedBuffers(
        CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(path, this, cancellationToken);
            try
            {
                var needsRepair = false;
                try { _ = await ReadCoreAsync(cancellationToken); }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    needsRepair = true;
                }
                if (!needsRepair)
                    return new(await WriteAsync(DefaultSeconds, cancellationToken), null);
                // Confirm that the exact bytes proposed for retention are still
                // rejected by the authenticated reader. A non-cooperating writer
                // that changes the file after the first rejection cannot be reset
                // on the strength of that older observation.
                var observedDigest = await HashRegularFileAsync(path, cancellationToken, buffers);
                try
                {
                    var stillRejected = false;
                    try { _ = await ReadCoreAsync(cancellationToken); }
                    catch (Exception exception) when (exception is InvalidDataException or JsonException)
                    {
                        stillRejected = true;
                    }
                    if (!stillRejected)
                        throw new InvalidDataException("The Undo Send setting changed during reset and was left unchanged.");
                    var verifiedDigest = await HashRegularFileAsync(path, cancellationToken, buffers);
                    try
                    {
                        if (!CryptographicOperations.FixedTimeEquals(observedDigest, verifiedDigest))
                            throw new InvalidDataException("The rejected Undo Send setting changed during reset and was left unchanged.");
                    }
                    catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
                    finally { buffers.Clear(verifiedDigest); }
                    return await RepairResetAsync(observedDigest, cancellationToken);
                }
                catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
                finally { buffers.Clear(observedDigest); }
            }
            catch (Exception bodyFailure)
            {
                processLock.RecordBodyFailure(bodyFailure);
                throw;
            }
        }
        finally { mutationGate.Release(); }
    }

    private async Task<UndoSendWindowResetResult> RepairResetAsyncWithOwnedBuffers(
        byte[] observedDigest, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        // The caller hashed and rejected these exact bytes under the lease.
        // The retained entry must still contain them after the move.
        RequireNoInterruptedRepair();
        var preferences = Defaults();
        var typeInfo = AppJsonSerializer.TypeInfo<UndoSendWindowPreferences>(JsonOptions);
        var encrypted = await privateStore.EncryptToUtf8JsonAsync(preferences, typeInfo, cancellationToken, buffers);
        var temporaryPath = path + ".reset-new-" + Guid.NewGuid().ToString("N");
        var retainedPath = path + ".reset-held-" + Guid.NewGuid().ToString("N");
        var journalCreated = false;
        var originalMoved = false;
        var originalMoveAttempted = false;
        var replacementPublished = false;
        var retainedVerified = false;
        try
        {
            if (encrypted.Length > MaximumFileBytes)
                throw new InvalidDataException("The repaired Undo Send setting exceeds its supported size.");
            // OwnerOnlyFileWriter establishes 0600 or a protected owner-only
            // Windows DACL before the encrypted bytes reach disk.
            await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                temporaryPath, encrypted, cancellationToken);
            var journalBytes = buffers.Produce(() => Encoding.UTF8.GetBytes(retainedPath));
            try
            {
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    journalPath, journalBytes, cancellationToken);
                journalCreated = true;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
            finally { buffers.Clear(journalBytes); }
            cancellationToken.ThrowIfCancellationRequested();
            RejectNonRegularFile(path);
            originalMoveAttempted = true;
            File.Move(path, retainedPath, overwrite: false);
            originalMoved = true;
            // Once the journal exists, cancellation must not interrupt repair
            // between its two directory moves. A crash still leaves the hold.
            var retainedDigest = await HashRegularFileAsync(retainedPath, CancellationToken.None, buffers);
            if (!CryptographicOperations.FixedTimeEquals(observedDigest, retainedDigest))
                throw new InvalidDataException("The Undo Send setting changed during repair; its journal was retained.");
            retainedVerified = true;
            // File.Move keeps the prepared file's own private ACL/mode. It
            // cannot inherit a damaged original Windows DACL like ReplaceFile.
            File.Move(temporaryPath, path, overwrite: false);
            replacementPublished = true;
            // A last retained-byte check prevents a non-cooperating replacement
            // during publication from being reported as a successful repair.
            retainedDigest = await HashRegularFileAsync(retainedPath, CancellationToken.None, buffers);
            if (!CryptographicOperations.FixedTimeEquals(observedDigest, retainedDigest))
            {
                retainedVerified = false;
                throw new InvalidDataException("The retained Undo Send setting changed during repair; its journal was retained.");
            }
            File.Delete(journalPath);
            journalCreated = false;
            return new(preferences, retainedPath);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            buffers.RecordBodyFailure(failure);
            // If publication did not occur, restore the old path when possible.
            // An unconfirmed rollback leaves the journal to block all reads.
            if (originalMoved && retainedVerified && !replacementPublished)
            {
                try
                {
                    // Recheck before rollback too: an uncooperative writer
                    // could have changed the retained entry after validation.
                    var rollbackDigest = await HashRegularFileAsync(retainedPath, CancellationToken.None, buffers);
                    try
                    {
                        if (CryptographicOperations.FixedTimeEquals(observedDigest, rollbackDigest))
                        {
                            File.Move(retainedPath, path, overwrite: false);
                            originalMoved = false;
                        }
                        else retainedVerified = false;
                    }
                    catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
                    finally { buffers.Clear(rollbackDigest); }
                }
                catch (Exception) { retainedVerified = false; }
            }
            if (journalCreated && !originalMoveAttempted && !originalMoved && !replacementPublished)
            {
                try
                {
                    // Clear the marker only after proving the original path
                    // exists and the retained path does not. A move can have
                    // succeeded even when its caller did not record the flag.
                    _ = File.GetAttributes(path);
                    try { _ = File.GetAttributes(retainedPath); }
                    catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
                    {
                        File.Delete(journalPath);
                        journalCreated = false;
                    }
                }
                catch (Exception) { }
            }
            if (journalCreated)
                throw new UndoSendWindowRepairHoldException(path, journalPath,
                    originalMoved && retainedVerified ? retainedPath : null, failure);
            throw;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(encrypted);
            try { File.Delete(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<byte[]> HashRegularFileAsyncWithOwnedBuffers(
        string candidatePath, CancellationToken cancellationToken, ProfileDocumentBufferScope temporary,
        ProfileDocumentBufferScope returnedBufferOwner)
    {
        RejectNonRegularFile(candidatePath);
        await using var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(candidatePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        var stream = streamOwner.Actual;
        try
        {
            // Reset can repair a modestly oversized setting but never scans an
            // arbitrary-size file. The one-byte probe catches growth during read.
            var length = stream.Length;
            if (length > MaximumRepairSourceBytes)
                throw new UndoSendWindowOversizedRepairHoldException(candidatePath, MaximumRepairSourceBytes);
            if (length <= 0)
                throw new InvalidDataException("The Undo Send setting became empty during repair and was left unchanged.");
            var bytes = temporary.Produce(() => new byte[checked((int)length)]);
            try
            {
                await stream.ReadExactlyAsync(bytes, cancellationToken);
                var extra = temporary.Produce(() => new byte[1]);
                if (await stream.ReadAsync(extra, cancellationToken) != 0)
                    throw new InvalidDataException("The Undo Send setting grew during repair and was left unchanged.");
                RejectNonRegularFile(candidatePath);
                return returnedBufferOwner.Produce(() => SHA256.HashData(bytes));
            }
            catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
            finally { temporary.Clear(bytes); }
        }
        catch (Exception documentBodyFailure)
        {
            streamOwner.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

}
