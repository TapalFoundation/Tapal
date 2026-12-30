using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum CleaningGroupPreferenceKind
{
    Keep,
    NeverSuggest,
    AlwaysApplyAction
}

public sealed record CleaningGroupPreference(
    string GroupId,
    string GroupTitle,
    CleaningGroupPreferenceKind Kind,
    string? ActionKey,
    string? ActionLabel,
    DateTimeOffset UpdatedAtUtc,
    string Note,
    string? AccountId = null,
    string Source = "UserSelected",
    int SourceDecisionCount = 1);

public sealed record CleaningPreferenceDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningGroupPreference> Preferences,
    IReadOnlyList<CleaningGroupPreference>? LegacyUnscopedPreferences = null)
{
    [JsonIgnore]
    public bool LegacyBackupCleanupPending { get; init; }
}

public sealed class CleaningPreferenceBackupCleanupException : IOException
{
    public CleaningPreferenceBackupCleanupException(Exception innerException)
        : base("Current cleanup choices were reset, but the encrypted legacy recovery copy still needs removal.", innerException)
    {
    }
}

public sealed class CleaningPreferenceService
{
    public const int CurrentSchemaVersion = 2;

    public static PreferenceContract<CleaningPreferenceDocument> Contract { get; } =
        new(
            "cleaning-learned-choices",
            new CleaningPreferenceDocument(CurrentSchemaVersion, [], []),
            PreferenceScope.Account,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Cleaning preferences cleared");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly string path;
    private readonly string legacyBackupPath;

    public CleaningPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "cleaning-preferences.json");
        legacyBackupPath = path + ".v1.encrypted-backup";
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.cleaning-preferences.key.v1",
            "Tapal.CleaningPreferences.v1",
            actualProfileOwner: this);
    }

    public Task<CleaningPreferenceDocument> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<CleaningPreferenceDocument> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            var stored = await ReadStoredAsync(cancellationToken);
            var document = Normalize(stored);
            // A committed v2 reset may leave the old backup after a failed delete.
            // Keep that visible even if a new active choice is saved afterward;
            // an empty v1 ledger alone does not prove that a reset committed.
            return stored?.SchemaVersion == CurrentSchemaVersion &&
                document.LegacyUnscopedPreferences?.Count == 0 &&
                LegacyBackupNeedsCleanup()
                ? document with { LegacyBackupCleanupPending = true }
                : document;
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public Task<CleaningGroupPreference> SaveAsync(
        string accountId,
        string groupId,
        string groupTitle,
        CleaningGroupPreferenceKind kind,
        string? actionKey,
        string? actionLabel,
        string note,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(accountId, groupId, groupTitle, kind, actionKey, actionLabel, note, cancellationToken), cancellationToken);

    private async Task<CleaningGroupPreference> SaveAsyncProfileDocumentCore2(
        string accountId,
        string groupId,
        string groupTitle,
        CleaningGroupPreferenceKind kind,
        string? actionKey,
        string? actionLabel,
        string note,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupTitle);
        ArgumentNullException.ThrowIfNull(note);
        var preference = new CleaningGroupPreference(
            groupId.Trim(),
            groupTitle.Trim(),
            kind,
            string.IsNullOrWhiteSpace(actionKey) ? null : actionKey.Trim(),
            string.IsNullOrWhiteSpace(actionLabel) ? null : actionLabel.Trim(),
            DateTimeOffset.UtcNow,
            note.Trim(),
            accountId.Trim());
        if (!ValidActive(preference))
            throw new ArgumentException("A cleanup choice needs one account, one group, and a valid action.");

        await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            var stored = await ReadStoredAsync(cancellationToken);
            await PreserveV1BeforeMutationAsync(stored, cancellationToken);
            var document = Normalize(stored);
            var preferences = document.Preferences
                .Where(existing =>
                    !string.Equals(existing.AccountId, preference.AccountId, StringComparison.Ordinal) ||
                    !string.Equals(existing.GroupId, preference.GroupId, StringComparison.Ordinal))
                .Append(preference)
                .OrderBy(existing => existing.AccountId, StringComparer.Ordinal)
                .ThenBy(existing => existing.GroupTitle, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await WriteAsync(document with { Preferences = preferences }, cancellationToken);
            return preference;
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    // The former API has no account identity; failing closed also keeps old callers
    // from silently assigning a Device-wide choice to a new schema.
    public Task<CleaningGroupPreference> SaveAsync(
        string groupId, string groupTitle, CleaningGroupPreferenceKind kind,
        string? actionKey, string? actionLabel, string note, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore3(groupId, groupTitle, kind, actionKey, actionLabel, note, cancellationToken), cancellationToken);

    private Task<CleaningGroupPreference> SaveAsyncProfileDocumentCore3(
        string groupId, string groupTitle, CleaningGroupPreferenceKind kind,
        string? actionKey, string? actionLabel, string note, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Choose one account before saving a cleanup preference.");

    public Task RemoveAsync(string accountId, string groupId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveAsyncProfileDocumentCore4(accountId, groupId, cancellationToken), cancellationToken);

    private async Task RemoveAsyncProfileDocumentCore4(string accountId, string groupId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        accountId = accountId.Trim();
        groupId = groupId.Trim();
        await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            var stored = await ReadStoredAsync(cancellationToken);
            await PreserveV1BeforeMutationAsync(stored, cancellationToken);
            var document = Normalize(stored);
            await WriteAsync(document with
            {
                Preferences = document.Preferences.Where(choice =>
                    !string.Equals(choice.AccountId, accountId, StringComparison.Ordinal) ||
                    !string.Equals(choice.GroupId, groupId, StringComparison.Ordinal)).ToArray()
            }, cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public Task RemoveAccountAsync(string accountId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveAccountAsyncProfileDocumentCore5(accountId, cancellationToken), cancellationToken);

    private async Task RemoveAccountAsyncProfileDocumentCore5(string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        accountId = accountId.Trim();
        await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            var stored = await ReadStoredAsync(cancellationToken);
            await PreserveV1BeforeMutationAsync(stored, cancellationToken);
            var document = Normalize(stored);
            await WriteAsync(document with
            {
                Preferences = document.Preferences.Where(choice =>
                    !string.Equals(choice.AccountId, accountId, StringComparison.Ordinal)).ToArray()
            }, cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearAsyncProfileDocumentCore6(cancellationToken), cancellationToken);

    private async Task ClearAsyncProfileDocumentCore6(CancellationToken cancellationToken)
    {
        await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            // Never erase an unauthenticated, malformed, or future-schema
            // document through the reset path.
            _ = await ReadStoredAsync(cancellationToken);
            // The explicit all-reset also forgets the inactive v1 ledger and its
            // encrypted recovery copy. No old choice is ever rebound implicitly.
            await WriteAsync(new CleaningPreferenceDocument(CurrentSchemaVersion, [], []), cancellationToken);
            try
            {
                File.Delete(legacyBackupPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                System.Security.SecurityException)
            {
                throw new CleaningPreferenceBackupCleanupException(exception);
            }
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private bool LegacyBackupNeedsCleanup()
    {
        try
        {
            // File.Exists silently reports false for inaccessible paths and
            // dangling links. A committed reset must not hide an uncertain copy.
            if (new FileInfo(legacyBackupPath).LinkTarget is not null)
                return true;
            _ = File.GetAttributes(legacyBackupPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException)
        {
            return true;
        }
    }

    private Task<CleaningPreferenceDocument?> ReadStoredAsync(CancellationToken cancellationToken) =>
        fileStore.LoadAsync<CleaningPreferenceDocument>(
            AppJsonSerializer.TypeInfo<CleaningPreferenceDocument>(JsonOptions),
            candidate => candidate.SchemaVersion switch
            {
                1 => candidate.Preferences is not null &&
                    candidate.Preferences.All(choice => choice is not null),
                CurrentSchemaVersion => ValidV2(candidate),
                _ => false
            },
            cancellationToken);

    private static CleaningPreferenceDocument Normalize(CleaningPreferenceDocument? stored) => stored switch
    {
        null => new CleaningPreferenceDocument(CurrentSchemaVersion, [], []),
        { SchemaVersion: 1 } legacy => new CleaningPreferenceDocument(
            CurrentSchemaVersion, [], legacy.Preferences.ToArray()),
        { } current => current with
        {
            LegacyUnscopedPreferences = current.LegacyUnscopedPreferences ?? []
        }
    };

    private static bool ValidV2(CleaningPreferenceDocument candidate)
    {
        if (candidate.Preferences is null || candidate.LegacyUnscopedPreferences is null ||
            candidate.LegacyUnscopedPreferences.Any(choice => choice is null))
            return false;
        var keys = new HashSet<(string AccountId, string GroupId)>();
        return candidate.Preferences.All(choice =>
            ValidActive(choice) && keys.Add((choice.AccountId!, choice.GroupId)));
    }

    private static bool ValidActive(CleaningGroupPreference? choice) =>
        choice is not null &&
        !string.IsNullOrWhiteSpace(choice.AccountId) &&
        !string.IsNullOrWhiteSpace(choice.GroupId) &&
        !string.IsNullOrWhiteSpace(choice.GroupTitle) &&
        !string.IsNullOrWhiteSpace(choice.Source) &&
        choice.SourceDecisionCount > 0 &&
        (choice.Kind is CleaningGroupPreferenceKind.Keep or
            CleaningGroupPreferenceKind.NeverSuggest or
            CleaningGroupPreferenceKind.AlwaysApplyAction) &&
        (choice.Kind == CleaningGroupPreferenceKind.AlwaysApplyAction
            ? !string.IsNullOrWhiteSpace(choice.ActionKey) && !string.IsNullOrWhiteSpace(choice.ActionLabel)
            : choice.ActionKey is null && choice.ActionLabel is null);

    private async Task PreserveV1BeforeMutationAsync(
        CleaningPreferenceDocument? stored,
        CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await PreserveV1BeforeMutationAsyncWithOwnedBuffers(stored, cancellationToken, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        if (stored?.SchemaVersion != 1)
            return;
        // The retained document lease covers the authenticated read, any
        // plaintext-to-encrypted migration, backup and v2 commit. A backup from
        // another v1 generation must never be accepted as this preimage.
        var bytes = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(path, cancellationToken);
        try
        {
            if (new FileInfo(legacyBackupPath).LinkTarget is not null)
                throw new IOException("The legacy cleanup recovery copy cannot be a symbolic link.");
            if (File.Exists(legacyBackupPath))
            {
                await VerifyExistingBackupAsync(bytes, cancellationToken);
                return;
            }
            try
            {
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    legacyBackupPath, bytes, cancellationToken);
            }
            catch (IOException) when (File.Exists(legacyBackupPath))
            {
                // A non-participating older writer may have created a backup.
                await VerifyExistingBackupAsync(bytes, cancellationToken);
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task VerifyExistingBackupAsync(byte[] expected, CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await VerifyExistingBackupAsyncWithOwnedBuffers(expected, cancellationToken, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        if (new FileInfo(legacyBackupPath).LinkTarget is not null)
            throw new IOException("The legacy cleanup recovery copy cannot be a symbolic link.");
        var backup = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(legacyBackupPath, cancellationToken);
        try
        {
            if (!backup.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException(
                    "The legacy cleanup recovery copy belongs to another document generation; choices were left unchanged.");
        }
        finally { CryptographicOperations.ZeroMemory(backup); }
    }

    private Task WriteAsync(CleaningPreferenceDocument document, CancellationToken cancellationToken) =>
        fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<CleaningPreferenceDocument>(JsonOptions),
            cancellationToken);
    private async Task PreserveV1BeforeMutationAsyncWithOwnedBuffers(
        CleaningPreferenceDocument? stored, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        if (stored?.SchemaVersion != 1)
            return;
        // The retained document lease covers the authenticated read, any
        // plaintext-to-encrypted migration, backup and v2 commit. A backup from
        // another v1 generation must never be accepted as this preimage.
        var bytes = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(path, cancellationToken, buffers);
        try
        {
            if (new FileInfo(legacyBackupPath).LinkTarget is not null)
                throw new IOException("The legacy cleanup recovery copy cannot be a symbolic link.");
            if (File.Exists(legacyBackupPath))
            {
                await VerifyExistingBackupAsync(bytes, cancellationToken);
                return;
            }
            try
            {
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    legacyBackupPath, bytes, cancellationToken);
            }
            catch (IOException) when (File.Exists(legacyBackupPath))
            {
                // A non-participating older writer may have created a backup.
                await VerifyExistingBackupAsync(bytes, cancellationToken);
            }
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally { buffers.Clear(bytes); }
    }

    private async Task VerifyExistingBackupAsyncWithOwnedBuffers(
        byte[] expected, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        if (new FileInfo(legacyBackupPath).LinkTarget is not null)
            throw new IOException("The legacy cleanup recovery copy cannot be a symbolic link.");
        var backup = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(legacyBackupPath, cancellationToken, buffers);
        try
        {
            if (!backup.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException(
                    "The legacy cleanup recovery copy belongs to another document generation; choices were left unchanged.");
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally { buffers.Clear(backup); }
    }

}
