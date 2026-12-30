using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Intelligence;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record DailyBriefSenderCorrection(
    string EmailAddress,
    string DisplayName,
    DailyBriefLane Lane,
    DateTimeOffset UpdatedAtUtc);

public sealed record DailyBriefPreferenceDocument(
    int SchemaVersion,
    IReadOnlyList<DailyBriefSenderCorrection> SenderCorrections);

public sealed class DailyBriefPreferenceService
{
    public const int CurrentSchemaVersion = 1;

    public static PreferenceContract<DailyBriefPreferenceDocument> Contract { get; } =
        new(
            "daily-brief-learning",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Daily Brief learning reset");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public DailyBriefPreferenceService(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "daily-brief-preferences.json"),
            "tapal.daily-brief-preferences.key.v1",
            "Tapal.DailyBriefPreferences.v1",
            actualProfileOwner: this);
    }

    public Task<DailyBriefPreferenceDocument> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<DailyBriefPreferenceDocument> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<DailyBriefPreferenceDocument>(
            AppJsonSerializer.TypeInfo<DailyBriefPreferenceDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion,
            cancellationToken);
        return document is null ? Defaults() : Normalize(document);
    }

    public Task<DailyBriefSenderCorrection> SaveSenderCorrectionAsync(
        string emailAddress,
        string displayName,
        DailyBriefLane lane,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveSenderCorrectionAsyncProfileDocumentCore2(emailAddress, displayName, lane, cancellationToken), cancellationToken);

    private async Task<DailyBriefSenderCorrection> SaveSenderCorrectionAsyncProfileDocumentCore2(
        string emailAddress,
        string displayName,
        DailyBriefLane lane,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = SenderPreferenceService.NormalizeEmail(emailAddress);
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            throw new InvalidOperationException("A sender email address is required for a Daily Brief correction.");
        }

        return await MutateAsync(
            document =>
            {
                var correction = new DailyBriefSenderCorrection(
                    normalizedEmail,
                    string.IsNullOrWhiteSpace(displayName) ? normalizedEmail : displayName.Trim(),
                    lane,
                    DateTimeOffset.UtcNow);
                var corrections = document.SenderCorrections
                    .Where(existing => !string.Equals(
                        existing.EmailAddress,
                        normalizedEmail,
                        StringComparison.OrdinalIgnoreCase))
                    .Append(correction)
                    .OrderBy(existing => existing.EmailAddress, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (document with { SenderCorrections = corrections }, correction);
            },
            cancellationToken);
    }

    public Task<bool> RemoveSenderCorrectionAsync(
        string emailAddress,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveSenderCorrectionAsyncProfileDocumentCore3(emailAddress, cancellationToken), cancellationToken);

    private async Task<bool> RemoveSenderCorrectionAsyncProfileDocumentCore3(
        string emailAddress,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = SenderPreferenceService.NormalizeEmail(emailAddress);
        return await MutateAsync(
            document =>
            {
                var corrections = document.SenderCorrections
                    .Where(existing => !string.Equals(
                        existing.EmailAddress,
                        normalizedEmail,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                return (document with { SenderCorrections = corrections }, corrections.Length != document.SenderCorrections.Count);
            },
            cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearAsyncProfileDocumentCore4(cancellationToken), cancellationToken);

    private async Task ClearAsyncProfileDocumentCore4(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await fileStore.SaveAsync(
                Defaults(),
                AppJsonSerializer.TypeInfo<DailyBriefPreferenceDocument>(JsonOptions),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public static DailyBriefPreferenceDocument Defaults() =>
        new(CurrentSchemaVersion, []);

    private static DailyBriefPreferenceDocument Normalize(DailyBriefPreferenceDocument document)
    {
        var corrections = (document.SenderCorrections ?? [])
            .Select(correction => correction with
            {
                EmailAddress = SenderPreferenceService.NormalizeEmail(correction.EmailAddress),
                DisplayName = string.IsNullOrWhiteSpace(correction.DisplayName)
                    ? SenderPreferenceService.NormalizeEmail(correction.EmailAddress)
                    : correction.DisplayName.Trim()
            })
            .Where(correction => !string.IsNullOrWhiteSpace(correction.EmailAddress))
            .GroupBy(correction => correction.EmailAddress, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(correction => correction.UpdatedAtUtc).First())
            .OrderBy(correction => correction.EmailAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new DailyBriefPreferenceDocument(CurrentSchemaVersion, corrections);
    }

    private async Task<T> MutateAsync<T>(
        Func<DailyBriefPreferenceDocument, (DailyBriefPreferenceDocument Document, T Result)> mutation,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var (document, result) = mutation(await LoadAsync(cancellationToken));
            await fileStore.SaveAsync(
                Normalize(document),
                AppJsonSerializer.TypeInfo<DailyBriefPreferenceDocument>(JsonOptions),
                cancellationToken);
            return result;
        }
        finally
        {
            mutationGate.Release();
        }
    }
}
