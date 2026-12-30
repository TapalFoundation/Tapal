using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task RegisterLocalImportEmlxSourceAsync(LocalImportEmlxSourceObservation observation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        cancellationToken.ThrowIfCancellationRequested();
        var value = observation with { };
        ValidateSourceRunFingerprint(value.RunFingerprint);
        ValidateSourceToken(value.SourceId);
        ValidateSourceIdentifier(value.TargetAccountId, nameof(observation.TargetAccountId));
        ValidateSourceIdentifier(value.DestinationFolderId, nameof(observation.DestinationFolderId));
        ValidatePrivateSourcePath(value.PrivateAbsolutePath);
        ValidateSourceInstant(value.ObservedAtUtc);
        if (value.PolicyVersion != 1 || value.MaximumMimeBytes <= 0 || value.MaximumMimeBytes > Array.MaxLength ||
            value.MaximumTrailerBytes is < 0 or > 64 * 1024 * 1024 ||
            value.MaximumMimeDepth is < 1 or > 256 || value.MaximumEntities <= 0 ||
            value.MaximumDecodedAttachmentBytes <= 0 || value.MaximumDecodedAttachmentBytes > Array.MaxLength ||
            value.MaximumAggregateDecodedBytes < value.MaximumDecodedAttachmentBytes ||
            value.MaximumAggregateDecodedBytes > Array.MaxLength ||
            value.MaximumProjectedTextCharacters <= 0)
            throw new ArgumentException("Invalid EMLX observation resource policy.", nameof(observation));
        if (value.EnvelopeLength is < 2 or > 12 || value.MimeOffset != value.EnvelopeLength ||
            value.MimeLength < 0 || value.MimeLength > value.MaximumMimeBytes ||
            value.TrailerOffset != value.MimeOffset + value.MimeLength ||
            value.TrailerLength < 0 || value.TrailerLength > value.MaximumTrailerBytes ||
            value.ContainerLength != value.TrailerOffset + value.TrailerLength ||
            !IsSourceHash(value.EnvelopeFingerprint, "emlx-envelope-v1:sha256:") ||
            !IsSourceHash(value.MimeFingerprint, "mime-bytes-v2:sha256:") ||
            !IsSourceHash(value.TrailerFingerprint, "emlx-trailer-v1:sha256:") ||
            !IsSourceHash(value.ContainerFingerprint, "emlx-container-v1:sha256:"))
            throw new ArgumentException("Invalid complete EMLX source byte ranges or fingerprints.", nameof(observation));

        (string Name, object? Value)[] columns =
        [
            ("run_fingerprint", value.RunFingerprint), ("source_id", value.SourceId),
            ("target_account_id", value.TargetAccountId),
            ("destination_folder_id", value.DestinationFolderId),
            ("private_absolute_path", value.PrivateAbsolutePath),
            ("policy_version", value.PolicyVersion),
            ("maximum_mime_bytes", value.MaximumMimeBytes),
            ("maximum_trailer_bytes", value.MaximumTrailerBytes),
            ("maximum_mime_depth", value.MaximumMimeDepth),
            ("maximum_entities", value.MaximumEntities),
            ("maximum_decoded_attachment_bytes", value.MaximumDecodedAttachmentBytes),
            ("maximum_aggregate_decoded_bytes", value.MaximumAggregateDecodedBytes),
            ("maximum_projected_text_characters", value.MaximumProjectedTextCharacters),
            ("envelope_length", value.EnvelopeLength), ("mime_offset", value.MimeOffset),
            ("mime_length", value.MimeLength), ("trailer_offset", value.TrailerOffset),
            ("trailer_length", value.TrailerLength), ("container_length", value.ContainerLength),
            ("envelope_fingerprint", value.EnvelopeFingerprint),
            ("mime_fingerprint", value.MimeFingerprint),
            ("trailer_fingerprint", value.TrailerFingerprint),
            ("container_fingerprint", value.ContainerFingerprint),
            ("observed_at_utc", FormatInstant(value.ObservedAtUtc))
        ];
        return PersistSourceProvenanceAsync("local_import_emlx_source_observations",
            "run_fingerprint, source_id", columns,
            async (connection, transaction) =>
                await ScalarAsync<long>(connection, """
                    SELECT COUNT(*) FROM accounts AS a
                    JOIN folders AS f ON f.account_id = a.id
                    WHERE a.id = $account AND f.id = $folder
                        AND a.provider_kind = 'AppleMailImport';
                    """, cancellationToken, transaction,
                    ("$account", value.TargetAccountId),
                    ("$folder", value.DestinationFolderId)) == 1,
            cancellationToken);
    }

    public Task RegisterLocalImportSourceRunAsync(LocalImportSourceRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(run.Policy);
        cancellationToken.ThrowIfCancellationRequested();
        // All members are immutable primitives; snapshot before returning a task.
        var value = run with { Policy = run.Policy with { } };
        ValidateSourceRunFingerprint(value.RunFingerprint);
        ValidateSourceIdentifier(value.TargetAccountId, nameof(run.TargetAccountId));
        ValidateSourceInstant(value.CreatedAtUtc);
        if (value.Kind is not (LocalImportSourceRunKind.Mbox or LocalImportSourceRunKind.Thunderbird))
            throw new ArgumentException("Unsupported import source run kind.", nameof(run));
        value.Policy.Validate();
        var p = value.Policy;
        (string Name, object? Value)[] columns =
        [
            ("run_fingerprint", value.RunFingerprint), ("kind", (int)value.Kind),
            ("target_account_id", value.TargetAccountId), ("policy_version", p.Version),
            ("reader_policy", p.ReaderPolicy), ("maximum_raw_bytes", p.MaximumRawBytes),
            ("maximum_mime_depth", p.MaximumMimeDepth), ("maximum_entities", p.MaximumEntities),
            ("maximum_decoded_attachment_bytes", p.MaximumDecodedAttachmentBytes),
            ("maximum_aggregate_decoded_bytes", p.MaximumAggregateDecodedBytes),
            ("maximum_projected_text_characters", p.MaximumProjectedTextCharacters),
            ("maximum_encoded_record_bytes", p.MaximumEncodedRecordBytes),
            ("maximum_envelope_bytes", p.MaximumEnvelopeBytes),
            ("maximum_header_lookahead_bytes", p.MaximumHeaderLookaheadBytes),
            ("created_at_utc", FormatInstant(value.CreatedAtUtc))
        ];
        return PersistSourceProvenanceAsync("local_import_source_runs", "run_fingerprint", columns,
            async (connection, transaction) =>
                await ScalarAsync<long>(connection, """
                    SELECT COUNT(*) FROM accounts WHERE id = $account
                        AND provider_kind IN ('AppleMailImport', 'ThunderbirdImport', 'Maildir');
                    """, cancellationToken, transaction, ("$account", value.TargetAccountId)) == 1,
            cancellationToken,
            async (connection, transaction, inserted) =>
            {
                if (!inserted || value.Kind != LocalImportSourceRunKind.Thunderbird) return;
                if (await ScalarAsync<long>(connection, """
                    SELECT COUNT(*) FROM accounts WHERE id = $account AND provider_kind = 'ThunderbirdImport';
                    """, cancellationToken, transaction, ("$account", value.TargetAccountId)) != 1)
                    throw new InvalidOperationException("A Thunderbird source run requires a Thunderbird import account.");
                // The old active pointer is about to be overwritten by this
                // pending run. Capture that exact same-account predecessor in
                // the registration transaction; an absent/pending/invalidated
                // pointer contributes no nomination and cannot be inferred later.
                await ExecuteNonQueryAsync(connection, """
                    INSERT INTO local_import_thunderbird_predecessor_nominations
                        (successor_run, account_id, predecessor_run)
                    SELECT $run, $account, active.run_fingerprint
                    FROM local_import_active_thunderbird_runs AS active
                    JOIN local_import_source_runs AS old
                        ON old.run_fingerprint = active.run_fingerprint
                    WHERE active.account_id IS $account AND active.is_active = 1
                      AND active.run_fingerprint IS NOT $run
                      AND old.kind = 2 AND old.target_account_id IS $account;
                    """, cancellationToken, transaction,
                    ("$account", value.TargetAccountId), ("$run", value.RunFingerprint));
                await ExecuteNonQueryAsync(connection, """
                    INSERT INTO local_import_active_thunderbird_runs (account_id, run_fingerprint, is_active)
                    VALUES ($account, $run, 0)
                    ON CONFLICT(account_id) DO UPDATE SET
                        run_fingerprint = excluded.run_fingerprint, is_active = 0;
                    """, cancellationToken, transaction,
                    ("$account", value.TargetAccountId), ("$run", value.RunFingerprint));
            });
    }

    public async Task ActivateThunderbirdImportRunAsync(string accountId, string runFingerprint,
        IReadOnlyList<MailFolder> expectedFolders, CancellationToken cancellationToken)
    {
        ValidateSourceIdentifier(accountId, nameof(accountId));
        ValidateSourceRunFingerprint(runFingerprint);
        ArgumentNullException.ThrowIfNull(expectedFolders);
        if (expectedFolders.Count is < 1 or > 20_000)
            throw new ArgumentException("The Thunderbird source folder set is empty or exceeds its limit.", nameof(expectedFolders));
        var expected = new Dictionary<string, MailFolder>(StringComparer.Ordinal);
        foreach (var folder in expectedFolders)
        {
            ArgumentNullException.ThrowIfNull(folder);
            ValidateSourceIdentifier(folder.Id, nameof(expectedFolders));
            if (!string.Equals(folder.AccountId, accountId, StringComparison.Ordinal) ||
                !expected.TryAdd(folder.Id, folder))
                throw new ArgumentException("The Thunderbird source folder set is not unique for this account.", nameof(expectedFolders));
        }
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    {
            var read = CreateCommand(connection, """
            SELECT id, name, kind, provider_path FROM folders WHERE account_id = $account;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(read);
                        try
                        {
                            AddParameter(read, "$account", accountId);
                            var rows = await AcquireProfileSqlPhysicalResourceAsync(async () => await read.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(rows);
                            try
                            {
                                var seen = 0;
                                while (await rows.ReadAsync(cancellationToken))
                                {
                                    var id = rows.GetString(0);
                                    if (!expected.TryGetValue(id, out var folder) ||
                                        !string.Equals(rows.GetString(1), folder.Name, StringComparison.Ordinal) ||
                                        !string.Equals(rows.GetString(2), folder.Kind.ToString(), StringComparison.Ordinal) ||
                                        !string.Equals(rows.IsDBNull(3) ? null : rows.GetString(3), folder.ProviderPath, StringComparison.Ordinal))
                                        throw new InvalidOperationException("The Thunderbird source folder set changed before activation.");
                                    seen++;
                                }
                                if (seen != expected.Count)
                                    throw new InvalidOperationException("The Thunderbird source folder set changed before activation.");

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
        await ExecuteNonQueryAsync(connection, """
            UPDATE local_import_active_thunderbird_runs SET is_active = 1
            WHERE account_id = $account AND run_fingerprint = $run AND is_active = 0
              AND EXISTS (SELECT 1 FROM accounts WHERE id = $account AND provider_kind = 'ThunderbirdImport')
              AND EXISTS (SELECT 1 FROM local_import_source_runs
                  WHERE run_fingerprint = $run AND target_account_id = $account AND kind = 2);
            """, cancellationToken, transaction, ("$account", accountId), ("$run", runFingerprint));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                        throw new InvalidOperationException("The Thunderbird source run is no longer the pending generation.");
                    // Only the verified activation transaction may confirm a predecessor
                    // nomination. No nomination means no immutable supersession witness;
                    // source/run timestamps or a merely different pointer are insufficient.
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO local_import_thunderbird_activated_supersessions
                (successor_run, account_id, predecessor_run)
            SELECT nomination.successor_run, nomination.account_id, nomination.predecessor_run
            FROM local_import_thunderbird_predecessor_nominations AS nomination
            WHERE nomination.successor_run IS $run AND nomination.account_id IS $account;
            """, cancellationToken, transaction, ("$account", accountId), ("$run", runFingerprint));
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<string?> ReadActiveThunderbirdImportRunAsync(string accountId,
        CancellationToken cancellationToken)
    {
        ValidateSourceIdentifier(accountId, nameof(accountId));
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical6 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical6.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical7 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, """
            SELECT active.run_fingerprint
            FROM local_import_active_thunderbird_runs AS active
            JOIN local_import_source_runs AS source ON source.run_fingerprint = active.run_fingerprint
            JOIN accounts AS account ON account.id = active.account_id
            WHERE active.account_id = $account AND active.is_active = 1
              AND source.target_account_id = active.account_id
              AND source.kind = 2 AND account.provider_kind = 'ThunderbirdImport';
            """);
                await using var profilePhysical8 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$account", accountId);
                    return await command.ExecuteScalarAsync(cancellationToken) as string;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task InvalidateThunderbirdImportRunAsync(string runFingerprint,
        CancellationToken cancellationToken)
    {
        ValidateSourceRunFingerprint(runFingerprint);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical9 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical9.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical10 = RetainProfileSqlResource(connection);
            try
            {
        await ExecuteNonQueryAsync(connection, """
            UPDATE local_import_active_thunderbird_runs SET is_active = 2
            WHERE run_fingerprint = $run AND is_active IN (0, 1);
            """, cancellationToken, null, ("$run", runFingerprint));

            }
            catch (Exception profileBodyFailure)
            {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task RegisterLocalImportSourceFileAsync(LocalImportSourceFile source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        var value = source with { };
        ValidateSourceRunFingerprint(value.RunFingerprint);
        ValidateSourceToken(value.SourceId);
        ValidateSourceIdentifier(value.DestinationFolderId, nameof(source.DestinationFolderId));
        ValidateSourceInstant(value.RegisteredAtUtc);
        if (value.Kind is not (LocalImportSourceFileKind.Mbox or LocalImportSourceFileKind.Eml))
            throw new ArgumentException("Unsupported import source file kind.", nameof(source));
        ValidatePrivateSourcePath(value.PrivateAbsolutePath);
        (string Name, object? Value)[] columns =
        [
            ("run_fingerprint", value.RunFingerprint), ("source_id", value.SourceId),
            ("kind", (int)value.Kind), ("private_absolute_path", value.PrivateAbsolutePath),
            ("destination_folder_id", value.DestinationFolderId),
            ("registered_at_utc", FormatInstant(value.RegisteredAtUtc))
        ];
        return PersistSourceProvenanceAsync("local_import_source_files", "run_fingerprint, source_id", columns,
            async (connection, transaction) =>
                await ScalarAsync<long>(connection, """
                    SELECT COUNT(*) FROM local_import_source_runs AS r
                    JOIN accounts AS a ON a.id = r.target_account_id
                    JOIN folders AS f ON f.account_id = a.id
                    WHERE r.run_fingerprint = $run AND f.id = $folder
                        AND a.provider_kind IN ('AppleMailImport', 'ThunderbirdImport', 'Maildir')
                        AND r.created_at_utc <= $registered;
                    """, cancellationToken, transaction, ("$run", value.RunFingerprint),
                    ("$folder", value.DestinationFolderId), ("$registered", FormatInstant(value.RegisteredAtUtc))) == 1,
            cancellationToken);
    }

    public Task RecordLocalImportSourceObservationAsync(LocalImportSourceObservation observation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        cancellationToken.ThrowIfCancellationRequested();
        var value = observation with { };
        ValidateSourceRunFingerprint(value.RunFingerprint);
        ValidateSourceToken(value.SourceId);
        ArgumentOutOfRangeException.ThrowIfNegative(value.Offset);
        if (value.DetailCode is not null && (value.DetailCode.Length is < 1 or > 128 ||
            value.DetailCode.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':'))))
            throw new ArgumentException("Source observation detail must be a bounded machine code.", nameof(observation));
        if (value.Kind == LocalImportSourceObservationKind.Record)
        {
            if (value.EncodedLength is not { } length || length < 0 || length > long.MaxValue - value.Offset ||
                !(IsSourceHash(value.WireFingerprint, "mbox-wire-v1:sha256:") ||
                  IsSourceHash(value.WireFingerprint, "mime-bytes-v2:sha256:")) ||
                (value.MimeFingerprint is not null && (!IsSourceHash(value.MimeFingerprint, "mime-bytes-v2:sha256:") ||
                    (IsSourceHash(value.WireFingerprint, "mime-bytes-v2:sha256:") &&
                     !string.Equals(value.WireFingerprint, value.MimeFingerprint, StringComparison.Ordinal)))))
                throw new ArgumentException("Invalid complete source record observation.", nameof(observation));
        }
        else if (value.Kind != LocalImportSourceObservationKind.HeldRemainder ||
            value.EncodedLength is not null || value.WireFingerprint is not null ||
            value.MimeFingerprint is not null || value.DetailCode is null)
            throw new ArgumentException("Held source remainder requires unknown length/hashes and a detail code.", nameof(observation));
        (string Name, object? Value)[] columns =
        [
            ("run_fingerprint", value.RunFingerprint), ("source_id", value.SourceId),
            ("kind", (int)value.Kind), ("source_offset", value.Offset),
            ("encoded_length", value.EncodedLength), ("wire_fingerprint", value.WireFingerprint),
            ("mime_fingerprint", value.MimeFingerprint), ("detail_code", value.DetailCode)
        ];
        var wireKind = IsSourceHash(value.WireFingerprint, "mbox-wire-v1:sha256:") ? 1 : 2;
        return PersistSourceProvenanceAsync("local_import_source_observations",
            "run_fingerprint, source_id, kind, source_offset", columns,
            async (connection, transaction) =>
                await ScalarAsync<long>(connection, """
                    SELECT COUNT(*) FROM local_import_source_files AS s
                    JOIN local_import_source_runs AS r ON r.run_fingerprint = s.run_fingerprint
                    JOIN accounts AS a ON a.id = r.target_account_id
                    JOIN folders AS f ON f.id = s.destination_folder_id AND f.account_id = a.id
                    WHERE s.run_fingerprint = $run AND s.source_id = $source
                        AND a.provider_kind IN ('AppleMailImport', 'ThunderbirdImport', 'Maildir')
                        AND (s.kind <> 2 OR $offset = 0)
                        AND ($kind = 2 OR (s.kind = $wireKind AND (
                            (s.kind = 1 AND $length BETWEEN 1 AND r.maximum_encoded_record_bytes)
                            OR (s.kind = 2 AND $length BETWEEN 0 AND r.maximum_raw_bytes))));
                    """, cancellationToken, transaction, ("$run", value.RunFingerprint),
                    ("$source", value.SourceId), ("$kind", (int)value.Kind),
                    ("$offset", value.Offset), ("$length", value.EncodedLength), ("$wireKind", wireKind)) == 1,
            cancellationToken);
    }

    private async Task PersistSourceProvenanceAsync(string table, string keyColumns,
        (string Name, object? Value)[] columns,
        Func<SqliteConnection, SqliteTransaction, Task<bool>> validateRelationship,
        CancellationToken cancellationToken,
        Func<SqliteConnection, SqliteTransaction, bool, Task>? afterRegistration = null)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical11 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical11.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical12 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical13 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    if (!await validateRelationship(connection, transaction))
                        throw new InvalidOperationException("Import source provenance destination or source relationship is invalid.");
                    // SQL identifiers are private source constants, never caller-provided.
                    var parameters = columns.Select((column, index) => ($"$v{index}", column.Value)).ToArray();
                    var names = string.Join(", ", columns.Select(column => column.Name));
                    var values = string.Join(", ", parameters.Select(parameter => parameter.Item1));
                    await ExecuteNonQueryAsync(connection,
                        $"INSERT INTO {table} ({names}) VALUES ({values}) ON CONFLICT ({keyColumns}) DO NOTHING;",
                        cancellationToken, transaction, parameters);
                    var inserted = await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) == 1;
                    // Compare every immutable field, including nullable values, on repeated
                    // keys. Never use REPLACE or UPDATE to repurpose an existing identity.
                    var match = string.Join(" AND ", columns.Select((column, index) => $"{column.Name} IS $v{index}"));
                    if (await ScalarAsync<long>(connection, $"SELECT COUNT(*) FROM {table} WHERE {match};",
                        cancellationToken, transaction, parameters) != 1)
                        throw new InvalidOperationException("Import source provenance conflicts with an immutable registration.");
                    if (afterRegistration is not null)
                        await afterRegistration(connection, transaction, inserted);
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void ValidateSourceRunFingerprint(string value)
    {
        if (!IsSourceLowerHex(value, 24)) throw new ArgumentException("Invalid import run fingerprint.");
    }

    private static void ValidateSourceToken(string value)
    {
        if (!IsSourceLowerHex(value, 32)) throw new ArgumentException("Invalid import source token.");
    }

    private static bool IsSourceLowerHex(string? value, int length) =>
        value is not null && value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsSourceHash(string? value, string prefix) =>
        value is not null && value.StartsWith(prefix, StringComparison.Ordinal) &&
        IsSourceLowerHex(value[prefix.Length..], 64);

    private static void ValidateSourceIdentifier(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Any(char.IsControl))
            throw new ArgumentException("Invalid source destination identifier.", parameter);
    }

    private static void ValidateSourceInstant(DateTimeOffset instant)
    {
        if (instant == DateTimeOffset.MinValue || instant.Offset != TimeSpan.Zero)
            throw new ArgumentException("Import source timestamps must be nondefault UTC instants.");
    }

    private static void ValidatePrivateSourcePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32768 || path.IndexOf('\0') >= 0 ||
            !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Import source path must be a bounded absolute path.");
        for (var index = 0; index < path.Length; index++)
        {
            if (!char.IsSurrogate(path[index])) continue;
            if (!char.IsHighSurrogate(path[index]) || index + 1 >= path.Length || !char.IsLowSurrogate(path[++index]))
                throw new ArgumentException("Import source path has invalid Unicode.");
        }
    }
}
