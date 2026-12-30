using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ShellLayoutPreferences(
    int SchemaVersion,
    bool IsAccountRailVisible,
    bool IsConversationListVisible,
    bool IsContentWorkspaceVisible,
    bool IsContextRailVisible,
    bool IsStatusBarVisible,
    double AccountRailWidth,
    double ConversationListWidth,
    double ContextRailWidth);

public sealed class ShellLayoutPreferenceService
{
    public const int CurrentSchemaVersion = 1;
    public const double AccountRailMinimumWidth = 188;
    public const double AccountRailMaximumWidth = 340;
    public const double DefaultAccountRailWidth = 236;
    public const double ConversationListMinimumWidth = 300;
    public const double ConversationListMaximumWidth = 560;
    public const double DefaultConversationListWidth = 392;
    public const double ContextRailMinimumWidth = 64;
    public const double ContextRailMaximumWidth = 300;
    public const double DefaultContextRailWidth = 64;

    public static PreferenceContract<ShellLayoutPreferences> Contract { get; } =
        new(
            "shell-layout",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Preview |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Workspace layout reset");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly PreferenceStateFileReader.RequiredField[] RequiredFields =
    [
        new("isAccountRailVisible", JsonValueKind.True, 1),
        new("isConversationListVisible", JsonValueKind.True, 1),
        new("isContentWorkspaceVisible", JsonValueKind.True, 1),
        new("isContextRailVisible", JsonValueKind.True, 1),
        new("isStatusBarVisible", JsonValueKind.True, 1),
        new("accountRailWidth", JsonValueKind.Number, 1),
        new("conversationListWidth", JsonValueKind.Number, 1),
        new("contextRailWidth", JsonValueKind.Number, 1)
    ];

    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly string path;

    public ShellLayoutPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "shell-layout-preferences.json");
    }

    public Task<ShellLayoutPreferences> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<ShellLayoutPreferences> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken) =>
        (await LoadWithStatusAsync(cancellationToken)).Preferences;

    internal Task<(ShellLayoutPreferences Preferences, bool Recovered)> LoadWithStatusAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadWithStatusAsyncProfileDocumentCore2(cancellationToken), cancellationToken);

    private async Task<(ShellLayoutPreferences Preferences, bool Recovered)> LoadWithStatusAsyncProfileDocumentCore2(
        CancellationToken cancellationToken)
    {
        string? text;
        try
        {
            text = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        }
        catch (InvalidDataException)
        {
            // Keep inaccessible bytes untouched. A later ordinary save is
            // checked again and will be held until explicit recovery.
            return (Defaults(), true);
        }

        if (text is null) return (Defaults(), false);

        try
        {
            PreferenceStateFileReader.ValidateDocument(text, CurrentSchemaVersion, RequiredFields);
            var preferences = AppJsonSerializer.Deserialize<ShellLayoutPreferences>(text, JsonOptions);
            return preferences?.SchemaVersion == CurrentSchemaVersion
                ? (Normalize(preferences), false)
                : (Defaults(), true);
        }
        catch (JsonException)
        {
            return (Defaults(), true);
        }
    }

    public Task<ShellLayoutPreferences> SaveAsync(
        ShellLayoutPreferences preferences,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore3(preferences, cancellationToken), cancellationToken);

    private async Task<ShellLayoutPreferences> SaveAsyncProfileDocumentCore3(
        ShellLayoutPreferences preferences,
        CancellationToken cancellationToken)
    {
        var normalized = Normalize(preferences);
        await WriteAsync(normalized, allowExplicitReset: false, cancellationToken);
        return normalized;
    }

    public Task<ShellLayoutPreferences> ResetAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResetAsyncProfileDocumentCore4(cancellationToken), cancellationToken);

    private async Task<ShellLayoutPreferences> ResetAsyncProfileDocumentCore4(CancellationToken cancellationToken)
    {
        var defaults = Defaults();
        await WriteAsync(defaults, allowExplicitReset: true, cancellationToken);
        return defaults;
    }

    // DATA about this SAME original profile operation. A terminal UI Task is
    // not substituted for the original writer's drain/disposal observations.
    internal sealed class RetainedOperation
    {
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal bool Configured, BodyReturned;
        internal ShellLayoutPreferences? BodyResult;
        internal bool? ReadRecovered;
    }

    internal Task<ShellLayoutPreferences> SaveRetainedAsync(ShellLayoutPreferences preferences,
        CancellationToken cancellationToken, RetainedOperation original) =>
        RunRetainedAsync(async () =>
        {
            var result = await SaveAsyncProfileDocumentCore3(preferences, cancellationToken);
            original.BodyResult = result; original.BodyReturned = true;
            return result;
        }, original, cancellationToken);

    internal Task<ShellLayoutPreferences> ResetRetainedAsync(CancellationToken cancellationToken,
        RetainedOperation original) => RunRetainedAsync(async () =>
        {
            var result = await ResetAsyncProfileDocumentCore4(cancellationToken);
            original.BodyResult = result; original.BodyReturned = true;
            return result;
        }, original, cancellationToken);

    internal Task<(ShellLayoutPreferences Preferences, bool Recovered)> LoadRetainedAsync(
        CancellationToken cancellationToken, RetainedOperation original) => RunRetainedAsync(async () =>
        {
            var result = await LoadWithStatusAsyncProfileDocumentCore2(cancellationToken);
            original.BodyResult = result.Preferences; original.ReadRecovered = result.Recovered;
            original.BodyReturned = true;
            return result;
        }, original, cancellationToken);

    private Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer,
        RetainedOperation original, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        original.Configured = ProfileDocumentMutationOwnership.RequirePathParticipant(path, this) is not null;
        return original.Configured
            ? ProfileDocumentMutationOwnership.RunObservedAsync(this, actualProducer, cancellationToken, original.Settlement)
            : ProfileDocumentMutationOwnership.RunAsync(this, actualProducer, cancellationToken);
    }

    private async Task WriteAsync(
        ShellLayoutPreferences preferences,
        bool allowExplicitReset,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path,
                cancellationToken);
            (bool Exists, byte[]? Hash, bool Unsupported) observedState = default;

            if (!allowExplicitReset)
            {
                string? existing;
                try
                {
                    existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
                    if (existing is not null)
                    {
                        PreferenceStateFileReader.ValidateDocument(
                            existing, CurrentSchemaVersion, RequiredFields);
                        _ = AppJsonSerializer.Deserialize<ShellLayoutPreferences>(existing, JsonOptions)
                            ?? throw new JsonException("Workspace layout preferences are incomplete.");
                    }

                    observedState = CaptureFileFingerprint(path);
                    if (observedState.Unsupported)
                    {
                        throw new InvalidDataException("The existing workspace layout is not a regular file.");
                    }
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    throw new IOException(
                        "The existing workspace layout was left unchanged; use Reset to replace it.",
                        exception);
                }
            }
            else if (await NeedsDamagedStateBackupAsync(cancellationToken))
            {
                await OwnerOnlyFileWriter.BackupDamagedFileBeforeResetAsync(path, cancellationToken);
            }

            var content = AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine;
            var changedDuringValidation = false;
            try
            {
                await OwnerOnlyFileWriter.WriteAtomicAsync(
                    path,
                    async (stream, token) =>
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
                        await stream.WriteAsync(bytes, token);
                    },
                    cancellationToken,
                    canPublish: allowExplicitReset
                        ? null
                        : () =>
                        {
                            var current = CaptureFileFingerprint(path);
                            if (FingerprintsMatch(observedState, current))
                            {
                                return true;
                            }

                            changedDuringValidation = true;
                            return false;
                        });
            }
            catch (InvalidOperationException exception) when (changedDuringValidation)
            {
                throw new IOException(
                    "The existing workspace layout changed before save and was left unchanged.",
                    exception);
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<bool> NeedsDamagedStateBackupAsync(CancellationToken cancellationToken)
    {
        try
        {
            var existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
            if (existing is null)
            {
                return false;
            }

            PreferenceStateFileReader.ValidateDocument(
                existing, CurrentSchemaVersion, RequiredFields);
            _ = AppJsonSerializer.Deserialize<ShellLayoutPreferences>(existing, JsonOptions)
                ?? throw new JsonException("Workspace layout preferences are incomplete.");
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return true;
        }
    }

    private static (bool Exists, byte[]? Hash, bool Unsupported) CaptureFileFingerprint(string targetPath)
    {
        var fullPath = Path.GetFullPath(targetPath);
        var info = new FileInfo(fullPath);
        if (info.LinkTarget is not null)
        {
            return (true, null, true);
        }

        if (!File.Exists(fullPath))
        {
            return (false, null, false);
        }

        if ((File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            return (true, null, true);
        }

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return (true, System.Security.Cryptography.SHA256.HashData(stream), false);
    }

    private static bool FingerprintsMatch(
        (bool Exists, byte[]? Hash, bool Unsupported) expected,
        (bool Exists, byte[]? Hash, bool Unsupported) current)
    {
        if (expected.Unsupported || current.Unsupported || expected.Exists != current.Exists)
        {
            return false;
        }

        if (!expected.Exists)
        {
            return true;
        }

        return expected.Hash is not null &&
               current.Hash is not null &&
               System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected.Hash, current.Hash);
    }

    public static ShellLayoutPreferences Defaults() =>
        new(
            CurrentSchemaVersion,
            IsAccountRailVisible: true,
            IsConversationListVisible: true,
            IsContentWorkspaceVisible: true,
            IsContextRailVisible: true,
            IsStatusBarVisible: true,
            DefaultAccountRailWidth,
            DefaultConversationListWidth,
            DefaultContextRailWidth);

    public static ShellLayoutPreferences Normalize(ShellLayoutPreferences preferences) =>
        preferences with
        {
            SchemaVersion = CurrentSchemaVersion,
            AccountRailWidth = ClampFinite(
                preferences.AccountRailWidth,
                DefaultAccountRailWidth,
                AccountRailMinimumWidth,
                AccountRailMaximumWidth),
            ConversationListWidth = ClampFinite(
                preferences.ConversationListWidth,
                DefaultConversationListWidth,
                ConversationListMinimumWidth,
                ConversationListMaximumWidth),
            ContextRailWidth = ClampFinite(
                preferences.ContextRailWidth,
                DefaultContextRailWidth,
                ContextRailMinimumWidth,
                ContextRailMaximumWidth)
        };

    private static double ClampFinite(double value, double fallback, double minimum, double maximum) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
}
