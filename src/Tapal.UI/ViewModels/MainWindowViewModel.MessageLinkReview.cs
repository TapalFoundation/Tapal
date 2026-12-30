using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private Task ReviewMessageLinkAsync(SafeMessageLink? link) =>
        ReviewMessageLinkOwnedAsync(link);

    private bool CanOpenReviewedMessageLink() =>
        AllowsAppEffect(TapalAppEffect.ExternalMessageContent) &&
        SelectedMessageDetail.HasUsableProjection && SelectedMessageLink?.CanOpen == true &&
        Volatile.Read(ref messageLinkReviewProjectionHeld) == 0 &&
        Volatile.Read(ref browserLinkOpenOutcomeNotificationHeld) == 0 &&
        Volatile.Read(ref browserLinkOpenActive) == 0 &&
        HasBrowserLinkOpenEffectCapacity &&
        CaptureCurrentVerifiedMailReader() is
            { Completion.Kind: MailReaderCompletionKind.VerifiedContent };

    [RelayCommand(CanExecute = nameof(CanOpenReviewedMessageLink))]
    private Task OpenReviewedMessageLinkAsync() => OpenReviewedLinkOwnedAsync();

    [RelayCommand]
    private void CloseMessageLinkReview()
    {
        var intent = Interlocked.Increment(ref messageLinkReviewIntentRevision);
        Volatile.Write(ref messageLinkReviewProjectionHeld, 1);
        messageLinkReviewProducers.RevokeCurrent();
        if (intent != Interlocked.Read(ref messageLinkReviewIntentRevision)) return;
        SelectedMessageLink = null;
        if (intent != Interlocked.Read(ref messageLinkReviewIntentRevision)) return;
        Volatile.Write(ref messageLinkReviewProjectionHeld, 0);
        OpenReviewedMessageLinkCommand.NotifyCanExecuteChanged();
        if (intent == Interlocked.Read(ref messageLinkReviewIntentRevision))
            StatusText = "Link review closed";
    }

}
