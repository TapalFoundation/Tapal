using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // An additional admission condition, not durable generation/intent ownership.
    // Only owned startup diagnostics can create this opaque, single-use observation.
    private StartupRecoveryObservation? startupRecoveryObservation;

    private enum StartupIntegrityFailure { Database, WalHeader }

    private sealed class StartupRecoveryObservation(
        StartupRecoveryEvidence evidence, byte[] keyIdentity, StartupIntegrityFailure failure)
    {
        internal StartupRecoveryEvidence Evidence { get; } = evidence;
        internal byte[] KeyIdentity { get; } = keyIdentity;
        internal StartupIntegrityFailure Failure { get; } = failure;

        internal bool Matches(StartupRecoveryObservation other) => Evidence.Matches(other.Evidence) &&
            CryptographicOperations.FixedTimeEquals(KeyIdentity, other.KeyIdentity) && Failure == other.Failure;
    }

    private sealed class StartupRecoveryEvidence(RecoveryFileEvidence[] files)
    {
        internal RecoveryFileEvidence[] Files { get; } = files;
        internal bool Matches(StartupRecoveryEvidence other) => Files.AsSpan().SequenceEqual(other.Files);
    }

    private readonly record struct RecoveryFileEvidence(bool Present, long Length, string Digest);

    // No record-generated ToString containing a passphrase; nothing here is serialized.
    private sealed class RecoveryDiagnosticKeys(string? passphrase, byte[] identity)
    {
        internal string? Passphrase { get; } = passphrase;
        internal byte[] Identity { get; } = identity;
    }

    private async Task RequireStartupRecoveryObservationOwnedAsync(CancellationToken cancellationToken)
    {
        var expected = startupRecoveryObservation;
        startupRecoveryObservation = null; // A failed/stale confirmation also requires fresh diagnosis.
        if (initialized || expected is null) throw RecoveryAdmissionUnavailable();
        var actual = await DiagnoseStartupRecoveryOwnedAsync(expected.Evidence, cancellationToken);
        if (actual is null || !expected.Matches(actual)) throw RecoveryAdmissionUnavailable();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<StartupRecoveryObservation?> DiagnoseStartupRecoveryOwnedAsync(
        StartupRecoveryEvidence expected, CancellationToken cancellationToken)
    {
        try
        {
            var current = await CaptureStartupRecoveryEvidenceOwnedAsync(cancellationToken);
            if (current is null || !expected.Matches(current)) return null;
            var keys = await ReadRecoveryDiagnosticKeysAsync(cancellationToken);
            var malformedWal = await HasMalformedRecoveryWalHeaderAsync(current, cancellationToken);

            // SQLite may checkpoint/delete WAL or regenerate SHM. Run it only on an
            // owned private copy. The live original is never opened by this diagnostic.
            using var scratch = PrivateMailDiagnosticDirectory.Create();
            RequireDiagnosticOutsidePayload(scratch.Path);
            var copy = Path.Combine(scratch.Path, "mail.db");
            await CopyRecoveryFileAsync(options.DatabasePath, copy, cancellationToken);
            if (current.Files[1].Present && !malformedWal)
                await CopyRecoveryFileAsync(options.DatabasePath + "-wal", copy + "-wal", cancellationToken);
            // Original SHM is fingerprinted but never copied; scratch SQLite rebuilds it.
            var afterCopy = await CaptureStartupRecoveryEvidenceOwnedAsync(cancellationToken);
            if (afterCopy is null || !current.Matches(afterCopy)) return null;

            var failure = await DiagnoseRecoveryCopyAsync(copy, keys.Passphrase, malformedWal, cancellationToken);
            if (failure is null) return null;
            var after = await CaptureStartupRecoveryEvidenceOwnedAsync(cancellationToken);
            if (after is null || !current.Matches(after)) return null;
            var finalKeys = await ReadRecoveryDiagnosticKeysAsync(cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(keys.Identity, finalKeys.Identity)) return null;
            cancellationToken.ThrowIfCancellationRequested();
            return new StartupRecoveryObservation(after, finalKeys.Identity, failure.Value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            // Diagnostic I/O, cleanup or permission errors are not corrupt-mail authority.
            if (translated.Kind == LocalStoreFailureKind.Corrupt) throw RecoveryAdmissionUnavailable();
            throw translated;
        }
    }

    private async Task<StartupRecoveryEvidence?> CaptureStartupRecoveryEvidenceOwnedAsync(CancellationToken cancellationToken)
    {
        // Reject unsupported rollback/super-journal or other database sidecar sets
        // for recovery admission. Normal SQLite startup may still handle them.
        var directory = Path.GetDirectoryName(options.DatabasePath)!;
        var name = Path.GetFileName(options.DatabasePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var enumerationLoan = ProfileMutationDomain.CurrentPhysicalResources;
        if (enumerationLoan is null)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var leaf = Path.GetFileName(entry);
                if (leaf.StartsWith(name + "-", comparison) &&
                    !leaf.Equals(name + "-wal", comparison) && !leaf.Equals(name + "-shm", comparison)) return null;
            }
        }
        else
        {
            using var entries = ProfilePhysicalResourceScope<IEnumerator<string>>.Create(
                () => Directory.EnumerateFileSystemEntries(directory).GetEnumerator(), enumerationLoan);
            try
            {
                while (entries.Value.MoveNext())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var leaf = Path.GetFileName(entries.Value.Current);
                    if (leaf.StartsWith(name + "-", comparison) &&
                        !leaf.Equals(name + "-wal", comparison) && !leaf.Equals(name + "-shm", comparison)) return null;
                }
            }
            catch (Exception bodyFailure) { entries.RecordBodyFailure(bodyFailure); throw; }
        }

        var paths = new[] { options.DatabasePath, options.DatabasePath + "-wal", options.DatabasePath + "-shm" };
        var files = new RecoveryFileEvidence[paths.Length];
        for (var index = 0; index < paths.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(paths[index]).LinkTarget is not null) return null;
            try
            {
                var stream = AcquireProfileSqlPhysicalResource(() => new FileStream(paths[index], FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan));
                await using var profilePhysical1 = RetainProfileSqlResource(stream);
                try
                {
                    var length = stream.Length;
                    var digest = await ProfilePhysicalHash.HashDataAsync(stream, cancellationToken, ProfileMutationDomain.CurrentPhysicalResources);
                    if (stream.Length != length) return null;
                    files[index] = new RecoveryFileEvidence(true, length, Convert.ToHexString(digest));

                }
                catch (Exception profileBodyFailure)
                {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (FileNotFoundException) { files[index] = new RecoveryFileEvidence(false, 0, ""); }
            catch (DirectoryNotFoundException) { return null; }
        }
        // Missing/empty database is initialization, never a corruption observation.
        return files[0].Present && files[0].Length > 0 ? new StartupRecoveryEvidence(files) : null;
    }

    private async Task<RecoveryDiagnosticKeys> ReadRecoveryDiagnosticKeysAsync(CancellationToken cancellationToken)
    {
        try { return await ReadExistingRecoveryKeysCoreAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { throw RecoveryAdmissionUnavailable(); }
    }

    private async Task<RecoveryDiagnosticKeys> ReadExistingRecoveryKeysCoreAsync(CancellationToken cancellationToken)
    {
        if (!options.EncryptAtRest) return new RecoveryDiagnosticKeys(null, []);
        if (secretStore is null) throw RecoveryAdmissionUnavailable();
        var passphrase = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken);
        var encodedBlobKey = await secretStore.ReadAsync($"{options.EncryptionKeyName}.blobs.v1", cancellationToken);
        if (string.IsNullOrWhiteSpace(passphrase) || string.IsNullOrWhiteSpace(encodedBlobKey))
            throw RecoveryAdmissionUnavailable();
        byte[] blobKey;
        try { blobKey = Convert.FromBase64String(encodedBlobKey); }
        catch (FormatException) { throw RecoveryAdmissionUnavailable(); }
        byte[]? passphraseBytes = null;
        try
        {
            if (blobKey.Length != 32) throw RecoveryAdmissionUnavailable();
            // DB passphrases are exact UTF-8 strings; do not trim/base64-decode them.
            // This in-memory comparison is not an authenticated durable key witness.
            passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
            using var hashPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
                () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), ProfileMutationDomain.CurrentPhysicalResources);
            var hash = hashPhysicalScope.Value;
            try
            {
                hash.AppendData("Tapal.RecoveryDiagnosticKeys.v1\0"u8);
                hash.AppendData(blobKey); // Fixed 32-byte boundary before the passphrase.
                hash.AppendData(passphraseBytes);
                return new RecoveryDiagnosticKeys(passphrase, hash.GetHashAndReset());

            }
            catch (Exception physicalBodyFailure)
            { hashPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blobKey);
            if (passphraseBytes is not null) CryptographicOperations.ZeroMemory(passphraseBytes);
        }
    }

    private async Task<bool> HasMalformedRecoveryWalHeaderAsync(StartupRecoveryEvidence evidence, CancellationToken cancellationToken)
    {
        if (!evidence.Files[1].Present || evidence.Files[1].Length == 0) return false;
        if (evidence.Files[1].Length < 32) return true;
        var header = new byte[32];
        var stream = AcquireProfileSqlPhysicalResource(() => new FileStream(options.DatabasePath + "-wal", FileMode.Open,
            FileAccess.Read, FileShare.Read, 32, FileOptions.Asynchronous));
        await using var profilePhysical2 = RetainProfileSqlResource(stream);
        try
        {
            await stream.ReadExactlyAsync(header, cancellationToken);
            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var encodedPageSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            var pageSize = encodedPageSize == 1 ? 65536u : encodedPageSize;
            return magic is not (0x377F0682 or 0x377F0683) ||
                pageSize is < 512 or > 65536 || (pageSize & (pageSize - 1)) != 0;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<StartupIntegrityFailure?> DiagnoseRecoveryCopyAsync(string copy, string? passphrase,
        bool malformedWal, CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();
        var authenticatedSchema = false;
        var compatibleHistory = false;
        var connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = copy, Pooling = false, Mode = SqliteOpenMode.ReadWrite
            }.ToString()));
        await using var profilePhysical3 = RetainProfileSqlResource(connection);
        try
        {
            try
            {
                await connection.OpenAsync(cancellationToken);
                if (options.EncryptAtRest)
                {
                    var key = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
                    await using var profilePhysical4 = RetainProfileSqlResource(key);
                    try
                    {
                        key.CommandText = $"PRAGMA key = '{EscapePragmaString(passphrase!)}';";
                        await key.ExecuteNonQueryAsync(cancellationToken);
                        var version = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
                        await using var profilePhysical5 = RetainProfileSqlResource(version);
                        try
                        {
                            version.CommandText = "PRAGMA cipher_version;";
                            if (string.IsNullOrWhiteSpace((await version.ExecuteScalarAsync(cancellationToken))?.ToString()))
                                throw RecoveryAdmissionUnavailable();

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                {
                    var schema = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
                    await using var profilePhysical6 = RetainProfileSqlResource(schema);
                    try
                    {
                        schema.CommandText = "SELECT count(*) FROM sqlite_schema;";
                        await schema.ExecuteScalarAsync(cancellationToken);
                        authenticatedSchema = true;
                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                // A readable schema alone cannot authorize rebuilding a newer or
                // unsupported mailbox. Reuse the ordinary migration-history policy
                // on this same owned copy before either corruption classification.
                await RequireCompatibleMigrationHistoryAsync(connection, cancellationToken);
                compatibleHistory = true;
                // A malformed original WAL cannot establish database/configuration
                // provenance. Only a successful schema read of the DB-only copy permits
                // this classification until durable generation witnesses are available.
                if (malformedWal) return StartupIntegrityFailure.WalHeader;
                var check = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
                await using var profilePhysical7 = RetainProfileSqlResource(check);
                try
                {
                    check.CommandText = "PRAGMA quick_check(1);";
                    var result = (await check.ExecuteScalarAsync(cancellationToken))?.ToString();
                    return string.IsNullOrWhiteSpace(result) || string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase)
                        ? null : StartupIntegrityFailure.Database;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26)
            {
                // Even configured plaintext may actually be healthy ciphertext opened
                // with the wrong configuration. Unreadable-schema errors alone cannot
                // authorize moving either format; a caller option is not provenance.
                // Corruption while reading compatibility evidence is still unknown
                // history, not permission to replace the original mailbox.
                if (!authenticatedSchema || !compatibleHistory) return null;
                return malformedWal ? StartupIntegrityFailure.WalHeader : StartupIntegrityFailure.Database;
            }
            catch (SqliteException exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                throw translated;
            }
            catch (SqliteException) { throw RecoveryAdmissionUnavailable(); }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task CopyRecoveryFileAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var input = AcquireProfileSqlPhysicalResource(() => new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan));
        await using var profilePhysical8 = RetainProfileSqlResource(input);
        try
        {
            var settings = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 81920, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            if (!OperatingSystem.IsWindows()) settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var output = AcquireProfileSqlPhysicalResource(() => new FileStream(destination, settings));
            await using var profilePhysical9 = RetainProfileSqlResource(output);
            try
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private void RequireDiagnosticOutsidePayload(string scratch)
    {
        var fullScratch = LocalStorageDirectoryAliases.Resolve(scratch);
        foreach (var root in new[] { options.BlobRoot, Path.Combine(Path.GetDirectoryName(options.DatabasePath)!, "recovery") })
        {
            var fullRoot = LocalStorageDirectoryAliases.Resolve(root);
            if (MailStoreLayout.PathsOverlap(fullScratch, fullRoot))
                throw RecoveryAdmissionUnavailable();
        }
    }

    private static LocalStoreFailureException RecoveryAdmissionUnavailable() => new(
        LocalStoreFailureKind.Unavailable,
        "Tapal could not confirm that the current local mailbox can be rebuilt safely.",
        "Unlock or repair secure storage, verify the mailbox configuration, then retry initialization. This recovery check did not move mailbox files.",
        new InvalidOperationException("A current, unchanged startup integrity observation is required."));
}
