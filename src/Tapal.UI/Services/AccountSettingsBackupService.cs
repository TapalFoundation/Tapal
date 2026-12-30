using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Release;

namespace Tapal.App.Services;

public sealed record AccountSettingsBackupResult(
    int AccountCount,
    string Path,
    string Message);

public sealed class AccountSettingsBackupImportFailedException : InvalidOperationException
{
    public AccountSettingsBackupImportFailedException(int acknowledgedAccountWrites,
        bool currentWriteMayHaveCompleted, Exception innerException)
        : base(innerException is AccountConfigurationFreshOnlyConflictException
            ? AccountSettingsBackupService.ImportConflictMessage(acknowledgedAccountWrites)
            : AccountSettingsBackupService.ImportFailureMessage(acknowledgedAccountWrites,
                currentWriteMayHaveCompleted, cancelled: false), innerException)
    {
        AcknowledgedAccountWrites = acknowledgedAccountWrites;
        CurrentWriteMayHaveCompleted = currentWriteMayHaveCompleted;
    }

    public int AcknowledgedAccountWrites { get; }
    public bool CurrentWriteMayHaveCompleted { get; }
}

public sealed class AccountSettingsBackupImportCanceledException : OperationCanceledException
{
    public AccountSettingsBackupImportCanceledException(int acknowledgedAccountWrites,
        bool currentWriteMayHaveCompleted, OperationCanceledException innerException)
        : base(AccountSettingsBackupService.ImportFailureMessage(acknowledgedAccountWrites,
            currentWriteMayHaveCompleted, cancelled: true), innerException, innerException.CancellationToken)
    {
        AcknowledgedAccountWrites = acknowledgedAccountWrites;
        CurrentWriteMayHaveCompleted = currentWriteMayHaveCompleted;
    }

    public int AcknowledgedAccountWrites { get; }
    public bool CurrentWriteMayHaveCompleted { get; }
}

public sealed record AccountSettingsBackupDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<AccountSettingsBackupAccount> Accounts);

public sealed record AccountSettingsBackupAccount(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    string ProviderProfileId,
    string ImapHost,
    int ImapPort,
    MailTransportSecurity ImapSecurity,
    string SmtpHost,
    int SmtpPort,
    MailTransportSecurity SmtpSecurity,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    int MaxMessagesPerFolder,
    bool DownloadBodies,
    SyncPolicy? SyncPolicy,
    IReadOnlyList<MailIdentity>? Identities,
    IReadOnlyList<string>? Aliases,
    string? NotificationMode = null,
    string? FocusNotificationMode = null,
    NotificationSoundSelection? SoundOverride = null)
{
    // Schemas 5 and 6 carry an explicit current choice. Older backups retain
    // the historical include-everything baseline when imported.
    public MailSpecialFolderViewPolicy? SpecialFolderPolicy { get; init; }
    public bool? SpecialFolderBaselineNewInstall { get; init; }
    public IReadOnlyList<MailIdentityRecipientDefaults>? RecipientDefaults { get; init; }
}

public sealed class AccountSettingsBackupService
{
    public const int CurrentSchemaVersion = 6;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly AccountConfigurationStore configurationStore;
    private readonly TapalPqcBackupEnvelopeService pqcEnvelopeService;

    public AccountSettingsBackupService(
        IPlatformServices platformServices,
        AccountConfigurationStore configurationStore,
        TapalPqcBackupEnvelopeService? pqcEnvelopeService = null)
    {
        this.configurationStore = configurationStore;
        this.pqcEnvelopeService = pqcEnvelopeService ?? new TapalPqcBackupEnvelopeService();
        DefaultBackupPath = Path.Combine(
            platformServices.Paths.ConfigDirectory,
            "tapal-account-settings-backup.json");
    }

    public string DefaultBackupPath { get; }

    public Task<AccountSettingsBackupResult> ExportAsync(CancellationToken cancellationToken) =>
        ExportAsync(DefaultBackupPath, cancellationToken);

