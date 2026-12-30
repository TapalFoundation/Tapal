using System.Text;
using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ComposerTemplate(
    string Id,
    string Name,
    string Subject,
    string Body,
    DateTimeOffset UpdatedAtUtc,
    bool IsBuiltIn = false);

public sealed record ComposerTemplateDocument(
    int SchemaVersion,
    IReadOnlyList<ComposerTemplate> Templates);

public sealed class ComposerTemplateLimitException(string message) : InvalidOperationException(message)
{
}

public sealed class ComposerTemplateService
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxCustomTemplates = 100;
    public const int MaxNameBytes = 256;
    public const int MaxSubjectBytes = 1024;
    public const int MaxBodyBytes = 16 * 1024;

    private const int MaxIdCharacters = 128;
    private const int MaxDocumentBytes = 16 * 1024 * 1024;

    public static PreferenceContract<ComposerTemplate[]> Contract { get; } =
        new(
            "custom-composer-templates",
            [],
            PreferenceScope.Workspace,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.Redacted,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Preview |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Custom composer templates changed",
            PreferenceDataKind.UserAuthoredCollection);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private static readonly ComposerTemplate[] BuiltInTemplates =
    [
        new(
            "builtin-thanks",
            "Thanks",
            string.Empty,
            "Thanks for sending this over. I will review it and get back to you.",
            DateTimeOffset.UnixEpoch,
            IsBuiltIn: true),
        new(
            "builtin-follow-up",
            "Follow up",
            "Following up",
            "I wanted to follow up on this and check whether there is anything else you need from me.",
            DateTimeOffset.UnixEpoch,
            IsBuiltIn: true),
        new(
            "builtin-meeting",
            "Meeting notes",
            "Meeting notes",
            "Sharing the notes from our conversation:\n\n- Decision:\n- Owner:\n- Next step:",
            DateTimeOffset.UnixEpoch,
            IsBuiltIn: true)
    ];

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public ComposerTemplateService(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "composer-templates.json"),
            "tapal.composer-templates.key.v1",
            "Tapal.ComposerTemplates.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<ComposerTemplate>> ListAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    // Reuses this service's actual original core and the one App mutation owner.
    // Capturing a domain return precedes lower writer drain/disposal. These
    // observations grant no new writer/profile/key or native admission.
    internal Task<IReadOnlyList<ComposerTemplate>> ListObservedAsync(CancellationToken cancellationToken,
        ComposerTemplateMetadataOriginalAction original) =>
        RunTemplateMetadataObservedAsync(original, () => ListAsyncProfileDocumentCore1(cancellationToken),
            static task => ((Task<IReadOnlyList<ComposerTemplate>>)task).GetAwaiter().GetResult(),
            returned => original.ActualReturnedCatalog = returned, cancellationToken);

    internal Task<ComposerTemplate> SaveObservedAsync(string? id, string name, string subject, string body,
        CancellationToken cancellationToken, ComposerTemplateMetadataOriginalAction original) =>
        RunTemplateMetadataObservedAsync(original, () => SaveAsyncProfileDocumentCore2(id, name, subject, body, cancellationToken),
            static task => ((Task<ComposerTemplate>)task).GetAwaiter().GetResult(),
            returned => original.ActualReturnedTemplate = returned, cancellationToken);

    internal Task DeleteObservedAsync(string id, CancellationToken cancellationToken,
        ComposerTemplateMetadataOriginalAction original) =>
        RunTemplateMetadataObservedAsync(original, () => DeleteAsyncProfileDocumentCore3(id, cancellationToken),
            static _ => true, static _ => { }, cancellationToken);

    private Task<T> RunTemplateMetadataObservedAsync<T>(ComposerTemplateMetadataOriginalAction original,
        Func<Task> actualOriginalCore, Func<Task, T> readAlreadyReturnedCore,
        Action<T> retainActualReturn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        original.OriginalLowerEntered = true;
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, ProduceAsync,
                cancellationToken, original.OriginalSettlement);
            original.ActualLowerTask = actual;
            return actual;
        }
        catch (Exception error)
        {
            original.OriginalLowerFailure ??= error;
            try { original.RetainFailure(error); }
            catch (Exception reporting) { original.BookkeepingFailure ??= reporting; }
            throw;
        }

        async Task<T> ProduceAsync()
        {
            try
            {
                var actual = actualOriginalCore();
                original.ActualCoreTask = actual; // Genuine core Task, not the adapter/cleanup Task.
                await actual.ConfigureAwait(false);
                var returned = readAlreadyReturnedCore(actual); // Already completed; no blocking wait.
                retainActualReturn(returned); // Internal callback-free domain field assignment only.
                original.OriginalDomainReturnObserved = true;
                return returned;
            }
            catch (Exception error)
            {
                original.OriginalCoreFailure ??= error;
                try { original.RetainFailure(error); }
                catch (Exception reporting) { original.BookkeepingFailure ??= reporting; }
                throw;
            }
        }
    }

    private async Task<IReadOnlyList<ComposerTemplate>> ListAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var templates = new List<ComposerTemplate>(BuiltInTemplates);
            templates.AddRange(await ListCustomAsync(cancellationToken));

            return templates
                .GroupBy(template => template.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .OrderBy(template => template.IsBuiltIn ? 0 : 1)
                .ThenBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<ComposerTemplate> SaveAsync(
        string? id,
        string name,
        string subject,
        string body,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(id, name, subject, body, cancellationToken), cancellationToken);

    private async Task<ComposerTemplate> SaveAsyncProfileDocumentCore2(
        string? id,
        string name,
        string subject,
        string body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(body);
        if (id is { Length: > MaxIdCharacters })
        {
            throw new ComposerTemplateLimitException("Template identity exceeds the supported limit. Nothing was saved.");
        }

        EnsureFieldFits(name, MaxNameBytes, "Template name", "256 bytes");
        EnsureFieldFits(subject, MaxSubjectBytes, "Template subject", "1 KiB");
        EnsureFieldFits(body, MaxBodyBytes, "Template body", "16 KiB");
        var template = new ComposerTemplate(
            string.IsNullOrWhiteSpace(id) || id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase)
                ? $"template-{Guid.NewGuid():N}"
                : id,
            string.IsNullOrWhiteSpace(name) ? "Untitled template" : name.Trim(),
            subject.Trim(),
            body.Trim(),
            DateTimeOffset.UtcNow);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var customTemplates = (await ListCustomAsync(cancellationToken))
                .Where(existing => !string.Equals(existing.Id, template.Id, StringComparison.OrdinalIgnoreCase))
                .Append(template)
                .OrderBy(existing => existing.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (customTemplates.Length > MaxCustomTemplates)
            {
                throw new ComposerTemplateLimitException(
                    $"Keep at most {MaxCustomTemplates} custom templates. Nothing was saved.");
            }

            await WriteCustomAsync(customTemplates, cancellationToken);
            return template;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => DeleteAsyncProfileDocumentCore3(id, cancellationToken), cancellationToken);

    private async Task DeleteAsyncProfileDocumentCore3(string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (id.Length > MaxIdCharacters)
        {
            throw new ComposerTemplateLimitException("Template identity exceeds the supported limit. Nothing was deleted.");
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var customTemplates = (await ListCustomAsync(cancellationToken))
                .Where(template => !string.Equals(template.Id, id, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            await WriteCustomAsync(customTemplates, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<IReadOnlyList<ComposerTemplate>> ListCustomAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<ComposerTemplateDocument>(
            AppJsonSerializer.TypeInfo<ComposerTemplateDocument>(JsonOptions),
            value => value.SchemaVersion == CurrentSchemaVersion &&
                     value.Templates is not null &&
                     value.Templates.All(template => template is not null),
            // An old plaintext document must not be rewritten before bounds and
            // the complete Save/Delete mutation have been admitted.
            legacyMigration: (_, _) => Task.CompletedTask,
            cancellationToken: cancellationToken,
            maximumFileBytes: MaxDocumentBytes);
        if (document is not null)
        {
            EnsureStoredTemplatesFit(document.Templates);
        }

        return document is not null
            ? document.Templates.Where(template => !template.IsBuiltIn).ToArray()
            : [];
    }

    private async Task WriteCustomAsync(
        IReadOnlyList<ComposerTemplate> templates,
        CancellationToken cancellationToken)
    {
        EnsureStoredTemplatesFit(templates);
        var document = new ComposerTemplateDocument(CurrentSchemaVersion, templates);
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<ComposerTemplateDocument>(JsonOptions),
            cancellationToken,
            maximumFileBytes: MaxDocumentBytes);
    }

    private static void EnsureStoredTemplatesFit(IReadOnlyList<ComposerTemplate> templates)
    {
        if (templates.Count > MaxCustomTemplates)
        {
            throw new ComposerTemplateLimitException(
                $"Saved templates exceed the {MaxCustomTemplates}-template limit. Nothing was changed.");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in templates)
        {
            if (string.IsNullOrWhiteSpace(template.Id) ||
                template.Id.Length > MaxIdCharacters ||
                template.Id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase) ||
                template.IsBuiltIn || !ids.Add(template.Id) ||
                template.Name is null || template.Subject is null || template.Body is null)
            {
                throw new InvalidDataException("A saved template has an unsupported or duplicate identity or field.");
            }

            EnsureFieldFits(template.Name, MaxNameBytes, "Saved template name", "256 bytes");
            EnsureFieldFits(template.Subject, MaxSubjectBytes, "Saved template subject", "1 KiB");
            EnsureFieldFits(template.Body, MaxBodyBytes, "Saved template body", "16 KiB");
        }
    }

    private static void EnsureFieldFits(string value, int maximumBytes, string label, string displayLimit)
    {
        if (value.Length > maximumBytes || Encoding.UTF8.GetByteCount(value) > maximumBytes)
        {
            throw new ComposerTemplateLimitException($"{label} exceeds {displayLimit}. Nothing was changed.");
        }
    }
}
