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

public sealed class ComposerTemplateService
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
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

    public ComposerTemplateService(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "composer-templates.json"),
            "tapal.composer-templates.key.v1",
            "Tapal.ComposerTemplates.v1");
    }

    public async Task<IReadOnlyList<ComposerTemplate>> ListAsync(CancellationToken cancellationToken)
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

    public async Task<ComposerTemplate> SaveAsync(
        string? id,
        string name,
        string subject,
        string body,
        CancellationToken cancellationToken)
    {
        var template = new ComposerTemplate(
            string.IsNullOrWhiteSpace(id) || id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase)
                ? $"template-{Guid.NewGuid():N}"
                : id,
            string.IsNullOrWhiteSpace(name) ? "Untitled template" : name.Trim(),
            subject.Trim(),
            body.Trim(),
            DateTimeOffset.UtcNow);
        var customTemplates = (await ListCustomAsync(cancellationToken))
            .Where(existing => !string.Equals(existing.Id, template.Id, StringComparison.OrdinalIgnoreCase))
            .Append(template)
            .OrderBy(existing => existing.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await WriteCustomAsync(customTemplates, cancellationToken);
        return template;
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var customTemplates = (await ListCustomAsync(cancellationToken))
            .Where(template => !string.Equals(template.Id, id, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        await WriteCustomAsync(customTemplates, cancellationToken);
    }

    private async Task<IReadOnlyList<ComposerTemplate>> ListCustomAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<ComposerTemplateDocument>(
            AppJsonSerializer.TypeInfo<ComposerTemplateDocument>(JsonOptions),
            value => value.SchemaVersion == CurrentSchemaVersion && value.Templates is not null,
            cancellationToken);
        return document is not null
            ? document.Templates.Where(template => !template.IsBuiltIn).ToArray()
            : [];
    }

    private async Task WriteCustomAsync(
        IReadOnlyList<ComposerTemplate> templates,
        CancellationToken cancellationToken)
    {
        var document = new ComposerTemplateDocument(CurrentSchemaVersion, templates);
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<ComposerTemplateDocument>(JsonOptions),
            cancellationToken);
    }
}
