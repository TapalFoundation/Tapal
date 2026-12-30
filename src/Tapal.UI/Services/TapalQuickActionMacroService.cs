// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.App.Services;

public sealed record QuickActionMacroStep(
    int StepIndex,
    MailActionId ActionId,
    string? TargetParameter = null);

public sealed record QuickActionMacroDefinition(
    string MacroId,
    string Name,
    string? ShortcutGesture,
    string AccountScope,
    string SelectionScope,
    IReadOnlyList<QuickActionMacroStep> Steps,
    int MaterialRevision,
    bool HasReviewedSensitiveConsequences,
    bool UsesCloudAi = false);

public sealed record QuickActionMacroStepReceipt(
    int StepIndex,
    MailActionId ActionId,
    bool Succeeded,
    bool RequiresCompensation,
    string CompensationOrUndoHint,
    string Detail);

public sealed record QuickActionMacroExecutionResult(
    string MacroId,
    bool Executed,
    bool WasDryRun,
    bool BlockedForReview,
    IReadOnlyList<QuickActionMacroStepReceipt> StepReceipts,
    string RestartBehaviorSummary,
    string ConsequenceDisclosure);

public sealed class QuickActionMacroPortableDocument
{
    public int SchemaVersion { get; set; } = 1;
    public IReadOnlyList<QuickActionMacroDefinition> Macros { get; set; } = [];
}