    public async Task<AccountSettingsBackupResult> ExportAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var document = await CreateBackupDocumentAsync(cancellationToken);
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
            cancellationToken);

        return new AccountSettingsBackupResult(
            document.Accounts.Count,
            path,
            $"Exported {document.Accounts.Count} account setting(s), including login usernames, without passwords or tokens.");
    }

    public async Task<AccountSettingsBackupResult> ExportEncryptedEnvelopeAsync(
        string path,
        ReadOnlyMemory<byte> recipientMlKem1024PublicKey,
        ReadOnlyMemory<byte> signingMlDsa87PrivateKey,
        ReadOnlyMemory<byte> signingMlDsa87PublicKey,
        CancellationToken cancellationToken,
        string context = TapalPqcBackupEnvelopeService.DefaultContext)
    {
        var document = await CreateBackupDocumentAsync(cancellationToken);
        var plaintextBytes = AppJsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        TapalPqcBackupEnvelopeDocument envelope;
        try
        {
            envelope = pqcEnvelopeService.SealAndSign(
                plaintextBytes,
                recipientMlKem1024PublicKey.Span,
                signingMlDsa87PrivateKey.Span,
                signingMlDsa87PublicKey.Span,
                context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }

        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            TapalPqcBackupEnvelopeService.SerializeEnvelopeJson(envelope) + Environment.NewLine,
            cancellationToken);

        return new AccountSettingsBackupResult(
            document.Accounts.Count,
            path,
            $"Exported {document.Accounts.Count} account setting(s) in a CNSA 2.0 encrypted INNVTKE1 envelope without passwords or tokens.");
    }

    public Task<AccountSettingsBackupResult> ImportAsync(CancellationToken cancellationToken) =>
        ImportAsync(DefaultBackupPath, cancellationToken);

    public async Task<AccountSettingsBackupResult> ImportAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Account settings backup file was not found.", path);
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        var document = ReadBackupDocument(text);
        return await ImportDocumentAsync(document, path, cancellationToken);
    }

    public async Task<AccountSettingsBackupResult> ImportEncryptedEnvelopeAsync(
        string path,
        ReadOnlyMemory<byte> recipientMlKem1024PrivateKey,
        ReadOnlyMemory<byte> expectedSigningMlDsa87PublicKey,
        CancellationToken cancellationToken,
        string expectedContext = TapalPqcBackupEnvelopeService.DefaultContext)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Encrypted account settings backup envelope was not found.", path);
        }

        var envelopeJson = await File.ReadAllTextAsync(path, cancellationToken);
        if (!TapalPqcBackupEnvelopeService.TryDeserializeEnvelopeJson(envelopeJson, out var envelope) ||
            envelope is null)
        {
            throw new InvalidDataException("Encrypted account settings backup envelope is malformed or unsupported.");
        }

        if (!pqcEnvelopeService.TryVerifyAndOpen(
                envelope,
                recipientMlKem1024PrivateKey.Span,
                expectedSigningMlDsa87PublicKey.Span,
                out var plaintextBytes,
                out var failureReason,
                expectedContext))
        {
            throw new CryptographicException(
                $"Encrypted account settings backup envelope verification or decryption failed ({failureReason}).");
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(plaintextBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }

        var document = ReadBackupDocument(text);
        return await ImportDocumentAsync(document, path, cancellationToken);
    }

    private async Task<AccountSettingsBackupDocument> CreateBackupDocumentAsync(CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var copied = new List<AccountSettingsBackupAccount>(accounts.Count);
        foreach (var listed in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, policy) = await configurationStore.ReadSpecialFolderBackupChoiceAsync(
                listed.AccountId, cancellationToken);
            if (current.WriterGeneration != listed.WriterGeneration ||
                current.AccountIncarnationId != listed.AccountIncarnationId)
                throw new InvalidOperationException("An account changed during backup; review and retry.");
            copied.Add(ToBackupAccount(current, policy));
        }

        return new AccountSettingsBackupDocument(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            copied);
    }

    private async Task<AccountSettingsBackupResult> ImportDocumentAsync(
        AccountSettingsBackupDocument document,
        string path,
        CancellationToken cancellationToken)
    {

        var acknowledgedAccountWrites = 0;
        var currentWriteMayHaveCompleted = false;
        try
        {
            foreach (var account in document.Accounts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stored = ToStoredAccount(account, document.SchemaVersion);
                var lease = await configurationStore.AcquireAccountSyncLeaseAsync(stored.AccountId, cancellationToken);
                Exception? primaryFailure = null;
                try
                {
                    // A backup contains settings, not authority to replace a live
                    // account or local archive with the same ID.
                    currentWriteMayHaveCompleted = true;
                    await configurationStore.SaveAsync(
                        stored,
                        cancellationToken,
                        lease,
                        replaceWriterGeneration: true,
                        requireAbsent: true);
                    currentWriteMayHaveCompleted = false;
                    acknowledgedAccountWrites++;
                }
                catch (Exception exception)
                {
                    if (exception is AccountConfigurationFreshOnlyConflictException)
                        currentWriteMayHaveCompleted = false;
                    primaryFailure = exception;
                    throw;
                }
                finally
                {
                    try { await lease.DisposeAsync(); }
                    catch when (primaryFailure is not null)
                    {
                        // Preserve the save failure/cancellation and its uncertain outcome.
                    }
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            throw new AccountSettingsBackupImportCanceledException(acknowledgedAccountWrites,
                currentWriteMayHaveCompleted, exception);
        }
        catch (Exception exception)
        {
            throw new AccountSettingsBackupImportFailedException(acknowledgedAccountWrites,
                currentWriteMayHaveCompleted, exception);
        }

        return new AccountSettingsBackupResult(
            acknowledgedAccountWrites,
            path,
            $"Acknowledged {acknowledgedAccountWrites} account settings write(s) with new local account IDs. Restored connections remain held pending explicit provider verification and local recovery.");
    }

    internal static string ImportFailureMessage(int acknowledgedAccountWrites,
        bool currentWriteMayHaveCompleted, bool cancelled) =>
        $"Account settings restore {(cancelled ? "stopped" : "failed")} after {acknowledgedAccountWrites} acknowledged account settings write(s). " +
        (currentWriteMayHaveCompleted ? "The last save may also have completed. " : string.Empty) +
        "Review the account settings. Restored connections remain held pending explicit provider verification and local recovery.";

    internal static string ImportConflictMessage(int acknowledgedAccountWrites) =>
        $"Account settings restore stopped after {acknowledgedAccountWrites} acknowledged account settings write(s): " +
        "fresh local account ID admission could not be confirmed against existing accounts, local archives, and retained IMAP recovery intents. That entry was not written. " +
        "Earlier entries may already have been added; review the backup and current accounts before retrying.";

    private static AccountSettingsBackupAccount ToBackupAccount(
        StoredImapSmtpAccount account, MailSpecialFolderViewPolicy policy) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            ProviderProfileId: account.ProviderProfileId,
            ImapHost: account.ImapHost,
            ImapPort: account.ImapPort,
            ImapSecurity: account.ImapSecurity,
            SmtpHost: account.SmtpHost,
            SmtpPort: account.SmtpPort,
            SmtpSecurity: account.SmtpSecurity,
            AuthenticationKind: account.AuthenticationKind,
            CredentialUserName: account.CredentialUserName,
            MaxMessagesPerFolder: account.MaxMessagesPerFolder,
            DownloadBodies: account.DownloadBodies,
            SyncPolicy: account.SyncPolicy,
            Identities: account.Identities,
            Aliases: account.Aliases,
            NotificationMode: NotificationAccountPolicy.Normalize(account.NotificationMode),
            FocusNotificationMode: NotificationAccountPolicy.Normalize(account.FocusNotificationMode),
            // A custom sound file is local to this installation and is never part of
            // an account-settings backup. Only portable built-in modes transfer.
            SoundOverride: account.SoundOverride is { IsValid: true, Mode: not NotificationSoundMode.Imported }
                ? account.SoundOverride : null)
        {
            SpecialFolderPolicy = policy,
            SpecialFolderBaselineNewInstall = account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall,
            RecipientDefaults = account.RecipientDefaults is { } defaults ? Array.AsReadOnly(defaults.ToArray()) : null
        };

    private static AccountSettingsBackupDocument ReadBackupDocument(string text)
    {
        using var parsed = JsonDocument.Parse(text);
        if (parsed.RootElement.ValueKind == JsonValueKind.Object &&
            parsed.RootElement.TryGetProperty("formatVersion", out var formatProp) &&
            string.Equals(formatProp.GetString(), TapalPqcBackupEnvelopeService.EnvelopeFormatVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Account settings backup is a CNSA 2.0 encrypted INNVTKE1 envelope. Use key-verified encrypted restore instead.");
        }

        RequireRecipientDefaultsBackupMetadata(parsed.RootElement);
        var document = AppJsonSerializer.Deserialize<AccountSettingsBackupDocument>(text, JsonOptions) ??
            throw new InvalidOperationException("Account settings backup file could not be read.");
        if (document.SchemaVersion is not (1 or 2 or 3 or 4 or 5 or CurrentSchemaVersion))
            throw new InvalidOperationException($"Account settings backup schema {document.SchemaVersion} is not supported.");
        RequireSpecialFolderChoicesForSchema(parsed.RootElement, document.SchemaVersion);
        return document;
    }

    private static void RequireRecipientDefaultsBackupMetadata(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return; // Original typed admission still decides legacy shape.
        var roots = root.EnumerateObject().Where(member => string.Equals(member.Name, "accounts", StringComparison.OrdinalIgnoreCase)).ToArray();
        var hasNewMetadata = false;
        foreach (var accounts in roots)
            if (accounts.Value.ValueKind == JsonValueKind.Array)
                foreach (var account in accounts.Value.EnumerateArray())
                    if (account.ValueKind == JsonValueKind.Object)
                        foreach (var member in account.EnumerateObject())
                        {
                            if (string.Equals(member.Name, "recipientDefaults", StringComparison.OrdinalIgnoreCase)) hasNewMetadata = true;
                            if (!string.Equals(member.Name, "identities", StringComparison.OrdinalIgnoreCase) || member.Value.ValueKind != JsonValueKind.Array) continue;
                            foreach (var identity in member.Value.EnumerateArray())
                                if (identity.ValueKind == JsonValueKind.Object && identity.EnumerateObject().Any(field =>
                                        string.Equals(field.Name, "recipientDefaultsContractVersion", StringComparison.OrdinalIgnoreCase))) hasNewMetadata = true;
                        }
        if (!hasNewMetadata) return; // Exact legacy1–5 rules remain in their original reader below.
        var schemas = root.EnumerateObject().Where(member => string.Equals(member.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (schemas.Length != 1 || schemas[0].Value.ValueKind != JsonValueKind.Number ||
            !schemas[0].Value.TryGetInt32(out var schema) || schema != CurrentSchemaVersion || roots.Length != 1 || roots[0].Value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The backup defaults metadata has an ambiguous or unsupported format.");
        var accountMembers = AppJsonSerializer.TypeInfo<AccountSettingsBackupAccount>(JsonOptions).Properties.Count;
        var identityMembers = AppJsonSerializer.TypeInfo<MailIdentity>(JsonOptions).Properties.Count;
        foreach (var account in roots[0].Value.EnumerateArray())
        {
            RequireUniqueBackupMetadataMembers(account, accountMembers);
            foreach (var member in account.EnumerateObject())
            {
                if (string.Equals(member.Name, "identities", StringComparison.OrdinalIgnoreCase) && member.Value.ValueKind == JsonValueKind.Array)
                    foreach (var identity in member.Value.EnumerateArray())
                    {
                        RequireUniqueBackupMetadataMembers(identity, identityMembers);
                        foreach (var field in identity.EnumerateObject())
                            if (string.Equals(field.Name, "recipientDefaultsContractVersion", StringComparison.OrdinalIgnoreCase) &&
                                (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt32(out var version) ||
                                 version != MailIdentity.CurrentRecipientDefaultsContractVersion))
                                throw new InvalidDataException("The backup identity defaults contract is unsupported.");
                    }
                if (!string.Equals(member.Name, "recipientDefaults", StringComparison.OrdinalIgnoreCase) || member.Value.ValueKind == JsonValueKind.Null) continue;
                if (member.Value.ValueKind != JsonValueKind.Array || member.Value.GetArrayLength() > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems)
                    throw new InvalidDataException("The backup defaults exceed the existing identity capacity or supported shape.");
                foreach (var entry in member.Value.EnumerateArray())
                {
                    RequireUniqueBackupMetadataMembers(entry, 8);
                    var fields = entry.EnumerateObject().ToArray();
                    if (fields.Length != 8) throw new InvalidDataException("A backup defaults entry is incomplete.");
                    foreach (var name in new[] { "schemaVersion", "accountIncarnationId", "identityId", "identityIncarnationId", "revision", "emailAddress", "cc", "bcc" })
                    {
                        var matches = fields.Where(field => string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (matches.Length != 1 || (name == "schemaVersion"
                                ? matches[0].Value.ValueKind != JsonValueKind.Number || !matches[0].Value.TryGetInt32(out var version) || version != 1
                                : matches[0].Value.ValueKind != JsonValueKind.String))
                            throw new InvalidDataException("A backup defaults entry is unsupported or incomplete.");
                    }
                }
            }
        }
    }

    private static void RequireUniqueBackupMetadataMembers(JsonElement value, int memberLimit)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A backup defaults metadata object is invalid.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in value.EnumerateObject())
            if (names.Count >= memberLimit || !names.Add(member.Name))
                throw new InvalidDataException("A backup defaults metadata object contains duplicate or unsupported members.");
    }

    private static void RequireSpecialFolderChoicesForSchema(JsonElement root, int schema)
    {
        var rootAccounts = root.ValueKind == JsonValueKind.Object
            ? root.EnumerateObject().Where(member =>
                string.Equals(member.Name, "accounts", StringComparison.OrdinalIgnoreCase)).ToArray()
            : Array.Empty<JsonProperty>();
        if (rootAccounts.Length != 1 ||
            rootAccounts[0].Value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The account backup has no account list.");
        foreach (var account in rootAccounts[0].Value.EnumerateArray())
        {
            if (account.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("An account backup entry is invalid.");
            var members = account.EnumerateObject().ToArray();
            var choices = members.Where(member => string.Equals(member.Name,
                "specialFolderPolicy", StringComparison.OrdinalIgnoreCase)).ToArray();
            var baselines = members.Where(member => string.Equals(member.Name,
                "specialFolderBaselineNewInstall", StringComparison.OrdinalIgnoreCase)).ToArray();
            var defaults = members.Where(member => string.Equals(member.Name, "recipientDefaults", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (schema < CurrentSchemaVersion && defaults.Length != 0 ||
                schema == CurrentSchemaVersion && (defaults.Length != 1 || defaults[0].Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null)))
                throw new InvalidDataException("The account backup has an unsupported or incomplete recipient defaults shape.");
            if (schema is not (5 or CurrentSchemaVersion))
            {
                if (choices.Length != 0 || baselines.Length != 0)
                    throw new InvalidDataException("An older account backup cannot contain a new special-folder choice.");
                continue;
            }
            if (choices.Length != 1 || choices[0].Value.ValueKind != JsonValueKind.Object ||
                baselines.Length != 1 || baselines[0].Value.ValueKind is not
                    (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("An account backup has an incomplete special-folder choice.");
            var flags = choices[0].Value.EnumerateObject().ToArray();
            foreach (var name in new[] { "showSentFolder", "showDraftsFolder",
                         "includeJunkInAllMail", "includeTrashInAllMail" })
            {
                var matches = flags.Where(member => string.Equals(member.Name, name,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1 || matches[0].Value.ValueKind is not
                    (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("An account backup has an incomplete special-folder choice.");
            }
            if (flags.Length != 4)
                throw new InvalidDataException("An account backup has an unknown special-folder choice.");
        }
    }

    private static StoredImapSmtpAccount ToStoredAccount(AccountSettingsBackupAccount account, int sourceSchema)
    {
        if (sourceSchema is 5 or CurrentSchemaVersion &&
            (account.SpecialFolderPolicy is null || account.SpecialFolderBaselineNewInstall is null))
            throw new InvalidDataException("The account backup has no complete special-folder choice and baseline.");
        if (account.SoundOverride is { } sound &&
            (!sound.IsValid || sound.Mode == NotificationSoundMode.Imported))
            throw new InvalidDataException(
                "The account backup contains an invalid or installation-local sound; review that entry before restoring it.");
        // A backup ID identifies the exported account; it is not authority to
        // revive that local incarnation, even after its SQL rows are erased.
        var exportedAccountId = account.AccountId?.Trim();
        var accountId = $"account-{Guid.NewGuid():N}";
        IReadOnlyList<MailIdentity>? identities = null;
        if (account.Identities is not null)
        {
            var remapped = new MailIdentity[account.Identities.Count];
            for (var index = 0; index < remapped.Length; index++)
            {
                var identity = account.Identities[index];
                if (identity is null || string.IsNullOrWhiteSpace(exportedAccountId) ||
                    !string.Equals(identity.AccountId, exportedAccountId, StringComparison.Ordinal))
                    throw new InvalidDataException("A backup identity is not owned by its exported account.");
                remapped[index] = identity with
                {
                    Id = index == 0 ? $"{accountId}:primary" : $"{accountId}:identity:{index}",
                    AccountId = accountId
                };
            }

            identities = remapped;
        }
        var emailAddress = account.EmailAddress.Trim();
        var displayName = string.IsNullOrWhiteSpace(account.DisplayName)
            ? emailAddress
            : account.DisplayName.Trim();
        var credentialUserName = string.IsNullOrWhiteSpace(account.CredentialUserName)
            ? emailAddress
            : account.CredentialUserName.Trim();

        var importedAt = DateTimeOffset.UtcNow;
        var health = new SyncHealth(
            SyncHealthState.ManualActionRequired,
            LastSuccessfulSync: null,
            LastAttemptAt: importedAt,
            UserAction: "This restored connection requires explicit provider verification and local recovery before syncing.",
            LastError: null,
            RetryStatus: "Connection held. Updating credentials or resuming sync does not release this hold.");
        var stored = new StoredImapSmtpAccount(
            AccountId: accountId,
            DisplayName: displayName,
            EmailAddress: emailAddress,
            ProviderProfileId: account.ProviderProfileId.Trim(),
            ImapHost: account.ImapHost.Trim(),
            ImapPort: account.ImapPort,
            ImapSecurity: account.ImapSecurity,
            SmtpHost: account.SmtpHost.Trim(),
            SmtpPort: account.SmtpPort,
            SmtpSecurity: account.SmtpSecurity,
            AuthenticationKind: account.AuthenticationKind,
            CredentialUserName: credentialUserName,
            SecretName: RestoredSecretName(accountId, account.AuthenticationKind),
            MaxMessagesPerFolder: Math.Clamp(account.MaxMessagesPerFolder, 25, 1000),
            DownloadBodies: account.DownloadBodies,
            SyncPolicy: account.SyncPolicy,
            Health: health,
            Identities: identities,
            Aliases: account.Aliases ?? [],
            NotificationMode: NotificationAccountPolicy.Normalize(account.NotificationMode),
            FocusNotificationMode: NotificationAccountPolicy.Normalize(account.FocusNotificationMode),
            SoundOverride: account.SoundOverride)
        {
            // Backups carry settings, never live incarnation authority. The
            // imported account remains unverified under its new local ID.
            AccountIncarnationId = null,
            RequiresConnectionVerification = true,
            RecipientDefaults = RemapBackupRecipientDefaults(account, accountId, identities, sourceSchema),
            SpecialFolderBaseline = sourceSchema is 5 or CurrentSchemaVersion && account.SpecialFolderBaselineNewInstall == true
                ? MailSpecialFolderViewPolicy.NewInstall : MailSpecialFolderViewPolicy.ExistingInstall,
            InitialSpecialFolderChoice = sourceSchema is 5 or CurrentSchemaVersion
                ? account.SpecialFolderPolicy : MailSpecialFolderViewPolicy.ExistingInstall
        };

        return SyncHealthTimeline.WithHealthEvent(
            stored,
            health,
            "Account settings were imported without credentials.",
            importedAt);
    }

    private static IReadOnlyList<MailIdentityRecipientDefaults>? RemapBackupRecipientDefaults(
        AccountSettingsBackupAccount source, string newAccountId, IReadOnlyList<MailIdentity>? newIdentities, int schema)
    {
        var marked = source.Identities?.Any(item => item.RecipientDefaultsContractVersion == MailIdentity.CurrentRecipientDefaultsContractVersion) == true;
        if (source.Identities?.Any(item => item.RecipientDefaultsContractVersion is { } version &&
                version != MailIdentity.CurrentRecipientDefaultsContractVersion) == true ||
            schema < CurrentSchemaVersion && marked || marked != (source.RecipientDefaults is not null))
            throw new InvalidDataException("The backup identity defaults contract is unsupported or incomplete.");
        if (schema < CurrentSchemaVersion || source.RecipientDefaults is not { } actual) return null;
        if (actual.Count > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems ||
            source.Identities is { Count: > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems } ||
            source.Aliases is { Count: > SettingsIdentityUnfinishedWorkContract.MaximumAliasItems })
            throw new InvalidDataException("The backup defaults exceed the existing identity recovery capacity.");
        var identityMap = new Dictionary<string, (string Id, string Address)>(StringComparer.Ordinal);
        if (source.Identities is { Count: > 0 } oldIdentities && newIdentities is not null)
            for (var index = 0; index < oldIdentities.Count; index++)
                identityMap.Add(oldIdentities[index].Id, (newIdentities[index].Id, newIdentities[index].EmailAddress));
        else
            identityMap.Add($"{source.AccountId}:primary", ($"{newAccountId}:primary", source.EmailAddress));
        foreach (var alias in MailRecipientInput.NormalizeAliases(source.Aliases ?? [], source.EmailAddress))
            identityMap.Add($"{source.AccountId}:alias:{alias.ToLowerInvariant()}",
                ($"{newAccountId}:alias:{alias.ToLowerInvariant()}", alias));
        var result = new List<MailIdentityRecipientDefaults>(actual.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in actual)
        {
            if (item is null || !MailRecipientInput.IsValidDefaultsEntry(item) || !seen.Add(item.IdentityId) ||
                !identityMap.TryGetValue(item.IdentityId, out var target) ||
                !string.Equals(item.EmailAddress, target.Address, StringComparison.OrdinalIgnoreCase) ||
                !MailRecipientInput.AreValidDefaults(item.Cc, item.Bcc))
                throw new InvalidDataException("The backup recipient defaults do not identify one exported identity.");
            // Retain historical incarnation/revision claims verbatim. The new
            // account has no incarnation and stays verification-held. These
            // values are visible in Writing, but cannot automatically apply.
            result.Add(item with { IdentityId = target.Id });
        }
        return Array.AsReadOnly(result.ToArray());
    }

    // Reserved reference used to identify legacy backup restores conservatively.
    // Future verified clearance must replace this reference before releasing hold.
    internal static string RestoredSecretName(
        string accountId,
        MailAuthenticationKind authenticationKind)
    {
        var kind = authenticationKind == MailAuthenticationKind.OAuth2Bearer ? "oauth" : "credential";
        return $"mail.account.{accountId}.{kind}.reconnect";
    }
}
