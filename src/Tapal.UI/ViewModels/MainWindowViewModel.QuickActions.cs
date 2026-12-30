// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalQuickActionMacroService? quickActionMacroService;
    private TapalEncompassingOperationHost<MainWindowViewModel>? quickActionOperationHost;
    private readonly ObservableCollection<QuickActionMacroDefinition> quickActionMacros = [];
    private QuickActionMacroDefinition? selectedQuickActionMacro;
    private QuickActionMacroExecutionResult? lastQuickActionExecutionResult;
    private string quickActionPreviewText = string.Empty;
    private string quickActionNameInput = string.Empty;
    private string quickActionAccountScopeInput = "selected-account";
    private string quickActionSelectionScopeInput = "selected-messages";
    private string quickActionLastOutcomeSummary =
        "Create a local reversible Quick Action macro or select one to preview its dry run.";

    public ObservableCollection<QuickActionMacroDefinition> QuickActionMacros => quickActionMacros;

    public string QuickActionNameInput
    {
        get => quickActionNameInput;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(quickActionNameInput, normalized, StringComparison.Ordinal)) return;
            quickActionNameInput = normalized;
            OnPropertyChanged(nameof(QuickActionNameInput));
        }
    }

    public string QuickActionAccountScopeInput
    {
        get => quickActionAccountScopeInput;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "selected-account" : value.Trim();
            if (string.Equals(quickActionAccountScopeInput, normalized, StringComparison.Ordinal)) return;
            quickActionAccountScopeInput = normalized;
            OnPropertyChanged(nameof(QuickActionAccountScopeInput));
        }
    }

    public string QuickActionSelectionScopeInput
    {
        get => quickActionSelectionScopeInput;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "selected-messages" : value.Trim();
            if (string.Equals(quickActionSelectionScopeInput, normalized, StringComparison.Ordinal)) return;
            quickActionSelectionScopeInput = normalized;
            OnPropertyChanged(nameof(QuickActionSelectionScopeInput));
        }
    }

    public string QuickActionLastOutcomeSummary
    {
        get => quickActionLastOutcomeSummary;
        private set
        {
            if (string.Equals(quickActionLastOutcomeSummary, value, StringComparison.Ordinal)) return;
            quickActionLastOutcomeSummary = value;
            OnPropertyChanged(nameof(QuickActionLastOutcomeSummary));
        }
    }

    public bool HasSelectedQuickActionMacro => selectedQuickActionMacro is not null;

    public QuickActionMacroDefinition? SelectedQuickActionMacro
    {
        get => selectedQuickActionMacro;
        set
        {
            if (Equals(selectedQuickActionMacro, value)) return;
            selectedQuickActionMacro = value;
            OnPropertyChanged(nameof(SelectedQuickActionMacro));
            OnPropertyChanged(nameof(HasSelectedQuickActionMacro));
            RefreshSelectedQuickActionPreview();
        }
    }

    public string QuickActionPreviewText
    {
        get => quickActionPreviewText;
        private set
        {
            if (string.Equals(quickActionPreviewText, value, StringComparison.Ordinal)) return;
            quickActionPreviewText = value;
            OnPropertyChanged(nameof(QuickActionPreviewText));
        }
    }

    public QuickActionMacroExecutionResult? LastQuickActionExecutionResult
    {
        get => lastQuickActionExecutionResult;
        private set
        {
            if (Equals(lastQuickActionExecutionResult, value)) return;
            lastQuickActionExecutionResult = value;
            OnPropertyChanged(nameof(LastQuickActionExecutionResult));
        }
    }

    public TapalQuickActionMacroService GetOrCreateQuickActionMacroService() =>
        quickActionMacroService ??= new TapalQuickActionMacroService();

    private TapalEncompassingOperationHost<MainWindowViewModel> GetOrCreateQuickActionOperationHost() =>
        quickActionOperationHost ??= new TapalEncompassingOperationHost<MainWindowViewModel>(this, maximumConcurrent: 1);

    [RelayCommand]
    private async Task DryRunSelectedQuickActionAsync()
    {
        if (selectedQuickActionMacro is null)
        {
            QuickActionLastOutcomeSummary = "Select or create a Quick Action macro before running a dry run.";
            return;
        }

        var receipt = await RunSelectedQuickActionGuardedAsync(isDryRun: true, CancellationToken.None);
        if (receipt.Result is not null)
        {
            QuickActionLastOutcomeSummary = receipt.Result.ConsequenceDisclosure;
        }
    }

    [RelayCommand]
    private void AcknowledgeSelectedQuickActionReview()
    {
        if (selectedQuickActionMacro is null)
        {
            QuickActionLastOutcomeSummary = "Select a Quick Action macro before approving its preview.";
            return;
        }

        try
        {
            var approved = GetOrCreateQuickActionMacroService()
                .AcknowledgeSensitiveReview(selectedQuickActionMacro.MacroId, selectedQuickActionMacro.MaterialRevision);
            SyncQuickActionMacrosFromService();
            SelectedQuickActionMacro = quickActionMacros.FirstOrDefault(m =>
                string.Equals(m.MacroId, approved.MacroId, StringComparison.Ordinal)) ?? approved;
            QuickActionLastOutcomeSummary =
                $"Preview approved for '{approved.Name}' (revision {approved.MaterialRevision}). Ready to run when messages are selected.";
        }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException)
        {
            QuickActionLastOutcomeSummary = error.Message;
        }
    }

    [RelayCommand]
    private async Task ExecuteReviewedQuickActionAsync()
    {
        if (selectedQuickActionMacro is null)
        {
            QuickActionLastOutcomeSummary = "Select a Quick Action macro before applying.";
            return;
        }

        var receipt = await RunSelectedQuickActionGuardedAsync(isDryRun: false, CancellationToken.None);
        if (receipt.Result is not null)
        {
            QuickActionLastOutcomeSummary = receipt.Result.BlockedForReview
                ? $"Review required before execution: {receipt.Result.ConsequenceDisclosure}"
                : receipt.Result.Executed
                    ? $"Executed '{selectedQuickActionMacro.Name}': {receipt.Result.ConsequenceDisclosure}"
                    : $"{receipt.Result.RestartBehaviorSummary} ({receipt.Result.StepReceipts.FirstOrDefault()?.Detail ?? receipt.Result.ConsequenceDisclosure})";
        }
    }

    [RelayCommand]
    private void CreateSafeQuickActionMacro()
    {
        if (string.IsNullOrWhiteSpace(quickActionNameInput))
        {
            QuickActionLastOutcomeSummary = "Enter a Quick Action name before creating a local macro.";
            return;
        }

        try
        {
            var created = GetOrCreateQuickActionMacroService().CreateMacro(
                quickActionNameInput,
                quickActionAccountScopeInput,
                quickActionSelectionScopeInput,
                [MailActionId.ToggleRead, MailActionId.Archive]);
            SyncQuickActionMacrosFromService();
            SelectedQuickActionMacro = quickActionMacros.FirstOrDefault(m =>
                string.Equals(m.MacroId, created.MacroId, StringComparison.Ordinal)) ?? created;
            QuickActionNameInput = string.Empty;
            QuickActionLastOutcomeSummary =
                $"Created local Quick Action '{created.Name}' ({created.Steps.Count} reversible steps; zero cloud AI).";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            QuickActionLastOutcomeSummary = error.Message;
        }
    }

    [RelayCommand]
    private void RefreshQuickActionMacros()
    {
        SyncQuickActionMacrosFromService();
        QuickActionLastOutcomeSummary = quickActionMacros.Count == 0
            ? "No saved Quick Action macros yet."
            : $"Loaded {quickActionMacros.Count} local Quick Action macro(s).";
    }

    internal async Task<EncompassingOperationReceipt<QuickActionMacroExecutionResult>> RunSelectedQuickActionGuardedAsync(
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        var macro = selectedQuickActionMacro
            ?? throw new InvalidOperationException("Select a Quick Action macro first.");
        var service = GetOrCreateQuickActionMacroService();
        var host = GetOrCreateQuickActionOperationHost();
        var context = BuildCurrentMailActionContext();

        return await host.RunAsync(
            macro,
            synchronousPrelude: static (m, _) =>
            {
                if (m.UsesCloudAi)
                {
                    throw new InvalidOperationException("Quick Actions cannot opt into cloud AI.");
                }
            },
            body: (m, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var result = isDryRun
                    ? service.RunSyntheticDryRun(m.MacroId, context)
                    : service.ExecuteReviewedMacro(m.MacroId, context);
                LastQuickActionExecutionResult = result;
                QuickActionPreviewText = result.ConsequenceDisclosure;
                return Task.FromResult(result);
            },
            cancellationToken: cancellationToken);
    }

    internal void SyncQuickActionMacrosFromService()
    {
        var service = GetOrCreateQuickActionMacroService();
        quickActionMacros.Clear();
        foreach (var item in service.ListMacros())
        {
            quickActionMacros.Add(item);
        }

        if (selectedQuickActionMacro is null ||
            !quickActionMacros.Any(m => string.Equals(m.MacroId, selectedQuickActionMacro.MacroId, StringComparison.Ordinal)))
        {
            SelectedQuickActionMacro = quickActionMacros.FirstOrDefault();
        }
        else
        {
            SelectedQuickActionMacro = quickActionMacros.First(m =>
                string.Equals(m.MacroId, selectedQuickActionMacro.MacroId, StringComparison.Ordinal));
        }

        RefreshSelectedQuickActionPreview();
    }

    private void RefreshSelectedQuickActionPreview()
    {
        QuickActionPreviewText = selectedQuickActionMacro is null
            ? string.Empty
            : GetOrCreateQuickActionMacroService().BuildReadableStepPreview(selectedQuickActionMacro.MacroId);
    }

    private MailActionExecutionContext BuildCurrentMailActionContext() =>
        new(
            AccountId: selectedNavigationItem.Title,
            ProviderProfileId: "local",
            HasSelection: SelectedMessage is not null,
            SelectedCount: SelectedMessage is not null ? 1 : 0,
            CanModifyProviderMailbox: SelectedMessage is not null,
            SupportsMoveOrArchive: true,
            SupportsLabels: true,
            SupportsUnsubscribeHeader: true,
            HasVerifiedSendIdentity: Accounts.Count > 0);
}
