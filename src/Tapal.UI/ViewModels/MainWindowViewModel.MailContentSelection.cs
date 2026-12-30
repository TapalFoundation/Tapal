namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private void OnSelectedMessageChanged(
        MessageRowViewModel? value, long storageRevision, long setterRevision, long contentGeneration,
        Func<bool>? continuation = null,
        Action<MailReaderAdmissionWitness?>? advancePresentation = null)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false &&
            setterRevision == selectedMessageSetterRevision &&
            storageRevision == selectedMessageStorageRevision &&
            contentGeneration == mailContentPresentationLeaseGate.Generation &&
            ReferenceEquals(selectedMessage, value) &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
        bool Step(Action action)
        {
            if (!Owns()) return false;
            action();
            return Owns();
        }

        // The original setter already stored the callback-free session
        // identity and advanced the reader before its notification tail.
        if (!Owns()) return;
        if (value is null || string.IsNullOrWhiteSpace(value.Summary.LocalIncarnationToken) ||
            !string.Equals(selectedMessageDetail.AccountId, value.AccountId, StringComparison.Ordinal) ||
            !string.Equals(selectedMessageDetail.MessageId, value.Id, StringComparison.Ordinal) ||
            !string.Equals(selectedMessageDetail.LocalIncarnationToken,
                value.Summary.LocalIncarnationToken, StringComparison.Ordinal))
        {
            if (!Step(() => _ = TryStoreSelectedMessageDetail(
                    MessageDetailViewModel.Empty, Owns, advancePresentation))) return;
            if (!Step(() => SetSelectedMessageLabelFromReader(null, Owns))) return;
        }
        if (!Step(ClearPendingDeleteConfirmation)) return;
        if (!Step(() => Interlocked.Increment(ref forwardPreparationVersion))) return;
        if (value is null && !Step(() => IsCompactMailboxReaderOpen = false)) return;
        if (!Step(() => IsMessageToolsOpen = false)) return;
        if (!Step(() => SelectedMessageLink = null)) return;
        if (!Step(() => OnPropertyChanged(nameof(HasSelectedMessage)))) return;
        if (!Step(NotifyResponsiveMailboxLayoutChanged)) return;
        if (!Step(NotifyMessageToolsChanged)) return;
        if (!Step(() => OnPropertyChanged(nameof(IsNoMessageSelectedState)))) return;
        if (!Step(() => OnPropertyChanged(nameof(DetailPaneTitle)))) return;
        if (!Step(() => OnPropertyChanged(nameof(MailWindowTitle)))) return;
        if (!Step(NotifyMailSafetyChanged)) return;
        if (initialized && !suppressSelectionLoads && Owns())
        {
            // Cancellation callbacks cannot give this old selection a new
            // reader source. Only BeginLoad's own generation may advance.
            var originalAdmission = CaptureMailReaderAdmissionWitness();
            var admittedReader = originalAdmission with
            {
                LoadGeneration = unchecked(originalAdmission.LoadGeneration + 1)
            };
            bool OwnsReaderLoad() => Owns() &&
                (OwnsMailReaderAdmissionWitness(originalAdmission) ||
                 OwnsMailReaderAdmissionWitness(admittedReader));
            if (Owns() && OwnsMailReaderAdmissionWitness(originalAdmission))
            {
                var token = BeginMailLoad(OwnsReaderLoad);
                if (!token.IsCancellationRequested && Owns() &&
                    OwnsMailReaderAdmissionWitness(admittedReader))
                    _ = ReadSelectedMessageAsync(token,
                        expectedAdmission: admittedReader);
            }
        }
        if (!Step(() => OnPropertyChanged(nameof(VisibleSelectedMessage)))) return;
        _ = Step(() => OnPropertyChanged(nameof(HasVisibleSelectedMessage)));
    }

    private void RetireRejectedMessageDetail(
        MessageDetailViewModel candidate, MessageDetailViewModel prior)
    {
        if (ReferenceEquals(candidate, prior) ||
            ReferenceEquals(candidate, selectedMessageDetail) ||
            ReferenceEquals(candidate, openedMailReader?.Detail) ||
            ReferenceEquals(candidate, openedMailReaderRetirementDebt?.Detail)) return;
        if (!ReferenceEquals(candidate.RemoteImages, prior.RemoteImages) &&
            !ReferenceEquals(candidate.RemoteImages, selectedMessageDetail.RemoteImages) &&
            !ReferenceEquals(candidate.RemoteImages, openedMailReader?.Detail.RemoteImages) &&
            !ReferenceEquals(candidate.RemoteImages, openedMailReaderRetirementDebt?.Detail.RemoteImages))
            DisposeRemoteImages(candidate);
        if (!ReferenceEquals(candidate.Attachments, prior.Attachments) &&
            !ReferenceEquals(candidate.Attachments, selectedMessageDetail.Attachments) &&
            !ReferenceEquals(candidate.Attachments, openedMailReader?.Detail.Attachments) &&
            !ReferenceEquals(candidate.Attachments, openedMailReaderRetirementDebt?.Detail.Attachments))
            DisposeAttachmentPreviews(candidate);
    }

    private void RetirePreviousMessageDetail(
        MessageDetailViewModel prior, MessageDetailViewModel accepted)
    {
        if (ReferenceEquals(prior, selectedMessageDetail) ||
            ReferenceEquals(prior, openedMailReader?.Detail) ||
            ReferenceEquals(prior, openedMailReaderRetirementDebt?.Detail)) return;
        if (!ReferenceEquals(prior.RemoteImages, accepted.RemoteImages) &&
            !ReferenceEquals(prior.RemoteImages, selectedMessageDetail.RemoteImages) &&
            !ReferenceEquals(prior.RemoteImages, openedMailReader?.Detail.RemoteImages) &&
            !ReferenceEquals(prior.RemoteImages, openedMailReaderRetirementDebt?.Detail.RemoteImages))
            DisposeRemoteImages(prior);
        if (!ReferenceEquals(prior.Attachments, accepted.Attachments) &&
            !ReferenceEquals(prior.Attachments, selectedMessageDetail.Attachments) &&
            !ReferenceEquals(prior.Attachments, openedMailReader?.Detail.Attachments) &&
            !ReferenceEquals(prior.Attachments, openedMailReaderRetirementDebt?.Detail.Attachments))
            DisposeAttachmentPreviews(prior);
    }

    private void OnSelectedMessageDetailChanged(
        MessageDetailViewModel value, long storageRevision, long contentGeneration,
        Func<bool>? continuation = null)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false &&
            storageRevision == selectedMessageDetailStorageRevision &&
            contentGeneration == mailContentPresentationLeaseGate.Generation &&
            ReferenceEquals(selectedMessageDetail, value) &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
        bool Step(Action action)
        {
            if (!Owns()) return false;
            action();
            return Owns();
        }

        // The stored detail changed before any observable callback. An old
        // confirmation cannot follow a display-only decoration, fresh reader,
        // or another attachment-row cohort into this new detail.
        RetireReaderRecoveryArmWithoutNotifications();
        if (!Step(() => OnPropertyChanged(nameof(ReaderRecoveryBulkActionLabel)))) return;
        if (!Step(() => OnPropertyChanged(nameof(ReaderRecoveryActionNotice)))) return;
        if (!Step(() => SelectedMessageLink = null)) return;
        if (!Step(() => SelectedMessageAttachmentBulkStatus =
                !value.HasUsableProjection && !string.IsNullOrEmpty(value.MessageId)
                    ? UnavailableMessageContentText : value.HasAttachments
                    ? "Save all exports only attachments allowed by the safety policy."
                    : "No attachments selected.")) return;
        if (!Step(() => OnPropertyChanged(nameof(IsReaderHeaderCcVisible)))) return;
        if (!Step(() => OnPropertyChanged(nameof(ReaderHeaderConversationCountLabel)))) return;
        if (!Step(() => OnPropertyChanged(nameof(IsReaderSummaryPreviewVisible)))) return;
        if (!Step(() => OnPropertyChanged(nameof(MessageLinkCountLabel)))) return;
        if (!Step(NotifyRemoteMessageContentChanged)) return;
        if (!Step(NotifyMessageToolsChanged)) return;
        if (!Step(NotifyCalendarCompanionChanged)) return;
        if (!Step(() => OnPropertyChanged(nameof(VisibleSelectedMessageDetail)))) return;
        _ = Step(() => OnPropertyChanged(nameof(SpatialQuickReplyPlaceholder)));
    }

}
