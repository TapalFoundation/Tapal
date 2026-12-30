// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ObservableCollection<DataAndAccessInventoryEntry> privacyDataAccessInventory = [];
    private readonly ObservableCollection<DataAndAccessInventoryEntry> filteredPrivacyDataAccessInventory = [];
    private TapalDataAndAccessInventoryService? dataAndAccessInventoryService;
    private TapalEncompassingOperationHost<MainWindowViewModel>? privacyInventoryOperationHost;
    private DataAndAccessInventoryEntry? selectedPrivacyInventoryEntry;
    private string privacyInventorySearchQuery = string.Empty;
    private string privacyInventorySummary =
        "Open Privacy Settings or choose Refresh Inventory to inspect local data, permissions, and pre-export disclosures.";
    private DiagnosticsExportDisclosure? diagnosticsPreExportDisclosure;
    private DateTimeOffset? lastDiagnosticsExportUtc;

    public ObservableCollection<DataAndAccessInventoryEntry> PrivacyDataAccessInventory =>
        privacyDataAccessInventory;

    public ObservableCollection<DataAndAccessInventoryEntry> FilteredPrivacyDataAccessInventory =>
        filteredPrivacyDataAccessInventory;

    public DataAndAccessInventoryEntry? SelectedPrivacyInventoryEntry
    {
        get => selectedPrivacyInventoryEntry;
        set
        {
            if (ReferenceEquals(selectedPrivacyInventoryEntry, value)) return;
            selectedPrivacyInventoryEntry = value;
            OnPropertyChanged(nameof(SelectedPrivacyInventoryEntry));
        }
    }

    public string PrivacyInventorySearchQuery
    {
        get => privacyInventorySearchQuery;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(privacyInventorySearchQuery, next, StringComparison.Ordinal)) return;
            privacyInventorySearchQuery = next;
            OnPropertyChanged(nameof(PrivacyInventorySearchQuery));
            ApplyPrivacyInventoryFilter();
        }
    }

    public string PrivacyInventorySummary
    {
        get => privacyInventorySummary;
        private set
        {
            if (string.Equals(privacyInventorySummary, value, StringComparison.Ordinal)) return;
            privacyInventorySummary = value;
            OnPropertyChanged(nameof(PrivacyInventorySummary));
        }
    }

    public DiagnosticsExportDisclosure DiagnosticsPreExportDisclosure
    {
        get => diagnosticsPreExportDisclosure ??= BuildInitialDiagnosticsDisclosure();
        private set
        {
            diagnosticsPreExportDisclosure = value;
            OnPropertyChanged(nameof(DiagnosticsPreExportDisclosure));
            OnPropertyChanged(nameof(DiagnosticsPreExportIncludedSummary));
            OnPropertyChanged(nameof(DiagnosticsPreExportExcludedSummary));
            OnPropertyChanged(nameof(DiagnosticsPreExportRedactionSummary));
        }
    }

    public string DiagnosticsPreExportIncludedSummary =>
        "Included: " + string.Join("; ", DiagnosticsPreExportDisclosure.IncludedInformation);

    public string DiagnosticsPreExportExcludedSummary =>
        "Excluded: " + string.Join(", ", DiagnosticsPreExportDisclosure.ExcludedInformation);

    public string DiagnosticsPreExportRedactionSummary =>
        $"{DiagnosticsPreExportDisclosure.RedactionResultSummary} Scope: {DiagnosticsPreExportDisclosure.AccountProviderScopeSummary} Refs: {DiagnosticsPreExportDisclosure.OperationReferencesSummary}";

    [RelayCommand]
    private Task RefreshPrivacyDataAccessInventoryAsync() =>
        RefreshPrivacyDataAccessInventoryGuardedAsync(CancellationToken.None);

    [RelayCommand]
    private void ClearPrivacyInventorySearch()
    {
        PrivacyInventorySearchQuery = string.Empty;
    }

    private TapalDataAndAccessInventoryService GetOrCreateDataAndAccessInventoryService() =>
        dataAndAccessInventoryService ??= new TapalDataAndAccessInventoryService(
            accountConfigurationStore,
            notificationPreferenceService,
            agentAuditStore,
            importRunOutcomeStore,
            diagnosticsBundleService);

    private TapalEncompassingOperationHost<MainWindowViewModel> GetOrCreatePrivacyInventoryOperationHost() =>
        privacyInventoryOperationHost ??= new TapalEncompassingOperationHost<MainWindowViewModel>(this, maximumConcurrent: 1);

    internal async Task<EncompassingOperationReceipt<bool>> RefreshPrivacyDataAccessInventoryGuardedAsync(
        CancellationToken cancellationToken = default)
    {
        var host = GetOrCreatePrivacyInventoryOperationHost();
        return await host.RunAsync(
            cancellationToken,
            synchronousPrelude: static (token, _) => token.ThrowIfCancellationRequested(),
            body: async (token, _, ct) =>
            {
                await RefreshPrivacyDataAccessInventoryCoreAsync(ct);
                return true;
            },
            cancellationToken: cancellationToken);
    }

    private DiagnosticsExportDisclosure BuildInitialDiagnosticsDisclosure() =>
        diagnosticsBundleService.BuildPreExportDisclosure(
            configuredAccountCount: configuredImapAccountIds.Count,
            auditEventCount: 0,
            notificationReceiptCount: 0,
            importRunCount: 0,
            crashEventCount: 0);

    private async Task RefreshPrivacyDataAccessInventorySafeAsync()
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested)) return;
        try
        {
            await RefreshPrivacyDataAccessInventoryCoreAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fire-and-forget refresh on section switch stays non-fatal.
        }
    }

    private async Task RefreshPrivacyDataAccessInventoryCoreAsync(CancellationToken cancellationToken)
    {
        if (disposed) return;

        var pendingScheduledCount = 0;
        try
        {
            var queued = await localStore.ListQueuedOperationSummariesAsync(250, cancellationToken);
            pendingScheduledCount = queued.Count(op => op.AvailableAt is not null && op.AvailableAt > DateTimeOffset.UtcNow);
        }
        catch (NotSupportedException)
        {
            pendingScheduledCount = presentedUndoableSend is null ? 0 : 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pendingScheduledCount = presentedUndoableSend is null ? 0 : 1;
        }

        if (disposed) return;

        var context = new DataAndAccessInventoryContext(
            BlockRemoteContent: BlockRemoteContent,
            RequireAttachmentConfirmation: RequireAttachmentConfirmation,
            IsLocalAiEnabled: IsAiEnabled,
            IsLocalEmbeddingsEnabled: IsLocalEmbeddingsEnabled,
            AllowCloudAi: false,
            HasLegacyModelMetadata: File.Exists(localModelRuntimeService.RegistryPath),
            NotificationModeSummary:
                $"Direct device · Badge: {NotificationBadgeMode} · Privacy: {NotificationPrivacyMode} · Focus: {NotificationFocusMode}",
            PendingScheduledSendCount: pendingScheduledCount,
            HelperAuditEventCount: 0,
            ImportRunCount: 0,
            CrashDiagnosticCount: 0,
            LastDiagnosticsExportUtc: lastDiagnosticsExportUtc);

        DataAndAccessInventorySnapshot snapshot;
        try
        {
            snapshot = await GetOrCreateDataAndAccessInventoryService().CaptureAsync(context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            snapshot = TapalDataAndAccessInventoryService.BuildSnapshot(context);
        }

        if (disposed) return;

        DiagnosticsPreExportDisclosure = snapshot.SupportExportDisclosure;

        privacyDataAccessInventory.Clear();
        foreach (var entry in snapshot.Entries)
        {
            privacyDataAccessInventory.Add(entry);
        }

        ApplyPrivacyInventoryFilter();
    }

    private void ApplyPrivacyInventoryFilter()
    {
        var matches = TapalDataAndAccessInventoryService.Filter(privacyDataAccessInventory, privacyInventorySearchQuery);
        filteredPrivacyDataAccessInventory.Clear();
        foreach (var entry in matches)
        {
            filteredPrivacyDataAccessInventory.Add(entry);
        }

        SelectedPrivacyInventoryEntry = filteredPrivacyDataAccessInventory.FirstOrDefault();

        var total = privacyDataAccessInventory.Count;
        var shown = filteredPrivacyDataAccessInventory.Count;
        PrivacyInventorySummary = string.IsNullOrWhiteSpace(privacyInventorySearchQuery)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Showing {shown} of {total} local data & access records · Optional diagnostics off by default and unnecessary for normal mail use.")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Showing {shown} of {total} matching records for \"{privacyInventorySearchQuery.Trim()}\" · Optional diagnostics off by default.");
    }
}
