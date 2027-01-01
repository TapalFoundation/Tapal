// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Core.Onboarding;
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
            headline: "A calmer start, flexible encrypted backups, and smoother everyday mail.",
            highlights:
            [
                new InnvtWhatsNewHighlight(
                    "sparkles",
                    "Instant, Quiet Launch",
                    "Opens straight into your inbox with zero welcome-screen flash and zero repeated password prompts."),
                new InnvtWhatsNewHighlight(
                    "storage",
                    "Encrypted Backup, Your Way",
                    "Back up locally or to Apple iCloud Drive, Google Drive, OneDrive, or any folder you trust — Innvt One cloud sync coming soon."),
                new InnvtWhatsNewHighlight(
                    "shield",
                    "Effortless Exit & Local Privacy",
                    "Closes cleanly without hanging while keeping mail, rules, and optional local AI private on your device.")
            ],
            technicalReleaseNotes:
                $"Tapal v{version} adopts Innvt Framework Wave 33/34 synchronous startup gating (InnvtStartupGateOverlayHost, calm single-surface InnvtStartupRecoveryHost with collapsed Technical details, atomic 0600 InnvtOnboardingStateStore with ResetForFreshStart()), zero-bypass pre-Wave-33 agreement verification, and cross-platform backup destination detection.");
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
