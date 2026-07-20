using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record PersistedOnboardingState(
    int SchemaVersion,
    string State,
    IReadOnlyList<string> CompletedStepIds,
    IReadOnlyList<string> SkippedStepIds,
    DateTimeOffset UpdatedAt,
    PersistedPrivacyChoices? PrivacyChoices = null);

public sealed record PersistedPrivacyChoices(
    bool BlockRemoteContent,
    bool RequireAttachmentConfirmation,
    bool EnableLocalAiAnalysis,
    bool EnableLocalEmbeddings,
    bool AllowCloudAi)
{
    public static PersistedPrivacyChoices Defaults { get; } =
        new(
            BlockRemoteContent: true,
            RequireAttachmentConfirmation: true,
            EnableLocalAiAnalysis: true,
            EnableLocalEmbeddings: false,
            AllowCloudAi: false);
}

public sealed class OnboardingStateStore
{
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;

    public OnboardingStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "onboarding-state.json");
    }

    public async Task<PersistedOnboardingState?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        return string.IsNullOrWhiteSpace(text)
            ? null
            : AppJsonSerializer.Deserialize<PersistedOnboardingState>(text, JsonOptions);
    }

    public async Task SaveAsync(PersistedOnboardingState state, CancellationToken cancellationToken)
    {
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(state, JsonOptions) + Environment.NewLine,
            cancellationToken);
    }
}
