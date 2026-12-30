using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private MailContentActorProducerCoordinator? mailContentFolderFlights;
    private MailContentActorProducerCoordinator? mailContentPageFlights;
    private MailContentActorProducerCoordinator? mailContentReaderFlights;
    private MailContentActorProducerCoordinator? mailContentRemoteImageFlights;
    private MailContentActorProducerCoordinator? mailContentRemoteTrustFlights;
    private MailContentActorProducerCoordinator? mailContentSmartAddressFlights;
    private readonly JoinedLocalReadWork mailListSmartAddressReads = new();
    private readonly FilesPageProducerCoordinator selectedAccountIdentitySettingsProducers = new();
    private readonly FilesPageProducerCoordinator identitySettingsSaveProducers = new(1);
    private bool identitySettingsSaveClosed;
    private readonly FilesPageProducerCoordinator onboardingSetupProducers = new(1);
    private readonly FilesPageProducerCoordinator onboardingCompletionProducers = new(1);
    private bool onboardingOperationsClosed;
    private readonly FilesPageProducerCoordinator mailContentRefreshProducers = new();
    private readonly FilesPageProducerCoordinator browserLinkOpenProducers = new(1);
    private readonly FilesPageProducerCoordinator messageLinkReviewProducers = new();
    private readonly FilesPageProducerCoordinator replyPreparationProducers = new();
    private ActorResultPublicationHandoff? mailContentRefreshPublication;
    private readonly SemaphoreSlim mailContentRefreshPublicationSlot = new(1, 1);
    private readonly object mailContentRefreshPublicationGate = new();
    private readonly TaskCompletionSource<bool> mailContentRefreshPublicationDrain =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int mailContentRefreshPublicationOperations;
    private bool mailContentRefreshPublicationClosed;
    private bool mailContentActorHandoffUnavailable;
    private int accountRefreshProjectionDepth;
    private long accountRefreshProjectionOwner;
    private int mailContentPageProjectionDepth;
    private long pendingMailContentAccountRevision;
    private long pendingMailContentAccountIntent;
    private AccountNodeViewModel? pendingMailContentAccount;
    private long pendingMailContentPageAccountRevision;
    private long pendingMailContentPageAccountIntent;
    private long pendingMailContentPageFolderIntent;
    private AccountNodeViewModel? pendingMailContentPageAccount;
    private FolderNodeViewModel? pendingMailContentPageFolder;
    private bool pendingMailContentPageNeedsFolders;
    private long selectionOnlyContentHoldOwner;
    private MailContentListReceipt? mailContentListReceipt;
    private VerifiedMailReaderReceipt? verifiedMailReaderReceipt;
    private int readerAttachmentEligibilityNotificationHeld;
    private int readerAttachmentEligibilityPublicationDepth;

    private sealed record VerifiedMailReaderReceipt(
        MailReaderCompletion Completion, long DetailStorageRevision);

    private bool OwnsVerifiedMailReaderCompletion(MailReaderCompletion completion)
    {
        if (disposed ||
            completion.AccountSetterRevision != selectedAccountSetterRevision ||
            !ReferenceEquals(completion.Account, selectedAccount) ||
            completion.ReaderGeneration != mailWorkspaceSession.ReaderGeneration ||
            !ReferenceEquals(completion.Row, selectedMessage)) return false;
        if (completion.Kind == MailReaderCompletionKind.RetainedOpenedContent)
            return completion.Opened is { } opened && OwnsOpenedMailReader(opened) &&
                selectedMessage is null &&
                ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty) &&
                ReferenceEquals(completion.VerifiedDetail, opened.Detail);
        if (completion.Kind == MailReaderCompletionKind.EmptySelection)
            return selectedMessage is null &&
                ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty);
        if (completion.Kind != MailReaderCompletionKind.VerifiedContent ||
            completion.Row is not { } row ||
            completion.VerifiedDetail is not { } detail ||
            !ReferenceEquals(selectedMessageDetail, detail) ||
            !detail.HasUsableProjection ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken)) return false;
        return string.Equals(row.AccountId, detail.AccountId, StringComparison.Ordinal) &&
            string.Equals(row.Id, detail.MessageId, StringComparison.Ordinal) &&
            string.Equals(row.Summary.LocalIncarnationToken,
                detail.LocalIncarnationToken, StringComparison.Ordinal);
    }

    private bool OwnsVerifiedMailReaderReceipt(VerifiedMailReaderReceipt receipt) =>
        receipt.DetailStorageRevision == selectedMessageDetailStorageRevision &&
        OwnsVerifiedMailReaderCompletion(receipt.Completion);

    private VerifiedMailReaderReceipt? CaptureCurrentVerifiedMailReader()
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            !HasVerifiedMailContentPresentation ||
            Volatile.Read(ref verifiedMailReaderReceipt) is not { } receipt ||
            !OwnsVerifiedMailReaderReceipt(receipt)) return null;
        return receipt;
    }

    private bool TryCaptureReadableMailPage(
        out MailContentListReceipt? list, out VerifiedMailReaderReceipt? reader)
    {
        list = mailContentListReceipt;
        reader = CaptureCurrentVerifiedMailReader();
        return statusPresentationActor is { IsCurrentActor: true } &&
            !mailContentActorHandoffUnavailable && MailLoading.IsReady &&
            HasVerifiedMailContentPresentation && list is not null && reader is not null &&
            ReferenceEquals(mailContentListReceipt, list) && OwnsMailContentListReceipt(list) &&
            ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), reader) &&
            OwnsVerifiedMailReaderReceipt(reader);
    }

    private bool NotifyVerifiedMailReaderEligibilityChanged(Func<bool>? stillOwned = null)
    {
        // The selection-only reader publishes its detail before this receipt.
        // Re-announce the already-bound attachment rows after installation;
        // notifying the parent detail alone does not refresh their Can* state.
        const int maximumRowsPerReaderNotification = 4_096;
        var receipt = Volatile.Read(ref verifiedMailReaderReceipt);
        var detail = selectedMessageDetail;
        var detailSetter = selectedMessageDetailSetterRevision;
        var detailStorage = selectedMessageDetailStorageRevision;
        var readerWitness = CaptureMailReaderAdmissionWitness();
        bool Owns() => !disposed && (stillOwned is null || stillOwned()) &&
            ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), receipt) &&
            ReferenceEquals(selectedMessageDetail, detail) &&
            detailSetter == selectedMessageDetailSetterRevision &&
            detailStorage == selectedMessageDetailStorageRevision &&
            OwnsMailReaderAdmissionWitness(readerWitness);
        if (!Owns()) return false;
        try
        {
            if (detail.Attachments.Count > maximumRowsPerReaderNotification)
                throw new InvalidDataException("Reader attachment eligibility exceeds its notification budget.");
            var attachments = detail.Attachments.ToArray();
            NotifyImapHistory(Owns);
            if (!Owns()) return false;
            OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction));
            if (!Owns()) return false;
            RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged();
            if (!Owns()) return false;
            OpenReviewedMessageLinkCommand.NotifyCanExecuteChanged();
            foreach (var attachment in attachments)
            {
                if (!Owns() || !detail.Attachments.Contains(attachment)) return false;
                attachment.NotifyActionEligibilityChanged();
            }
            if (!Owns()) return false;
            OnPropertyChanged(nameof(CanSaveSelectedMessageAttachments));
            if (!Owns()) return false;
            OnPropertyChanged(nameof(CanRecoverSelectedMessageAttachments));
            if (!Owns()) return false;
            SaveSelectedMessageAttachmentsCommand.NotifyCanExecuteChanged();
            if (!Owns()) return false;
            RecoverSelectedMessageAttachmentsCommand.NotifyCanExecuteChanged();
            return Owns();
        }
        catch
        {
            if (Owns()) Volatile.Write(ref readerAttachmentEligibilityNotificationHeld, 1);
            throw;
        }
    }

    private bool TryInstallVerifiedMailReaderReceipt(
        MailReaderCompletion completion, Func<bool> current) =>
        TryInstallVerifiedMailReaderReceipt(completion, current, out _);

    private bool TryInstallVerifiedMailReaderReceipt(
        MailReaderCompletion completion, Func<bool> current,
        out VerifiedMailReaderReceipt? installedReceipt)
    {
        installedReceipt = null;
        if (!current() || !OwnsVerifiedMailReaderCompletion(completion)) return false;
        var receipt = new VerifiedMailReaderReceipt(
            completion, selectedMessageDetailStorageRevision);
        installedReceipt = receipt;
        Volatile.Write(ref verifiedMailReaderReceipt, receipt);
        Volatile.Write(ref readerAttachmentEligibilityNotificationHeld, 0);
        // A staged page has no public reader eligibility. Its page owner
        // publishes the full list/reader notification after releasing the
        // lease, so do not create a nested reader from a partial page.
        if (!HasVerifiedMailContentPresentation)
            return current() && OwnsVerifiedMailReaderReceipt(receipt) &&
                ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), receipt);
        Interlocked.Increment(ref readerAttachmentEligibilityPublicationDepth);
        try
        {
            bool notified;
            try
            {
                notified = NotifyVerifiedMailReaderEligibilityChanged(current);
            }
            catch
            {
                HoldFailedVerifiedMailReaderReceipt(receipt, current,
                    preservePrimaryFailure: true);
                throw;
            }
            if (notified && current() && OwnsVerifiedMailReaderReceipt(receipt) &&
                ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), receipt))
                return true;
            HoldFailedVerifiedMailReaderReceipt(receipt, current,
                preservePrimaryFailure: false);
            return false;
        }
        finally { Interlocked.Decrement(ref readerAttachmentEligibilityPublicationDepth); }
    }

    private void HoldFailedVerifiedMailReaderReceipt(
        VerifiedMailReaderReceipt receipt, Func<bool> current, bool preservePrimaryFailure)
    {
        try
        {
            if (!current() || !OwnsVerifiedMailReaderReceipt(receipt) ||
                !ReferenceEquals(Interlocked.CompareExchange(
                    ref verifiedMailReaderReceipt, null, receipt), receipt)) return;
            Volatile.Write(ref readerAttachmentEligibilityNotificationHeld, 1);
            if (!current() || !OwnsVerifiedMailReaderReceipt(receipt) ||
                Volatile.Read(ref verifiedMailReaderReceipt) is not null) return;
            try { NotifyVerifiedMailReaderEligibilityChanged(current); }
            catch (Exception error) when (preservePrimaryFailure || error is not OutOfMemoryException)
            {
                ReportVerifiedMailReaderNotificationFailure(error);
            }
        }
        catch (Exception error) when (preservePrimaryFailure)
        {
            ReportVerifiedMailReaderNotificationFailure(error);
        }
    }

    private static void ReportVerifiedMailReaderNotificationFailure(Exception error)
    {
        try
        {
            System.Diagnostics.Debug.WriteLine(
                $"Reader publication recovery held: {error.GetType().Name}");
        }
        catch (Exception) { }
    }

    private bool TryAdoptVerifiedMailReaderDetailSuccessor(
        MessageDetailViewModel original, MessageDetailViewModel successor,
        long originalDetailStorageRevision, Func<bool> current)
    {
        if (!current() ||
            Volatile.Read(ref verifiedMailReaderReceipt) is not { } prior ||
            prior.DetailStorageRevision != originalDetailStorageRevision ||
            !ReferenceEquals(prior.Completion.VerifiedDetail, original) ||
            !ReferenceEquals(selectedMessageDetail, successor) ||
            selectedMessageDetailStorageRevision != originalDetailStorageRevision + 1 ||
            !IsReviewedSmartAddressReaderSuccessor(successor, original)) return false;
        return TryInstallVerifiedMailReaderReceipt(
            prior.Completion with { VerifiedDetail = successor }, current);
    }

    private static bool IsReviewedSmartAddressReaderSuccessor(
        MessageDetailViewModel successor, MessageDetailViewModel original) =>
        original.HasUsableProjection && successor.HasUsableProjection &&
        string.Equals(successor.AccountId, original.AccountId, StringComparison.Ordinal) &&
        string.Equals(successor.MessageId, original.MessageId, StringComparison.Ordinal) &&
        string.Equals(successor.LocalIncarnationToken,
            original.LocalIncarnationToken, StringComparison.Ordinal) &&
        successor.RecordedImportance == original.RecordedImportance &&
        string.Equals(successor.Subject, original.Subject, StringComparison.Ordinal) &&
        string.Equals(successor.From, original.From, StringComparison.Ordinal) &&
        string.Equals(successor.To, original.To, StringComparison.Ordinal) &&
        string.Equals(successor.Cc, original.Cc, StringComparison.Ordinal) &&
        string.Equals(successor.DateLabel,
            original.DateLabel, StringComparison.Ordinal) &&
        string.Equals(successor.PlainTextBody,
            original.PlainTextBody, StringComparison.Ordinal) &&
        string.Equals(successor.SafeHtmlText,
            original.SafeHtmlText, StringComparison.Ordinal) &&
        string.Equals(successor.DisplayBody,
            original.DisplayBody, StringComparison.Ordinal) &&
        string.Equals(successor.SummaryPreview,
            original.SummaryPreview, StringComparison.Ordinal) &&
        string.Equals(successor.SummaryMetadata,
            original.SummaryMetadata, StringComparison.Ordinal) &&
        string.Equals(successor.PrintableText,
            original.PrintableText, StringComparison.Ordinal) &&
        string.Equals(successor.MessageHeaders,
            original.MessageHeaders, StringComparison.Ordinal) &&
        string.Equals(successor.RawSource, original.RawSource, StringComparison.Ordinal) &&
        string.Equals(successor.AccessibilitySummary,
            original.AccessibilitySummary, StringComparison.Ordinal) &&
        successor.RawMimeStatus == original.RawMimeStatus &&
        string.Equals(successor.RawPointerWitness,
            original.RawPointerWitness, StringComparison.Ordinal) &&
        string.Equals(successor.SelectedOriginalContentWitness,
            original.SelectedOriginalContentWitness, StringComparison.Ordinal) &&
        string.Equals(successor.SelectedOriginalAccountIncarnationId,
            original.SelectedOriginalAccountIncarnationId, StringComparison.Ordinal) &&
        ReferenceEquals(successor.LocalArchiveSource, original.LocalArchiveSource) &&
        Equals(successor.ContentObservation, original.ContentObservation) &&
        string.Equals(successor.RemoteContentWitness,
            original.RemoteContentWitness, StringComparison.Ordinal) &&
        ReferenceEquals(successor.RemoteContentLineage,
            original.RemoteContentLineage) &&
        ReferenceEquals(successor.Links, original.Links) &&
        ReferenceEquals(successor.RemoteImages, original.RemoteImages) &&
        ReferenceEquals(successor.Attachments, original.Attachments) &&
        ReferenceEquals(successor.ThreadMessages, original.ThreadMessages) &&
        ReferenceEquals(successor.Labels, original.Labels) &&
        successor.HtmlDisplayLimited == original.HtmlDisplayLimited &&
        successor.InteractiveContentLimited == original.InteractiveContentLimited;

    private readonly record struct MailViewingListProjection(
        bool GroupConversations, int PreviewLineCount,
        bool UseSmartAddresses, bool EmphasizeUnreadMessages);

    private static MailViewingListProjection ListProjectionOf(
        MailViewingPreferences preferences) => new(
            preferences.GroupConversations, preferences.PreviewLineCount,
            preferences.UseSmartAddresses, preferences.EmphasizeUnreadMessages);

    // These observations come from the actual actor callback that completed
    // this invocation. Awaiting a producer cannot mint a receipt for a later
    // independently selected page or reader.
    private sealed record MailFolderContextReceipt(
        MailReaderAdmissionWitness ReaderAdmission,
        Func<bool> SourceContinuity, Func<bool> SelectionContinuity);

    private bool OwnsMailFolderContextReceipt(
        MailFolderContextReceipt receipt, bool requireActor = true) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        receipt.SourceContinuity() &&
        OwnsMailReaderAdmissionWitness(receipt.ReaderAdmission, requireActor: requireActor) &&
        mailContentPresentationLeaseGate.IsOwner(receipt.ReaderAdmission.ContentGeneration);

    private sealed record MailContentPagePublicationReceipt(
        MailContentListReceipt List,
        VerifiedMailReaderReceipt Reader,
        MailReaderAdmissionWitness ReaderAdmission,
        LoadingStateViewModel.TransitionWitness LoadingStatus,
        Func<bool> SourceContinuity,
        bool ReturnedToList = false);

    private bool OwnsMailContentPagePublicationReceipt(
        MailContentPagePublicationReceipt receipt,
        LoadingStateViewModel.TransitionWitness? admittedLoading = null,
        bool requireActor = true, bool requireReady = true) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        receipt.SourceContinuity() &&
        OwnsMailReaderAdmissionWitness(receipt.ReaderAdmission, requireActor: requireActor) &&
        ReferenceEquals(mailContentListReceipt, receipt.List) &&
        OwnsMailContentListReceipt(receipt.List) &&
        ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), receipt.Reader) &&
        OwnsVerifiedMailReaderReceipt(receipt.Reader) &&
        mailContentPresentationLeaseGate.CanRead(receipt.ReaderAdmission.ContentGeneration) &&
        (!requireReady || MailLoading.IsReady) &&
        MailLoading.OwnsTransitionWitness(admittedLoading ?? receipt.LoadingStatus);

    // Recovery keeps the original failed publication's own status admission.
    // The original exception remains primary even if recovery callbacks fail.
    private void HoldMailStatusAfterFailure(
        Exception failure, Func<bool> ownsRecovery,
        Func<LoadingStateViewModel.TransitionWitness?> originalStatus,
        Action<LoadingStateViewModel.TransitionWitness> onRecoveryAdmitted,
        Action<Exception>? retainFailure = null)
    {
        try { retainFailure?.Invoke(failure); }
        catch (Exception) { /* A diagnostic cannot replace the first fault. */ }
        try
        {
            if (originalStatus() is not { } original || !ownsRecovery()) return;
            LoadingStateViewModel.TransitionWitness? recoveryAdmission = null;
            bool OwnsError()
            {
                // TryUpdate clears its out slot before the first owns check.
                // Keep the caller's failed witness intact until this separate
                // slot contains the setter's genuinely admitted own Error.
                if (recoveryAdmission is { } admitted)
                    onRecoveryAdmitted(admitted);
                return ownsRecovery();
            }
            _ = MailLoading.TrySetErrorAfterFailureOwned(
                "Mailbox publication notifications failed. Refresh this mailbox.",
                OwnsError, original, out recoveryAdmission, retainFailure);
        }
        catch (Exception) { /* Preserve the original notification fault. */ }
    }

    private bool RunMailStatusPublicationOrHold(
        Func<bool> steps, Func<bool> ownsRecovery,
        Func<LoadingStateViewModel.TransitionWitness?> originalStatus,
        Action<LoadingStateViewModel.TransitionWitness> onRecoveryAdmitted,
        Action<Exception>? retainFailure = null)
    {
        try { return steps(); }
        catch (Exception failure)
        {
            HoldMailStatusAfterFailure(failure, ownsRecovery,
                originalStatus, onRecoveryAdmitted, retainFailure);
            throw;
        }
    }

    private bool ConfirmMailStatusTransitionOrHold(
        LoadingStateTransitionReceipt receipt, Func<bool> ownsRecovery,
        Func<LoadingStateViewModel.TransitionWitness?> originalStatus,
        Action<LoadingStateViewModel.TransitionWitness> onRecoveryAdmitted,
        Action<Exception>? retainFailure = null) =>
        RunMailStatusPublicationOrHold(
            () => ConfirmAssistantStatusTransition(receipt), ownsRecovery,
            originalStatus, onRecoveryAdmitted, retainFailure);

    private sealed record MailContentListReceipt(
        AccountNodeViewModel? Account,
        FolderNodeViewModel? Folder,
        long ViewGeneration,
        MailViewingListProjection ViewingProjection,
        string ReadyStatus)
    {
        public MailSourceLifetimeClaim? SourceNavigation { get; init; }
        public ImapHistoryWriteResult? HistoricalPage { get; init; }
        public SavedSearchAccountScopeWitness? SavedAccountScope { get; init; }
        public MailPageReadPolicy ReaderPolicy { get; init; } = MailPageReadPolicy.Ordinary;
        public IReadOnlyList<AccountSpecialFolderPolicySnapshot>? EnteredSpecialFolderCohort { get; init; }
    }

    private bool OwnsMailContentListReceipt(MailContentListReceipt receipt) =>
        !disposed && (receipt.SavedAccountScope is null || OwnsActiveSavedSearchAccountScope(receipt.SavedAccountScope)) &&
        ReferenceEquals(receipt.Account, selectedAccount) &&
        ReferenceEquals(receipt.Folder, selectedFolder) &&
        receipt.ViewGeneration == mailWorkspaceSession.ViewGeneration &&
        receipt.ViewingProjection == ListProjectionOf(
            Volatile.Read(ref viewingPreferencesPresentation));

    private long ReserveReaderHoldBeforeSelectionNotification()
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        var owner = mailContentPresentationLeaseGate.ReserveHold();
        RetireOpenedMailReaderUnless(null);
        RetireReaderRecoveryArmWithoutNotifications();
        selectionOnlyContentHoldOwner = owner;
        var priorDetail = selectedMessageDetail;
        selectedMessageDetail = MessageDetailViewModel.Empty;
        selectedMessageLink = null;
        selectedMessageLabel = null;
        mailWorkspaceSession.AdvanceReaderGeneration();
        Volatile.Write(ref verifiedMailReaderReceipt, null);
        if (!mailContentPresentationLeaseGate.IsOwner(owner)) return owner;
        RetirePreviousMessageDetail(priorDetail, MessageDetailViewModel.Empty);
        if (mailContentPresentationLeaseGate.IsOwner(owner))
            _ = NotifyMailContentPresentationLeaseChanged(owner, notifyListRows: false);
        return owner;
    }

    private async Task<MailReaderCompletion> TryReleaseSelectionOnlyReaderHoldAsync(
        FilesPageProducerCoordinator.Flight flight,
        long selectionOwner,
        long contentGenerationAtAdmission,
        MailReaderCompletion completion,
        Action<bool>? onAutomaticRemoteImagesEligible = null)
    {
        if (completion.Kind is not (MailReaderCompletionKind.VerifiedContent or
                MailReaderCompletionKind.EmptySelection)) return completion;
        Func<bool, bool>? ownsSelectionSettlement = null;
        var outcome = await mailContentReaderFlights!.TryPublishAsync(flight, current =>
        {
            if (!current() ||
                mailContentPresentationLeaseGate.Generation != contentGenerationAtAdmission ||
                !OwnsVerifiedMailReaderCompletion(completion) ||
                (completion.Row is not null &&
                    !messageRows.StagedContains(completion.Row))) return false;
            if (selectionOwner != 0)
            {
                if (!mailContentPresentationLeaseGate.IsOwner(selectionOwner) ||
                    selectionOnlyContentHoldOwner != selectionOwner ||
                    mailContentListReceipt is not { } list ||
                    !OwnsMailContentListReceipt(list)) return false;

                // Retain the original reader and loading intent before release
                // observers. Only this release may advance its content witness.
                var originalReader = CaptureMailReaderAdmissionWitness();
                var releasedReader = originalReader with
                { ContentGeneration = checked(originalReader.ContentGeneration + 1) };
                var detail = selectedMessageDetail;
                var detailSetter = selectedMessageDetailSetterRevision;
                var detailStorage = selectedMessageDetailStorageRevision;
                var folder = selectedFolder;
                var folderIntent = selectedFolderSelectionIntentRevision;
                var loading = MailLoading;
                var originalLoading = loading.CaptureTransitionWitness();
                LoadingStateViewModel.TransitionWitness? readyAdmission = null;
                LoadingStateViewModel.TransitionWitness? repairAdmission = null;
                VerifiedMailReaderReceipt? installedReceipt = null;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo? firstFailure = null;
                var repairAttempted = false;

                bool OwnsSource(MailReaderAdmissionWitness reader, bool requireActor = true) =>
                    current() && OwnsMailReaderAdmissionWitness(reader, requireActor: requireActor) &&
                    selectionOnlyContentHoldOwner == selectionOwner &&
                    ReferenceEquals(selectedMessageDetail, detail) &&
                    selectedMessageDetailSetterRevision == detailSetter &&
                    selectedMessageDetailStorageRevision == detailStorage &&
                    ReferenceEquals(selectedFolder, folder) &&
                    selectedFolderSelectionIntentRevision == folderIntent &&
                    ReferenceEquals(mailContentListReceipt, list) &&
                    OwnsMailContentListReceipt(list) && OwnsVerifiedMailReaderCompletion(completion);
                bool OwnsReleasedReader(bool requireActor = true) =>
                    OwnsSource(releasedReader, requireActor) &&
                    mailContentPresentationLeaseGate.CanRead(releasedReader.ContentGeneration);
                bool OwnsFailureSource(bool requireActor = true) =>
                    OwnsReleasedReader(requireActor) ||
                    (OwnsSource(originalReader, requireActor) &&
                        mailContentPresentationLeaseGate.IsOwner(selectionOwner));
                LoadingStateViewModel.TransitionWitness StatusWitness() =>
                    repairAdmission ?? readyAdmission ?? originalLoading;
                bool OwnsStatus() => loading.OwnsTransitionWitness(StatusWitness());
                bool HasInstalledReaderReceipt() =>
                    installedReceipt is { } receipt && OwnsVerifiedMailReaderReceipt(receipt) &&
                    ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), receipt) &&
                    Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) == 0 &&
                    Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) == 0;
                bool OwnsInstalledReader() => OwnsReleasedReader() && HasInstalledReaderReceipt();
                void RetainFirstFailure(Exception error) =>
                    firstFailure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);

                ownsSelectionSettlement = requireVerifiedReceipt => OwnsStatus() &&
                    (requireVerifiedReceipt
                        ? OwnsReleasedReader(requireActor: false) && HasInstalledReaderReceipt()
                        : OwnsFailureSource(requireActor: false) &&
                            (Volatile.Read(ref verifiedMailReaderReceipt) is not { } settledReceipt ||
                                ReferenceEquals(settledReceipt, installedReceipt)));
                void RepairOriginalFailure()
                {
                    if (repairAttempted || !OwnsFailureSource() || !OwnsStatus()) return;
                    repairAttempted = true;
                    var hadFailure = firstFailure is not null;
                    try
                    {
                        var liveReceipt = Volatile.Read(ref verifiedMailReaderReceipt);
                        if (liveReceipt is not null &&
                            !ReferenceEquals(liveReceipt, installedReceipt)) return;
                        if (installedReceipt is { } receipt && ReferenceEquals(liveReceipt, receipt))
                            HoldFailedVerifiedMailReaderReceipt(receipt,
                                () => OwnsFailureSource() && OwnsStatus(), hadFailure);
                        if (!OwnsFailureSource() || !OwnsStatus() ||
                            Volatile.Read(ref verifiedMailReaderReceipt) is not null) return;
                        Volatile.Write(ref readerAttachmentEligibilityNotificationHeld, 1);
                        var expectedLoading = StatusWitness();
                        _ = loading.TrySetErrorAfterFailureOwned(
                            "The selected message could not be confirmed. Refresh this mailbox.",
                            () => OwnsFailureSource() &&
                                Volatile.Read(ref verifiedMailReaderReceipt) is null,
                            expectedLoading, out repairAdmission, RetainFirstFailure);
                    }
                    catch (Exception error) when (hadFailure)
                    {
                        // A secondary repair cannot replace an already observed
                        // publication error or turn a typed refusal into success.
                        ReportVerifiedMailReaderNotificationFailure(error);
                    }
                }

                try
                {
                    if (!ReleaseMailContentHoldAfterVerifiedReader(selectionOwner, completion))
                    {
                        RepairOriginalFailure();
                        return false;
                    }
                    if (!OwnsReleasedReader() || !OwnsStatus()) return false;
                    if (!TryInstallVerifiedMailReaderReceipt(completion,
                            () => OwnsReleasedReader() && OwnsStatus(), out installedReceipt))
                    {
                        RepairOriginalFailure();
                        return false;
                    }
                    if (!OwnsInstalledReader() || !OwnsStatus())
                    {
                        RepairOriginalFailure();
                        return false;
                    }
                    var ready = loading.TrySetReadyOwned(list.ReadyStatus,
                        OwnsInstalledReader, originalLoading, out readyAdmission, RetainFirstFailure);
                    if (!ready.IsConfirmed || !OwnsInstalledReader() || !OwnsStatus())
                    {
                        RepairOriginalFailure();
                        return false;
                    }
                    onAutomaticRemoteImagesEligible?.Invoke(
                        !BlockRemoteContent || IsSelectedSenderRemoteContentTrusted);
                    return true;
                }
                catch (Exception error)
                {
                    RetainFirstFailure(error);
                    RepairOriginalFailure();
                    firstFailure!.Throw();
                    throw;
                }
            }
            else if (mailContentPresentationLeaseGate.IsHeld)
            {
                // The page owner will release only after this typed reader and
                // its own exact complete-page callback have both settled.
                if (!mailContentPresentationLeaseGate.IsOwner(contentGenerationAtAdmission))
                    return false;
            }
            else if (!HasVerifiedMailContentPresentation) return false;
            if (!current() || !OwnsVerifiedMailReaderCompletion(completion)) return false;
            return TryInstallVerifiedMailReaderReceipt(completion, current);
        });
        if (outcome == MailContentActorPublicationKind.CommittedCurrent &&
            (ownsSelectionSettlement?.Invoke(true) ?? true))
            return completion;
        var originalSelectionCurrent = ownsSelectionSettlement?.Invoke(false) ??
            (mailContentPresentationLeaseGate.Generation == contentGenerationAtAdmission &&
                completion.ReaderGeneration == mailWorkspaceSession.ReaderGeneration &&
                completion.AccountSetterRevision == selectedAccountSetterRevision &&
                ReferenceEquals(completion.Account, selectedAccount) &&
                ReferenceEquals(completion.Row, selectedMessage));
        return completion with
        {
            Kind = originalSelectionCurrent
                ? MailReaderCompletionKind.HeldUnverified
                : MailReaderCompletionKind.Superseded,
            VerifiedDetail = null
        };
    }

    private void RecordSuppressedMailContentAccountSelection()
    {
        pendingMailContentAccountRevision = selectedAccountSetterRevision;
        pendingMailContentAccountIntent = selectedAccountSelectionIntentRevision;
        pendingMailContentAccount = selectedAccount;
        pendingMailContentPageAccountRevision = 0;
        pendingMailContentPageAccountIntent = 0;
    }

    private void RecordSuppressedMailContentPageSelection()
    {
        pendingMailContentPageAccountRevision = selectedAccountSetterRevision;
        pendingMailContentPageAccountIntent = selectedAccountSelectionIntentRevision;
        pendingMailContentPageFolderIntent = selectedFolderSelectionIntentRevision;
        pendingMailContentPageAccount = selectedAccount;
        pendingMailContentPageFolder = selectedFolder;
        pendingMailContentPageNeedsFolders = folderProjectionDepth != 0;
    }

    private void ObserveMailContentSuppressionExit()
    {
        try
        {
            ObserveKnownInboxModeCommit();
            if (mailContentPageProjectionDepth != 0 || folderProjectionDepth != 0 ||
                accountRefreshProjectionDepth != 0 ||
                suppressSelectionLoads || suppressSourceSelection ||
                statusPresentationActor is { IsCurrentActor: false }) return;
            // Each cancellation callback can synchronously select C while B is
            // admitted. Drain the latest pending intent, never an older captured
            // node, and bound adversarial synchronous churn.
            for (var attempt = 0; attempt < 16; attempt++)
            {
                var accountRevision = pendingMailContentAccountRevision;
                if (accountRevision != 0)
                {
                    var account = pendingMailContentAccount;
                    var accountIntent = pendingMailContentAccountIntent;
                    pendingMailContentAccountRevision = 0;
                    pendingMailContentAccountIntent = 0;
                    pendingMailContentAccount = null;
                    pendingMailContentPageAccountRevision = 0;
                    pendingMailContentPageAccountIntent = 0;
                    bool OwnsPendingAccount() => initialized && !disposed &&
                        !Volatile.Read(ref startupShutdownRequested) &&
                        accountRevision == selectedAccountSetterRevision &&
                        accountIntent == selectedAccountSelectionIntentRevision &&
                        ReferenceEquals(account, selectedAccount);
                    if (!OwnsPendingAccount()) continue;
                    PrepareOrdinaryMailSelectionLoad(OwnsPendingAccount, OwnsPendingAccount,
                        out _, needsFolders: true)();
                    continue;
                }

                var pageAccountRevision = pendingMailContentPageAccountRevision;
                if (pageAccountRevision == 0) return;
                var pageAccount = pendingMailContentPageAccount;
                var pageAccountIntent = pendingMailContentPageAccountIntent;
                var folderIntent = pendingMailContentPageFolderIntent;
                var folder = pendingMailContentPageFolder;
                var needsFolders = pendingMailContentPageNeedsFolders;
                pendingMailContentPageAccountRevision = 0;
                pendingMailContentPageAccountIntent = 0;
                pendingMailContentPageAccount = null;
                pendingMailContentPageFolder = null;
                pendingMailContentPageNeedsFolders = false;
                bool OwnsPendingPage() => initialized && !disposed &&
                    !Volatile.Read(ref startupShutdownRequested) &&
                    pageAccountRevision == selectedAccountSetterRevision &&
                    pageAccountIntent == selectedAccountSelectionIntentRevision &&
                    folderIntent == selectedFolderSelectionIntentRevision &&
                    ReferenceEquals(pageAccount, selectedAccount) &&
                    ReferenceEquals(folder, selectedFolder);
                if (!OwnsPendingPage()) continue;
                PrepareOrdinaryMailSelectionLoad(OwnsPendingPage, OwnsPendingPage,
                    out _, needsFolders)();
            }
            if (pendingMailContentAccountRevision != 0 ||
                pendingMailContentPageAccountRevision != 0)
            {
                var account = selectedAccount;
                var accountIntent = selectedAccountSelectionIntentRevision;
                var folder = selectedFolder;
                var folderIntent = selectedFolderSelectionIntentRevision;
                var contentOwner = mailContentPresentationLeaseGate.Generation;
                var pendingAccount = pendingMailContentAccountRevision;
                var pendingPage = pendingMailContentPageAccountRevision;
                bool OwnsHeldContext() => !disposed &&
                    !Volatile.Read(ref startupShutdownRequested) &&
                    (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                    ReferenceEquals(selectedAccount, account) &&
                    selectedAccountSelectionIntentRevision == accountIntent &&
                    ReferenceEquals(selectedFolder, folder) &&
                    selectedFolderSelectionIntentRevision == folderIntent &&
                    pendingMailContentAccountRevision == pendingAccount &&
                    pendingMailContentPageAccountRevision == pendingPage &&
                    mailContentPresentationLeaseGate.IsOwner(contentOwner) &&
                    mailContentPresentationLeaseGate.IsHeld;
                _ = MailLoading.TrySetErrorOwned(
                    "Mailbox context kept changing. Refresh the current selection to verify its content.",
                    OwnsHeldContext);
            }
        }
        finally
        {
            ObserveObservedMailingListsContextAfterOriginalOwner();
        }
    }

    // The normal desktop path has a live binding. A headless binding without
    // its exact host cannot queue a result back to that actor; it must hold
    // content instead of falling back to an off-actor setter. The design-only
    // no-binding path retains its existing synchronous behavior.
    private void InitializeMailContentOwnership(
        StatusPresentationActorBinding? binding,
        StatusPresentationHeadlessActor? host)
    {
        InitializeHistoricalMailOwnershipOwner(binding, host);
        if (binding is null) return;
        if (binding.IsHeadless &&
            (host is null || !ReferenceEquals(host.Binding, binding)))
        {
            mailContentActorHandoffUnavailable = true;
            return;
        }
        ActorResultPublicationHandoff NewHandoff() => binding.IsHeadless
            ? ActorResultPublicationHandoff.ForHeadlessHost(host!)
            : ActorResultPublicationHandoff.ForCurrentLiveActor(binding);
        mailContentFolderFlights = new MailContentActorProducerCoordinator(NewHandoff());
        mailContentPageFlights = new MailContentActorProducerCoordinator(NewHandoff());
        mailContentReaderFlights = new MailContentActorProducerCoordinator(NewHandoff());
        mailContentRemoteImageFlights = new MailContentActorProducerCoordinator(NewHandoff());
        mailContentRemoteTrustFlights = new MailContentActorProducerCoordinator(NewHandoff());
        mailContentSmartAddressFlights = new MailContentActorProducerCoordinator(NewHandoff());
        mailContentRefreshPublication = NewHandoff();
    }

    private async Task<bool> PublishMailContentRefreshProjectionAsync(
        Func<bool> actorSteps, CancellationToken cancellationToken,
        Task? originalProducerBeforeSlot = null, Task? originalRetirementBeforeSlot = null,
        Action<Exception>? retainCompletionFailure = null)
    {
        if (mailContentActorHandoffUnavailable) return false;
        lock (mailContentRefreshPublicationGate)
        {
            if (mailContentRefreshPublicationClosed) return false;
            mailContentRefreshPublicationOperations++;
        }
        var acquired = false;
        try
        {
            // This operation is already in the original Close drain. Neither
            // predecessor is an awaited child of this completion publication.
            if (originalProducerBeforeSlot is not null && originalRetirementBeforeSlot is not null &&
                retainCompletionFailure is not null)
            {
                try { await originalProducerBeforeSlot.ConfigureAwait(false); }
                catch (Exception error) { retainCompletionFailure(error); }
                try { await originalRetirementBeforeSlot.ConfigureAwait(false); }
                catch (Exception error) { retainCompletionFailure(error); }
            }
            try
            {
                await mailContentRefreshPublicationSlot.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                acquired = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            var publication = mailContentRefreshPublication;
            if (publication is null)
                return !disposed && !cancellationToken.IsCancellationRequested && actorSteps();
            // Always submit from outside the actor. Nested account/source
            // callbacks cannot execute a second refresh result inline, while
            // the awaited slot prevents one-pending-turn Busy loss.
            var claimed = false;
            var committed = false;
            var submission = await Task.Run(() =>
                publication.TrySubmit(() =>
                {
                    claimed = true;
                    committed = actorSteps();
                }, cancellationToken)).ConfigureAwait(false);
            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null) return false;
            var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
            return outcome == StatusActorTurnOutcome.Completed && claimed && committed;
        }
        catch (Exception error) when (retainCompletionFailure is not null)
        {
            retainCompletionFailure(error);
            return false;
        }
        finally
        {
            if (acquired) mailContentRefreshPublicationSlot.Release();
            lock (mailContentRefreshPublicationGate)
            {
                mailContentRefreshPublicationOperations--;
                if (mailContentRefreshPublicationClosed &&
                    mailContentRefreshPublicationOperations == 0)
                    mailContentRefreshPublicationDrain.TrySetResult(true);
            }
        }
    }

    private Task CloseMailContentOwnershipAsync()
    {
        Volatile.Write(ref onboardingOperationsClosed, true);
        var observedMailingLists = CloseObservedMailingListsOwnershipAsync();
        CloseCredentialInputResolution();
        Volatile.Write(ref identitySettingsSaveClosed, true);
        var onboardingSetup = onboardingSetupProducers.CloseAsync();
        var onboardingCompletion = onboardingCompletionProducers.CloseAsync();
        var welcomeAnimations = CloseWelcomeAnimationOwnershipAsync();
        var identitySaveProducer = identitySettingsSaveProducers.CloseAsync();
        var identityRecoveryProducer = CloseSettingsIdentityRecoveryOwnership();
        var undoSendPreferenceRecovery = CloseUndoSendOriginalActionOwnership();
        var mailReminderDefaultsRecovery = CloseMailReminderDefaultsRecoveryOwnership();
        var mailRulesEditorRecovery = CloseMailRulesEditorRecoveryOwnership();
        var composerTemplateMetadataRecovery = CloseComposerTemplateMetadataRecoveryOwnership();
        var accountSetupRecovery = CloseAccountSetupRecoveryOwnership();
        var nativeMailQueue = CloseNativeMailQueueOwnershipAsync();
        RetireReaderRecoveryArmWithoutNotifications();
        lock (mailContentRefreshPublicationGate)
        {
            mailContentRefreshPublicationClosed = true;
            if (mailContentRefreshPublicationOperations == 0)
                mailContentRefreshPublicationDrain.TrySetResult(true);
        }
        var folder = mailContentFolderFlights?.CloseAsync() ?? Task.CompletedTask;
        var page = mailContentPageFlights?.CloseAsync() ?? Task.CompletedTask;
        var reader = mailContentReaderFlights?.CloseAsync() ?? Task.CompletedTask;
        var remoteImages = mailContentRemoteImageFlights?.CloseAsync() ?? Task.CompletedTask;
        var remoteTrust = mailContentRemoteTrustFlights?.CloseAsync() ?? Task.CompletedTask;
        var smartAddress = mailContentSmartAddressFlights?.CloseAsync() ?? Task.CompletedTask;
        var smartListReads = mailListSmartAddressReads.CloseAsync();
        var refreshGraphHealth = mailRefreshGraphHealthReads.CloseAsync();
        var refresh = mailContentRefreshPublication?.CloseAdmission() ?? Task.CompletedTask;
        var refreshProducer = mailContentRefreshProducers.CloseAsync();
        var browserOpen = browserLinkOpenProducers.CloseAsync();
        var linkReview = messageLinkReviewProducers.CloseAsync();
        var replyPreparation = replyPreparationProducers.CloseAsync();
        var identityProducer = selectedAccountIdentitySettingsProducers.CloseAsync();
        var viewingProducer = viewingPreferenceProducers.CloseAsync();
        var appearanceProducer = appearancePreferenceProducers.CloseAsync();
        var sourceNavigation = sourceMailNavigationProducers.CloseAsync();
        var readerRecovery = readerAttachmentRecoveryProducers.CloseAsync();
        var readerAttachmentActions = readerAttachmentActionProducers.CloseAsync();
        var selectedMessageExports = selectedMessageExportProducers.CloseAsync();
        var calendarImports = calendarImportProducers.CloseAsync();
        var selectedReaderLabel = CloseSelectedReaderLabelOwnership();
        var historicalOwnership = CloseHistoricalMailOwnershipOwner();
        var originalMailReminder = CloseOriginalMailReminderOwnership();
        var originalMailReminderCompletion = CloseOriginalMailReminderCompletionOwnership();
        return Task.WhenAll(folder, page, reader, remoteImages, remoteTrust, smartAddress,
            smartListReads, refreshGraphHealth,
            refresh, refreshProducer, browserOpen, linkReview, replyPreparation,
            onboardingSetup, onboardingCompletion, welcomeAnimations, identitySaveProducer, identityRecoveryProducer, undoSendPreferenceRecovery, mailReminderDefaultsRecovery, mailRulesEditorRecovery, composerTemplateMetadataRecovery, accountSetupRecovery, identityProducer, viewingProducer,
            appearanceProducer, sourceNavigation, selectedReaderLabel, readerRecovery,
            readerAttachmentActions, selectedMessageExports, calendarImports,
            historicalOwnership, originalMailReminder, originalMailReminderCompletion, nativeMailQueue,
            observedMailingLists, mailContentRefreshPublicationDrain.Task);
    }
}
