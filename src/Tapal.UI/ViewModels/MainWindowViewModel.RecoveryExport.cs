using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public event EventHandler? PreparedDraftPrivateCopyRequested;

    private bool TryRequestPreparedDraftPrivateCopy()
    {
        if (!CanExportPreparedDraftRecovery || PreparedDraftPrivateCopyRequested is null) return false;
        PreparedDraftPrivateCopyRequested.Invoke(this, EventArgs.Empty);
        return true;
    }

    private ComposerRecoverySnapshot? RecoveryExportSnapshot =>
        uncertainComposerSubmission ??
        (pendingComposerRecoverySnapshot is { IsRetired: false, PreparedSend: not null } or
            { IsRetired: false, PreparedScheduledSend: not null }
            ? pendingComposerRecoverySnapshot : null);

    public bool CanExportComposerRecovery => !disposed && RecoveryExportSnapshot is
        { PreparedSend: not null } or { PreparedScheduledSend: not null };

    private ComposerRecoverySnapshot? PreparedDraftExportSnapshot =>
        composerDraftPublication?.Marker is { IsRetired: false, PreparedDraft: not null } current ? current :
        composerRecoveryState is { IsRetired: false, PreparedDraft: not null } recovered ? recovered :
        pendingComposerRecoverySnapshot is { IsRetired: false, PreparedDraft: not null } pending ? pending : null;

    public bool CanExportPreparedDraftRecovery => CanReviewDraftPublication && PreparedDraftExportSnapshot is not null;

    public async Task<ComposerRecoveryExportDocument?> CaptureComposerRecoveryExportAsync(
        CancellationToken cancellationToken)
    {
        await composerRecoveryGate.WaitAsync(cancellationToken);
        try
        {
            if (disposed || RecoveryExportSnapshot is not { } snapshot ||
                snapshot.PreparedSend is null && snapshot.PreparedScheduledSend is null) return null;
            // No storage read is required: this path must remain available when
            // the sole original is in memory and local persistence is unavailable.
            return ComposerRecoveryExportDocument.Create(snapshot);
        }
        finally { composerRecoveryGate.Release(); }
    }

    public async Task<ComposerRecoveryExportDocument?> CapturePreparedDraftRecoveryExportAsync(
        CancellationToken cancellationToken)
    {
        await composerRecoveryGate.WaitAsync(cancellationToken);
        try
        {
            if (!CanExportPreparedDraftRecovery || PreparedDraftExportSnapshot is not { } marker) return null;
            // Keep the marker stable while constructing one owned copy, then
            // release the gate before the native picker can outlive recovery.
            return await Task.Run(() => ComposerRecoveryExportDocument.CreatePreparedDraft(marker), cancellationToken);
        }
        finally { composerRecoveryGate.Release(); }
    }

    public void ReportComposerRecoveryExportResult(string outcome, string? sourceOperationId = null)
    {
        if (disposed) return;
        var status = outcome switch
        {
            "saved" => "Recovery copy saved. Send status is unchanged; review outgoing mail before sending again.",
            "cancelled" => "Recovery copy cancelled. The captured message and send status are unchanged.",
            "unavailable" => "Saving a recovery copy is unavailable on this device. Keep Tapal open and retry recovery.",
            _ => "A complete recovery copy could not be saved. A partial file may remain; keep Tapal open and retry."
        };
        StatusText = status;
        // A file picker can outlive changes to the active recovery draft. Never
        // describe a different/newer message as having been exported.
        if (sourceOperationId is not null &&
            (RecoveryExportSnapshot?.PreparedSend?.Id == sourceOperationId ||
             RecoveryExportSnapshot?.PreparedScheduledSend?.Operation.Id == sourceOperationId))
            ComposerRecoveryStatus = status;
        AddAudit("User", "Recovery copy", outcome == "saved" ? "One private copy saved" : "Copy not confirmed");
        OnPropertyChanged(nameof(CanExportComposerRecovery));
    }

    public void ReportPreparedDraftRecoveryExportResult(string outcome, string? sourceOperationId = null)
    {
        if (disposed) return;
        var status = outcome switch
        {
            "saved" => "Private draft copy saved. The original save request and its publication status are unchanged.",
            "cancelled" => "Private draft copy cancelled. The original save request is unchanged.",
            "unavailable" => "Saving a private draft copy is unavailable on this device. The original save request remains retained.",
            _ => "A complete private draft copy could not be saved. A partial file may remain; the original request is unchanged."
        };
        StatusText = status;
        if (sourceOperationId is not null && PreparedDraftExportSnapshot?.PreparedDraft?.Operation.Id == sourceOperationId)
            ComposerRecoveryStatus = status;
        AddAudit("User", "Private draft copy", outcome == "saved" ? "One private copy saved" : "Copy not confirmed");
        OnPropertyChanged(nameof(CanExportPreparedDraftRecovery));
    }
}
