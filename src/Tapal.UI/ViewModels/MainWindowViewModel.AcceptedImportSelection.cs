using Avalonia.Platform.Storage;

namespace Tapal.App.ViewModels;

internal enum MailImportPickerNotice
{
    Cancelled,
    AmbiguousSelection,
    UnreadableFile,
    NonLocalFolder,
    Unavailable,
    CleanupIncomplete,
    BusyFileSelection,
    BusySourceSelection
}

public sealed partial class MainWindowViewModel
{
    private AcceptedImportFile? pendingImportFile;
    private long mailImportSourceGeneration;
    private long mailImportPickerGeneration;
    private long mailImportStatusChangeVersion;
    private long mailImportOperationPresentationVersion;

    partial void OnMailImportStatusChanged(string value) =>
        Interlocked.Increment(ref mailImportStatusChangeVersion);

    // A source change owns its actual generation before any observable callback.
    // Picker and run identity additionally guard writes; a newer picker alone
    // does not revoke this selected source's generation-only summary notice.
    private sealed class MailImportSourceSelectionIntent(MainWindowViewModel owner)
    {
        internal long SourceGeneration { get; private set; } =
            Interlocked.Read(ref owner.mailImportSourceGeneration);
        private readonly long pickerGeneration = Interlocked.Read(ref owner.mailImportPickerGeneration);
        private readonly long operationVersion = Interlocked.Read(ref owner.mailImportOperationPresentationVersion);
        private readonly long calendarOperationRevision = Interlocked.Read(ref owner.calendarImportOperationRevision);
        internal CancellationTokenSource? Operation { get; } = owner.activeMailImportCts;
        internal AcceptedImportFile? PendingFile { get; } = owner.pendingImportFile;
        internal bool SummaryNotificationAttempted { get; set; }
        internal bool OwnsSourceGeneration => !owner.disposed &&
            SourceGeneration == Interlocked.Read(ref owner.mailImportSourceGeneration);
        internal bool IsCurrent => OwnsSourceGeneration &&
            pickerGeneration == Interlocked.Read(ref owner.mailImportPickerGeneration) &&
            operationVersion == Interlocked.Read(ref owner.mailImportOperationPresentationVersion) &&
            calendarOperationRevision == Interlocked.Read(ref owner.calendarImportOperationRevision) &&
            ReferenceEquals(owner.activeMailImportCts, Operation);

        internal bool TryAdvanceGeneration()
        {
            if (!IsCurrent) return false;
            var previous = SourceGeneration;
            var next = unchecked(previous + 1);
            if (Interlocked.CompareExchange(ref owner.mailImportSourceGeneration, next, previous) != previous)
                return false;
            SourceGeneration = next;
            SummaryNotificationAttempted = false;
            return true;
        }
    }

    // One captured picker presentation, retained by its original event args.
    // This owns only informational stores; it grants no source or cleanup right.
    internal sealed class MailImportPickerPresentation
    {
        private readonly MainWindowViewModel owner;
        private readonly MailImportSourcePickerKind kind;
        private readonly MailImportSourceSelectionIntent source;
        private readonly long refreshIntent;
        private long statusVersion;
        private long headlineVersion;

        internal MailImportPickerPresentation(MainWindowViewModel owner, MailImportSourcePickerKind kind)
        {
            this.owner = owner;
            this.kind = kind;
            source = new MailImportSourceSelectionIntent(owner);
            statusVersion = Interlocked.Read(ref owner.mailImportStatusChangeVersion);
            headlineVersion = Interlocked.Read(ref owner.forwardStatusAssignmentVersion);
            refreshIntent = Interlocked.Read(ref owner.explicitMailRefreshHeadlineIntentRevision);
        }

        internal void PublishPrompt() => PublishHeadline(kind == MailImportSourcePickerKind.File
            ? "Choose an import file" : "Choose a local import folder");

        internal void PublishStatus(string status, string headline) =>
            owner.PublishMailImportSourceNotice(source, status, headline,
                statusVersion, headlineVersion, refreshIntent, this);

        internal void PublishHeadline(string headline)
        {
            var originalStatus = statusVersion;
            var originalHeadline = headlineVersion;
            _ = owner.SetStatusText(headline, assignment => source.IsCurrent &&
                Interlocked.Read(ref owner.mailImportStatusChangeVersion) == originalStatus &&
                Interlocked.Read(ref owner.explicitMailRefreshHeadlineIntentRevision) == refreshIntent &&
                assignment == unchecked(originalHeadline + 1), this);
        }

