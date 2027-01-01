// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Core.Onboarding;
using Innvt.Framework.Core.Recovery;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Release;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer coordinator over Framework Wave 33 <see cref="InnvtOnboardingGate"/> and
/// <see cref="InnvtOnboardingStateStore"/>, providing synchronous pre-first-frame route evaluation,
/// seamless schema v2 legacy migration, and cross-platform encrypted backup destination preferences.
/// </summary>
public sealed class TapalOnboardingGateService
{
    public const string CurrentTermsVersion = "2026-12-30";
    public const string TermsSummaryText =
        "Your mail stays encrypted on your device. Expand to read Terms, User Agreement & Privacy.";

    public const string FullAgreementText =
        "Tapal Terms of Use, User Agreement & Privacy Promise (Pre-Release Template v2026-12-30)\n\n" +
        "1. Free Local-First Mail Client: Normal mail reading, composing, calendar, tasks, journal, rules, cleanup, direct provider sync, and encrypted local backup require no paid subscription or Innvt account.\n\n" +
        "2. Encrypted Device Storage: Messages, attachments, and keys are stored locally in SQLCipher AES-256 with secrets protected by your operating system keystore (Keychain, DPAPI/CNG, Android Keystore, libsecret).\n\n" +
        "3. Direct Provider Connections & Zero Telemetry: Tapal connects directly to Gmail, Microsoft 365/Outlook, iCloud, or IMAP/SMTP servers you choose. Tracking images are blocked by default and optional AI stays off until you enable it.\n\n" +
        "4. User-Controlled Encrypted Backups: Choose this device, iCloud Drive, Google Drive, OneDrive, or any folder you trust. Cloud AI connectors remain unavailable in v1, and final commercial store counsel sign-off precedes retail App Store/Play release.";

    public static IReadOnlyList<InnvtOnboardingStoryItem> DefaultStoryItems { get; } = Array.AsReadOnly(
    [
        new InnvtOnboardingStoryItem(
            "sparkles",
            "Calm Brief",
            "Important mail surfaces first while newsletter noise stays quiet."),
        new InnvtOnboardingStoryItem(
            "cleanup",
            "One-Tap Cleanup",
            "Group clutter by sender with clear preview and instant undo."),
        new InnvtOnboardingStoryItem(
            "shield",
            "Private & Offline",
            "Encrypted on your device with direct sync and zero tracking.")
    ]);

    public static InnvtWhatsNewRelease CurrentWhatsNewRelease => CreateWhatsNewRelease(CurrentAppVersion);

    public static string CurrentAppVersion =>
        ProductionDefaults.CurrentProductVersion is { Length: > 0 } ver &&
        !string.Equals(ver, "unavailable", StringComparison.OrdinalIgnoreCase)
            ? ver
            : ProductionDefaults.ProductVersion;

    public static InnvtAppIdentity AppIdentity { get; } = new(
        brandId: "tapal",
        displayName: "Tapal",
        applicationId: "com.tapal.app",
        keychainService: "Tapal");

    private readonly IPlatformServices platformServices;
    private readonly IInnvtOnboardingStateStore stateStore;
    private readonly InnvtBackupLocationResolver backupLocationResolver;
    private readonly TapalPqcBackupEnvelopeService pqcEnvelopeService;
    private readonly object gateSync = new();
    private InnvtOnboardingGate gate;

    public TapalOnboardingGateService(
        IPlatformServices platformServices,
        IInnvtOnboardingStateStore? stateStore = null,
        InnvtBackupLocationResolver? backupLocationResolver = null,
        TapalPqcBackupEnvelopeService? pqcEnvelopeService = null)
    {
        this.platformServices = platformServices ?? throw new ArgumentNullException(nameof(platformServices));
        this.stateStore = stateStore ?? new InnvtOnboardingStateStore(platformServices.Paths.ConfigDirectory);
        this.backupLocationResolver = backupLocationResolver ?? new InnvtBackupLocationResolver();
        this.pqcEnvelopeService = pqcEnvelopeService ?? new TapalPqcBackupEnvelopeService();

        MigrateLegacyCompletedStateIfNeeded(this.stateStore, platformServices.Paths.ConfigDirectory);
        gate = new InnvtOnboardingGate(this.stateStore);
    }

