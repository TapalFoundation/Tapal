using System.Collections.ObjectModel;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int ProviderIdentityRecoveryDisplayLimit = 100;
    private bool providerIdentityRecoveryCasesLoaded;
    private bool providerIdentityRecoveryCasesStale = true;
    private bool providerIdentityRecoveryCapabilityUnavailable;
    private int providerIdentityRecoveryRefreshVersion;
    private int providerIdentityRecoveryStateVersion;

    public ObservableCollection<ProviderIdentityRecoveryCaseViewModel> ProviderIdentityRecoveryCases { get; } = [];

    public bool HasProviderIdentityRecoveryCases => ProviderIdentityRecoveryCases.Count > 0;

    public string ProviderIdentityRecoverySummary => providerIdentityRecoveryCapabilityUnavailable
        ? "Unresolved message locations cannot be checked because this mail store does not support identity recovery review. No empty result was confirmed."
        : !providerIdentityRecoveryCasesLoaded
        ? "Select Refresh above to check unresolved message locations. This list has not been checked yet."
        : providerIdentityRecoveryCasesStale
        ? "These results may have changed. Select Refresh above to check current unresolved message locations."
        : ProviderIdentityRecoveryCases.Count == 0
        ? "No unresolved message locations were found in the last check."
        : ProviderIdentityRecoveryCases.Count == ProviderIdentityRecoveryDisplayLimit
        ? "Showing the first 100 unresolved message locations. Cancelling queued work does not resolve these locations."
        : $"{ProviderIdentityRecoveryCases.Count} unresolved message location(s). Cancelling queued work does not resolve these locations.";

    private Task RefreshProviderIdentityRecoveryCasesAsync() =>
        RefreshProviderIdentityRecoveryCasesAsync(refreshWitness: null);

    private async Task RefreshProviderIdentityRecoveryCasesAsync(
        MailFollowupOrigin? refreshWitness)
    {
        var version = 0;
        var stateVersion = 0;
        if (!await PublishMailRefreshUiAsync(refreshWitness, owns =>
            {
                if (!owns() || disposed) return false;
                version = ++providerIdentityRecoveryRefreshVersion;
                stateVersion = providerIdentityRecoveryStateVersion;
                providerIdentityRecoveryCasesStale = true;
                OnPropertyChanged(nameof(ProviderIdentityRecoverySummary));
                return owns();
            })) return;
        var identities = localStore as IProviderMessageIdentityStore;
        var cases = identities is null ? null : await Task.Run(() =>
            identities.ListProviderIdentityRecoveryCasesAsync(null,
                ProviderIdentityRecoveryDisplayLimit,
                refreshWitness?.Token ?? CancellationToken.None));
        _ = await PublishMailRefreshUiAsync(refreshWitness, owns =>
        {
            bool Owns() => !disposed && owns() && version == providerIdentityRecoveryRefreshVersion;
            if (!Owns()) return false;
            ProviderIdentityRecoveryCases.Clear();
            if (!Owns()) return false;
            if (cases is not null)
                foreach (var recovery in cases)
                {
                    if (!Owns()) return false;
                    ProviderIdentityRecoveryCases.Add(new ProviderIdentityRecoveryCaseViewModel(recovery));
                }
            if (!Owns()) return false;
            providerIdentityRecoveryCasesLoaded = cases is not null;
            providerIdentityRecoveryCapabilityUnavailable = cases is null;
            providerIdentityRecoveryCasesStale = stateVersion != providerIdentityRecoveryStateVersion;
            OnPropertyChanged(nameof(HasProviderIdentityRecoveryCases));
            if (!Owns()) return false;
            OnPropertyChanged(nameof(ProviderIdentityRecoverySummary));
            return Owns();
        });
    }

    private void MarkProviderIdentityRecoveryCasesStale()
    {
        providerIdentityRecoveryStateVersion++;
        providerIdentityRecoveryCasesStale = true;
        OnPropertyChanged(nameof(ProviderIdentityRecoverySummary));
    }
}

public sealed class ProviderIdentityRecoveryCaseViewModel
{
    public ProviderIdentityRecoveryCaseViewModel(ProviderIdentityRecoveryCase recovery)
    {
        AccountId = recovery.AccountId;
        MessageId = recovery.MessageId;
        Title = string.IsNullOrWhiteSpace(recovery.Subject) ? "Message without a subject" : recovery.Subject;
        var account = string.IsNullOrWhiteSpace(recovery.AccountDisplayName) ? recovery.AccountId : recovery.AccountDisplayName;
        Detail = recovery.PendingOperationId is not null
            ? $"{account}: Tapal has not confirmed the move from {recovery.Source?.FolderProviderPath ?? "the original folder"} to {recovery.PendingDestinationPath ?? "the destination folder"}."
            : $"{account}: this cached message has no verified mailbox identity. Tapal cannot safely apply actions to its old server location.";
        SafetyNote = recovery.HasProcessingOperation || recovery.PendingOperationStatus == "processing"
            ? "Provider work is still recorded as processing. A recovery window expiring does not prove that the server request has stopped."
            : recovery.PendingOperationId is not null
                ? "The server outcome remains unknown. Cancelling or retrying the queue entry does not resolve it. New mail in the destination folder may remain withheld from the cache."
                : "Keep the cached copy while its identity is unresolved. Refreshing the mailbox does not prove that a newly discovered message is the same one.";
        AccessibilityLabel = $"{Title}. {Detail} {SafetyNote}";
    }

    public string AccountId { get; }
    public string MessageId { get; }
    public string Title { get; }
    public string Detail { get; }
    public string SafetyNote { get; }
    public string AccessibilityLabel { get; }
}
