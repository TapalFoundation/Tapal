// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalFolderLabelOrganizationService? folderLabelOrganizationService;
    private readonly List<FolderVisualOverlaySpec> folderVisualOverlays = new();

    internal TapalFolderLabelOrganizationService FolderOrganizationService =>
        folderLabelOrganizationService ??= new TapalFolderLabelOrganizationService();

    public IReadOnlyList<FolderVisualOverlaySpec> FolderVisualOverlays => folderVisualOverlays;

    public FolderOrganizationMutationResult TryApplyFolderVisualOverlay(
        FolderVisualOverlaySpec candidate,
        string activeAccountId,
        string activeAccountIncarnationId,
        long currentSnapshotGeneration)
    {
        var result = FolderOrganizationService.ValidateAndApplyOverlay(
            candidate, activeAccountId, activeAccountIncarnationId, currentSnapshotGeneration);
        if (result.IsAdmitted && result.Applied is { } applied)
        {
            folderVisualOverlays.RemoveAll(existing => Equals(existing.Key, applied.Key));
            folderVisualOverlays.Add(applied);
            OnPropertyChanged(nameof(FolderVisualOverlays));
        }

        return result;
    }

    public int ResetFolderVisualOverlaysWithoutProviderDeletion(string accountId, string accountIncarnationId)
    {
        var retained = FolderOrganizationService.ResetLocalOverlaysWithoutProviderDeletion(
            folderVisualOverlays, accountId, accountIncarnationId, out var providerFoldersDeleted);
        folderVisualOverlays.Clear();
        folderVisualOverlays.AddRange(retained);
        OnPropertyChanged(nameof(FolderVisualOverlays));
        return providerFoldersDeleted;
    }
}