    public InnvtOnboardingState CurrentState
    {
        get
        {
            lock (gateSync)
            {
                return gate.CurrentState;
            }
        }
    }

    public bool HasCompletedWave33Onboarding
    {
        get
        {
            lock (gateSync)
            {
                var state = gate.CurrentState;
                return state.OnboardingCompleted
                    && !InnvtOnboardingState.RequiresInitialTermsAcceptance(state.TermsAcceptedVersion);
            }
        }
    }

    public InnvtOnboardingState ResetForFreshStart()
    {
        lock (gateSync)
        {
            return gate.ResetForFreshStart();
        }
    }

    public InnvtStartupRouteDecision EvaluateStartupRoute(string? appVersionOverride = null)
    {
        var appVersion = NormalizeVersion(appVersionOverride) ?? CurrentAppVersion;
        var context = new InnvtOnboardingGateContext(
            currentAppVersion: appVersion,
            requiredTermsVersion: CurrentTermsVersion,
            hasReleaseHighlightsForCurrentVersion: true,
            requireTermsReacceptanceOnVersionChange: false);
        lock (gateSync)
        {
            return gate.EvaluateStartupRoute(context);
        }
    }

    public IReadOnlyList<InnvtDetectedBackupLocation> DetectBackupLocations() =>
        backupLocationResolver.DetectLocations("Tapal", platformServices.Paths.DataDirectory);

    public InnvtOnboardingState CompleteOnboarding(
        InnvtBackupProvider provider,
        string? customFolderPath,
        InnvtBackupCadence cadence,
        string? appVersionOverride = null)
    {
        lock (gateSync)
        {
            return gate.CompleteOnboarding(
                NormalizeVersion(appVersionOverride) ?? CurrentAppVersion,
                CurrentTermsVersion,
                provider,
                provider == InnvtBackupProvider.CustomFolder ? customFolderPath : null,
                cadence);
        }
    }

    public InnvtOnboardingState MarkWhatsNewSeen(string? appVersionOverride = null)
    {
        lock (gateSync)
        {
            return gate.MarkWhatsNewSeen(NormalizeVersion(appVersionOverride) ?? CurrentAppVersion);
        }
    }

    public InnvtOnboardingState UpdateBackupPreference(
        InnvtBackupProvider provider,
        string? customFolderPath,
        InnvtBackupCadence cadence)
    {
        lock (gateSync)
        {
            return gate.UpdateBackupPreference(
                provider,
                provider == InnvtBackupProvider.CustomFolder ? customFolderPath : null,
                cadence);
        }
    }

    public bool TrySyncLegacyCompletedFromDisk()
    {
        lock (gateSync)
        {
            var current = gate.CurrentState;
            if (current.OnboardingCompleted
                && !InnvtOnboardingState.RequiresInitialTermsAcceptance(current.TermsAcceptedVersion))
            {
                return false;
            }

            // Pick up a Wave 33 completion written to onboarding-state.v1.json by another
            // coordinator (for example SmokeMailboxSeeder) before checking legacy v2.
            var diskV1 = stateStore.Load();
            if (diskV1.OnboardingCompleted
                && !InnvtOnboardingState.RequiresInitialTermsAcceptance(diskV1.TermsAcceptedVersion))
            {
                gate = new InnvtOnboardingGate(stateStore);
                return true;
            }

            if (current.OnboardingCompleted || !TryReadLegacyCompletedTimestamp(platformServices.Paths.ConfigDirectory, out var updatedAt))
            {
                return false;
            }

            // Migrate legacy v2 timestamp/backup metadata with TermsAcceptedVersion = "legacy-v2"
            // so pre-Wave-33 profiles never bypass Wave 33 visual onboarding & agreement acceptance.
            stateStore.Save(new InnvtOnboardingState
            {
                SchemaVersion = InnvtOnboardingState.CurrentSchemaVersion,
                OnboardingCompleted = true,
                TermsAcceptedVersion = "legacy-v2",
                TermsAcceptedUtc = diskV1.TermsAcceptedUtc ?? updatedAt ?? DateTimeOffset.UtcNow,
                LastSeenAppVersion = null,
                BackupProvider = diskV1.BackupProvider,
                BackupCustomPath = diskV1.BackupCustomPath,
                BackupCadence = diskV1.BackupCadence,
            });

            gate = new InnvtOnboardingGate(stateStore);
            return false;
        }
    }

