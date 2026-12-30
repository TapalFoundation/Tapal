using System.Text.Json;
using Tapal.Platform;
using Tapal.Ai;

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

public sealed class OnboardingStateStore : IAiAnalysisPolicy
{
    public const int CurrentSchemaVersion = 2;

    public static PreferenceContract<PersistedPrivacyChoices> PrivacyContract { get; } =
        new(
            "privacy",
            PersistedPrivacyChoices.Defaults,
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
            "Privacy settings reset");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private readonly string path;
    private readonly string privacyDenyPath;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    // Only asynchronous saves hold this gate. A UI privacy choice must restrict
    // the live policy immediately without waiting for a slow file publication.
    private readonly SemaphoreSlim privacyPublicationGate = new(1, 1);
    private readonly object policyGate = new();
    private readonly Func<string, CancellationToken, Task<string>> readText;
    private readonly Func<string, string, CancellationToken, Task> writeText;
    private long privacyRevision;
    private bool tracksPrivacyChanges;
    private bool analysisPermitted = true;
    private bool embeddingsPermitted = true;
    private bool requestedAnalysis;
    private bool requestedEmbeddings;

    public OnboardingStateStore(IPlatformServices platformServices)
        : this(
            Path.Combine(platformServices.Paths.ConfigDirectory, "onboarding-state.json"),
            static async (path, cancellationToken) =>
                await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken)
                ?? throw new FileNotFoundException("Onboarding state does not exist.", path),
            static (path, text, cancellationToken) =>
                OwnerOnlyFileWriter.WriteAllTextAtomicAsync(path, text, cancellationToken))
    {
    }

    // Narrow I/O seam for deterministic ordering tests; production always uses
    // the original local reader and owner-only atomic writer above.
    internal OnboardingStateStore(
        string path,
        Func<string, CancellationToken, Task<string>> readText,
        Func<string, string, CancellationToken, Task> writeText)
    {
        this.path = path;
        privacyDenyPath = path + ".ai-privacy-deny";
        this.readText = readText;
        this.writeText = writeText;
    }

    internal string ConfigDirectory => Path.GetDirectoryName(path) ?? string.Empty;

    public Task<PersistedOnboardingState?> ReadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<PersistedOnboardingState?> ReadAsyncProfileDocumentCore1(CancellationToken cancellationToken) =>
        (await ReadWithStatusAsync(cancellationToken)).State;

    internal Task<(PersistedOnboardingState? State, bool Recovered)> ReadWithStatusAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadWithStatusAsyncProfileDocumentCore2(cancellationToken), cancellationToken);

    private async Task<(PersistedOnboardingState? State, bool Recovered)> ReadWithStatusAsyncProfileDocumentCore2(
        CancellationToken cancellationToken)
    {
        string? text;
        try
        {
            text = await readText(path, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { text = null; }
        catch (DirectoryNotFoundException) { text = null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return (UnavailableState, true);
        }

        try
        {
            var deny = await ReadPrivacyDenyAsync(cancellationToken).ConfigureAwait(false);
            if (text is null)
                return deny is null ? (null, false) : (UnavailableState, true);
            var state = ParsePersistedState(text);
            var savedChoices = state.PrivacyChoices ?? PersistedPrivacyChoices.Defaults;
            var choices = ApplyPrivacyDeny(savedChoices, deny);
            var interruptedPrivacyPublication =
                savedChoices.EnableLocalAiAnalysis != choices.EnableLocalAiAnalysis ||
                savedChoices.EnableLocalEmbeddings != choices.EnableLocalEmbeddings;
            return (state with { PrivacyChoices = choices }, interruptedPrivacyPublication);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return (UnavailableState, true);
        }
    }

    // Existing non-privacy consumers retain their behavior until privacy tracking
    // starts. Thereafter an unversioned write could overwrite a newer UI choice.
    public Task SaveAsync(PersistedOnboardingState state, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore3(state, cancellationToken), cancellationToken);

    private Task SaveAsyncProfileDocumentCore3(PersistedOnboardingState state, CancellationToken cancellationToken) =>
        SaveCoreAsync(state, expectedPrivacyRevision: null, cancellationToken);

    public Task SaveAsync(
        PersistedOnboardingState state,
        long expectedPrivacyRevision,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore4(state, expectedPrivacyRevision, cancellationToken), cancellationToken);

    private Task SaveAsyncProfileDocumentCore4(
        PersistedOnboardingState state,
        long expectedPrivacyRevision,
        CancellationToken cancellationToken) =>
        SaveCoreAsync(state, expectedPrivacyRevision, cancellationToken);

    // Only this observation object accompanies the actual privacy producer.
    // It carries facts, never a new document/participant or publication grant.
    internal sealed class PrivacyChoiceWriteObservation
    {
        internal bool ProducerEntered, ExistingDocumentRead, DocumentWasAbsent;
        internal PersistedOnboardingState? ActualState;
        internal Task<string>? ActualRead;
        internal Task? ActualMainWrite;
        internal bool MainWriteReturned;
    }

    internal Task SavePrivacyChoicesObservedAsync(PersistedOnboardingState originalFallback,
        long expectedPrivacyRevision, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement settlement,
        PrivacyChoiceWriteObservation observation) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => SaveCoreAsync(originalFallback, expectedPrivacyRevision, cancellationToken,
                privacyOnly: true, observation), cancellationToken, settlement);

    /// <summary>
    /// Immediately restricts this instance. Enabling never clears an existing
    /// restriction until the matching current revision is successfully persisted.
    /// Call before starting the corresponding SaveAsync overload.
    /// </summary>
    public long BeginAiPrivacyChange(bool enableAnalysis, bool enableEmbeddings)
    {
        lock (policyGate)
        {
            // This is an in-memory restriction, not a claim of durability. The
            // caller presents Pending until SaveAsync publishes the deny intent
            // and the matching main state under the asynchronous save gate.
            privacyRevision = checked(privacyRevision + 1);
            tracksPrivacyChanges = true;
            requestedAnalysis = enableAnalysis;
            requestedEmbeddings = enableEmbeddings;
            analysisPermitted &= enableAnalysis;
            embeddingsPermitted &= enableEmbeddings;
            return privacyRevision;
        }
    }

    public Task<AiAnalysisOptions> ApplyAsync(
        AiAnalysisOptions requested,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ApplyAsyncProfileDocumentCore5(requested, cancellationToken), cancellationToken);

    private async Task<AiAnalysisOptions> ApplyAsyncProfileDocumentCore5(
        AiAnalysisOptions requested,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requested);
        cancellationToken.ThrowIfCancellationRequested();
        var choices = await ReadPolicyChoicesAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        lock (policyGate)
        {
            // Apply the live mask AFTER awaiting the file: an old read must never
            // erase a newer in-process restriction. Reads never update this mask.
            bool enabled = requested.IsEnabled && choices.EnableLocalAiAnalysis && analysisPermitted;
            return requested with
            {
                IsEnabled = enabled,
                UseLocalEmbeddings = enabled && requested.UseLocalEmbeddings &&
                    choices.EnableLocalEmbeddings && embeddingsPermitted,
                AllowCloudConnectors = false
            };
        }
    }

    private async Task SaveCoreAsync(
        PersistedOnboardingState state,
        long? expectedPrivacyRevision,
        CancellationToken cancellationToken, bool privacyOnly = false,
        PrivacyChoiceWriteObservation? observation = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        cancellationToken.ThrowIfCancellationRequested();
        if (observation is not null) observation.ProducerEntered = true;
        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PersistedOnboardingState? actualExisting = null;
            try
            {
                var actualRead = readText(path, cancellationToken);
                if (observation is not null) observation.ActualRead = actualRead;
                var existing = await actualRead.ConfigureAwait(false);
                actualExisting = ParsePersistedState(existing);
                if (observation is not null) observation.ExistingDocumentRead = true;
            }
            catch (FileNotFoundException)
            { if (observation is not null) observation.DocumentWasAbsent = true; }
            catch (DirectoryNotFoundException)
            { if (observation is not null) observation.DocumentWasAbsent = true; }
            catch (JsonException exception)
            {
                throw new InvalidDataException("The existing onboarding state was left unchanged; repair it before saving.", exception);
            }

            if (privacyOnly && actualExisting is not null)
                state = actualExisting with
                {
                    UpdatedAt = state.UpdatedAt,
                    PrivacyChoices = state.PrivacyChoices
                };
            if (observation is not null) observation.ActualState = state;
            await privacyPublicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (policyGate)
                {
                    ValidateSaveRevision(state, expectedPrivacyRevision);
                }

                var choices = state.PrivacyChoices ?? PersistedPrivacyChoices.Defaults;
                PrivacyDeny? finalDeny = null;
                var needsFinalDeny = false;
                if (expectedPrivacyRevision is not null)
                {
                    // An unreadable deny intent is a hold, never permission to
                    // overwrite it with an enabling choice.
                    var previousDeny = await ReadPrivacyDenyAsync(cancellationToken).ConfigureAwait(false);
                    var prepublishDeny = new PrivacyDeny(
                        (previousDeny?.EnableAnalysis ?? true) && choices.EnableLocalAiAnalysis,
                        (previousDeny?.EnableEmbeddings ?? true) && choices.EnableLocalEmbeddings);
                    if (!prepublishDeny.EnableAnalysis || !prepublishDeny.EnableEmbeddings)
                    {
                        // Keep both the old and requested restrictions until the
                        // main state commits. Mixed toggles must not relax an old
                        // deny while introducing a new one.
                        await WritePrivacyDenyAsync(prepublishDeny, cancellationToken).ConfigureAwait(false);
                        lock (policyGate) ValidateSaveRevision(state, expectedPrivacyRevision);
                    }

                    // The final sidecar may relax only after the matching main
                    // document is committed below.
                    finalDeny = new PrivacyDeny(
                        choices.EnableLocalAiAnalysis, choices.EnableLocalEmbeddings);
                    needsFinalDeny = prepublishDeny != finalDeny;
                }

                // Keep synchronous filesystem setup and final rename off a UI
                // continuation. A request superseded during this write remains
                // restricted in memory and its own save is queued next.
                var actualMainWrite = Task.Run(() => writeText(
                    path,
                    AppJsonSerializer.Serialize(state, JsonOptions) + Environment.NewLine,
                    cancellationToken), cancellationToken);
                if (observation is not null) observation.ActualMainWrite = actualMainWrite;
                await actualMainWrite.ConfigureAwait(false);
                if (observation is not null) observation.MainWriteReturned = true;

                lock (policyGate)
                {
                    ValidateSaveRevision(state, expectedPrivacyRevision);
                }

                if (expectedPrivacyRevision is not null && needsFinalDeny)
                {
                    await WritePrivacyDenyAsync(finalDeny!, cancellationToken).ConfigureAwait(false);
                    lock (policyGate) ValidateSaveRevision(state, expectedPrivacyRevision);
                }

                if (expectedPrivacyRevision is not null)
                {
                    lock (policyGate)
                    {
                        ValidateSaveRevision(state, expectedPrivacyRevision);
                        analysisPermitted = requestedAnalysis;
                        embeddingsPermitted = requestedEmbeddings;
                    }
                }
            }
            finally
            {
                privacyPublicationGate.Release();
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private void ValidateSaveRevision(PersistedOnboardingState state, long? expectedPrivacyRevision)
    {
        if (expectedPrivacyRevision is null)
        {
            if (tracksPrivacyChanges)
                throw new InvalidOperationException("A tracked privacy change requires its current revision when saving onboarding state.");
            return;
        }

        var choices = state.PrivacyChoices ?? PersistedPrivacyChoices.Defaults;
        if (!tracksPrivacyChanges || expectedPrivacyRevision != privacyRevision ||
            choices.EnableLocalAiAnalysis != requestedAnalysis ||
            choices.EnableLocalEmbeddings != requestedEmbeddings)
        {
            throw new InvalidOperationException("The Assistant privacy change has been superseded or does not match this save.");
        }
    }

    private async Task<PersistedPrivacyChoices> ReadPolicyChoicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Unlike ReadAsync, do not use File.Exists: inaccessible paths must
            // not be mistaken for a missing legacy preference and enabled.
            string? text;
            try { text = await readText(path, cancellationToken).ConfigureAwait(false); }
            catch (FileNotFoundException) { text = null; }
            catch (DirectoryNotFoundException) { text = null; }
            var deny = await ReadPrivacyDenyAsync(cancellationToken).ConfigureAwait(false);
            if (text is null)
                return deny is null ? PersistedPrivacyChoices.Defaults : DisabledChoices;
            return ApplyPrivacyDeny(
                ParsePersistedState(text).PrivacyChoices ?? PersistedPrivacyChoices.Defaults, deny);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException)
        {
            return DisabledChoices;
        }
    }

    private sealed record PrivacyDeny(bool EnableAnalysis, bool EnableEmbeddings);

    private async Task<PrivacyDeny?> ReadPrivacyDenyAsync(CancellationToken cancellationToken)
    {
        // The injected I/O seam owns only the original onboarding document;
        // sidecar access always uses the conservative owner-only file policy.
        var text = await PreferenceStateFileReader.ReadExistingTextAsync(
            privacyDenyPath, cancellationToken).ConfigureAwait(false);
        if (text is null) return null;
        using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(text));
        var document = documentOwner.Actual;
        try
        {
            var values = ReadUniqueObject(document.RootElement);
            if (values.Count != 3 ||
                !values.TryGetValue("schemaVersion", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1 ||
                !TryBoolean(values, "enableLocalAiAnalysis", out var analysis) ||
                !TryBoolean(values, "enableLocalEmbeddings", out var embeddings))
                throw new JsonException("The private AI deny intent is incomplete.");
            return new PrivacyDeny(analysis, embeddings);
        }
        catch (Exception documentBodyFailure)
        {
            documentOwner.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private Task WritePrivacyDenyAsync(PrivacyDeny deny, CancellationToken cancellationToken) =>
        Task.Run(() => OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            privacyDenyPath,
            "{\"schemaVersion\":1,\"enableLocalAiAnalysis\":" +
            (deny.EnableAnalysis ? "true" : "false") +
            ",\"enableLocalEmbeddings\":" +
            (deny.EnableEmbeddings ? "true" : "false") + "}" + Environment.NewLine,
            cancellationToken), cancellationToken);

    private static PersistedPrivacyChoices ApplyPrivacyDeny(
        PersistedPrivacyChoices choices, PrivacyDeny? deny) =>
        deny is null ? choices : choices with
        {
            EnableLocalAiAnalysis = choices.EnableLocalAiAnalysis && deny.EnableAnalysis,
            EnableLocalEmbeddings = choices.EnableLocalEmbeddings && deny.EnableEmbeddings,
            AllowCloudAi = false
        };

    private static PersistedPrivacyChoices DisabledChoices { get; } =
        PersistedPrivacyChoices.Defaults with { EnableLocalAiAnalysis = false, EnableLocalEmbeddings = false, AllowCloudAi = false };

    // A damaged document must not reopen local AI or bypass onboarding. This is
    // an in-memory holding state; SaveCoreAsync refuses to replace its bytes.
    private static PersistedOnboardingState UnavailableState { get; } =
        new(CurrentSchemaVersion, "active", [], [], DateTimeOffset.MinValue, DisabledChoices);

    private static PersistedOnboardingState ParsePersistedState(string text)
    {
        using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(text));
        var document = documentOwner.Actual;
        try
        {
            var root = ReadUniqueObject(document.RootElement);
            if (!root.TryGetValue("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out var version) || version is not (1 or CurrentSchemaVersion) ||
                !root.TryGetValue("state", out var state) || state.ValueKind != JsonValueKind.String ||
                (state.GetString() is not { } stateName ||
                    (!string.Equals(stateName, "active", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(stateName, "completed", StringComparison.OrdinalIgnoreCase))) ||
                !IsStringArray(root, "completedStepIds") || !IsStringArray(root, "skippedStepIds") ||
                !root.TryGetValue("updatedAt", out var updated) || updated.ValueKind != JsonValueKind.String ||
                !updated.TryGetDateTimeOffset(out _))
                throw new JsonException("Onboarding state has an unsupported schema.");

            // Known v1/v2 records may predate privacy choices. Missing/null means
            // the explicit historical defaults only when the rest is well formed.
            PersistedPrivacyChoices choices = PersistedPrivacyChoices.Defaults;
            if (root.TryGetValue("privacyChoices", out var privacy) && privacy.ValueKind != JsonValueKind.Null)
            {
                var values = ReadUniqueObject(privacy);
                if (!TryBoolean(values, "blockRemoteContent", out var remote) ||
                    !TryBoolean(values, "requireAttachmentConfirmation", out var attachments) ||
                    !TryBoolean(values, "enableLocalAiAnalysis", out var analysis) ||
                    !TryBoolean(values, "enableLocalEmbeddings", out var embeddings) ||
                    !TryBoolean(values, "allowCloudAi", out _))
                    throw new JsonException("Onboarding privacy choices are incomplete.");
                choices = new(remote, attachments, analysis, embeddings, AllowCloudAi: false);
            }

            var parsed = AppJsonSerializer.Deserialize<PersistedOnboardingState>(text, JsonOptions);
            if (parsed is null || parsed.CompletedStepIds is null || parsed.SkippedStepIds is null)
                throw new JsonException("Onboarding state is incomplete.");
            return parsed with { PrivacyChoices = choices };
        }
        catch (Exception documentBodyFailure)
        {
            documentOwner.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private static Dictionary<string, JsonElement> ReadUniqueObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException("Privacy state must be an object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
            if (!values.TryAdd(property.Name, property.Value))
                throw new JsonException("Privacy state contains duplicate properties.");
        return values;
    }

    private static bool IsStringArray(Dictionary<string, JsonElement> values, string name) =>
        values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Array &&
        value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String);

    private static bool TryBoolean(Dictionary<string, JsonElement> values, string name, out bool result)
    {
        result = false;
        if (!values.TryGetValue(name, out var value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        result = value.GetBoolean();
        return true;
    }
}
