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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;

    public MailViewingPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "mail-viewing-preferences.json");
    }

    public async Task<MailViewingPreferences> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return Defaults();
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Defaults();
        }

        var preferences = AppJsonSerializer.Deserialize<MailViewingPreferences>(text, JsonOptions);
        return preferences?.SchemaVersion switch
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
            _ => Defaults()
        };
    }

    public async Task<MailViewingPreferences> SaveAsync(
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
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine,
            cancellationToken);
        return preferences;
    }

    public Task<MailViewingPreferences> SaveAsync(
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
