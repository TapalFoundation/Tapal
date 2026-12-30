using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int CalendarSourceByteLimit = 16 * 1024 * 1024;
    private const long CalendarRunByteLimit = 128L * 1024 * 1024;
    private const long CalendarRunProjectionLimit = 64L * 1024 * 1024;
    private const int CalendarRunEventLimit = 10_000;
    private static readonly UTF8Encoding CalendarImportUtf8 = new(false, true);
    private CancellationTokenSource? activeCalendarImportCts;
    private bool isCalendarImportRunning;
    private long calendarImportOperationRevision;

    public bool IsCalendarImportRunning
    {
        get => isCalendarImportRunning;
        private set
        {
            if (isCalendarImportRunning == value) return;
            isCalendarImportRunning = value;
            OnPropertyChanged();
            NotifyCalendarImportAvailability();
            NotifyThunderbirdRootReviewAvailability();
            NotifyMailImportRollbackStateChanged();
        }
    }

    public bool CanStartCalendarImport => AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && activeCalendarImportCts is null && !IsCalendarImportRunning && !IsMailImportRunning && !IsMailImportRollbackRunning;
    public bool CanCancelCalendarImport => IsCalendarImportRunning && activeCalendarImportCts is { IsCancellationRequested: false };
    public string CalendarImportScopeSummary =>
        "Copies supported, non-recurring timed and all-day events into the local calendar. Floating clock times follow your current time zone. Sources needing unsupported time, participant or recurrence features stay held for review. Event revision dates are not copied, and importing does not respond to invitations. Sources remain unchanged. Import history and rollback are not yet available.";

    private void NotifyCalendarImportAvailability() => NotifyCalendarImportAvailability(null);

    private void NotifyCalendarImportAvailability(Func<bool>? continuation,
        Innvt.Framework.Avalonia.Presentation.PresentationCleanup? completion = null)
    {
        bool Notify(string property)
        {
            if (completion is null)
            {
                if (continuation is not null && !continuation()) return false;
                OnPropertyChanged(property);
            }
            else
            {
                completion.Attempt(() =>
                {
                    if (continuation is null || continuation()) OnPropertyChanged(property);
                });
            }
            return true;
        }

        if (!Notify(nameof(CanStartCalendarImport))) return;
        if (!Notify(nameof(CanCancelCalendarImport))) return;
        _ = Notify(nameof(CanImportSelectedMessageCalendarInvites));
    }

    [RelayCommand]
    private void CancelCalendarImport()
    {
        if (!CanCancelCalendarImport || statusPresentationActor?.IsCurrentActor != true) return;
        var operation = activeCalendarImportCts!;
        var revision = Interlocked.Read(ref calendarImportOperationRevision);
        bool Current() => !disposed && statusPresentationActor?.IsCurrentActor == true &&
            ReferenceEquals(activeCalendarImportCts, operation) &&
            revision == Interlocked.Read(ref calendarImportOperationRevision);
        if (!Current()) return;
        operation.Cancel();
        if (!Current()) return;
        NotifyCalendarImportAvailability(Current);
        if (!Current()) return;
        _ = TrySetCalendarImportStatusOwned(
            "Calendar import cancellation requested. Already acknowledged events remain saved.", Current);
    }

    [RelayCommand]
    private Task ImportCalendarIcsAsync() => RunCalendarImportAsync(fromAttachments: false);

    [RelayCommand]
    private Task ImportSelectedMessageCalendarInvitesAsync() => RunCalendarImportAsync(fromAttachments: true);

    private sealed record CalendarImportSource(string Key, bool Attachment, SourceDirectoryLinkPolicy DirectoryLinks,
        AttachmentMetadata? CapturedAttachment = null, SelectedOriginalMessageSource? OriginalSource = null);
    private sealed record CalendarSourceProjection(IReadOnlyList<CalendarEvent> Events, int ByteCount, long Characters, int MetadataOmissions);
    private sealed class StagedCalendarImport(CalendarEvent calendarEvent)
    {
        internal CalendarEvent Event { get; } = calendarEvent;
        internal int Observations { get; set; } = 1;
        internal bool Conflicting { get; set; }
    }
    private sealed class CalendarImportRunLimitException : Exception { }
    private sealed class CalendarImportSourceHoldException(string message) : FormatException(message) { }

    private Task RunCalendarImportAsync(bool fromAttachments)
    {
        if (!AllowsAppEffect(TapalAppEffect.PersonalInformation)) return Task.CompletedTask;
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            selectedMessageContentActionAdmissionDepth != 0 || !CanStartCalendarImport) return Task.CompletedTask;
        // Capture before running/status/cancellation callbacks. The attachment
        // branch never rereads whatever message happens to be selected later.
        var path = fromAttachments ? string.Empty : CalendarImportPath.Trim();
        SelectedMessageContentActionAdmission? admission = null;
        if (fromAttachments)
        {
            var ingress = CaptureMailReaderAdmissionWitness();
            var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
            var intent = Interlocked.Increment(ref selectedMessageContentActionIntent);
            admission = CaptureSelectedMessageContentAction(SelectedMessageContentActionKind.Calendar, intent);
            if (admission is null)
            {
                TryPublishSelectedMessageAdmissionHeld(ingress, intent, headlineVersion,
                    "Calendar attachment import held. Select or refresh the original message and its complete supported attachment selection before trying again.");
                return Task.CompletedTask;
            }
        }
        selectedMessageContentActionAdmissionDepth++;
        try
        {
            var start = calendarImportProducers.TryStartLatest(flight =>
                RunCalendarImportCoreAsync(flight, admission, path));
            return start.Producer ?? Task.CompletedTask;
        }
        finally { selectedMessageContentActionAdmissionDepth--; }
    }

    private bool TrySetCalendarImportStatusOwned(string copy, Func<bool> current)
    {
        if (!current()) return false;
        if (string.Equals(CalendarImportStatus, copy, StringComparison.Ordinal)) return true;
        OnPropertyChanging(nameof(CalendarImportStatus));
        if (!current())
        {
            // Pair the announced change with the actual value; no old copy was stored.
            OnPropertyChanged(nameof(CalendarImportStatus));
            return false;
        }
        calendarImportStatus = copy;
        OnPropertyChanged(nameof(CalendarImportStatus));
        return current();
    }

    private bool TrySetCalendarImportRollbackConfirmationOwned(bool value, Func<bool> current)
    {
        if (!current()) return false;
        if (IsMailImportRollbackConfirmationOpen == value) return true;
        OnPropertyChanging(nameof(IsMailImportRollbackConfirmationOpen));
        if (!current())
        { OnPropertyChanged(nameof(IsMailImportRollbackConfirmationOpen)); return false; }
        isMailImportRollbackConfirmationOpen = value;
        // Preserve the generated property's dependent notifications, with the
        // operation predicate carried through every synchronous callback.
        NotifyMailImportRollbackStateChanged(current);
        if (!current()) return false;
        OnPropertyChanged(nameof(IsMailImportRollbackConfirmationOpen));
        return current();
    }

    private bool NotifyCalendarImportOperationOwned(Func<bool> current)
    {
        foreach (var name in new[] { nameof(IsCalendarImportRunning), nameof(CanStartCalendarImport),
                     nameof(CanCancelCalendarImport), nameof(CanImportSelectedMessageCalendarInvites) })
        {
            if (!current()) return false;
            OnPropertyChanged(name);
        }
        if (!current()) return false;
        NotifyThunderbirdRootReviewAvailability(current);
        if (!current()) return false;
        NotifyMailImportRollbackStateChanged(current);
        return current();
    }

    private async Task RunCalendarImportCoreAsync(FilesPageProducerCoordinator.Flight flight,
        SelectedMessageContentActionAdmission? admission, string capturedPath)
    {
        if (!CanStartCalendarImport) return;
        // The shared admission also represents archive EML actions. Retain this
        // calendar operation's original live source and witness before callbacks.
        var originalCalendarSource = admission?.Source;
        var originalCalendarContentWitness = admission?.ContentWitness;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(flight.Token);
        var token = operation.Token;
        var operationRevision = 0L;
        long? outcomeRevision = null;
        if (admission is not null)
        {
            try { outcomeRevision = RecordSelectedMessageActionAdmission(admission); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Debug.WriteLine($"Calendar result admission held: {error.GetType().Name}"); return; }
        }
        bool Owns() => !disposed && flight.IsCurrent && !token.IsCancellationRequested &&
            operationRevision == Interlocked.Read(ref calendarImportOperationRevision) &&
            ReferenceEquals(activeCalendarImportCts, operation) &&
            (admission is null || OwnsSelectedMessageContentAction(admission));
        Task<bool> PublishStatus(string copy) => PublishMailContentRefreshProjectionAsync(() =>
            TrySetCalendarImportStatusOwned(copy, Owns), token);
        var created = 0;
        var duplicates = 0;
        var conflicts = 0;
        var heldSources = 0;
        var completeSources = 0;
        var exactCopies = 0;
        var stagedConflictObservations = 0;
        var metadataOmissions = 0;
        var attemptedWrite = false;
        var writeInFlight = false;
        var finalState = "Calendar import complete";
        var finalDetail = string.Empty;
        string? firstResultId = null;
        var reasons = new List<string>();
        Exception? firstFailure = null;
        try
        {
            var started = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent || token.IsCancellationRequested || !CanStartCalendarImport ||
                    (admission is not null && !OwnsSelectedMessageContentAction(admission))) return false;
                operationRevision = Interlocked.Increment(ref calendarImportOperationRevision);
                activeCalendarImportCts = operation;
                // Register the global busy owner before any notification.
                isCalendarImportRunning = true;
                if (!TrySetCalendarImportRollbackConfirmationOwned(false, Owns)) return false;
                return Owns() && NotifyCalendarImportOperationOwned(Owns);
            }, token);
            if (!started)
            {
                finalState = "Calendar attachment import held";
                finalDetail = "The original operation changed before source admission. No calendar events were written.";
                return;
            }
            if (!await PublishStatus("Selecting calendar sources within the import limits..."))
            {
                finalState = "Calendar import held";
                finalDetail = "The original operation changed before reads or writes.";
                return;
            }
            IReadOnlyList<CalendarImportSource> sources;
            if (admission is not null)
            {
                var message = originalCalendarSource is { } capturedSource &&
                    !string.IsNullOrWhiteSpace(originalCalendarContentWitness)
                    ? await queryService.ReadOriginalSelectedMessageAsync(
                        capturedSource, originalCalendarContentWitness, token)
                    : null;
                if (message is null || !message.HasUsableProjection)
                {
                    finalState = "Calendar attachment import held";
                    finalDetail = "The original account, message or content changed. No calendar events were written.";
                    return;
                }
                sources = Array.AsReadOnly(admission.Attachments.Select(attachment =>
                    new CalendarImportSource(attachment.Id, true, SourceDirectoryLinkPolicy.Reject,
                        attachment, originalCalendarSource)).ToArray());
            }
            else
            {
                var path = capturedPath;
                if (string.IsNullOrWhiteSpace(path))
                {
                    finalState = "Calendar import path is empty";
                    finalDetail = "Enter a local .ics file or folder path.";
                    return;
                }
                var selection = await LocalImportPathDiscovery.DiscoverAsync(path, IsIcsFile, token);
                if (!selection.Discovery.IsComplete)
                {
                    finalState = "Calendar source discovery needs review";
                    finalDetail = "The source selection is incomplete; no calendar events were written. Check the path, permissions, links and selection limits.";
                    return;
                }
                sources = selection.Discovery.Files.Select(path => new CalendarImportSource(path, false, selection.DirectoryLinks)).ToArray();
            }
            if (sources.Count == 0)
            {
                finalState = "No calendar sources found";
                finalDetail = "The complete selection contains no supported calendar files or attachments.";
                return;
            }

            long inputBytes = 0;
            long retainedCharacters = 0;
            var eventObservations = 0;
            var staged = new Dictionary<string, StagedCalendarImport>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                var remaining = CalendarRunByteLimit - inputBytes;
                if (remaining <= 0) throw new CalendarImportRunLimitException();
                var byteLimit = (int)Math.Min(CalendarSourceByteLimit, remaining);
                CalendarSourceProjection projection;
                try
                {
                    projection = await ReadCalendarImportSourceAsync(source, byteLimit, token);
                }
                catch (Exception error) when (IsCalendarSourceFailure(error))
                {
                    token.ThrowIfCancellationRequested();
                    // The failure may follow a full bounded read. Charge its cap
                    // rather than treating an unobserved read length as zero.
                    inputBytes += byteLimit;
                    if (byteLimit < CalendarSourceByteLimit)
                        throw new CalendarImportRunLimitException();
                    heldSources++;
                    if (reasons.Count < 8)
                        reasons.Add(error is MessageContentUnavailableException ? UnavailableMessageContentText :
                            error is IcsParseException or CalendarImportSourceHoldException ? error.Message : "A calendar source was unreadable, invalid UTF-8 or outside the source limits.");
                    continue;
                }
                inputBytes += projection.ByteCount;
                if (projection.Events.Count > CalendarRunEventLimit - eventObservations ||
                    projection.Characters > CalendarRunProjectionLimit - retainedCharacters)
                    throw new CalendarImportRunLimitException();
                eventObservations += projection.Events.Count;
                retainedCharacters += projection.Characters;
                metadataOmissions += projection.MetadataOmissions;
                completeSources++;
                foreach (var calendarEvent in projection.Events)
                {
                    token.ThrowIfCancellationRequested();
                    if (!staged.TryGetValue(calendarEvent.Id, out var prior))
                        staged.Add(calendarEvent.Id, new(calendarEvent));
                    else
                    {
                        prior.Observations++;
                        if (SameCalendarImportProjection(prior.Event, calendarEvent, token)) exactCopies++;
                        else prior.Conflicting = true;
                    }
                }
                if (!await PublishStatus($"Staged {eventObservations.ToString(CultureInfo.InvariantCulture)} event observation(s); {heldSources.ToString(CultureInfo.InvariantCulture)} source(s) held. No events written yet."))
                {
                    finalState = "Calendar import held";
                    finalDetail = "The original reader or import operation changed before writes. No events were written.";
                    return;
                }
            }

            // Contradictory copies anywhere in the complete admitted selection
            // hold that identity, rather than letting source order choose a winner.
            stagedConflictObservations = staged.Values.Where(item => item.Conflicting).Sum(item => item.Observations);
            foreach (var item in staged.Values.Where(item => !item.Conflicting)
                         .OrderBy(item => item.Event.RecurrenceOriginalStartsAt is null ? 0 : 1)
                         .ThenBy(item => item.Event.Id, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                Task<LocalCalendarImportResult>? writer = null;
                LocalCalendarImportResult? observedResult = null;
                Exception? admissionFailure = null;
                Exception? writerFailure = null;
                var admitted = false;
                try
                {
                    admitted = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!Owns()) return false;
                        attemptedWrite = true;
                        writeInFlight = true;
                        if (outcomeRevision is { } revision)
                            UpdateSelectedMessageActionOutcome(revision, prior => prior with
                            { State = SelectedMessageContentEffectState.MayHaveStarted,
                              UnconfirmedCalendarWrites = prior.UnconfirmedCalendarWrites + 1 });
                        // This exact task is retained before the actor returns.
                        // Its join below is independent of publication failure,
                        // cancellation, supersession and exception filters.
                        writer = Task.Run(() => admission is null
                            ? localStore.ImportLocalCalendarEventAsync(new(item.Event), CancellationToken.None)
                            : localStore.ImportOriginalSelectedCalendarEventAsync(new(item.Event),
                                originalCalendarSource ?? throw new CalendarImportSourceHoldException(
                                    "The original calendar attachment identity is unavailable."),
                                Array.AsReadOnly(admission.Attachments), CancellationToken.None));
                        return true;
                    }, token);
                }
                catch (Exception error)
                {
                    admissionFailure = error;
                }
                finally
                {
                    if (writer is not null)
                    {
                        try { observedResult = await writer.ConfigureAwait(false); }
                        catch (Exception error) { writerFailure = error; }
                    }
                }
                if (writer is null)
                {
                    if (admissionFailure is not null)
                        ExceptionDispatchInfo.Capture(admissionFailure).Throw();
                    finalState = "Calendar import held";
                    finalDetail = "The original source changed before the next write. Acknowledged earlier results remain saved.";
                    break;
                }

                // Fold a returned acknowledgment before preserving an earlier
                // actor/producer failure. Presentation cannot turn a known
                // commit into an unobserved write or grant duplicate ownership.
                Exception? observationFailure = null;
                if (writerFailure is null)
                {
                    try
                    {
                        if (observedResult is null)
                            throw new InvalidOperationException("The calendar store returned no import result.");
                        switch (observedResult.Disposition)
                        {
                            case LocalCalendarImportDisposition.Created when string.Equals(observedResult.EventId, item.Event.Id, StringComparison.Ordinal):
                                created++; firstResultId ??= observedResult.EventId; break;
                            case LocalCalendarImportDisposition.Duplicate when !string.IsNullOrWhiteSpace(observedResult.EventId):
                                duplicates++; firstResultId ??= observedResult.EventId; break;
                            case LocalCalendarImportDisposition.Conflict: conflicts++; break;
                            case LocalCalendarImportDisposition.SourceHeld:
                                finalState = "Calendar attachment import held";
                                finalDetail = "The complete original account, message or attachment cohort changed. The held transaction wrote no event; acknowledged earlier results remain saved.";
                                break;
                            default: throw new InvalidOperationException("The calendar store returned an unsupported import result.");
                        }
                        writeInFlight = false;
                        RecordCounts();
                    }
                    catch (Exception error) { observationFailure = error; }
                }
                // Preserve the first observed failure, even if the actual
                // writer or subsequent private receipt fold also failed.
                if (admissionFailure is not null)
                    ExceptionDispatchInfo.Capture(admissionFailure).Throw();
                if (writerFailure is not null)
                    ExceptionDispatchInfo.Capture(writerFailure).Throw();
                if (observationFailure is not null)
                    ExceptionDispatchInfo.Capture(observationFailure).Throw();
                if (!admitted) Debug.WriteLine("Calendar write actor settlement held after effect admission.");
                if (observedResult!.Disposition == LocalCalendarImportDisposition.SourceHeld) break;
                if (!await PublishStatus(Counts()))
                {
                    finalState = "Calendar import outcome retained";
                    finalDetail = "The original reader changed. Acknowledged results remain saved; remaining staged events were not written.";
                    break;
                }
            }
            if (heldSources != 0 || conflicts != 0 || stagedConflictObservations != 0)
                finalState = "Calendar import needs review";
            if (finalDetail.Length == 0)
                finalDetail = "Only complete supported sources were considered. " +
                    (reasons.Count == 0 ? string.Empty : string.Join(" ", reasons.Distinct(StringComparer.Ordinal)));
        }
        catch (CalendarImportRunLimitException error)
        {
            firstFailure ??= error;
            finalState = "Calendar import run limit reached";
            finalDetail = "The whole staged selection was held before writes. Choose fewer or smaller sources; no event prefix was imported.";
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            firstFailure ??= error;
            finalState = "Calendar import cancelled";
            finalDetail = "Already acknowledged events remain saved; unstored staged events were discarded.";
        }
        catch (Exception error)
        {
            firstFailure ??= error;
            Debug.WriteLine($"Calendar import producer failed: {error.GetType().Name}");
            finalState = "Calendar import failed";
            finalDetail = "The import stopped. Already acknowledged results remain recorded in the counts below; source and existing calendar items were not intentionally overwritten.";
        }
        finally
        {
            try
            {
                if (writeInFlight)
                    finalDetail += " The last joined write did not return a verified result; its commit state is unconfirmed.";
                // Every entered writer above has settled. Retain counts before
                // refresh/status observers and before marking this result complete.
                if (outcomeRevision is { } revision)
                {
                    RecordCounts();
                    UpdateSelectedMessageActionOutcome(revision, prior => prior with
                    { Detail = finalState + ". " + Counts() + " " + finalDetail });
                }
                if (attemptedWrite && !disposed)
                {
                    try
                    {
                        var refreshed = admission is null
                            ? (await LoadCalendarAsync(CancellationToken.None)).IsComplete
                            : await RefreshCalendarAfterOriginalSelectedImportAsync(admission, flight, firstResultId, Owns);
                        if (!refreshed)
                        {
                            finalDetail += " Calendar display refresh was held; reload the calendar to inspect saved results.";
                            if (outcomeRevision is { } retainedRevision)
                                UpdateSelectedMessageActionOutcome(retainedRevision, prior => prior with
                                { Detail = finalState + ". " + Counts() + " " + finalDetail });
                        }
                    }
                    catch (Exception error)
                    {
                        firstFailure ??= error;
                        Debug.WriteLine($"Calendar import refresh held: {error.GetType().Name}");
                        finalDetail += " Calendar display refresh failed; reload the calendar to inspect saved results.";
                        if (outcomeRevision is { } retainedRevision)
                            UpdateSelectedMessageActionOutcome(retainedRevision, prior => prior with
                            { Detail = finalState + ". " + Counts() + " " + finalDetail });
                    }
                }
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (outcomeRevision is not null) _ = TryPresentSelectedMessageActionOutcomes();
                        if (Owns())
                        {
                            if (!TrySetCalendarImportStatusOwned(finalState + ". " + Counts() + " " + finalDetail, Owns))
                                return false;
                            if (admission is not null) TryPublishSelectedMessageContentHeadline(admission, finalState);
                            else StatusText = finalState;
                            if (Owns()) _ = AddAuditOwned("User", "Local calendar import outcome", Counts() +
                                (writeInFlight ? " Last write unconfirmed." : string.Empty), Owns);
                        }
                        return true;
                    }, CancellationToken.None);
                }
                catch (Exception error)
                {
                    firstFailure ??= error;
                    Debug.WriteLine($"Calendar import result display held: {error.GetType().Name}");
                }
            }
            catch (Exception error)
            {
                firstFailure ??= error;
                Debug.WriteLine($"Calendar import evidence settlement held: {error.GetType().Name}");
            }
            finally
            {
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!ReferenceEquals(activeCalendarImportCts, operation) ||
                            operationRevision != Interlocked.Read(ref calendarImportOperationRevision)) return false;
                        activeCalendarImportCts = null;
                        isCalendarImportRunning = false;
                        var releaseRevision = Interlocked.Increment(ref calendarImportOperationRevision);
                        return NotifyCalendarImportOperationOwned(() => !disposed &&
                            releaseRevision == Interlocked.Read(ref calendarImportOperationRevision) &&
                            activeCalendarImportCts is null && !isCalendarImportRunning);
                    }, CancellationToken.None);
                }
                catch (Exception error)
                {
                    firstFailure ??= error;
                    Debug.WriteLine($"Calendar import busy release held: {error.GetType().Name}");
                }
                finally
                {
                    // Actor refusal/fault cannot leave this private operation
                    // leased. Exact CTS retirement invokes no UI callback and
                    // never clears a newer operation's busy state.
                    if (ReferenceEquals(Interlocked.CompareExchange(ref activeCalendarImportCts, null, operation), operation))
                        isCalendarImportRunning = false;
                    if (outcomeRevision is { } settledRevision)
                    {
                        try
                        {
                            CompleteSelectedMessageActionOutcome(settledRevision);
                            _ = await PublishMailContentRefreshProjectionAsync(() =>
                                TryPresentSelectedMessageActionOutcomes(), CancellationToken.None);
                        }
                        catch (Exception error)
                        {
                            firstFailure ??= error;
                            Debug.WriteLine($"Settled calendar result display held: {error.GetType().Name}");
                        }
                    }
                }
            }
            // Recoverable failures retain the existing public held/failed result.
            // An excluded fatal failure also propagates when the body returned
            // early, after exact writer/actor joins and private retirement.
            if (firstFailure is OutOfMemoryException)
                ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }

        void RecordCounts()
        {
            if (outcomeRevision is not { } revision) return;
            UpdateSelectedMessageActionOutcome(revision, prior => prior with
            {
                Created = created, Duplicates = duplicates, Conflicts = conflicts,
                UnconfirmedCalendarWrites = writeInFlight ? 1 : 0,
                State = writeInFlight ? SelectedMessageContentEffectState.Unknown :
                    created != 0 ? SelectedMessageContentEffectState.Saved : SelectedMessageContentEffectState.Held
            });
        }

        string Counts() => $"{created} created; {duplicates} verified existing; {conflicts} local conflicts; " +
            $"{stagedConflictObservations} conflicting source event observation(s); {exactCopies} exact source copy observation(s); " +
            $"{completeSources} complete source(s); {heldSources} held source(s); {metadataOmissions} source metadata observation(s) not copied.";
    }

    private async Task<CalendarSourceProjection> ReadCalendarImportSourceAsync(CalendarImportSource source, int byteLimit, CancellationToken token)
    {
        string text;
        int byteCount;
        if (source.Attachment)
        {
            byte[]? bytes = null;
            try
            {
                if (source.OriginalSource is not { } original || source.CapturedAttachment is not { } expectedAttachment)
                    throw new CalendarImportSourceHoldException("The original calendar attachment identity is unavailable.");
                bytes = await localStore.ReadAttachmentBytesForOriginalMessageAsync(expectedAttachment,
                    original.MessageId, original.AccountId, original.AccountIncarnationId,
                    original.MessageLocalIncarnationToken, byteLimit, token);
                if (bytes is null) throw new IOException("Calendar attachment content is unavailable.");
                token.ThrowIfCancellationRequested();
                if (source.CapturedAttachment is not { } expected || bytes.LongLength != expected.SizeBytes ||
                    !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected.ContentHash, StringComparison.OrdinalIgnoreCase))
                    throw new CalendarImportSourceHoldException("A calendar attachment changed after selection. Refresh the message before retrying.");
                byteCount = bytes.Length;
                text = await Task.Run(() => CalendarImportUtf8.GetString(bytes!), token);
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
        else
        {
            (text, byteCount) = await Task.Run(async () =>
            {
                var decoded = await BoundedLocalTextReader.ReadUtf8Async(source.Key,
                    new LocalSourceTextLimits(byteLimit, CalendarSourceByteLimit, 1024 * 1024, 100_000), source.DirectoryLinks, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return (decoded, CalendarImportUtf8.GetByteCount(decoded));
            }, token);
        }
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var invites = icsCalendarService.ParseInvites(text, IcsParseLimits.LocalFileDefault, token);
            var events = new CalendarEvent[invites.Count];
            long characters = 0;
            var omissions = 0;
            for (var index = 0; index < invites.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var invite = invites[index];
                if (invite.Method.Length != 0 && !invite.Method.Equals("PUBLISH", StringComparison.OrdinalIgnoreCase) &&
                    !invite.Method.Equals("REQUEST", StringComparison.OrdinalIgnoreCase))
                    throw new CalendarImportSourceHoldException("A scheduling message requires calendar lifecycle handling before it can be imported.");
                if (!string.IsNullOrWhiteSpace(invite.Event.RecurrenceRule) || invite.Event.RecurrenceOriginalStartsAt is not null ||
                    invite.Event.Temporal is { } temporal && (temporal.RecurrenceId is not null ||
                        temporal.RecurrenceDates.Count != 0 || temporal.ExclusionDates.Count != 0))
                    throw new CalendarImportSourceHoldException("Recurring events require recurrence-engine support before this source can be imported faithfully.");
                if (invite.ProjectionGaps.Any(gap => gap != CalendarImportProjectionGap.RevisionTimestamps))
                    throw new CalendarImportSourceHoldException("This source contains participant, status or time semantics that the local calendar model cannot yet retain.");
                omissions += invite.ProjectionGaps.Count + (invite.Method.Length == 0 ? 0 : 1);
                events[index] = invite.Event;
                characters = checked(characters + CalendarProjectionCharacters(invite.Event));
            }
            // Return events only. Whole-calendar RawIcs strings are not retained
            // in the staged run and are not silently claimed as durable evidence.
            return new CalendarSourceProjection(Array.AsReadOnly(events), byteCount, characters, omissions);
        }, token);
    }

    private static bool IsCalendarSourceFailure(Exception error) =>
        (error is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or DecoderFallbackException or MessageContentUnavailableException) &&
        error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform };

    private static bool SameCalendarImportProjection(CalendarEvent left, CalendarEvent right, CancellationToken cancellationToken) =>
        (left with { AttendeeEmails = Array.Empty<string>(), ReminderOffsetsMinutesBefore = Array.Empty<int>(), Temporal = null }) ==
        (right with { AttendeeEmails = Array.Empty<string>(), ReminderOffsetsMinutesBefore = Array.Empty<int>(), Temporal = null }) &&
        left.AttendeeEmails.SequenceEqual(right.AttendeeEmails, StringComparer.Ordinal) &&
        (left.ReminderOffsetsMinutesBefore ?? []).SequenceEqual(right.ReminderOffsetsMinutesBefore ?? []) &&
        CalendarTemporalEquality.AreEqual(left.Temporal, right.Temporal, cancellationToken);

    private static long CalendarProjectionCharacters(CalendarEvent calendarEvent) =>
        (long)calendarEvent.Id.Length + (calendarEvent.ExternalUid?.Length ?? 0) + calendarEvent.Summary.Length +
        (calendarEvent.Location?.Length ?? 0) + (calendarEvent.OrganizerEmail?.Length ?? 0) +
        calendarEvent.AttendeeEmails.Sum(address => (long)address.Length) + (calendarEvent.RecurrenceRule?.Length ?? 0) +
        (calendarEvent.TimeZoneId?.Length ?? 0) + (calendarEvent.AvailabilityStatus?.Length ?? 0) +
        (calendarEvent.RecurrenceParentId?.Length ?? 0) + (calendarEvent.RecurrenceExceptionKind?.Length ?? 0) +
        (calendarEvent.SourceAccountId?.Length ?? 0) + (calendarEvent.ReminderOffsetsMinutesBefore?.Count ?? 0) * 4L +
        CalendarTemporalProjectionCharacters(calendarEvent.Temporal);

    private static long CalendarTemporalProjectionCharacters(CalendarTemporalMetadata? temporal) => temporal is null ? 0 :
        256L + (temporal.Start.TimeZoneId?.Length ?? 0) + (temporal.End?.TimeZoneId?.Length ?? 0) +
        (temporal.RecurrenceId?.TimeZoneId?.Length ?? 0) +
        temporal.TimeZones.Sum(zone => 64L + zone.SourceScope.Length + zone.TimeZoneId.Length + zone.ComponentText.Length) +
        temporal.RecurrenceDates.Sum(value => 64L + (value.TimeZoneId?.Length ?? 0)) +
        temporal.ExclusionDates.Sum(value => 64L + (value.TimeZoneId?.Length ?? 0));
}