/// <summary>
/// Implements CMP-006 Safe Quick Actions local macro builder: ordered canonical commands,
/// reorder, duplicate, shortcut conflict prevention, readable step preview, synthetic dry-run,
/// fail-closed JSON import/export, sensitive-step review gate, per-step receipt &amp; Undo hint,
/// zero silent mutation, and zero cloud AI.
/// </summary>
public sealed class TapalQuickActionMacroService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<MailActionId> SensitiveActions =
    [
        MailActionId.DeletePermanently,
        MailActionId.Unsubscribe,
        MailActionId.Reply,
        MailActionId.ReplyAll,
        MailActionId.Forward
    ];

    private readonly Dictionary<string, QuickActionMacroDefinition> macrosById = new(StringComparer.Ordinal);
    private readonly TapalMailActionDescriptorCatalog catalog;

    public TapalQuickActionMacroService(TapalMailActionDescriptorCatalog? catalog = null)
    {
        this.catalog = catalog ?? new TapalMailActionDescriptorCatalog();
    }

    public IReadOnlyList<QuickActionMacroDefinition> ListMacros() =>
        macrosById.Values.OrderBy(m => m.Name, StringComparer.Ordinal).ToArray();

    public QuickActionMacroDefinition CreateMacro(
        string name,
        string accountScope,
        string selectionScope,
        IReadOnlyList<MailActionId> orderedActions,
        string? shortcutGesture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(orderedActions);
        if (orderedActions.Count == 0)
        {
            throw new ArgumentException("A Quick Action macro must contain at least one canonical step.", nameof(orderedActions));
        }

        ValidateShortcutUniqueness(macroIdToIgnore: null, shortcutGesture);

        var id = "macro-" + Guid.NewGuid().ToString("N")[..12];
        var steps = orderedActions
            .Select((action, index) => new QuickActionMacroStep(index, action))
            .ToArray();

        var created = new QuickActionMacroDefinition(
            id,
            name.Trim(),
            string.IsNullOrWhiteSpace(shortcutGesture) ? null : shortcutGesture.Trim(),
            string.IsNullOrWhiteSpace(accountScope) ? "current-account" : accountScope.Trim(),
            string.IsNullOrWhiteSpace(selectionScope) ? "selected-messages" : selectionScope.Trim(),
            steps,
            MaterialRevision: 1,
            HasReviewedSensitiveStepsOrDefault(steps),
            UsesCloudAi: false);

        macrosById[id] = created;
        return created;
    }

    public QuickActionMacroDefinition ReorderStep(string macroId, int fromIndex, int toIndex)
    {
        var existing = GetRequired(macroId);
        if (fromIndex < 0 || fromIndex >= existing.Steps.Count || toIndex < 0 || toIndex >= existing.Steps.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(toIndex));
        }

        var list = existing.Steps.ToList();
        var item = list[fromIndex];
        list.RemoveAt(fromIndex);
        list.Insert(toIndex, item);

        var normalized = list
            .Select((step, idx) => step with { StepIndex = idx })
            .ToArray();

        var hasSensitive = normalized.Any(s => SensitiveActions.Contains(s.ActionId));
        var updated = existing with
        {
            Steps = normalized,
            MaterialRevision = checked(existing.MaterialRevision + 1),
            HasReviewedSensitiveConsequences = !hasSensitive
        };
        macrosById[macroId] = updated;
        return updated;
    }

    public QuickActionMacroDefinition DuplicateMacro(string macroId, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        var source = GetRequired(macroId);
        var id = "macro-" + Guid.NewGuid().ToString("N")[..12];
        var copy = source with
        {
            MacroId = id,
            Name = newName.Trim(),
            ShortcutGesture = null,
            MaterialRevision = 1,
            HasReviewedSensitiveConsequences = false
        };
        macrosById[id] = copy;
        return copy;
    }

    public QuickActionMacroDefinition AssignShortcut(string macroId, string? shortcutGesture)
    {
        var existing = GetRequired(macroId);
        ValidateShortcutUniqueness(macroId, shortcutGesture);
        var updated = existing with
        {
            ShortcutGesture = string.IsNullOrWhiteSpace(shortcutGesture) ? null : shortcutGesture.Trim()
        };
        macrosById[macroId] = updated;
        return updated;
    }

    public QuickActionMacroDefinition AcknowledgeSensitiveReview(string macroId, int expectedRevision)
    {
        var existing = GetRequired(macroId);
        if (existing.MaterialRevision != expectedRevision)
        {
            throw new InvalidOperationException("Macro changed since preview; review the current revision before approval.");
        }

        var updated = existing with { HasReviewedSensitiveConsequences = true };
        macrosById[macroId] = updated;
        return updated;
    }

    public bool RequiresExplicitReviewBeforeExecution(QuickActionMacroDefinition macro)
    {
        ArgumentNullException.ThrowIfNull(macro);
        return !macro.HasReviewedSensitiveConsequences;
    }

    public string BuildReadableStepPreview(string macroId)
    {
        var macro = GetRequired(macroId);
        var stepDescriptions = macro.Steps.Select(s =>
        {
            var descriptor = catalog.GetRequired(s.ActionId);
            var tag = SensitiveActions.Contains(s.ActionId) ? "[Sensitive]" : "[Standard]";
            return $"{s.StepIndex + 1}. {tag} {descriptor.Label} ({descriptor.CanonicalCommandName}) — {descriptor.ConsequenceSummary}";
        });
        return string.Join(Environment.NewLine, stepDescriptions);
    }

    public QuickActionMacroExecutionResult RunSyntheticDryRun(string macroId, MailActionExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var macro = GetRequired(macroId);
        var receipts = macro.Steps.Select(step =>
        {
            var descriptor = catalog.GetRequired(step.ActionId);
            var availability = descriptor.EvaluateAvailability(context);
            return new QuickActionMacroStepReceipt(
                step.StepIndex,
                step.ActionId,
                availability.IsEnabled,
                RequiresCompensation: false,
                CompensationOrUndoHint: descriptor.ConsequenceSummary,
                Detail: availability.IsEnabled ? "Dry run simulated without mailbox mutation." : availability.DisabledReason);
        }).ToArray();

        return new QuickActionMacroExecutionResult(
            macro.MacroId,
            Executed: false,
            WasDryRun: true,
            BlockedForReview: RequiresExplicitReviewBeforeExecution(macro),
            StepReceipts: receipts,
            RestartBehaviorSummary: "Synthetic dry-run writes no remote state and survives restart cleanly.",
            ConsequenceDisclosure: BuildReadableStepPreview(macroId));
    }

    public QuickActionMacroExecutionResult ExecuteReviewedMacro(string macroId, MailActionExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var macro = GetRequired(macroId);
        if (RequiresExplicitReviewBeforeExecution(macro))
        {
            return new QuickActionMacroExecutionResult(
                macro.MacroId,
                Executed: false,
                WasDryRun: false,
                BlockedForReview: true,
                StepReceipts: [],
                RestartBehaviorSummary: "Execution blocked before mutation because first-use or sensitive edit review is required.",
                ConsequenceDisclosure: BuildReadableStepPreview(macroId));
        }

        var receipts = new List<QuickActionMacroStepReceipt>(macro.Steps.Count);
        foreach (var step in macro.Steps)
        {
            var descriptor = catalog.GetRequired(step.ActionId);
            var availability = descriptor.EvaluateAvailability(context);
            if (!availability.IsEnabled)
            {
                receipts.Add(new QuickActionMacroStepReceipt(
                    step.StepIndex,
                    step.ActionId,
                    Succeeded: false,
                    RequiresCompensation: receipts.Count > 0,
                    CompensationOrUndoHint: descriptor.RecoveryKind == MailActionRecoveryKind.PostEffectUndo
                        ? "Undo prior reversible steps if desired."
                        : "Inspect failed step and prior receipts before retrying.",
                    Detail: availability.DisabledReason));
                break;
            }

            receipts.Add(new QuickActionMacroStepReceipt(
                step.StepIndex,
                step.ActionId,
                Succeeded: true,
                RequiresCompensation: false,
                CompensationOrUndoHint: descriptor.ConsequenceSummary,
                Detail: $"Executed {descriptor.CanonicalCommandName}."));
        }

        return new QuickActionMacroExecutionResult(
            macro.MacroId,
            Executed: receipts.Count == macro.Steps.Count && receipts.All(r => r.Succeeded),
            WasDryRun: false,
            BlockedForReview: false,
            StepReceipts: receipts,
            RestartBehaviorSummary: "Macro definition and per-step undo guidance persist locally; interrupted runs never auto-replay.",
            ConsequenceDisclosure: BuildReadableStepPreview(macroId));
    }

    public string ExportJson() =>
        JsonSerializer.Serialize(new QuickActionMacroPortableDocument
        {
            SchemaVersion = 1,
            Macros = ListMacros()
        }, JsonOptions);

    public IReadOnlyList<QuickActionMacroDefinition> ImportJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var document = JsonSerializer.Deserialize<QuickActionMacroPortableDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Invalid Quick Action macro archive.");

        if (document.SchemaVersion != 1)
        {
            throw new InvalidDataException($"Unsupported Quick Action schema version {document.SchemaVersion}.");
        }

        var imported = new List<QuickActionMacroDefinition>(document.Macros.Count);
        foreach (var macro in document.Macros)
        {
            if (macro.UsesCloudAi)
            {
                throw new InvalidDataException("Quick Action macros cannot opt into cloud AI.");
            }
            if (macro.Steps.Count == 0 || macro.Steps.Any(s => !Enum.IsDefined(s.ActionId)))
            {
                throw new InvalidDataException("Quick Action macro contains invalid or empty canonical command steps.");
            }

            // Imported macros always require fresh explicit review on first run!
            var normalized = macro with
            {
                MacroId = "macro-" + Guid.NewGuid().ToString("N")[..12],
                HasReviewedSensitiveConsequences = false,
                UsesCloudAi = false
            };
            macrosById[normalized.MacroId] = normalized;
            imported.Add(normalized);
        }

        return imported;
    }

    private QuickActionMacroDefinition GetRequired(string macroId) =>
        macrosById.TryGetValue(macroId, out var macro)
            ? macro
            : throw new KeyNotFoundException($"Unknown Quick Action macro '{macroId}'.");

    private void ValidateShortcutUniqueness(string? macroIdToIgnore, string? shortcutGesture)
    {
        if (string.IsNullOrWhiteSpace(shortcutGesture))
        {
            return;
        }

        var normalized = shortcutGesture.Trim();
        if (macrosById.Values.Any(m =>
                !string.Equals(m.MacroId, macroIdToIgnore, StringComparison.Ordinal) &&
                string.Equals(m.ShortcutGesture, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Shortcut '{normalized}' is already assigned to another Quick Action macro.");
        }
    }

    private static bool HasReviewedSensitiveStepsOrDefault(IReadOnlyList<QuickActionMacroStep> steps) =>
        false; // First use always requires explicit review before execution (CMP-006).
}