        // These are called only by the original actual stores, before their
        // post-store notifications. No callback/newest counter is sampled.
        internal void RecordStatusStored(long assignment)
        {
            if (assignment == unchecked(statusVersion + 1)) statusVersion = assignment;
        }
        internal void RecordHeadlineStored(long assignment)
        {
            if (assignment == unchecked(headlineVersion + 1)) headlineVersion = assignment;
        }
    }

    internal void ReportMailImportPickerNotice(MailImportPickerNotice notice,
        MailImportSourcePickerKind kind, MailImportPickerPresentation? presentation)
    {
        var sourceKind = kind == MailImportSourcePickerKind.File ? "file" : "folder";
        (string? Status, string Headline) message = notice switch
        {
            MailImportPickerNotice.Cancelled => (null, "Import source selection cancelled"),
            MailImportPickerNotice.AmbiguousSelection =>
                ("The picker returned an ambiguous selection. Choose one import source and try again; no import was started.", "Import selection needs review"),
            MailImportPickerNotice.UnreadableFile =>
                ("The selected item is not a readable file. No import was started.", "Import file held"),
            MailImportPickerNotice.NonLocalFolder =>
                ("The selected folder has no local path. This folder import route is held; no import was started.", "Import folder held"),
            MailImportPickerNotice.Unavailable =>
                ($"The system {sourceKind} picker is unavailable. Paste a local path instead; provider mailboxes and source applications will not be changed.", $"Import {sourceKind} picker unavailable"),
            MailImportPickerNotice.CleanupIncomplete =>
                ("Selected-file access cleanup was incomplete. Review the current import selection before continuing.", "Import source cleanup needs review"),
            MailImportPickerNotice.BusyFileSelection =>
                ("Finish the active import or rollback before choosing another file. No new source was selected.", "Import file selection held"),
            MailImportPickerNotice.BusySourceSelection =>
                ("Finish the active import or rollback before choosing another source. No new source was selected.", "Import source selection held"),
            _ => throw new ArgumentOutOfRangeException(nameof(notice))
        };
        if (presentation is null)
        {
            // Existing public/default source callers keep their original stores.
            if (message.Status is not null) MailImportStatus = message.Status;
            StatusText = message.Headline;
        }
        else if (message.Status is not null)
            presentation.PublishStatus(message.Status, message.Headline);
        else presentation.PublishHeadline(message.Headline);
        if (notice == MailImportPickerNotice.Unavailable)
            AddAudit("TAPAL", "Local import picker unavailable", $"Local {sourceKind}; private detail omitted");
    }

    public string MailImportPath
    {
        get => mailImportPath;
        set => TrySetMailImportPath(value, new MailImportSourceSelectionIntent(this), retirePendingFile: true);
    }

    private bool TrySetMailImportPath(string value, MailImportSourceSelectionIntent intent,
        bool retirePendingFile)
    {
        if (!intent.IsCurrent) return false;
        if (string.Equals(mailImportPath, value, StringComparison.Ordinal)) return true;
        if (!intent.TryAdvanceGeneration()) return false;
        Exception? firstFailure = null;
        try
        {
            if (!intent.IsCurrent) return false;
            OnPropertyChanging(nameof(MailImportPath));
            if (!intent.IsCurrent) return false;
            mailImportPath = value;
            ApplyMailImportPathChange(intent, retirePendingFile);
            // The path was stored under this source generation. A picker/run
            // change alone cannot make its value-only notification untruthful.
            if (!intent.OwnsSourceGeneration) return false;
            OnPropertyChanged(nameof(MailImportPath));
            return intent.IsCurrent;
        }
        catch (Exception error) { firstFailure = error; throw; }
        finally { NotifyMailImportReviewSummary(intent, firstFailure); }
    }

    private void NotifyMailImportReviewSummary(MailImportSourceSelectionIntent intent, Exception? firstFailure)
    {
        if (!intent.OwnsSourceGeneration || intent.SummaryNotificationAttempted) return;
        intent.SummaryNotificationAttempted = true;
        try { OnPropertyChanged(nameof(MailImportReviewSummary)); }
        catch (Exception) when (firstFailure is not null)
        {
            // FIRST is already propagating. Do not replace it, retry this event,
            // or claim that the rest of a failing multicast dispatch completed.
        }
    }

