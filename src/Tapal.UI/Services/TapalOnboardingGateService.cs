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
    public const string CurrentTermsVersion = "2027-01-01";
    public const string FullTermsUrl = "https://tapal.innvt.in/terms";
    public const string TermsSummaryText =
        "Encrypted on your device with optional cloud sync and zero ad tracking. Review Terms & Privacy.";

    public const string FullAgreementText =
        "Tapal Terms of Service, User Agreement & Privacy Policy (v2027-01-01)\n\n" +
        "1. Unified Communication Platform: Tapal brings Mail, Calendar, Contacts, Tasks, and Journal together today — with Chat, Calls, and Meetings arriving in Tapal v2 — inside one calm workspace. Core local features and direct provider connections require no paid subscription or Innvt account.\n\n" +
        "2. Your Everyday Interface for Ava: Tapal is designed as your everyday workspace for Ava, your personal on-device intelligence. Optional AI features stay off until you enable them, and Ava never sends messages or triggers external actions without your approval.\n\n" +
        "3. Encrypted Device Custody & Backups: Your workspace databases, messages, and keys remain encrypted on your device using SQLCipher AES-256 and your OS keystore (macOS Keychain, DPAPI/CNG, Android Keystore, libsecret). Choose local backups, iCloud Drive, Google Drive, OneDrive, or any folder you trust.\n\n" +
        "4. Optional Connected Services & Innvt One: Direct IMAP/SMTP, Gmail, Microsoft 365/Outlook, iCloud, and CalDAV/CardDAV links connect straight to providers you choose. Optional Innvt One encrypted cloud sync and hosted services activate only when you explicitly turn them on.\n\n" +
        "5. Zero Ad Tracking, Export & Control: Tapal contains zero ad-profiling or third-party tracking analytics, blocks remote tracking images by default, and lets you inspect, export, or delete your local workspace anytime.";

    public static IReadOnlyList<InnvtTermsHighlight> DefaultTermsHighlights { get; } = Array.AsReadOnly(
    [
        new InnvtTermsHighlight(
            "lock-filled",
            "Unified & Local-First Custody",
            "Your mail, calendar, contacts, tasks, journal, and future chat/call workspaces stay encrypted in SQLCipher AES-256 under your OS keystore."),
        new InnvtTermsHighlight(
            "sparkles",
            "You Direct Ava at Every Step",
            "Optional Ava intelligence stays off until you enable it and never sends messages or takes external actions without your confirmation."),
        new InnvtTermsHighlight(
            "verified-user-filled",
            "Zero Ad Tracking, Chosen Connections",
            "No ad profiling or third-party telemetry brokers. Connect directly to your providers, back up to a drive you trust, or opt into Innvt One later."),
        new InnvtTermsHighlight(
            "save",
            "Full Control & Instant Export",
            "Inspect privacy settings, change backup destinations, or export encrypted backups cleanly whenever you choose.")
    ]);

    public static IReadOnlyList<InnvtOnboardingStoryItem> DefaultStoryItems { get; } = Array.AsReadOnly(
    [
        new InnvtOnboardingStoryItem(
            "mail",
            "One Calm Communication Hub",
            "Mail, Calendar, Chat, Calls & Meetings unified in one focused workspace instead of five noisy apps."),
        new InnvtOnboardingStoryItem(
            "sparkles",
            "Your Everyday Interface for Ava",
            "Ava briefs your day, summarizes threads, prepares meetings, and drafts replies only with your approval."),
        new InnvtOnboardingStoryItem(
            "shield",
            "Private on Device, Cloud When You Choose",
            "Encrypted locally with direct provider sync and your own backups — plus optional Innvt One encrypted sync.")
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

    internal static string ResolveLocalBackupFallbackRoot(AppDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var dataFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.DataDirectory));
        var parent = Path.GetDirectoryName(dataFull);
        return string.IsNullOrWhiteSpace(parent)
            ? Path.GetFullPath(Path.Combine(dataFull, "..", "backups"))
            : Path.Combine(parent, "backups");
    }

    public IReadOnlyList<InnvtDetectedBackupLocation> DetectBackupLocations() =>
        backupLocationResolver.DetectLocations("Tapal", ResolveLocalBackupFallbackRoot(platformServices.Paths));

    public string ResolveBackupDirectoryFor(InnvtBackupProvider provider, string? customFolderPath = null)
    {
        var normalized = provider == InnvtBackupProvider.InnvtOneFuture
            ? InnvtBackupProvider.LocalOnly
            : provider;
        var resolvedCustomPath = normalized == InnvtBackupProvider.CustomFolder && !string.IsNullOrWhiteSpace(customFolderPath)
            ? CanonicalizeCustomRootPath(customFolderPath)
            : null;
        return backupLocationResolver.ResolveBackupDirectory(
            normalized,
            "Tapal",
            ResolveLocalBackupFallbackRoot(platformServices.Paths),
            resolvedCustomPath);
    }

    private static string CanonicalizeCustomRootPath(string rawPath)
    {
        var trimmed = rawPath.Trim();
        var probe = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        var suffixSegments = new Stack<string>();
        while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe) && !File.Exists(probe))
        {
            var parent = Path.GetDirectoryName(probe);
            var leaf = Path.GetFileName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
            {
                break;
            }

            suffixSegments.Push(leaf);
            probe = parent;
        }

        if (Directory.Exists(probe))
        {
            try
            {
                var info = new DirectoryInfo(probe);
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                {
                    probe = resolved.FullName;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        var full = probe;
        while (suffixSegments.Count > 0)
        {
            full = Path.Combine(full, suffixSegments.Pop());
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(full));
    }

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
                ResolveLocalBackupFallbackRoot(platformServices.Paths),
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

        var candidateDirs = new List<string>();
        if (TryResolveActiveBackupDirectory(out var backupDir, out _) &&
            !string.IsNullOrWhiteSpace(backupDir) &&
            Directory.Exists(backupDir))
        {
            candidateDirs.Add(backupDir);
        }

        if (CurrentState.BackupProvider == InnvtBackupProvider.LocalOnly)
        {
            var legacyLocalDir = Path.Combine(
                platformServices.Paths.DataDirectory,
                "Tapal",
                InnvtBackupLocationResolver.DefaultBackupSubfolder);
            if (Directory.Exists(legacyLocalDir))
            {
                candidateDirs.Add(legacyLocalDir);
            }
        }

        foreach (var candidateDir in candidateDirs)
        {
            var manifestPath = Path.Combine(candidateDir, InnvtBackupLocationResolver.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                continue;
            }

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
                        BackupDirectoryPath: candidateDir,
                        IsPreMigrationSnapshot: false,
                        CreatedUtc: manifest.CreatedUtc);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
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
            headline: "Crisp onboarding navigation and verified live backup switching across devices and drives.",
            highlights:
            [
                new InnvtWhatsNewHighlight(
                    "chevron-left",
                    "Balanced Onboarding Back & Skip Actions",
                    "Clean split-footer Back, Set up later, and Continue controls across setup steps and responsive window widths."),
                new InnvtWhatsNewHighlight(
                    "save",
                    "Live Encrypted Backup Destination Switching",
                    "Move or keep encrypted snapshots across This Device Only, iCloud Drive, Google Drive, OneDrive, or custom drives with free-space and conflict checks."),
                new InnvtWhatsNewHighlight(
                    "shield",
                    "Verified Checksums & Crash-Safe Recovery",
                    "Every destination switch flushes SQLCipher WAL frames, verifies SHA-256 and database integrity before committing, and rolls back interrupted moves cleanly.")
            ],
            technicalReleaseNotes:
                $"Tapal v{version} adopts Innvt Framework Wave 38 (balanced split Back/Continue onboarding footer, InnvtBackupDestinationMigrationCoordinator, SQLCipher WAL-checkpointed consistent snapshots via IBackupSnapshotTransferAdapter, InnvtBackupDestinationSettingsView + InnvtBackupMigrationSheet 3-way conflict modal, and crash-safe startup migration recovery on .NET 10.0.405).");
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
