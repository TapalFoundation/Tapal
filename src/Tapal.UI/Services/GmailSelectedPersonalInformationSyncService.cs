using Tapal.Core.Contracts;
using Tapal.Providers.Gmail;

namespace Tapal.App.Services;

internal sealed record GmailSelectedPimSyncResult(
    PersonalInformationSyncSummary Summary,
    GmailAccountSettings SelectedSettings);

/// <summary>
/// Explicit selected Gmail Calendar and People read. A single encrypted-config
/// account writer owns selection, provider observation, and the atomic local
/// commit; this service never obtains a second writer in the provider path.
/// </summary>
public sealed class GmailSelectedPersonalInformationSyncService
{
    private static readonly GmailPimSyncOptions SelectedOptions = new(
        DateTimeOffset.MinValue,
        DateTimeOffset.MaxValue,
        MaxEvents: 2_500,
        MaxContacts: 1_000,
        UnfilteredPrimaryCalendar: true);

    private readonly AccountConfigurationStore configurationStore;
    private readonly GmailPersonalInformationSyncService syncService;

    public GmailSelectedPersonalInformationSyncService(
        AccountConfigurationStore configurationStore,
        GmailPersonalInformationSyncService syncService)
    {
        this.configurationStore = configurationStore;
        this.syncService = syncService;
    }

    internal async Task<GmailSelectedPimSyncResult> SyncSelectedAsync(
        string accountId, Action<GmailPimSyncPhase>? reportPhase,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            accountId, cancellationToken);
        using var operation = owner.RetainOperation(configurationStore.Writer, accountId);
        var admission = await configurationStore.IssueSelectedGmailPimSyncAdmissionAsync(
            accountId, owner, cancellationToken);
        var summary = await syncService.SyncSelectedAsync(
            admission, SelectedOptions, reportPhase, cancellationToken);
        return new GmailSelectedPimSyncResult(summary, admission.Settings);
    }
}