    private bool TrySetMailImportSourceStatus(string value, MailImportSourceSelectionIntent intent,
        MailImportPickerPresentation? pickerPresentation = null)
    {
        if (!intent.IsCurrent) return false;
        var previous = Interlocked.Read(ref mailImportStatusChangeVersion);
        var changed = !string.Equals(MailImportStatus, value, StringComparison.Ordinal);
        if (changed)
        {
            OnPropertyChanging(nameof(MailImportStatus));
            if (!intent.IsCurrent || Interlocked.Read(ref mailImportStatusChangeVersion) != previous)
                return false;
            mailImportStatus = value;
            OnMailImportStatusChanged(value);
            pickerPresentation?.RecordStatusStored(unchecked(previous + 1));
            OnPropertyChanged(nameof(MailImportStatus));
        }
        return intent.IsCurrent &&
            Interlocked.Read(ref mailImportStatusChangeVersion) == unchecked(previous + (changed ? 1 : 0)) &&
            string.Equals(MailImportStatus, value, StringComparison.Ordinal);
    }

    private void PublishMailImportSourceNotice(MailImportSourceSelectionIntent intent,
        string status, string headline, long? expectedStatusVersion = null,
        long? expectedHeadlineVersion = null, long? expectedRefreshIntent = null,
        MailImportPickerPresentation? pickerPresentation = null)
    {
        var headlineVersion = expectedHeadlineVersion ??
            Interlocked.Read(ref forwardStatusAssignmentVersion);
        if (expectedStatusVersion.HasValue &&
            Interlocked.Read(ref mailImportStatusChangeVersion) != expectedStatusVersion.Value) return;
        if (!TrySetMailImportSourceStatus(status, intent, pickerPresentation)) return;
        var statusVersion = Interlocked.Read(ref mailImportStatusChangeVersion);
        if (!intent.IsCurrent || Interlocked.Read(ref forwardStatusAssignmentVersion) != headlineVersion ||
            (expectedRefreshIntent.HasValue &&
             Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision) != expectedRefreshIntent.Value))
            return;
        _ = SetStatusText(headline, assignment => intent.IsCurrent &&
            Interlocked.Read(ref mailImportStatusChangeVersion) == statusVersion &&
            string.Equals(MailImportStatus, status, StringComparison.Ordinal) &&
            (!expectedHeadlineVersion.HasValue || assignment == unchecked(headlineVersion + 1)) &&
            (!expectedRefreshIntent.HasValue ||
             Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision) == expectedRefreshIntent.Value),
            pickerPresentation);
    }

    // A native picker request and its selected source have separate lifetimes.
    // Canceling a newer picker does not revoke a previously accepted file, but
    // a typed edit or a second picker invalidates a late callback.
    private (long Picker, long Source) CaptureMailImportPickerTicket() =>
        (Interlocked.Increment(ref mailImportPickerGeneration), Interlocked.Read(ref mailImportSourceGeneration));

    public bool IsCurrentMailImportPickerTicket(long pickerGeneration, long sourceGeneration) =>
        !disposed && pickerGeneration == Interlocked.Read(ref mailImportPickerGeneration) &&
        sourceGeneration == Interlocked.Read(ref mailImportSourceGeneration);

    private void ApplyMailImportPathChange(MailImportSourceSelectionIntent intent, bool retirePendingFile)
    {
        InvalidateThunderbirdExternalRootReview();
        if (!intent.IsCurrent) return;
        if (retirePendingFile && !RetirePendingImportFile(reportCleanupFailure: true, intent: intent)) return;
        if (!intent.IsCurrent) return;
        if (intent.Operation is not null)
        {
            PublishMailImportSourceNotice(intent,
                "The active import continues from its captured source. The edited path is for a later import.",
                "Next import source changed");
        }
    }

    private bool RetirePendingImportFile(bool reportCleanupFailure,
        MailImportSourceSelectionIntent? intent = null)
    {
        AcceptedImportFile? previous;
        if (intent is null)
            previous = Interlocked.Exchange(ref pendingImportFile, null);
        else
        {
            if (!intent.IsCurrent) return false;
            previous = Interlocked.CompareExchange(ref pendingImportFile, null, intent.PendingFile);
            if (!ReferenceEquals(previous, intent.PendingFile)) return false;
        }
        if (previous is null) return true;
        try
        {
            previous.Dispose();
            return true;
        }
        catch (Exception cleanupFailure)
        {
            // Original callers keep their existing cleanup classification. The
            // selected-source route must not replace a failed Dispose with a
            // later audit/status callback failure, or borrow a newer selection.
            try
            {
                AddAudit("TAPAL", "Selected import file grant cleanup uncertain", "Private detail omitted");
                if (reportCleanupFailure)
                {
                    const string status = "The previous selected file grant could not be confirmed closed. No import was started from it. Review this source before continuing.";
                    if (intent is not null)
                        PublishMailImportSourceNotice(intent, status, "Import file cleanup needs review");
                    else if (!disposed)
                    {
                        MailImportStatus = status;
                        StatusText = "Import file cleanup needs review";
                    }
                }
            }
            catch (Exception) when (intent is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
            return false;
        }
    }

    private static void ReleaseUnselectedImportGrant(IStorageItem item)
    {
        try { item.Dispose(); }
        catch { /* The caller's newer selection and status remain authoritative. */ }
    }

    private static bool IsAcceptedImportFileSourceFailure(Exception error) =>
        error is NotSupportedException or ArgumentException or InvalidOperationException or
            System.Security.SecurityException;

    // This method consumes the caller's exact file grant in every outcome.
    // The picker must exclude this same object from its remaining-item cleanup.
    public void ApplyAcceptedImportFileSelection(
        IStorageFile file, long pickerGeneration, long sourceGeneration)
        => ApplyAcceptedImportFileSelection(file, pickerGeneration, sourceGeneration, null);

    internal void ApplyAcceptedImportFileSelection(
        IStorageFile file, long pickerGeneration, long sourceGeneration,
        MailImportPickerPresentation? pickerPresentation)
    {
        ArgumentNullException.ThrowIfNull(file);
        var ownsFile = true;
        try
        {
            if (!IsCurrentMailImportPickerTicket(pickerGeneration, sourceGeneration)) return;
            if (IsMailImportRunning || IsMailImportRollbackRunning || IsCalendarImportRunning)
            {
                ReportMailImportPickerNotice(MailImportPickerNotice.BusyFileSelection,
                    MailImportSourcePickerKind.File, pickerPresentation);
                return;
            }
            var intent = new MailImportSourceSelectionIntent(this);
            if (!RetirePendingImportFile(reportCleanupFailure: true, intent: intent) || !intent.IsCurrent) return;

            // Keep this exact owner's actual path generation across callbacks.
            // Do not increment from whatever newer source a path observer left.
            if (!TrySetMailImportPath(string.Empty, intent, retirePendingFile: false) ||
                !intent.TryAdvanceGeneration()) return;
            var acceptedGeneration = intent.SourceGeneration;
            Exception? sourceFailure = null;
            try { if (intent.IsCurrent) InvalidateThunderbirdExternalRootReview(); }
            catch (Exception error) { sourceFailure = error; throw; }
            finally { NotifyMailImportReviewSummary(intent, sourceFailure); }
            if (!intent.IsCurrent) return;
            AcceptedImportFile accepted;
            try
            {
                // Constructor owns/disposes rejected grants as well.
                ownsFile = false;
                accepted = new AcceptedImportFile(file, acceptedGeneration);
            }
            catch (ArgumentException error)
            {
                try { PublishMailImportSourceNotice(intent,
                    "The selected import file name is unsupported or unsafe. Choose a supported mail or contact export.",
                    "Import file held"); }
                catch (Exception) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw(); }
                return;
            }
            catch (NotSupportedException error)
            {
                try { PublishMailImportSourceNotice(intent,
                    "The selected import file type is unsupported. Choose EML, MBOX or vCard, or use the separate Apple Mail folder action.",
                    "Import file type held"); }
                catch (Exception) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw(); }
                return;
            }
            catch (Exception error)
            {
                try { PublishMailImportSourceNotice(intent,
                    "The selected import file could not be retained. Choose it again before importing.",
                    "Import file selection failed"); }
                catch (Exception) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw(); }
                return;
            }

            if (!intent.IsCurrent)
            {
                try { accepted.Dispose(); }
                catch (Exception) { AddAudit("TAPAL", "Stale import file grant cleanup uncertain", "Private detail omitted"); }
                return;
            }

            pendingImportFile = accepted;
            var status = accepted.Format switch
            {
                AcceptedImportFileFormat.Eml => "Selected an EML file. Choose Import EML to read this exact selected file.",
                AcceptedImportFileFormat.VCard => "Selected a vCard file. Choose Import vCard to read this exact selected file.",
                AcceptedImportFileFormat.Mbox => "Selected an MBOX file, but this picker-stream route needs durable source provenance before import. Use an explicitly typed local path for MBOX for now.",
                _ => "Selected import file needs review."
            };
            PublishMailImportSourceNotice(intent, status, accepted.Format == AcceptedImportFileFormat.Mbox
                ? "Selected MBOX held for provenance" : "Import file selected");
            if (!intent.IsCurrent) return;
            AddAudit("User", "Import file selected", $"{accepted.Format}; file name omitted");
        }
        finally
        {
            if (ownsFile) ReleaseUnselectedImportGrant(file);
        }
    }
}
