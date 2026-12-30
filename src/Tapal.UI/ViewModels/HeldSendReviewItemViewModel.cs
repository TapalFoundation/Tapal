using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

/// <summary>A metadata-only held-send observation; it never owns a send timer.</summary>
public sealed class HeldSendReviewItemViewModel : ObservableObject
{
    private readonly Func<HeldSendReviewItemViewModel, Task> cancel;
    private string detail;
    private bool busy;

    public HeldSendReviewItemViewModel(
        QueuedMailOperationSummary summary, bool exactReadDeferred,
        Func<HeldSendReviewItemViewModel, Task> cancel)
    {
        this.cancel = cancel;
        Id = summary.Id;
        AccountId = summary.AccountId;
        PresentationGeneration = summary.UndoPresentationGeneration ?? string.Empty;
        Title = summary.CreatedAt == DateTimeOffset.MinValue
            ? "Held send requiring review"
            : $"Held send from {summary.CreatedAt.ToLocalTime():MMM d, HH:mm}";
        CanCancel = summary.IdentityAvailable && !string.IsNullOrWhiteSpace(Id) &&
                    !string.IsNullOrWhiteSpace(AccountId) &&
                    !string.IsNullOrWhiteSpace(PresentationGeneration);
        detail = !summary.IdentityAvailable
            ? "This held send needs local ownership or identity review. It remains held, and no provider send will start from this view."
            : !summary.OutboundPayloadWithinReplayBudget
            ? "The original send request exceeds the replay limit. It remains held, and no Undo timer or provider send will start from this view."
            : exactReadDeferred
            ? "Undo controls are limited to two active held sends. This send remains held. Resolve another held send, then refresh to inspect this one."
            : "The original send request could not be read exactly. It remains held; refresh or review recovery before taking action.";
        CancelCommand = new AsyncRelayCommand(CancelAsync, () => CanCancel && !busy);
    }

    public string Id { get; }
    public string AccountId { get; }
    public string PresentationGeneration { get; }
    public string Title { get; }
    public string Detail { get => detail; private set => SetProperty(ref detail, value); }
    public bool CanCancel { get; }
    public IAsyncRelayCommand CancelCommand { get; }

    private async Task CancelAsync()
    {
        if (!CanCancel || busy) return;
        busy = true;
        CancelCommand.NotifyCanExecuteChanged();
        try { await cancel(this); }
        catch (Exception) { Detail = "Cancellation could not be confirmed. The original held send remains for review."; }
        finally { busy = false; CancelCommand.NotifyCanExecuteChanged(); }
    }

    public void ReportUnchanged() => Detail = "The held send changed before cancellation. Refresh and review its latest status.";
}
