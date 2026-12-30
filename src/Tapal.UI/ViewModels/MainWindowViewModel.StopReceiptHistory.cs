// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long historicalStopReceiptLoadVersion;
    private IReadOnlyList<HistoricalStopReceiptProjection> historicalStopReceipts = [];
    private string historicalStopReceiptSummary = "No historical download stop receipts inspected.";

    public IReadOnlyList<HistoricalStopReceiptProjection> HistoricalStopReceipts => historicalStopReceipts;
    public string HistoricalStopReceiptSummary => historicalStopReceiptSummary;
    public bool HasHistoricalStopReceipts => historicalStopReceipts.Count > 0;
    public bool CanRefreshHistoricalStopReceipts =>
        !disposed &&
        CanManageSelectedAccount &&
        !IsProviderContentRecoveryBusy &&
        !string.IsNullOrWhiteSpace(SelectedAccount?.Id) &&
        !string.IsNullOrWhiteSpace(SelectedAccount?.AccountIncarnationId) &&
        localStore is IProviderContentStopOperationDiscovery and IProviderContentStopReceiptReader;

    internal void ResetHistoricalStopReceiptPresentation()
    {
        Interlocked.Increment(ref historicalStopReceiptLoadVersion);
        historicalStopReceipts = [];
        historicalStopReceiptSummary = "No historical download stop receipts inspected.";
        OnPropertyChanged(nameof(HistoricalStopReceipts));
        OnPropertyChanged(nameof(HistoricalStopReceiptSummary));
        OnPropertyChanged(nameof(HasHistoricalStopReceipts));
        OnPropertyChanged(nameof(CanRefreshHistoricalStopReceipts));
        RefreshHistoricalStopReceiptsForSelectedAccountCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRefreshHistoricalStopReceipts))]
    private async Task RefreshHistoricalStopReceiptsForSelectedAccountAsync()
    {
        var selected = SelectedAccount;
        if (disposed || !CanRefreshHistoricalStopReceipts ||
            string.IsNullOrWhiteSpace(selected?.Id) ||
            string.IsNullOrWhiteSpace(selected?.AccountIncarnationId))
        {
            return;
        }

        await RefreshHistoricalStopReceiptsAsync(
            selected.Id,
            selected.AccountIncarnationId,
            cancellationToken: CancellationToken.None);
    }

    /// <summary>
    /// Inspects a single Stop operation using full durable cross-reopen and post-<c>DeleteLocalData</c>
    /// tombstone resolution (<c>D3d</c> / <c>D3</c>), including <c>L1182</c> external trusted-head
    /// backup-rollback checks without leaking raw tokens or recovery effect authority.
    /// </summary>
    internal async Task<HistoricalStopReceiptProjection> InspectDurableStopReceiptAsync(
        Guid operationId,
        string accountId,
        string accountIncarnationId,
        bool allowInitialBootstrapOnEmptyHistory = true,
        CancellationToken cancellationToken = default)
    {
        var capturedSelectionVersion = providerContentRecoverySelectionVersion;
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            operationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(accountIncarnationId) ||
            localStore is not IProviderContentStopReceiptReader reader)
        {
            return LifetimeAndStopRosterCustody.ProjectHistoricalStopReceipt(
                new ProviderContentStopReceiptReadResult(ProviderContentStopReceiptReadKind.Held),
                operationId,
                accountId,
                accountIncarnationId,
                capturedSelectionVersion,
                providerContentRecoverySelectionVersion,
                disposed);
        }

        if (localStore is SqliteLocalMailStore sqlStore)
        {
            var headStore = new SecretStoreProviderContentStopHistoryHeadStore(platformServices.SecretStore);
            var observation = await sqlStore.ReadProviderContentStopDurableReceiptAsync(
                operationId,
                accountId,
                accountIncarnationId,
                headStore,
                allowInitialBootstrapOnEmptyHistory,
                cancellationToken);

            return LifetimeAndStopRosterCustody.ProjectDurableStopReceipt(
                observation,
                operationId,
                accountId,
                accountIncarnationId,
                capturedSelectionVersion,
                providerContentRecoverySelectionVersion,
                disposed);
        }

        var fallback = await reader.ReadProviderContentStopOperationAsync(
            operationId, accountId, accountIncarnationId, cancellationToken);
        return LifetimeAndStopRosterCustody.ProjectHistoricalStopReceipt(
            fallback,
            operationId,
            accountId,
            accountIncarnationId,
            capturedSelectionVersion,
            providerContentRecoverySelectionVersion,
            disposed);
    }

    /// <summary>
    /// Reads persisted historical 0091 Stop receipts and compact retired tombstones for an exact
    /// account/incarnation selection through the UI actor without leaking raw tokens or letting
    /// an older account projection overwrite a newer selection's headline or status.
    /// Includes full clock-reversal cursor rescan when a future cursor yields an empty suffix.
    /// </summary>
    internal async Task<IReadOnlyList<HistoricalStopReceiptProjection>> RefreshHistoricalStopReceiptsAsync(
        string accountId,
        string accountIncarnationId,
        Guid[]? explicitOperationIds = null,
        ProviderContentStopDiscoveryCursor? cursorProbe = null,
        CancellationToken cancellationToken = default)
    {
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(accountIncarnationId) ||
            localStore is not (IProviderContentStopOperationDiscovery discovery and IProviderContentStopReceiptReader reader))
        {
            return [];
        }

        var loadVersion = Interlocked.Increment(ref historicalStopReceiptLoadVersion);
        var capturedSelectionVersion = providerContentRecoverySelectionVersion;

        var discovered = await discovery.DiscoverProviderContentStopOperationsAsync(
            accountId, accountIncarnationId, cursorProbe, 64, cancellationToken);

        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            loadVersion != Interlocked.Read(ref historicalStopReceiptLoadVersion) ||
            capturedSelectionVersion != providerContentRecoverySelectionVersion)
        {
            return [];
        }

        // D3b clock-reversal safeguard: if a caller-supplied future cursor returned an empty Complete suffix,
        // rescan from cursor = null to reconcile exact IDs behind the skewed position.
        var operationIds = new List<Guid>();
        if (discovered.Kind == ProviderContentStopDiscoveryReadKind.Complete &&
            discovered.Page is { Operations.Count: > 0 })
        {
            operationIds.AddRange(discovered.Page.Operations.Select(op => op.OperationId));
        }
        else if (cursorProbe is not null &&
                 discovered.Kind == ProviderContentStopDiscoveryReadKind.Complete &&
                 discovered.Page is { Operations.Count: 0 })
        {
            var rescanned = await discovery.DiscoverProviderContentStopOperationsAsync(
                accountId, accountIncarnationId, cursor: null, 64, cancellationToken);
            if (rescanned.Kind == ProviderContentStopDiscoveryReadKind.Complete &&
                rescanned.Page is { Operations.Count: > 0 })
            {
                operationIds.AddRange(rescanned.Page.Operations.Select(op => op.OperationId));
            }
        }

        if (explicitOperationIds is { Length: > 0 })
        {
            foreach (var id in explicitOperationIds)
            {
                if (!operationIds.Contains(id))
                    operationIds.Add(id);
            }
        }

        var projections = new List<HistoricalStopReceiptProjection>(operationIds.Count);
        foreach (var operationId in operationIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoricalStopReceiptProjection projected;
            if (localStore is SqliteLocalMailStore sqlStore)
            {
                var headStore = new SecretStoreProviderContentStopHistoryHeadStore(platformServices.SecretStore);
                var durable = await sqlStore.ReadProviderContentStopDurableReceiptAsync(
                    operationId, accountId, accountIncarnationId, headStore,
                    allowInitialBootstrapOnEmptyHistory: true, cancellationToken);
                projected = LifetimeAndStopRosterCustody.ProjectDurableStopReceipt(
                    durable,
                    operationId,
                    accountId,
                    accountIncarnationId,
                    capturedSelectionVersion,
                    providerContentRecoverySelectionVersion,
                    disposed);
            }
            else
            {
                var read = await reader.ReadProviderContentStopOperationAsync(
                    operationId, accountId, accountIncarnationId, cancellationToken);
                projected = LifetimeAndStopRosterCustody.ProjectHistoricalStopReceipt(
                    read,
                    operationId,
                    accountId,
                    accountIncarnationId,
                    capturedSelectionVersion,
                    providerContentRecoverySelectionVersion,
                    disposed);
            }

            if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
                loadVersion != Interlocked.Read(ref historicalStopReceiptLoadVersion) ||
                capturedSelectionVersion != providerContentRecoverySelectionVersion)
            {
                return [];
            }

            projections.Add(projected);
        }

        historicalStopReceipts = projections.AsReadOnly();
        historicalStopReceiptSummary = projections.Count == 0
            ? $"No historical Stop receipts found for {accountId}."
            : string.Join(" | ", projections.Select(p => p.Summary));
        OnPropertyChanged(nameof(HistoricalStopReceipts));
        OnPropertyChanged(nameof(HistoricalStopReceiptSummary));
        OnPropertyChanged(nameof(HasHistoricalStopReceipts));
        OnPropertyChanged(nameof(CanRefreshHistoricalStopReceipts));
        RefreshHistoricalStopReceiptsForSelectedAccountCommand.NotifyCanExecuteChanged();
        return historicalStopReceipts;
    }
}
