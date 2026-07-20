using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum MailRuleMatchField
{
    From,
    To,
    Subject,
    Preview,
    AnyText
}

public enum MailRuleActionKind
{
    MarkRead,
    Flag,
    MoveToFolder,
    ApplyLabel
}

public sealed record MailRuleDefinition(
    string Id,
    string Name,
    int Order,
    bool IsEnabled,
    MailRuleMatchField MatchField,
    string Pattern,
    MailRuleActionKind ActionKind,
    string? TargetId,
    string? TargetName,
    string? TargetProviderPath,
    string? TargetAccountId,
    bool StopProcessing);

public sealed record MailRulePreview(
    string RuleId,
    string RuleName,
    int RuleOrder,
    string MessageId,
    string AccountId,
    string Subject,
    MailRuleActionKind ActionKind,
    string? TargetId,
    string? TargetName,
    string? TargetProviderPath,
    string Summary,
    bool HasConflict,
    string Conflict);

public sealed record MailRuleDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<MailRuleDefinition> Rules);

public sealed record MailRuleImportExportResult(
    int RuleCount,
    string Path,
    string Message);

public sealed class MailRuleService
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore rulesFileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public MailRuleService(IPlatformServices platformServices)
    {
        DefaultRulesPath = Path.Combine(platformServices.Paths.ConfigDirectory, "tapal-mail-rules.json");
        DefaultExchangePath = Path.Combine(platformServices.Paths.ConfigDirectory, "tapal-mail-rules-export.json");
        rulesFileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            DefaultRulesPath,
            "tapal.mail-rules.key.v1",
            "Tapal.MailRules.v1");
    }

    public string DefaultRulesPath { get; }

    public string DefaultExchangePath { get; }

    public async Task<IReadOnlyList<MailRuleDefinition>> LoadAsync(CancellationToken cancellationToken)
    {
        var document = await rulesFileStore.LoadAsync<MailRuleDocument>(
            AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion && candidate.Rules is not null,
            cancellationToken);

        return document is null ? [] : Normalize(document.Rules);
    }

    public async Task SaveAsync(
        IReadOnlyList<MailRuleDefinition> rules,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            var document = NewDocument(rules);
            await rulesFileStore.SaveAsync(
                document,
                AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<MailRuleImportExportResult> ExportAsync(
        IReadOnlyList<MailRuleDefinition> rules,
        CancellationToken cancellationToken)
    {
        await WriteExchangeDocumentAsync(rules, cancellationToken);
        return new MailRuleImportExportResult(
            rules.Count,
            DefaultExchangePath,
            $"Exported {rules.Count} mail rule(s).");
    }

    public async Task<MailRuleImportExportResult> ImportAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(DefaultExchangePath))
        {
            throw new FileNotFoundException("Mail rules import file was not found.", DefaultExchangePath);
        }

        var text = await File.ReadAllTextAsync(DefaultExchangePath, cancellationToken);
        var document = AppJsonSerializer.Deserialize<MailRuleDocument>(text, JsonOptions) ??
            throw new InvalidOperationException("Mail rules import file could not be read.");
        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"Mail rules schema {document.SchemaVersion} is not supported.");
        }

        var rules = Normalize(document.Rules);
        await SaveAsync(rules, cancellationToken);
        return new MailRuleImportExportResult(
            rules.Count,
            DefaultExchangePath,
            $"Imported {rules.Count} mail rule(s).");
    }

    public IReadOnlyList<MailRulePreview> Preview(
        IReadOnlyList<MailRuleDefinition> rules,
        IReadOnlyList<MailMessageSummary> messages,
        IReadOnlyDictionary<string, MailFolder> foldersById,
        IReadOnlyDictionary<string, MailLabel> labelsById)
    {
        var previews = new List<MailRulePreview>();
        var terminalActions = new Dictionary<string, MailRulePreview>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var rule in Normalize(rules).Where(rule => rule.IsEnabled))
            {
                if (!Matches(rule, message))
                {
                    continue;
                }

                var preview = BuildPreview(rule, message, foldersById, labelsById, terminalActions);
                previews.Add(preview);
                if (!preview.HasConflict &&
                    preview.ActionKind is MailRuleActionKind.MoveToFolder)
                {
                    terminalActions[message.Id] = preview;
                }

                if (rule.StopProcessing)
                {
                    break;
                }
            }
        }

        return previews
            .OrderBy(preview => preview.RuleOrder)
            .ThenBy(preview => preview.Subject, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<MailRuleDefinition> Normalize(
        IEnumerable<MailRuleDefinition> rules) =>
        rules
            .Where(rule => !string.IsNullOrWhiteSpace(rule.Name))
            .OrderBy(rule => rule.Order)
            .ThenBy(rule => rule.Name, StringComparer.OrdinalIgnoreCase)
            .Select((rule, index) => rule with
            {
                Id = string.IsNullOrWhiteSpace(rule.Id) ? $"rule-{Guid.NewGuid():N}" : rule.Id,
                Name = rule.Name.Trim(),
                Order = index + 1,
                Pattern = rule.Pattern.Trim()
            })
            .ToArray();

    private async Task WriteExchangeDocumentAsync(
        IReadOnlyList<MailRuleDefinition> rules,
        CancellationToken cancellationToken)
    {
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            DefaultExchangePath,
            AppJsonSerializer.Serialize(NewDocument(rules), JsonOptions) + Environment.NewLine,
            cancellationToken);
    }

    private static MailRuleDocument NewDocument(IReadOnlyList<MailRuleDefinition> rules) =>
        new(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            Normalize(rules));

    private static MailRulePreview BuildPreview(
        MailRuleDefinition rule,
        MailMessageSummary message,
        IReadOnlyDictionary<string, MailFolder> foldersById,
        IReadOnlyDictionary<string, MailLabel> labelsById,
        IReadOnlyDictionary<string, MailRulePreview> terminalActions)
    {
        var conflict = string.Empty;
        var targetName = rule.TargetName;
        var targetProviderPath = rule.TargetProviderPath;

        if (rule.ActionKind == MailRuleActionKind.MoveToFolder)
        {
            if (string.IsNullOrWhiteSpace(rule.TargetId) ||
                !foldersById.TryGetValue(rule.TargetId, out var folder))
            {
                conflict = "Move target folder no longer exists.";
            }
            else if (!string.Equals(folder.AccountId, message.AccountId, StringComparison.Ordinal))
            {
                conflict = "Move target belongs to a different account.";
            }
            else if (terminalActions.TryGetValue(message.Id, out var earlierMove) &&
                !string.Equals(earlierMove.TargetId, folder.Id, StringComparison.Ordinal))
            {
                conflict = $"Earlier rule already moves this message to {earlierMove.TargetName}.";
            }
            else
            {
                targetName = folder.Name;
                targetProviderPath = folder.ProviderPath ?? folder.Name;
            }
        }
        else if (rule.ActionKind == MailRuleActionKind.ApplyLabel)
        {
            if (string.IsNullOrWhiteSpace(rule.TargetId) ||
                !labelsById.TryGetValue(rule.TargetId, out var label))
            {
                conflict = "Label/category target no longer exists.";
            }
            else if (!string.Equals(label.AccountId, message.AccountId, StringComparison.Ordinal))
            {
                conflict = "Label/category target belongs to a different account.";
            }
            else
            {
                targetName = label.Name;
                targetProviderPath = label.ProviderPath;
            }
        }

        return new MailRulePreview(
            rule.Id,
            rule.Name,
            rule.Order,
            message.Id,
            message.AccountId,
            message.Subject,
            rule.ActionKind,
            rule.TargetId,
            targetName,
            targetProviderPath,
            SummaryFor(rule, message, targetName),
            HasConflict: !string.IsNullOrWhiteSpace(conflict),
            Conflict: conflict);
    }

    private static string SummaryFor(
        MailRuleDefinition rule,
        MailMessageSummary message,
        string? targetName) =>
        rule.ActionKind switch
        {
            MailRuleActionKind.MarkRead => $"{rule.Name}: mark '{message.Subject}' read",
            MailRuleActionKind.Flag => $"{rule.Name}: flag '{message.Subject}'",
            MailRuleActionKind.MoveToFolder => $"{rule.Name}: move '{message.Subject}' to {targetName ?? "missing folder"}",
            MailRuleActionKind.ApplyLabel => $"{rule.Name}: apply {targetName ?? "missing label"} to '{message.Subject}'",
            _ => $"{rule.Name}: act on '{message.Subject}'"
        };

    private static bool Matches(MailRuleDefinition rule, MailMessageSummary message)
    {
        if (string.IsNullOrWhiteSpace(rule.Pattern))
        {
            return false;
        }

        var pattern = rule.Pattern.Trim();
        return rule.MatchField switch
        {
            MailRuleMatchField.From => Contains(message.From, pattern),
            MailRuleMatchField.To => message.To.Concat(message.Cc).Any(value => Contains(value, pattern)),
            MailRuleMatchField.Subject => Contains(message.Subject, pattern),
            MailRuleMatchField.Preview => Contains(message.BodyPreview, pattern),
            MailRuleMatchField.AnyText =>
                Contains(message.From, pattern) ||
                message.To.Concat(message.Cc).Any(value => Contains(value, pattern)) ||
                Contains(message.Subject, pattern) ||
                Contains(message.BodyPreview, pattern),
            _ => false
        };
    }

    private static bool Contains(string value, string pattern) =>
        value.Contains(pattern, StringComparison.OrdinalIgnoreCase);
}