    public bool TryResolveActiveBackupDirectory(out string? directoryPath, out string statusDetail)
    {
        var state = gate.CurrentState;
        try
        {
            directoryPath = backupLocationResolver.ResolveBackupDirectory(
                state.BackupProvider,
                "Tapal",
                platformServices.Paths.DataDirectory,
                state.BackupCustomPath);
            statusDetail = FormatPreferenceSummary(state.BackupProvider, directoryPath, state.BackupCadence);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            directoryPath = null;
            statusDetail = ex.Message;
            return false;
        }
    }

    public sealed record TapalDetectedBackupInfo(
        string SummaryPreview,
        string? SnapshotFilePath,
        string? ExpectedSha384,
        string? BackupDirectoryPath,
        bool IsPreMigrationSnapshot,
        DateTimeOffset CreatedUtc);

    public bool TryDetectLatestRecoveryBackup(out TapalDetectedBackupInfo? backup)
    {
        if (TryDetectLatestPreMigrationSnapshot(out backup))
        {
            return true;
        }

        if (TryResolveActiveBackupDirectory(out var backupDir, out _) &&
            !string.IsNullOrWhiteSpace(backupDir) &&
            Directory.Exists(backupDir))
        {
            var manifestPath = Path.Combine(backupDir, InnvtBackupLocationResolver.ManifestFileName);
            if (File.Exists(manifestPath))
            {
                try
                {
                    var json = File.ReadAllText(manifestPath, Encoding.UTF8);
                    if (InnvtBackupLocationResolver.TryParseManifestJson(json, out var manifest) &&
                        manifest is not null)
                    {
                        var providerLabel = manifest.Provider switch
                        {
                            InnvtBackupProvider.LocalOnly => "Local backup",
                            InnvtBackupProvider.AppleICloudDrive => "iCloud Drive backup",
                            InnvtBackupProvider.GoogleDrive => "Google Drive backup",
                            InnvtBackupProvider.OneDrive => "OneDrive backup",
                            InnvtBackupProvider.CustomFolder => "Custom folder backup",
                            _ => "Encrypted backup"
                        };
                        backup = new TapalDetectedBackupInfo(
                            SummaryPreview: $"{providerLabel} (v{manifest.AppVersion}, {manifest.CreatedUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC)",
                            SnapshotFilePath: null,
                            ExpectedSha384: null,
                            BackupDirectoryPath: backupDir,
                            IsPreMigrationSnapshot: false,
                            CreatedUtc: manifest.CreatedUtc);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }

        backup = null;
        return false;
    }

    private bool TryDetectLatestPreMigrationSnapshot(out TapalDetectedBackupInfo? backup)
    {
        backup = null;
        var dataDir = platformServices.Paths.DataDirectory;
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return false;
        }

        var snapshotDir = Path.Combine(dataDir, InnvtDatabaseMigrationSnapshotGuard.DefaultSnapshotFolderName);
        if (!Directory.Exists(snapshotDir))
        {
            return false;
        }

        string[] manifestFiles;
        try
        {
            manifestFiles = Directory.GetFiles(snapshotDir, "tapal.db.pre-v*.sha384.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        TapalDetectedBackupInfo? newest = null;
        foreach (var manifestPath in manifestFiles)
        {
            try
            {
                var manifestInfo = new FileInfo(manifestPath);
                if (manifestInfo.LinkTarget is not null || manifestInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var snapshotFileName = ReadJsonStringCaseInsensitive(root, "snapshotFileName");
                var plaintextSha384 = ReadJsonStringCaseInsensitive(root, "plaintextSha384");
                var appVersion = ReadJsonStringCaseInsensitive(root, "appVersion");
                var createdRaw = ReadJsonStringCaseInsensitive(root, "createdUtc");
                if (string.IsNullOrWhiteSpace(snapshotFileName) ||
                    !string.Equals(Path.GetFileName(snapshotFileName), snapshotFileName, StringComparison.Ordinal))
                {
                    continue;
                }

                var pairedSnapshotPath = Path.Combine(snapshotDir, snapshotFileName);
                var pairedInfo = new FileInfo(pairedSnapshotPath);
                if (!pairedInfo.Exists ||
                    pairedInfo.Length == 0 ||
                    pairedInfo.LinkTarget is not null ||
                    pairedInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var createdUtc = DateTimeOffset.TryParse(
                    createdRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedCreated)
                    ? parsedCreated
                    : new DateTimeOffset(pairedInfo.LastWriteTimeUtc, TimeSpan.Zero);

                var versionTag = string.IsNullOrWhiteSpace(appVersion) ? "previous" : $"v{appVersion.Trim()}";
                var candidate = new TapalDetectedBackupInfo(
                    SummaryPreview: $"Pre-update snapshot ({versionTag}, {createdUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC)",
                    SnapshotFilePath: pairedSnapshotPath,
                    ExpectedSha384: plaintextSha384,
                    BackupDirectoryPath: snapshotDir,
                    IsPreMigrationSnapshot: true,
                    CreatedUtc: createdUtc);

                if (newest is null || candidate.CreatedUtc > newest.CreatedUtc)
                {
                    newest = candidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        backup = newest;
        return backup is not null;
    }

    private static string? ReadJsonStringCaseInsensitive(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    public async Task WriteBackupManifestAsync(string directoryPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var (_, json) = CreateManifestJson();
        var manifestPath = Path.Combine(directoryPath, InnvtBackupLocationResolver.ManifestFileName);
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(manifestPath, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteSignedBackupManifestAsync(
        string directoryPath,
        ReadOnlyMemory<byte> signingMlDsa87PrivateKey,
        ReadOnlyMemory<byte> signingMlDsa87PublicKey,
        CancellationToken cancellationToken,
        string context = TapalPqcBackupEnvelopeService.DefaultContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var (_, manifestJson) = CreateManifestJson();
        var manifestUtf8Bytes = Encoding.UTF8.GetBytes(manifestJson);
        var detachedSignature = pqcEnvelopeService.SignDetachedManifest(
            manifestUtf8Bytes,
            signingMlDsa87PrivateKey.Span,
            signingMlDsa87PublicKey.Span,
            context);
        var signatureJson = TapalPqcBackupEnvelopeService.SerializeDetachedManifestSignatureJson(detachedSignature) + Environment.NewLine;

        var manifestPath = Path.Combine(directoryPath, InnvtBackupLocationResolver.ManifestFileName);
        var signaturePath = Path.Combine(directoryPath, TapalPqcBackupEnvelopeService.ManifestSignatureFileName);
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(manifestPath, manifestJson, cancellationToken).ConfigureAwait(false);
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(signaturePath, signatureJson, cancellationToken).ConfigureAwait(false);
    }

    public bool TryVerifySignedBackupManifest(
        string directoryPath,
        ReadOnlySpan<byte> expectedSigningMlDsa87PublicKey,
        out InnvtBackupManifestMetadata? manifest,
        out string? failureReason,
        string expectedContext = TapalPqcBackupEnvelopeService.DefaultContext)
    {
        manifest = null;
        failureReason = null;

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            failureReason = "missing_directory_path";
            return false;
        }

        var manifestPath = Path.Combine(directoryPath, InnvtBackupLocationResolver.ManifestFileName);
        var signaturePath = Path.Combine(directoryPath, TapalPqcBackupEnvelopeService.ManifestSignatureFileName);
        if (!File.Exists(manifestPath) || !File.Exists(signaturePath))
        {
            failureReason = "missing_manifest_or_signature_file";
            return false;
        }

        var manifestBytes = File.ReadAllBytes(manifestPath);
        var manifestJson = Encoding.UTF8.GetString(manifestBytes);
        var signatureJson = File.ReadAllText(signaturePath);

        if (!TapalPqcBackupEnvelopeService.TryDeserializeDetachedManifestSignatureJson(signatureJson, out var signatureDoc) ||
            signatureDoc is null)
        {
            failureReason = "malformed_signature_file";
            return false;
        }

        if (!pqcEnvelopeService.TryVerifyDetachedManifest(
                manifestBytes,
                signatureDoc,
                expectedSigningMlDsa87PublicKey,
                out failureReason,
                expectedContext))
        {
            return false;
        }

        if (!InnvtBackupLocationResolver.TryParseManifestJson(manifestJson, out manifest) || manifest is null)
        {
            failureReason = "malformed_manifest_json";
            return false;
        }

        return true;
    }

    private (InnvtBackupManifestMetadata Manifest, string Json) CreateManifestJson()
    {
        var state = gate.CurrentState;
        var provider = state.BackupProvider == InnvtBackupProvider.InnvtOneFuture
            ? InnvtBackupProvider.LocalOnly
            : state.BackupProvider;
        var manifest = InnvtBackupLocationResolver.CreateEncryptedBackupManifest(
            AppIdentity,
            CurrentAppVersion,
            provider,
            state.BackupCadence);
        var json = InnvtBackupLocationResolver.SerializeManifestJson(manifest) + Environment.NewLine;
        return (manifest, json);
    }

    public static string FormatPreferenceSummary(
        InnvtBackupProvider provider,
        string? customOrResolvedPath,
        InnvtBackupCadence cadence)
    {
        var providerLabel = provider switch
        {
            InnvtBackupProvider.AppleICloudDrive => "Apple iCloud Drive",
            InnvtBackupProvider.GoogleDrive => "Google Drive",
            InnvtBackupProvider.OneDrive => "Microsoft OneDrive",
            InnvtBackupProvider.CustomFolder => string.IsNullOrWhiteSpace(customOrResolvedPath)
                ? "Custom Folder"
                : $"Custom Folder ({customOrResolvedPath})",
            _ => "This Device Only"
        };

        return provider == InnvtBackupProvider.LocalOnly
            ? $"{providerLabel} · Private local storage"
            : $"{providerLabel} · {cadence} encrypted backup";
    }

    public static void MarkCompletedInConfigDirectory(
        string configDirectory,
        InnvtBackupProvider provider = InnvtBackupProvider.LocalOnly,
        InnvtBackupCadence cadence = InnvtBackupCadence.Daily,
        string? appVersionOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        var store = new InnvtOnboardingStateStore(configDirectory);
        var version = NormalizeVersion(appVersionOverride) ?? CurrentAppVersion;
        store.Save(new InnvtOnboardingState
        {
            SchemaVersion = InnvtOnboardingState.CurrentSchemaVersion,
            OnboardingCompleted = true,
            TermsAcceptedVersion = CurrentTermsVersion,
            TermsAcceptedUtc = DateTimeOffset.UtcNow,
            LastSeenAppVersion = version,
            BackupProvider = provider,
            BackupCustomPath = null,
            BackupCadence = cadence,
        });
    }

    public static InnvtWhatsNewRelease CreateWhatsNewRelease(string? appVersion)
    {
        var version = NormalizeVersion(appVersion) ?? CurrentAppVersion;
        return new InnvtWhatsNewRelease(
            appVersion: version,
            headline: "Clean in-place database upgrades, zero leftover clutter, and calm backup recovery.",
            highlights:
            [
                new InnvtWhatsNewHighlight(
                    "sparkles",
                    "Zero-Clutter In-Place Updates",
                    "Mail and task databases verify integrity before and after every update, automatically restoring if interrupted and cleaning up temporary files once verified."),
                new InnvtWhatsNewHighlight(
                    "storage",
                    "Calm Backup Recovery",
                    "Encrypted backups on this device, iCloud Drive, Google Drive, OneDrive, or your chosen folder restore your workspace directly without creating clutter folders."),
                new InnvtWhatsNewHighlight(
                    "shield",
                    "Seamless Key Custody Continuity",
                    "Encryption keys carry forward smoothly across Tapal updates and signing upgrades with zero repeated Keychain prompts.")
            ],
            technicalReleaseNotes:
                $"Tapal v{version} adopts Innvt Framework Wave 36 (DeleteTemporarySnapshotAfterVerifiedSuccess = true across InnvtDatabaseMigrationOptions and OpenSource contracts, permanent removal of legacy archive-and-start-fresh UI and coordinators, verified pre/post integrity checks with automatic rollback, CustodyUpgradeMasterKeyProvider continuity, and calm Retry / Restore from Backup / Quit recovery on .NET 10.0.405).");
    }

    private static void MigrateLegacyCompletedStateIfNeeded(
        IInnvtOnboardingStateStore store,
        string configDirectory)
    {
        var current = store.Load();
        if (current.OnboardingCompleted)
        {
            return;
        }

        if (!TryReadLegacyCompletedTimestamp(configDirectory, out var updatedAt))
        {
            return;
        }

        // Migrate legacy v2 completed state WITHOUT setting LastSeenAppVersion so returning
        // upgraded installations see the one-time What's New dialog exactly once.
        store.Save(new InnvtOnboardingState
        {
            SchemaVersion = InnvtOnboardingState.CurrentSchemaVersion,
            OnboardingCompleted = true,
            TermsAcceptedVersion = "legacy-v2",
            TermsAcceptedUtc = updatedAt ?? DateTimeOffset.UtcNow,
            LastSeenAppVersion = null,
            BackupProvider = InnvtBackupProvider.LocalOnly,
            BackupCustomPath = null,
            BackupCadence = InnvtBackupCadence.Daily,
        });
    }

    private static bool TryReadLegacyCompletedTimestamp(
        string configDirectory,
        out DateTimeOffset? updatedAt)
    {
        updatedAt = null;
        if (string.IsNullOrWhiteSpace(configDirectory))
        {
            return false;
        }

        var legacyPath = Path.Combine(configDirectory, "onboarding-state.json");
        try
        {
            if (!File.Exists(legacyPath))
            {
                return false;
            }

            var attrs = File.GetAttributes(legacyPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var info = new FileInfo(legacyPath);
            if (info.Length <= 0 || info.Length > InnvtOnboardingStateStore.MaxStateBytes)
            {
                return false;
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(legacyPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("state", out var stateElem) ||
                stateElem.ValueKind != JsonValueKind.String ||
                !string.Equals(stateElem.GetString(), "completed", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("updatedAt", out var updatedElem) &&
                updatedElem.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(updatedElem.GetString(), out var parsed))
            {
                updatedAt = parsed;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? NormalizeVersion(string? version) =>
        string.IsNullOrWhiteSpace(version) ? null : version.Trim();
}
