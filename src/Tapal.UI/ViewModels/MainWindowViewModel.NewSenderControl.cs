// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalNewSenderControlService? newSenderControlService;
    private readonly ObservableCollection<ManagedNewSenderRecord> filteredManagedNewSenders = [];
    private string newSenderSearchQuery = string.Empty;
    private string newSenderAddressInput = string.Empty;
    private string newSenderScreeningStatus =
        "Preview Allow, Defer, or Block on a sender using local history before applying any decision.";
    private ManagedNewSenderRecord? selectedManagedNewSender;
    private NewSenderConsequencePreview? pendingNewSenderConsequencePreview;

    public ObservableCollection<ManagedNewSenderRecord> FilteredManagedNewSenders =>
        filteredManagedNewSenders;

    public string NewSenderAddressInput
    {
        get => newSenderAddressInput;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(newSenderAddressInput, next, StringComparison.Ordinal)) return;
            newSenderAddressInput = next;
            OnPropertyChanged(nameof(NewSenderAddressInput));
        }
    }

    public string NewSenderScreeningStatus
    {
        get => newSenderScreeningStatus;
        private set
        {
            if (string.Equals(newSenderScreeningStatus, value, StringComparison.Ordinal)) return;
            newSenderScreeningStatus = value;
            OnPropertyChanged(nameof(NewSenderScreeningStatus));
        }
    }

    public ManagedNewSenderRecord? SelectedManagedNewSender
    {
        get => selectedManagedNewSender;
        set
        {
            if (Equals(selectedManagedNewSender, value)) return;
            selectedManagedNewSender = value;
            OnPropertyChanged(nameof(SelectedManagedNewSender));
            OnPropertyChanged(nameof(HasSelectedManagedNewSender));
        }
    }

    public bool HasSelectedManagedNewSender => selectedManagedNewSender is not null;

    public bool HasPendingNewSenderPreview => pendingNewSenderConsequencePreview is not null;

    public string PendingNewSenderPreviewSummary => pendingNewSenderConsequencePreview is null
        ? "No pending new-sender consequence preview."
        : $"{pendingNewSenderConsequencePreview.Action} -> {pendingNewSenderConsequencePreview.SenderAddress}: " +
          $"{pendingNewSenderConsequencePreview.ThisMessageConsequence} " +
          $"{pendingNewSenderConsequencePreview.ExistingMessagesConsequence} " +
          $"{pendingNewSenderConsequencePreview.FutureMailConsequence} " +
          $"({pendingNewSenderConsequencePreview.DataSourceDisclosure})";

    public string NewSenderSearchQuery
    {
        get => newSenderSearchQuery;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(newSenderSearchQuery, next, StringComparison.Ordinal)) return;
            newSenderSearchQuery = next;
            OnPropertyChanged(nameof(NewSenderSearchQuery));
            RefreshManagedNewSenderDirectory();
        }
    }

    public NewSenderConsequencePreview? PendingNewSenderConsequencePreview
    {
        get => pendingNewSenderConsequencePreview;
        private set
        {
            if (Equals(pendingNewSenderConsequencePreview, value)) return;
            pendingNewSenderConsequencePreview = value;
            OnPropertyChanged(nameof(PendingNewSenderConsequencePreview));
            OnPropertyChanged(nameof(HasPendingNewSenderPreview));
            OnPropertyChanged(nameof(PendingNewSenderPreviewSummary));
        }
    }

    public TapalNewSenderControlService GetOrCreateNewSenderControlService() =>
        newSenderControlService ??= new TapalNewSenderControlService();

    public NewSenderConsequencePreview PreviewNewSenderDecision(
        string accountId,
        string senderAddress,
        NewSenderDecisionAction action,
        bool allowProviderContactsLookup = false)
    {
        var preview = GetOrCreateNewSenderControlService()
            .BuildConsequencePreview(accountId, senderAddress, action, allowProviderContactsLookup);
        PendingNewSenderConsequencePreview = preview;
        return preview;
    }

    public ManagedNewSenderRecord ApplyNewSenderDecision(
        string accountId,
        string senderAddress,
        NewSenderDecisionAction action,
        DateTimeOffset nowUtc)
    {
        var record = GetOrCreateNewSenderControlService()
            .ApplyDecision(accountId, senderAddress, action, nowUtc);
        RefreshManagedNewSenderDirectory();
        return record;
    }

    public ManagedNewSenderRecord? RecoverManagedNewSender(
        string accountId,
        string senderAddress,
        DateTimeOffset nowUtc)
    {
        var updated = GetOrCreateNewSenderControlService()
            .UnblockOrRecoverSender(accountId, senderAddress, nowUtc);
        RefreshManagedNewSenderDirectory();
        return updated;
    }

    [RelayCommand]
    private void PreviewAllowNewSender() =>
        PreviewNewSenderActionSafe(NewSenderDecisionAction.Accept);

    [RelayCommand]
    private void PreviewDeferNewSender() =>
        PreviewNewSenderActionSafe(NewSenderDecisionAction.Defer);

    [RelayCommand]
    private void PreviewBlockNewSender() =>
        PreviewNewSenderActionSafe(NewSenderDecisionAction.BlockSender);

    [RelayCommand]
    private void ApplyPendingNewSenderDecision()
    {
        var preview = pendingNewSenderConsequencePreview;
        if (preview is null)
        {
            NewSenderScreeningStatus = "Preview a new-sender decision before applying.";
            return;
        }

        var record = ApplyNewSenderDecision(preview.AccountId, preview.SenderAddress, preview.Action, DateTimeOffset.UtcNow);
        NewSenderScreeningStatus = $"Applied {record.Status} for {record.SenderAddress} ({record.AccountId}).";
    }

    [RelayCommand]
    private void RecoverSelectedManagedNewSender()
    {
        var target = selectedManagedNewSender;
        if (target is null)
        {
            NewSenderScreeningStatus = "Select a deferred or blocked sender entry to recover.";
            return;
        }

        var recovered = RecoverManagedNewSender(target.AccountId, target.SenderAddress, DateTimeOffset.UtcNow);
        NewSenderScreeningStatus = recovered is null
            ? $"No managed entry found for {target.SenderAddress}."
            : $"Recovered {recovered.SenderAddress} to {recovered.Status}.";
    }

    [RelayCommand]
    private void ClearNewSenderSearch()
    {
        NewSenderSearchQuery = string.Empty;
    }

    private void PreviewNewSenderActionSafe(NewSenderDecisionAction action)
    {
        var accountId = SelectedAccount?.Id;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            accountId = "local-default";
        }

        try
        {
            var preview = PreviewNewSenderDecision(accountId, newSenderAddressInput, action, allowProviderContactsLookup: false);
            NewSenderScreeningStatus =
                $"Preview ready for {preview.SenderAddress}: {(preview.RequiresExplicitProviderConfirmation ? "explicit confirmation required before applying." : "ready to apply.")}";
        }
        catch (ArgumentException error)
        {
            NewSenderScreeningStatus = error.Message;
        }
    }

    private void RefreshManagedNewSenderDirectory()
    {
        var results = GetOrCreateNewSenderControlService()
            .SearchManagedSenders(newSenderSearchQuery, includeOnlyDeferredOrBlocked: true);
        filteredManagedNewSenders.Clear();
        foreach (var item in results)
        {
            filteredManagedNewSenders.Add(item);
        }
    }
}
