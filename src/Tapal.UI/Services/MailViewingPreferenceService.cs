using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record MailViewingPreferences(
    int SchemaVersion,
    bool GroupConversations,
    int PreviewLineCount,
    bool MarkSelectedMessageRead,
    string ReaderHeaderMode,
    bool UseSmartAddresses,
    bool EmphasizeUnreadMessages,
    bool ShowReaderSummaryPreview);

public sealed class MailViewingPreferenceService
{
    public const int CurrentSchemaVersion = 7;
    public const bool DefaultGroupConversations = false;
    public const int DefaultPreviewLineCount = 1;
    public const bool DefaultMarkSelectedMessageRead = false;
    public const string CompactReaderHeaderMode = "compact";
    public const string StandardReaderHeaderMode = "standard";
    public const string DetailedReaderHeaderMode = "detailed";
    public const string DefaultReaderHeaderMode = StandardReaderHeaderMode;
    public const bool DefaultUseSmartAddresses = true;
    public const bool DefaultEmphasizeUnreadMessages = true;
    public const bool DefaultShowReaderSummaryPreview = true;
    public const int MinimumPreviewLineCount = 0;
    public const int MaximumPreviewLineCount = 3;

    public static PreferenceContract<MailViewingPreferences> Contract { get; } =
        new(
            "mail-viewing",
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
            "Viewing settings reset");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly PreferenceStateFileReader.RequiredField[] RequiredFields =
    [
        new("groupConversations", JsonValueKind.True, 1),
        new("previewLineCount", JsonValueKind.Number, 2),
        new("markSelectedMessageRead", JsonValueKind.True, 3),
        new("readerHeaderMode", JsonValueKind.String, 4),
        new("useSmartAddresses", JsonValueKind.True, 5),
        new("emphasizeUnreadMessages", JsonValueKind.True, 6),
        new("showReaderSummaryPreview", JsonValueKind.True, 7)
    ];

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public MailViewingPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "mail-viewing-preferences.json");
    }

    public Task<MailViewingPreferences> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<MailViewingPreferences> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken) =>
        (await LoadWithStatusAsync(cancellationToken)).Preferences;

    internal Task<(MailViewingPreferences Preferences, bool Recovered)> LoadWithStatusAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadWithStatusAsyncProfileDocumentCore2(cancellationToken), cancellationToken);

    private async Task<(MailViewingPreferences Preferences, bool Recovered)> LoadWithStatusAsyncProfileDocumentCore2(
        CancellationToken cancellationToken)
    {
        string? text;
        try
        {
            text = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        }
        catch (InvalidDataException)
        {
            // Presentation recovery is in memory only. An inaccessible file is
            // never replaced as a side effect of opening the settings screen.
            return (Defaults(), true);
        }

        if (text is null) return (Defaults(), false);

        try
        {
            PreferenceStateFileReader.ValidateDocument(text, CurrentSchemaVersion, RequiredFields);
            var preferences = AppJsonSerializer.Deserialize<MailViewingPreferences>(text, JsonOptions);
            var loaded = preferences?.SchemaVersion switch
            {
                CurrentSchemaVersion => Normalize(preferences),
                6 => Normalize(new MailViewingPreferences(
                    CurrentSchemaVersion,
                    preferences.GroupConversations,
                    preferences.PreviewLineCount,
                    preferences.MarkSelectedMessageRead,
                    preferences.ReaderHeaderMode,
                    preferences.UseSmartAddresses,
                    preferences.EmphasizeUnreadMessages,
                    DefaultShowReaderSummaryPreview)),
                5 => Normalize(new MailViewingPreferences(
                    CurrentSchemaVersion,
                    preferences.GroupConversations,
                    preferences.PreviewLineCount,
                    preferences.MarkSelectedMessageRead,
                    preferences.ReaderHeaderMode,
                    preferences.UseSmartAddresses,
                    DefaultEmphasizeUnreadMessages,
                    DefaultShowReaderSummaryPreview)),
                4 => Normalize(new MailViewingPreferences(
                    CurrentSchemaVersion,
                    preferences.GroupConversations,
                    preferences.PreviewLineCount,
                    preferences.MarkSelectedMessageRead,
                    preferences.ReaderHeaderMode,
                    DefaultUseSmartAddresses,
                    DefaultEmphasizeUnreadMessages,
                    DefaultShowReaderSummaryPreview)),
                3 => Normalize(new MailViewingPreferences(
                    CurrentSchemaVersion,
                    preferences.GroupConversations,
                    preferences.PreviewLineCount,
                    preferences.MarkSelectedMessageRead,
                    DefaultReaderHeaderMode,
                    DefaultUseSmartAddresses,
                    DefaultEmphasizeUnreadMessages,
                    DefaultShowReaderSummaryPreview)),
                2 => Normalize(new MailViewingPreferences(
                    CurrentSchemaVersion,
                    preferences.GroupConversations,
                    preferences.PreviewLineCount,
                    DefaultMarkSelectedMessageRead,
                    DefaultReaderHeaderMode,
                    DefaultUseSmartAddresses,
                    DefaultEmphasizeUnreadMessages,
                    DefaultShowReaderSummaryPreview)),
                1 => Normalize(new MailViewingPreferences(
                    CurrentSchemaVersion,
                    preferences.GroupConversations,
                    DefaultPreviewLineCount,
                    DefaultMarkSelectedMessageRead,
                    DefaultReaderHeaderMode,
                    DefaultUseSmartAddresses,
                    DefaultEmphasizeUnreadMessages,
                    DefaultShowReaderSummaryPreview)),
                _ => throw new JsonException("Viewing preferences are incomplete.")
            };
            return (loaded, false);
        }
        catch (JsonException)
        {
            return (Defaults(), true);
        }
    }

    public Task<MailViewingPreferences> SaveAsync(
        bool groupConversations,
        int previewLineCount,
        bool markSelectedMessageRead,
        string readerHeaderMode,
        bool useSmartAddresses,
        bool emphasizeUnreadMessages,
        bool showReaderSummaryPreview,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore3(groupConversations, previewLineCount, markSelectedMessageRead, readerHeaderMode, useSmartAddresses, emphasizeUnreadMessages, showReaderSummaryPreview, cancellationToken), cancellationToken);

    private async Task<MailViewingPreferences> SaveAsyncProfileDocumentCore3(
        bool groupConversations,
        int previewLineCount,
        bool markSelectedMessageRead,
        string readerHeaderMode,
        bool useSmartAddresses,
        bool emphasizeUnreadMessages,
        bool showReaderSummaryPreview,
        CancellationToken cancellationToken)
    {
        var preferences = Normalize(new MailViewingPreferences(
            CurrentSchemaVersion,
            groupConversations,
            previewLineCount,
            markSelectedMessageRead,
            readerHeaderMode,
            useSmartAddresses,
            emphasizeUnreadMessages,
            showReaderSummaryPreview));
        await WriteAsync(preferences, allowExplicitReset: false, cancellationToken);
        return preferences;
    }

    public Task<MailViewingPreferences> SaveAsync(
        bool groupConversations,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore4(groupConversations, cancellationToken), cancellationToken);

    private Task<MailViewingPreferences> SaveAsyncProfileDocumentCore4(
        bool groupConversations,
        CancellationToken cancellationToken) =>
        SaveAsync(
            groupConversations,
            DefaultPreviewLineCount,
            DefaultMarkSelectedMessageRead,
            DefaultReaderHeaderMode,
            DefaultUseSmartAddresses,
            DefaultEmphasizeUnreadMessages,
            DefaultShowReaderSummaryPreview,
            cancellationToken);

    public Task<MailViewingPreferences> ResetAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResetAsyncProfileDocumentCore5(cancellationToken), cancellationToken);

    private async Task<MailViewingPreferences> ResetAsyncProfileDocumentCore5(CancellationToken cancellationToken)
    {
        var defaults = Defaults();
        await WriteAsync(defaults, allowExplicitReset: true, cancellationToken);
        return defaults;
    }

    private async Task WriteAsync(
        MailViewingPreferences preferences,
        bool allowExplicitReset,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            if (!allowExplicitReset)
            {
                var existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
                if (existing is not null)
                {
                    try
                    {
                        PreferenceStateFileReader.ValidateDocument(existing, CurrentSchemaVersion, RequiredFields);
                        _ = AppJsonSerializer.Deserialize<MailViewingPreferences>(existing, JsonOptions)
                            ?? throw new JsonException("Viewing preferences are incomplete.");
                    }
                    catch (JsonException exception)
                    {
                        throw new InvalidDataException("The existing viewing preferences were left unchanged; use Reset to replace them.", exception);
                    }
                }
            }
            else if (await NeedsDamagedStateBackupAsync(cancellationToken))
            {
                await OwnerOnlyFileWriter.BackupDamagedFileBeforeResetAsync(path, cancellationToken);
            }

            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                path,
                AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine,
                cancellationToken);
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

            PreferenceStateFileReader.ValidateDocument(existing, CurrentSchemaVersion, RequiredFields);
            _ = AppJsonSerializer.Deserialize<MailViewingPreferences>(existing, JsonOptions)
                ?? throw new JsonException("Viewing preferences are incomplete.");
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return true;
        }
    }

    public static MailViewingPreferences Defaults() =>
        new(
            CurrentSchemaVersion,
            DefaultGroupConversations,
            DefaultPreviewLineCount,
            DefaultMarkSelectedMessageRead,
            DefaultReaderHeaderMode,
            DefaultUseSmartAddresses,
            DefaultEmphasizeUnreadMessages,
            DefaultShowReaderSummaryPreview);

    private static MailViewingPreferences Normalize(MailViewingPreferences preferences) =>
        preferences with
        {
            SchemaVersion = CurrentSchemaVersion,
            PreviewLineCount = Math.Clamp(
                preferences.PreviewLineCount,
                MinimumPreviewLineCount,
                MaximumPreviewLineCount),
            ReaderHeaderMode = NormalizeReaderHeaderMode(preferences.ReaderHeaderMode)
        };

    public static string NormalizeReaderHeaderMode(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            CompactReaderHeaderMode => CompactReaderHeaderMode,
            DetailedReaderHeaderMode => DetailedReaderHeaderMode,
            _ => StandardReaderHeaderMode
        };
}
