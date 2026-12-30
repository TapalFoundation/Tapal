using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaximumSelectedMessageActionOutcomes = 32;
    private readonly FilesPageProducerCoordinator selectedMessageExportProducers = new(4);
    private readonly FilesPageProducerCoordinator calendarImportProducers = new(1);
    private readonly object selectedMessageActionOutcomeGate = new();
    private readonly object selectedMessageExportPublicationGate = new();
    private readonly List<SelectedMessageActionOutcome> selectedMessageActionOutcomes = [];
    private long selectedMessageContentActionIntent;
    private long selectedMessageActionReceiptRevision;
    private long selectedMessageActionOutcomeRevision;
    private long selectedMessageActionReviewedRevision = -1;
    private int selectedMessageActionOutcomeNotificationDepth;
    private int selectedMessageActionOutcomeNotificationHeld;
    private int selectedMessageContentActionAdmissionDepth;

    private enum SelectedMessageContentActionKind { Text, Pdf, PrintPdf, Eml, Calendar }
    private enum SelectedMessageContentEffectState { NotStarted, Held, MayHaveStarted, Saved, Unknown }

    private sealed record SelectedMessageContentActionAdmission(
        SelectedMessageContentActionKind Kind, MailReaderAdmissionWitness ReaderWitness,
        VerifiedMailReaderReceipt? Reader, MessageDetailViewModel Detail, long DetailSetterRevision,
        long DetailStorageRevision, AccountNodeViewModel Account, SelectedOriginalMessageSource? Source,
        LocalArchiveMessageSource? LocalArchiveSource,
        MailMessageSummary Summary, string? ContentWitness, string? RawPointerWitness,
        AttachmentViewModel[] AttachmentRows, AttachmentMetadata[] Attachments,
        long Intent, long HeadlineVersion);

    private sealed record SelectedMessageActionOutcome(
        long Revision, SelectedMessageContentActionKind Kind,
        SelectedOriginalMessageSource? Source, LocalArchiveMessageSource? LocalArchiveSource, string AccountLabel, string MessageLabel,
        DateTimeOffset AdmittedAtUtc, SelectedMessageContentEffectState State,
        string? ExportPath, int Created, int Duplicates, int Conflicts,
        int UnconfirmedCalendarWrites, string Detail, bool Completed);

    public bool HasUnacknowledgedSelectedMessageActionOutcomes
    {
        get { lock (selectedMessageActionOutcomeGate) return selectedMessageActionOutcomes.Count != 0; }
    }

    public string SelectedMessageActionOutcomeSummary
    {
        get
        {
            lock (selectedMessageActionOutcomeGate)
            {
                if (selectedMessageActionOutcomes.Count == 0)
                    return "No selected-message export or calendar import result needs review.";
                var first = selectedMessageActionOutcomes[0];
                return $"Oldest {SelectedMessageContentActionLabel(first.Kind)} result from {first.AdmittedAtUtc.ToLocalTime():g} " +
                    $"for {first.AccountLabel}, message {first.MessageLabel}. " +
                    $"{selectedMessageActionOutcomes.Count} result(s) awaiting review." +
                    (first.Completed ? string.Empty : " Work is still settling.");
            }
        }
    }

    public string SelectedMessageActionOutcomeDetails
    {
        get
        {
            lock (selectedMessageActionOutcomeGate)
            {
                if (selectedMessageActionOutcomes.Count == 0) return string.Empty;
                var first = selectedMessageActionOutcomes[0];
                if (first.Kind == SelectedMessageContentActionKind.Calendar)
                    return $"{first.Created} created; {first.Duplicates} verified existing; {first.Conflicts} local conflicts; " +
                        $"{first.UnconfirmedCalendarWrites} unconfirmed write(s). " + first.Detail +
                        " Refreshing this result never retries an import. Importing does not respond to invitations.";
                var state = first.State switch
                {
                    SelectedMessageContentEffectState.Saved => "The private export was saved.",
                    SelectedMessageContentEffectState.Unknown or SelectedMessageContentEffectState.MayHaveStarted =>
                        "The export outcome is uncertain; inspect the recorded candidate before retrying. An existing file alone does not prove this action created it.",
                    SelectedMessageContentEffectState.Held => "The original source was held before a public export started.",
                    _ => "The original export is still settling."
                };
                return state + " " + first.Detail +
                    (first.ExportPath is null ? string.Empty : " A private export candidate is retained for this result.") +
                    (first.Kind == SelectedMessageContentActionKind.PrintPdf
                        ? " This action prepares a PDF. It does not submit an operating-system print job." : string.Empty);
            }
        }
    }

    private static string SelectedMessageContentActionLabel(SelectedMessageContentActionKind kind) => kind switch
    {
        SelectedMessageContentActionKind.Text => "printable text export",
        SelectedMessageContentActionKind.Pdf => "PDF export",
        SelectedMessageContentActionKind.PrintPdf => "print PDF preparation",
        SelectedMessageContentActionKind.Eml => "original EML export",
        _ => "calendar attachment import"
    };

    [RelayCommand]
    private void ReviewSelectedMessageActionOutcomes() => _ = TryPresentSelectedMessageActionOutcomes();

    private bool CanAcknowledgeSelectedMessageActionOutcome()
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            Volatile.Read(ref selectedMessageActionOutcomeNotificationHeld) != 0) return false;
        lock (selectedMessageActionOutcomeGate)
            return selectedMessageActionReviewedRevision == selectedMessageActionOutcomeRevision &&
                selectedMessageActionOutcomes.Count != 0 && selectedMessageActionOutcomes[0].Completed;
    }

    [RelayCommand(CanExecute = nameof(CanAcknowledgeSelectedMessageActionOutcome))]
    private void AcknowledgeSelectedMessageActionOutcome()
    {
        if (Volatile.Read(ref selectedMessageActionOutcomeNotificationDepth) != 0 ||
            !CanAcknowledgeSelectedMessageActionOutcome()) return;
        lock (selectedMessageActionOutcomeGate)
        {
            if (selectedMessageActionReviewedRevision != selectedMessageActionOutcomeRevision ||
                selectedMessageActionOutcomes.Count == 0 || !selectedMessageActionOutcomes[0].Completed) return;
            selectedMessageActionOutcomes.RemoveAt(0);
            selectedMessageActionOutcomeRevision++;
            selectedMessageActionReviewedRevision = -1;
            Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 1);
        }
        _ = TryPresentSelectedMessageActionOutcomes();
    }

    private bool OwnsSelectedMessageActionOutcomeRevision(long revision)
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true) return false;
        lock (selectedMessageActionOutcomeGate) return selectedMessageActionOutcomeRevision == revision;
    }

    private bool TryPresentSelectedMessageActionOutcomes()
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            Interlocked.CompareExchange(ref selectedMessageActionOutcomeNotificationDepth, 1, 0) != 0)
        {
            Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 1);
            return false;
        }
        var confirmed = false;
        try
        {
            long revision;
            lock (selectedMessageActionOutcomeGate) revision = selectedMessageActionOutcomeRevision;
            OnPropertyChanged(nameof(HasUnacknowledgedSelectedMessageActionOutcomes));
            if (!OwnsSelectedMessageActionOutcomeRevision(revision)) return false;
            OnPropertyChanged(nameof(SelectedMessageActionOutcomeSummary));
            if (!OwnsSelectedMessageActionOutcomeRevision(revision)) return false;
            OnPropertyChanged(nameof(SelectedMessageActionOutcomeDetails));
            if (!OwnsSelectedMessageActionOutcomeRevision(revision)) return false;
            lock (selectedMessageActionOutcomeGate)
            {
                if (selectedMessageActionOutcomeRevision != revision) return false;
                selectedMessageActionReviewedRevision = revision;
                Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 0);
            }
            AcknowledgeSelectedMessageActionOutcomeCommand.NotifyCanExecuteChanged();
            confirmed = OwnsSelectedMessageActionOutcomeRevision(revision) &&
                Volatile.Read(ref selectedMessageActionOutcomeNotificationHeld) == 0;
            return confirmed;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Selected-message result display held: {error.GetType().Name}");
            Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 1);
            return false;
        }
        finally
        {
            // Reviewed state is provisional until the final command event
            // returns under this exact revision. Every failed/superseded exit,
            // including an excluded fatal fault, retains acknowledgment hold.
            if (!confirmed) Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 1);
            Volatile.Write(ref selectedMessageActionOutcomeNotificationDepth, 0);
        }
    }

    private long RecordSelectedMessageActionAdmission(SelectedMessageContentActionAdmission admission)
    {
        var revision = Interlocked.Increment(ref selectedMessageActionReceiptRevision);
        lock (selectedMessageActionOutcomeGate)
        {
            if (selectedMessageActionOutcomes.Count >= MaximumSelectedMessageActionOutcomes)
                throw new InvalidOperationException("Review retained message action results before starting another action.");
            selectedMessageActionOutcomes.Add(new(revision, admission.Kind, admission.Source, admission.LocalArchiveSource,
                ShortReaderAttachmentActionLabel(admission.Account.Name),
                ShortReaderAttachmentActionLabel(admission.Summary.Subject), DateTimeOffset.UtcNow,
                SelectedMessageContentEffectState.NotStarted, null, 0, 0, 0, 0, string.Empty, false));
            selectedMessageActionOutcomeRevision++;
            selectedMessageActionReviewedRevision = -1;
            Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 1);
        }
        return revision;
    }

    private void UpdateSelectedMessageActionOutcome(long revision,
        Func<SelectedMessageActionOutcome, SelectedMessageActionOutcome> update)
    {
        lock (selectedMessageActionOutcomeGate)
        {
            var index = selectedMessageActionOutcomes.FindIndex(item => item.Revision == revision);
            if (index < 0) throw new InvalidOperationException("An admitted message action result was lost before settlement.");
            var updated = update(selectedMessageActionOutcomes[index]);
            selectedMessageActionOutcomes[index] = updated with
            { Detail = BoundSelectedMessageActionDetail(updated.Detail) };
            selectedMessageActionOutcomeRevision++;
            selectedMessageActionReviewedRevision = -1;
            Volatile.Write(ref selectedMessageActionOutcomeNotificationHeld, 1);
        }
    }

    private static string BoundSelectedMessageActionDetail(string value)
    {
        const int maximumCharacters = 8_192;
        if (value.Length <= maximumCharacters) return value;
        var length = maximumCharacters;
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length] + "… Additional source explanation omitted; effect counts are retained above.";
    }

    private void CompleteSelectedMessageActionOutcome(long revision) =>
        UpdateSelectedMessageActionOutcome(revision, prior => prior with
        {
            State = prior.State switch
            {
                SelectedMessageContentEffectState.NotStarted => SelectedMessageContentEffectState.Held,
                SelectedMessageContentEffectState.MayHaveStarted => SelectedMessageContentEffectState.Unknown,
                _ => prior.State
            },
            Completed = true
        });

    private SelectedMessageContentActionAdmission? CaptureSelectedMessageContentAction(
        SelectedMessageContentActionKind kind, long intent)
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) != 0 ||
            selectedMessage is not { } row || selectedMessageDetail is not { } detail ||
            ReferenceEquals(detail, MessageDetailViewModel.Empty) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(row.AccountId) ||
            !string.Equals(row.Id, detail.MessageId, StringComparison.Ordinal) ||
            !string.Equals(row.AccountId, detail.AccountId, StringComparison.Ordinal) ||
            !string.Equals(row.Summary.LocalIncarnationToken, detail.LocalIncarnationToken,
                StringComparison.Ordinal) ||
            !LocalArchiveGeneration.IsCanonical(row.Summary.LocalIncarnationToken)) return null;
        var archive = kind == SelectedMessageContentActionKind.Eml ? detail.LocalArchiveSource : null;
        if (archive is null
            ? !IsCanonicalSelectedMessageLifetime(row.Summary.LocalIncarnationToken) ||
              !IsCanonicalSelectedMessageLifetime(detail.SelectedOriginalAccountIncarnationId)
            : detail.SelectedOriginalAccountIncarnationId is not null ||
              !MatchesLocalArchiveReaderCohort(archive, row.AccountId, row.Id, row.Summary.FolderId,
                  row.Summary.LocalIncarnationToken)) return null;
        var reader = CaptureCurrentVerifiedMailReader();
        if (archive is not null && (reader is null || !ReferenceEquals(reader.Completion.VerifiedDetail, detail) ||
            Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) != 0)) return null;
        if (kind != SelectedMessageContentActionKind.Eml &&
            (reader is null || !ReferenceEquals(reader.Completion.VerifiedDetail, detail) ||
             Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) != 0 ||
             string.IsNullOrWhiteSpace(detail.SelectedOriginalContentWitness))) return null;
        if (kind == SelectedMessageContentActionKind.Eml &&
            string.IsNullOrWhiteSpace(detail.RawPointerWitness)) return null;
        var accounts = Accounts.Where(item => !item.IsUnified &&
            string.Equals(item.Id, row.AccountId, StringComparison.Ordinal)).Take(2).ToArray();
        if (accounts.Length != 1 || (archive is not null ? accounts[0].AccountIncarnationId is not null :
            !string.Equals(accounts[0].AccountIncarnationId,
                detail.SelectedOriginalAccountIncarnationId, StringComparison.Ordinal))) return null;
        AttachmentViewModel[] attachmentRows = [];
        AttachmentMetadata[] attachments = [];
        if (kind == SelectedMessageContentActionKind.Calendar)
        {
            var selection = CaptureCalendarInviteAttachmentSelection(detail.Attachments, CancellationToken.None);
            if (!selection.IsComplete || selection.Attachments.Count == 0) return null;
            attachmentRows = selection.Attachments.ToArray();
            attachments = attachmentRows.Select(item => item.Attachment).ToArray();
            if (attachments.Any(item => !IsCanonicalSelectedMessageLifetime(item.AttachmentRowIncarnationToken)))
                return null;
        }
        var admission = new SelectedMessageContentActionAdmission(kind,
            CaptureMailReaderAdmissionWitness(), reader, detail,
            selectedMessageDetailSetterRevision, selectedMessageDetailStorageRevision,
            accounts[0], archive is null ? new(row.AccountId, detail.SelectedOriginalAccountIncarnationId!,
                row.Id, row.Summary.LocalIncarnationToken!) : null, archive, row.Summary,
            detail.SelectedOriginalContentWitness, detail.RawPointerWitness,
            attachmentRows, attachments, intent,
            Interlocked.Read(ref forwardStatusAssignmentVersion));
        return OwnsSelectedMessageContentAction(admission) ? admission : null;
    }

    private static bool IsCanonicalSelectedMessageLifetime(string? token) =>
        token is not null && Guid.TryParseExact(token, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(token, parsed.ToString("N"), StringComparison.Ordinal);

    private bool OwnsSelectedMessageContentAction(SelectedMessageContentActionAdmission admission) =>
        !disposed && statusPresentationActor?.IsCurrentActor == true &&
        Interlocked.Read(ref selectedMessageContentActionIntent) == admission.Intent &&
        OwnsMailReaderAdmissionWitness(admission.ReaderWitness) &&
        ReferenceEquals(selectedMessageDetail, admission.Detail) &&
        selectedMessageDetailSetterRevision == admission.DetailSetterRevision &&
        selectedMessageDetailStorageRevision == admission.DetailStorageRevision &&
        (admission.LocalArchiveSource is { } archive
            ? admission.Kind == SelectedMessageContentActionKind.Eml && admission.Source is null &&
              ReferenceEquals(admission.Detail.LocalArchiveSource, archive) &&
              admission.Detail.SelectedOriginalAccountIncarnationId is null && admission.Account.AccountIncarnationId is null &&
              MatchesLocalArchiveReaderCohort(archive, admission.Summary.AccountId, admission.Summary.Id,
                  admission.Summary.FolderId, admission.Summary.LocalIncarnationToken) &&
              ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader)
            : admission.Source is { } original &&
              string.Equals(admission.Detail.SelectedOriginalAccountIncarnationId,
                  original.AccountIncarnationId, StringComparison.Ordinal) &&
              string.Equals(admission.Account.AccountIncarnationId,
                  original.AccountIncarnationId, StringComparison.Ordinal)) &&
        Accounts.Contains(admission.Account) &&
        Accounts.Count(item => !item.IsUnified && string.Equals(item.Id,
            admission.Summary.AccountId, StringComparison.Ordinal)) == 1 &&
        (admission.Kind == SelectedMessageContentActionKind.Eml
            ? string.Equals(admission.Detail.RawPointerWitness, admission.RawPointerWitness, StringComparison.Ordinal)
            : Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) == 0 &&
              Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) == 0 &&
              ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader) &&
              string.Equals(admission.Detail.SelectedOriginalContentWitness,
                  admission.ContentWitness, StringComparison.Ordinal)) &&
        admission.AttachmentRows.Length == admission.Attachments.Length &&
        admission.AttachmentRows.Select((item, index) => admission.Detail.Attachments.Contains(item) &&
            ReferenceEquals(item.Attachment, admission.Attachments[index])).All(valid => valid);

    private void TryPublishSelectedMessageContentHeadline(
        SelectedMessageContentActionAdmission admission, string copy)
    {
        var version = admission.HeadlineVersion;
        if (!OwnsSelectedMessageContentAction(admission) ||
            Interlocked.Read(ref forwardStatusAssignmentVersion) != version) return;
        try
        {
            _ = SetStatusText(copy, assignment => assignment == version + 1 &&
                OwnsSelectedMessageContentAction(admission));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Selected-message headline held: {error.GetType().Name}"); }
    }

    private void TryPublishSelectedMessageAdmissionHeld(MailReaderAdmissionWitness ingress,
        long intent, long headlineVersion, string copy)
    {
        if (!OwnsMailReaderAdmissionWitness(ingress) ||
            intent != Interlocked.Read(ref selectedMessageContentActionIntent) ||
            headlineVersion != Interlocked.Read(ref forwardStatusAssignmentVersion)) return;
        try
        {
            _ = SetStatusText(copy, version => version == headlineVersion + 1 &&
                intent == Interlocked.Read(ref selectedMessageContentActionIntent) &&
                OwnsMailReaderAdmissionWitness(ingress));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Message action admission display held: {error.GetType().Name}"); }
    }

    private Task RunSelectedMessageExportAsync(SelectedMessageContentActionKind kind,
        CancellationToken cancellationToken = default)
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            selectedMessageContentActionAdmissionDepth != 0) return Task.CompletedTask;
        var ingress = CaptureMailReaderAdmissionWitness();
        var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var intent = Interlocked.Increment(ref selectedMessageContentActionIntent);
        var admission = CaptureSelectedMessageContentAction(kind, intent);
        if (admission is null)
        {
            TryPublishSelectedMessageAdmissionHeld(ingress, intent, headlineVersion,
                "Message export held. Select or refresh the original message reader before trying again.");
            return Task.CompletedTask;
        }
        selectedMessageContentActionAdmissionDepth++;
        try
        {
            var start = selectedMessageExportProducers.TryStartLatest(flight =>
                RunSelectedMessageExportFlightAsync(flight, admission, cancellationToken));
            if (start.Admission != FilesPageProducerAdmission.Accepted)
                TryPublishSelectedMessageContentHeadline(admission,
                    "Message export is held while earlier work settles. Review retained results before retrying.");
            return start.Producer ?? Task.CompletedTask;
        }
        finally { selectedMessageContentActionAdmissionDepth--; }
    }

    private async Task RunSelectedMessageExportFlightAsync(FilesPageProducerCoordinator.Flight flight,
        SelectedMessageContentActionAdmission admission, CancellationToken cancellationToken)
    {
        long revision;
        try { revision = RecordSelectedMessageActionAdmission(admission); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Message result admission held: {error.GetType().Name}");
            TryPublishSelectedMessageContentHeadline(admission,
                "Message result review is full. Review earlier results before exporting again.");
            return;
        }
        byte[]? bytes = null;
        CancellationTokenSource? readCancellation = null;
        var token = default(CancellationToken);
        var copy = string.Empty;
        Task? writer = null;
        LocalArchiveRawMimeRead? archiveRawRead = null;
        var writerSettled = false;
        var exportMayHaveStarted = false;
        var emlPublishedUnderGate = false;
        var emlRefusedBeforeMove = false;
        var emlReachedMoveAttempt = false;
        Exception? firstFailure = null;
        try
        {
            try
            {
                readCancellation = CancellationTokenSource.CreateLinkedTokenSource(flight.Token, cancellationToken);
                token = readCancellation.Token;
                if (admission.LocalArchiveSource is { } archive)
                {
                    // Actual source and full destination credit precede the
                    // existing atomic writer's private destination factory.
                    archiveRawRead = await queryService.PrepareLocalArchiveRawMimeReadAsync(
                        archive, admission.RawPointerWitness!, token).ConfigureAwait(false);
                    if (archiveRawRead is null)
                    { copy = "The original local message could not be verified. Refresh its reader before retrying."; return; }
                }
                if (admission.Kind != SelectedMessageContentActionKind.Eml)
                {
                    var message = await queryService.ReadOriginalSelectedMessageAsync(
                        admission.Source!, admission.ContentWitness!, token).ConfigureAwait(false);
                    if (message is null || !message.HasUsableProjection)
                    { copy = "The original message content could not be verified. Refresh its reader before retrying."; return; }
                    if (admission.Kind != SelectedMessageContentActionKind.Text && !TryAdmitPrintablePdfProjection(message))
                    { copy = PdfProjectionAdmissionHoldText("PDF preparation"); return; }
                    if (!TryBuildPrintableExportText(message, out var printable))
                    { copy = "The original HTML-only message could not be converted safely. Export EML to preserve its source."; return; }
                    if (admission.Kind == SelectedMessageContentActionKind.Text)
                        bytes = new UTF8Encoding(false, true).GetBytes(printable + Environment.NewLine);
                    else if (!PrintablePdfComposer.TryCreate(printable, out bytes, out var failure))
                    { copy = PdfCompositionHoldText("PDF preparation", failure); return; }
                }
                // Effect admission and may-start recording occur without public
                // callbacks on the original actor. Once started, the actual writer
                // remains joined and its result is retained after UI supersession.
                var admitted = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (!flight.IsCurrent || token.IsCancellationRequested ||
                        !OwnsSelectedMessageContentAction(admission)) return false;
                    var path = Path.GetFullPath(admission.Kind == SelectedMessageContentActionKind.PrintPdf
                        ? PrintExportPath(admission.Summary)
                        : MessageExportPath(admission.Summary, admission.Kind switch
                        {
                            SelectedMessageContentActionKind.Text => ".txt",
                            SelectedMessageContentActionKind.Eml => ".eml",
                            _ => ".pdf"
                        }));
                    UpdateSelectedMessageActionOutcome(revision, prior => prior with
                    { State = SelectedMessageContentEffectState.MayHaveStarted, ExportPath = path });
                    exportMayHaveStarted = true;
                    writer = Task.Run(async () =>
                    {
                        if (admission.Kind == SelectedMessageContentActionKind.Eml)
                        {
                            var published = await OwnerOnlyFileWriter.WriteAtomicGuardedAsync(
                                path,
                                async (stream, writeToken) =>
                                {
                                    long written;
                                    if (archiveRawRead is { } prepared)
                                        written = await prepared.CopyToAsync(stream, writeToken).ConfigureAwait(false);
                                    else
                                    {
                                        var result = await queryService.StreamOriginalSelectedRawMimeAsync(
                                            admission.Source!, admission.RawPointerWitness!, stream, writeToken).ConfigureAwait(false);
                                        if (result.Status != SelectedOriginalRawMimeStreamStatus.Complete)
                                            throw new MessageExportContentUnavailableException("The original EML could not be verified.");
                                        written = result.BytesWritten;
                                    }
                                    if (written <= 0 || written != stream.Length)
                                        throw new MessageExportContentUnavailableException("The original EML could not be verified.");
                                },
                                token,
                                selectedMessageExportPublicationGate,
                                canPublish: () => !disposed && !flight.Token.IsCancellationRequested && !token.IsCancellationRequested,
                                beforeMove: () =>
                                {
                                    emlReachedMoveAttempt = true;
                                    UpdateSelectedMessageActionOutcome(revision, prior => prior with
                                    { State = SelectedMessageContentEffectState.MayHaveStarted, ExportPath = path });
                                },
                                afterMove: () =>
                                {
                                    emlPublishedUnderGate = true;
                                    UpdateSelectedMessageActionOutcome(revision, prior => prior with
                                    { State = SelectedMessageContentEffectState.Saved, ExportPath = path });
                                },
                                overwrite: false).ConfigureAwait(false);
                            if (!published)
                                emlRefusedBeforeMove = true;
                        }
                        else
                            await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                                path, bytes!, CancellationToken.None).ConfigureAwait(false);
                    });
                    return true;
                }, token).ConfigureAwait(false);
                if (writer is null)
                { copy = "The original reader changed before export admission. No public export started."; return; }
                if (!admitted) Debug.WriteLine("Message export actor settlement held after writer admission.");
                await writer.ConfigureAwait(false);
                writerSettled = true;
                if (emlRefusedBeforeMove && !emlPublishedUnderGate)
                {
                    UpdateSelectedMessageActionOutcome(revision, prior => prior with
                    { State = SelectedMessageContentEffectState.Held, ExportPath = null });
                    copy = "The original EML export was canceled before publication. No file was written.";
                    return;
                }
                UpdateSelectedMessageActionOutcome(revision, prior => prior with
                { State = SelectedMessageContentEffectState.Saved });
                copy = admission.Kind switch
                {
                    SelectedMessageContentActionKind.Text => "Printable text exported (message text only; attachments omitted).",
                    SelectedMessageContentActionKind.PrintPdf => "Print-ready PDF prepared (message text only; attachments omitted).",
                    SelectedMessageContentActionKind.Eml => "Original EML exported to your private message exports folder.",
                    _ => "PDF exported (message text only; attachments omitted)."
                };
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                firstFailure ??= error;
                Debug.WriteLine($"Selected-message export held: {error.GetType().Name}");
                // Actor publication can fault after admission. Keep the actual
                // writer joined before classifying its private candidate.
                if (writer is not null)
                {
                    try
                    {
                        await writer.ConfigureAwait(false);
                        writerSettled = true;
                        if (emlRefusedBeforeMove && !emlPublishedUnderGate)
                        {
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Held, ExportPath = null });
                            copy = "The original EML export was canceled before publication. No file was written.";
                        }
                        else
                        {
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Saved });
                            copy = "The original private export was saved; its current-reader presentation was held.";
                        }
                    }
                    catch (Exception writeError)
                    {
                        firstFailure ??= writeError;
                        writerSettled = true;
                        if (emlPublishedUnderGate)
                        {
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Saved, ExportPath = prior.ExportPath });
                            copy = "The original private export was saved; its current-reader presentation was held.";
                        }
                        else if (admission.Kind == SelectedMessageContentActionKind.Eml &&
                                 (emlRefusedBeforeMove || !emlReachedMoveAttempt))
                        {
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Held, ExportPath = null });
                            copy = "The original EML export stopped before publication. No file was written.";
                        }
                        else
                        {
                            Debug.WriteLine($"Message export result uncertain: {writeError.GetType().Name}");
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Unknown });
                            copy = "The private export result is uncertain. Review the retained candidate before retrying.";
                        }
                    }
                }
                else copy = exportMayHaveStarted
                    ? "The private export admission could not be confirmed. Review the retained candidate before retrying."
                    : error is EncoderFallbackException
                        ? "The original message contains invalid Unicode. Export EML to preserve its source."
                        : "The original reader or content could not be verified. No public export started.";
            }
        }
        catch (Exception error)
        {
            // This encloses the ordinary error classifier as well as the
            // producer. A later classifier fault cannot replace its first fault.
            firstFailure ??= error;
        }
        finally
        {
            try
            {
                if (writer is not null && !writerSettled)
                {
                    Exception? settlementFailure = null;
                    try { await writer.ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        firstFailure ??= error;
                        settlementFailure = error;
                    }
                    writerSettled = true;
                    if (settlementFailure is null)
                    {
                        if (emlRefusedBeforeMove && !emlPublishedUnderGate)
                        {
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Held, ExportPath = null });
                            copy = "The original EML export was canceled before publication. No file was written.";
                        }
                        else
                        {
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.Saved });
                            copy = "The original private export was saved; its producer or presentation failed after admission.";
                        }
                    }
                    else if (emlPublishedUnderGate)
                    {
                        UpdateSelectedMessageActionOutcome(revision, prior => prior with
                        { State = SelectedMessageContentEffectState.Saved });
                        copy = "The original private export was saved; its producer or presentation failed after admission.";
                    }
                    else if (admission.Kind == SelectedMessageContentActionKind.Eml &&
                             (emlRefusedBeforeMove || !emlReachedMoveAttempt))
                    {
                        UpdateSelectedMessageActionOutcome(revision, prior => prior with
                        { State = SelectedMessageContentEffectState.Held, ExportPath = null });
                        copy = "The original EML export stopped before publication. No file was written.";
                    }
                    else
                    {
                        UpdateSelectedMessageActionOutcome(revision, prior => prior with
                        { State = SelectedMessageContentEffectState.Unknown });
                        copy = "The original private export outcome is uncertain. Inspect the retained candidate before retrying.";
                    }
                }
            }
            catch (Exception error) { firstFailure ??= error; }
            finally
            {
                // The writer has settled before any borrowed bytes are cleared.
                if (archiveRawRead is { } prepared)
                    try { await prepared.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        firstFailure ??= error;
                        if (exportMayHaveStarted)
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                                { State = SelectedMessageContentEffectState.Unknown });
                        copy = "The original source could not finish settling. Review the retained export before retrying.";
                    }
                try { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
                catch (Exception error) { firstFailure ??= error; }
            }
            try { UpdateSelectedMessageActionOutcome(revision, prior => prior with { Detail = copy }); }
            catch (Exception error) { firstFailure ??= error; }
            try { CompleteSelectedMessageActionOutcome(revision); }
            catch (Exception error) { firstFailure ??= error; }
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    _ = TryPresentSelectedMessageActionOutcomes();
                    bool Owns() => flight.IsCurrent && OwnsSelectedMessageContentAction(admission);
                    if (!Owns()) return true;
                    TryPublishSelectedMessageContentHeadline(admission, copy);
                    if (Owns()) _ = AddAuditOwned("User", "Original message export outcome observed",
                        "One original message; review retained result", Owns);
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { firstFailure ??= error; }
            finally
            {
                try { readCancellation?.Dispose(); }
                catch (Exception error) { firstFailure ??= error; }
            }
            // Recoverable producer failures retain the normal Saved/Held/Unknown
            // outcome. An excluded first failure is rethrown only after every
            // retirement attempt, including an early-return path, has settled.
            if (firstFailure is OutOfMemoryException)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    private async Task<bool> RefreshCalendarAfterOriginalSelectedImportAsync(
        SelectedMessageContentActionAdmission admission, FilesPageProducerCoordinator.Flight flight,
        string? firstResultId, Func<bool> current)
    {
        var receipt = await RequestCalendarRangeAsync(flight.Token,
            importProducer: (request, token) => RefreshCalendarAfterOriginalSelectedImportCoreAsync(
                admission, firstResultId, current, request, token),
            importAuthority: () => current() && OwnsSelectedMessageContentAction(admission)).ConfigureAwait(false);
        if (!receipt.IsComplete || receipt.Request is not { } accepted) return false;
        // Current original-mail authority includes bound actor affinity; evaluate
        // it in the existing complete UI publication receipt, not on a pool tail.
        return await PublishMailContentRefreshProjectionAsync(() => IsCurrentCalendarRange(accepted),
            flight.Token).ConfigureAwait(false);
    }

    private async Task<bool> RefreshCalendarAfterOriginalSelectedImportCoreAsync(
        SelectedMessageContentActionAdmission admission, string? firstResultId, Func<bool> current, CalendarRangeRequest request, CancellationToken cancellationToken)
    {
        var generation = request.Generation;
        var context = request.Context;
        var rangeStart = default(DateTimeOffset);
        var rangeEnd = default(DateTimeOffset);
        var rangeLabel = string.Empty;
        var selection = request.Selection;
        var selectedKey = selection.EventKey ?? string.Empty;
        var selectedCancellationKey = selection.CancellationKey ?? string.Empty;
        var viewMode = SelectedCalendarViewMode;
        var expectedRangeLabel = CalendarRangeLabel;
        void CaptureCalendarStorage()
        {
            request.CurrentSelection = selection = CaptureCalendarRangeSelection();
            expectedRangeLabel = CalendarRangeLabel;
        }
        var started = await PublishMailContentRefreshProjectionAsync(() =>
        {
            bool Owns() => initialized && current() && OwnsSelectedMessageContentAction(admission) &&
                IsCurrentCalendarRange(request) && OwnsCalendarRangeSelection(selection);
            if (!Owns()) return false;
            // Intake already installed a callback-free availability hold. Publish
            // the captured latest mode under the original mail action authority.
            SelectedCalendarViewMode = request.Mode;
            if (!Owns()) return false;
            CalendarLoading.SetLoading("Refreshing calendar after import...");
            if (!Owns()) return false;
            var range = request.Range;
            rangeStart = range.StartsAt; rangeEnd = range.EndsAt; rangeLabel = range.Label;
            if (!IsCurrentCalendarRange(request)) return false;
            viewMode = SelectedCalendarViewMode;
            CaptureCalendarStorage();
            return true;
        }, cancellationToken).ConfigureAwait(false);
        if (!started) return false;
        var queried = await QueryCalendarOccurrencesAsync(
            rangeStart, rangeEnd, context, cancellationToken).ConfigureAwait(false);
        var result = RequireCompleteCalendarOccurrences(queried);
        var items = result.Occurrences.Select(item => new CalendarEventViewModel(item, context,
            queried.OriginalRows.GetValueOrDefault(item.SourceEventId))).ToArray();
        var conflicts = await Task.Run(() => BuildCalendarConflicts(items, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return await PublishMailContentRefreshProjectionAsync(() =>
        {
            bool Owns() => current() && IsCurrentCalendarRange(request) && generation == Interlocked.Read(ref calendarLoadGeneration) &&
                SelectedCalendarViewMode == viewMode &&
                OwnsCalendarRangeSelection(selection) &&
                string.Equals(CalendarRangeLabel, expectedRangeLabel, StringComparison.Ordinal);
            bool Step(Action action)
            {
                if (!Owns()) return false;
                action();
                return Owns();
            }
            if (!Owns()) return false;
            var released = false;
            try
            {
                // Keep availability held throughout callback-bearing collection
                // publication. A superseded partial refresh grants no complete
                // calendar/availability projection and never retargets the mail action.
                calendarRangeLoading = true;
                calendarRangeHoldReason = "Calendar display is being refreshed after a local import.";
                if (!MutateMailRefreshCollection(CalendarEvents, CalendarEvents.Clear, Owns) ||
                    !MutateMailRefreshCollection(CalendarConflicts, CalendarConflicts.Clear, Owns) ||
                    !MutateMailRefreshCollection(CalendarCancelledOccurrences, CalendarCancelledOccurrences.Clear, Owns)) return false;
                foreach (var item in items)
                    if (!MutateMailRefreshCollection(CalendarEvents, () => CalendarEvents.Add(item), Owns)) return false;
                foreach (var item in conflicts.Items)
                    if (!MutateMailRefreshCollection(CalendarConflicts, () => CalendarConflicts.Add(item), Owns)) return false;
                foreach (var item in result.Cancellations)
                    if (!MutateMailRefreshCollection(CalendarCancelledOccurrences,
                            () => CalendarCancelledOccurrences.Add(new CalendarEventViewModel(item, context,
                                queried.OriginalRows.GetValueOrDefault(item.SourceEventId))), Owns)) return false;
                var selected = CalendarEvents.FirstOrDefault(item => firstResultId is not null &&
                    string.Equals(item.Id, firstResultId, StringComparison.Ordinal)) ??
                    CalendarEvents.FirstOrDefault(item => item.OccurrenceKey == selectedKey);
                if (!TrySetOriginalImportCalendarSelectionOwned(selected, Owns, CaptureCalendarStorage)) return false;
                var cancelled = CalendarCancelledOccurrences.FirstOrDefault(item =>
                    item.OccurrenceKey == selectedCancellationKey) ?? CalendarCancelledOccurrences.FirstOrDefault();
                if (!TrySetOriginalImportCalendarCancellationOwned(cancelled, Owns, CaptureCalendarStorage)) return false;
                if (!TrySetOriginalImportCalendarRangeLabelOwned(rangeLabel, Owns, CaptureCalendarStorage)) return false;
                calendarConflictTotal = conflicts.Total;
                calendarConflictCounts = conflicts.Counts;
                if (!Step(() => CalendarLoading.SetReady($"{CalendarEvents.Count} event(s)"))) return false;
                calendarRangeLoading = false;
                calendarRangeHoldReason = null;
                released = Step(() => NotifyCalendarCompanionChanged(Owns));
                if (released && Owns()) request.SourceSnapshot = queried.SourceSnapshot;
                return released;
            }
            finally
            {
                if (!released && generation == Interlocked.Read(ref calendarLoadGeneration))
                {
                    // Callback-free truthful hold; a newer calendar generation
                    // owns its own complete projection and is never overwritten.
                    calendarRangeLoading = false;
                    calendarRangeHoldReason = "Calendar display refresh was interrupted; reload the calendar before using availability.";
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }


    private bool TrySetOriginalImportCalendarSelectionOwned(CalendarEventViewModel? value,
        Func<bool> current, Action captureStored)
    {
        if (!current()) return false;
        if (ReferenceEquals(SelectedCalendarEvent, value)) return true;
        OnPropertyChanging(nameof(SelectedCalendarEvent));
        if (!current())
        { OnPropertyChanged(nameof(SelectedCalendarEvent)); return false; }
        // No observer occurs between the final predicate and actual storage.
        selectedCalendarEvent = value;
        Interlocked.Increment(ref calendarEventSelectionGeneration);
        Interlocked.Increment(ref calendarEditLoadGeneration);
        captureStored();
        OnPropertyChanged(nameof(SelectedCalendarEvent));
        if (!current()) return false;
        OnPropertyChanged(nameof(HasSelectedCalendarEvent));
        if (!current()) return false;
        NotifyCalendarCompanionChanged(current);
        if (!current()) return false;
        if (value is not null && (string.IsNullOrWhiteSpace(CalendarRsvpAttendeeEmail) ||
            !value.Event.AttendeeEmails.Any(email => string.Equals(email, CalendarRsvpAttendeeEmail,
                StringComparison.OrdinalIgnoreCase))))
        {
            if (!TrySetOriginalImportCalendarAttendeeOwned(value.Event.AttendeeEmails.FirstOrDefault() ??
                    string.Empty, current, captureStored)) return false;
        }
        if (!current()) return false;
        NotifyCalendarMutationChanged(current);
        return current();
    }

    private bool TrySetOriginalImportCalendarCancellationOwned(CalendarEventViewModel? value,
        Func<bool> current, Action captureStored)
    {
        if (!current()) return false;
        if (ReferenceEquals(SelectedCalendarCancelledOccurrence, value)) return true;
        OnPropertyChanging(nameof(SelectedCalendarCancelledOccurrence));
        if (!current())
        { OnPropertyChanged(nameof(SelectedCalendarCancelledOccurrence)); return false; }
        selectedCalendarCancelledOccurrence = value;
        Interlocked.Increment(ref calendarEditLoadGeneration);
        captureStored();
        OnPropertyChanged(nameof(SelectedCalendarCancelledOccurrence));
        if (!current()) return false;
        NotifyCalendarCompanionChanged(current);
        if (!current()) return false;
        NotifyCalendarMutationChanged(current);
        return current();
    }

    private bool TrySetOriginalImportCalendarRangeLabelOwned(string value,
        Func<bool> current, Action captureStored)
    {
        if (!current()) return false;
        if (string.Equals(CalendarRangeLabel, value, StringComparison.Ordinal)) return true;
        OnPropertyChanging(nameof(CalendarRangeLabel));
        if (!current())
        { OnPropertyChanged(nameof(CalendarRangeLabel)); return false; }
        calendarRangeLabel = value;
        captureStored();
        OnPropertyChanged(nameof(CalendarRangeLabel));
        return current();
    }

    private bool TrySetOriginalImportCalendarAttendeeOwned(string value,
        Func<bool> current, Action captureStored)
    {
        if (!current()) return false;
        if (string.Equals(CalendarRsvpAttendeeEmail, value, StringComparison.Ordinal)) return true;
        OnPropertyChanging(nameof(CalendarRsvpAttendeeEmail));
        if (!current())
        { OnPropertyChanged(nameof(CalendarRsvpAttendeeEmail)); return false; }
        calendarRsvpAttendeeEmail = value;
        Interlocked.Increment(ref calendarRsvpAttendeeGeneration);
        captureStored();
        OnPropertyChanged(nameof(CalendarRsvpAttendeeEmail));
        if (!current()) return false;
        NotifyCalendarCompanionChanged(current);
        return current();
    }

}
