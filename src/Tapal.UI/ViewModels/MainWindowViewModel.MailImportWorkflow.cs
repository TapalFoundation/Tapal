using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Ai;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Mime;
using Tapal.Core.Product;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Release;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // A durable run can finish after the user has edited the next source.
    // Keep its acknowledged counts and audit trail, but never let its progress
    // or refresh cleanup reclaim the newer selection's visible status.
    private sealed partial class MailImportRunPresentation(
        MainWindowViewModel owner, CancellationTokenSource operation, long sourceGeneration,
        long headlineRefreshIntent, string? capturedSourceKindKey = null, string? capturedSourceLabel = null)
    {
        internal MainWindowViewModel Owner => owner;
        internal CancellationTokenSource Operation => operation;
        internal string CapturedSourceKindKey { get; } = capturedSourceKindKey ?? string.Empty;
        internal string CapturedSourceLabel { get; } = capturedSourceLabel ?? string.Empty;
        internal string CapturedDestinationAccountId { get; } = ImportedMailAccountId;
        internal string CapturedDestinationFolderId { get; } = ImportedMailFolderId;
        internal string CapturedDestinationCaptionKey { get; } = "mail.import.eml.destination";
        internal string? RunStatus { get; private set; }
        private bool reviewSourceCaptureAttempted;
        private string? capturedReviewSourceKind;
        private string? capturedReviewSourceContext;

        // Reserve this run's one actual reset BEFORE Clear can notify an
        // observer. Neither a matching kind nor an empty collection may borrow
        // a newer reset's context after reentry, failure or source revocation.
        internal void ResetReviewSourceContext(string sourceKind)
        {
            if (reviewSourceCaptureAttempted)
                throw new InvalidOperationException("The import run review reset was already reserved.");
            reviewSourceCaptureAttempted = true;
            if (!IsCurrent) return;
            var nextContext =
                $"Result from the captured {sourceKind} source at the time of that run. The current source field may differ.";
            capturedReviewSourceKind = sourceKind;
            capturedReviewSourceContext = nextContext;
            owner.mailImportReviewResetOwner = this;
            var clearCompleted = false;
            try
            {
                MutateReviewItems(item: null);
                clearCompleted = true;
            }
            finally
            {
                // Keep old metadata if Clear failed before mutation. A callback
                // failure after mutation can bind the empty collection only to
                // this still-current original reset. Pure checks/scalar writes
                // introduce no later notification that could replace FIRST.
                if (IsCurrent && ReferenceEquals(owner.mailImportReviewResetOwner, this) &&
                    ReferenceEquals(capturedReviewSourceContext, nextContext) &&
                    (clearCompleted || owner.MailImportReviewItems.Count == 0))
                {
                    owner.mailImportReviewSourceGeneration = sourceGeneration;
                    owner.mailImportReviewSourceKind = sourceKind;
                    owner.mailImportReviewSourceContext = nextContext;
                }
            }
        }

        private bool OwnsReviewSourceContext() => IsCurrent &&
            ReferenceEquals(owner.mailImportReviewResetOwner, this) &&
            capturedReviewSourceKind is not null && capturedReviewSourceContext is not null &&
            owner.mailImportReviewSourceGeneration == sourceGeneration &&
            string.Equals(owner.mailImportReviewSourceKind, capturedReviewSourceKind, StringComparison.Ordinal) &&
            ReferenceEquals(owner.mailImportReviewSourceContext, capturedReviewSourceContext);

        internal void AddReviewItem(string severity, string source, string title,
            string detail, string nextStep)
        {
            if (capturedReviewSourceContext is not { } context ||
                !OwnsReviewSourceContext()) return;
            var item = new MailImportReviewItemViewModel(
                severity, source, title, detail, nextStep, context);
            if (!OwnsReviewSourceContext()) return;
            // The terminal row already carries the original context. Later
            // notification recovery never undoes it or retags a newer source.
            MutateReviewItems(item);
        }

        private void MutateReviewItems(MailImportReviewItemViewModel? item)
        {
            var items = owner.MailImportReviewItems;
            var originalCount = items.Count;
            var notificationRevision = Interlocked.Read(ref owner.mailImportReviewNotificationRevision);
            Exception? firstFailure = null;
            try
            {
                if (item is null) items.Clear();
                else items.Add(item);
            }
            catch (Exception error) { firstFailure = error; }
            if (firstFailure is null) return;

            // Count/Item[] can throw after the row mutation but before the
            // actual collection handler enters. Recover only this still-owned
            // effect, once, through the same finite getter notices. A normal or
            // nested notice entry already owns its notices and is not replayed.
            try
            {
                // Eligibility and effect inspection are also best effort. An
                // exposed external mutation may change Count/indexed access;
                // it must not replace the original collection-observer failure.
                if (!owner.disposed && ReferenceEquals(items, owner.MailImportReviewItems) &&
                    Interlocked.Read(ref owner.mailImportReviewNotificationRevision) == notificationRevision)
                {
                    var originalEffectRemains = item is null
                        ? originalCount > 0 && items.Count == 0
                        : items.Count == originalCount + 1 && ReferenceEquals(items[originalCount], item);
                    if (originalEffectRemains)
                        owner.NotifyMailImportReviewItemsStateChanged();
                }
            }
            catch (Exception error) { firstFailure ??= error; }
            // The collection observer's original raw failure precedes every
            // recovery notice. No rollback or completed multicast is claimed.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }

        internal bool IsCurrent => !owner.disposed &&
            ReferenceEquals(owner.activeMailImportCts, operation) &&
            Interlocked.Read(ref owner.mailImportSourceGeneration) == sourceGeneration;

        internal bool MayPublishHeadline => IsCurrent &&
            Interlocked.Read(ref owner.explicitMailRefreshHeadlineIntentRevision) == headlineRefreshIntent;

        internal void SetStatus(string status)
        {
            RunStatus = status;
            if (IsCurrent) owner.MailImportStatus = status;
        }

        internal void AppendStatus(string suffix) => SetStatus((RunStatus ?? string.Empty) + suffix);

        internal void SetHeadline(string headline)
        {
            // The import result remains visible in MailImportStatus. The shared
            // headline can belong to a newer explicit mailbox Refresh.
            _ = owner.SetStatusText(headline, _ => MayPublishHeadline);
        }

        internal void RestoreAfterRefresh()
        {
            // MailImportStatus belongs to this import run. The shared headline
            // may now belong to an independent user Mail refresh, even when
            // this import's source and cancellation token remain current.
            var status = RunStatus;
            if (status is not null && IsCurrent)
            {
                try { owner.MailImportStatus = status; }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Import refresh status presentation failed: {exception.GetType().Name}");
                }
            }
        }
    }

    private async Task InterruptImportRunAsync(ImportRunHandle? handle)
    {
        if (handle is not null && activeMailImportProgress is not null)
        {
            await CheckpointImportRunAsync(
                handle,
                activeMailImportProgress,
                CancellationToken.None,
                force: true);
        }

        if (handle is not null && !await importRunOutcomeStore.InterruptAsync(
                handle,
                DateTimeOffset.UtcNow,
                CancellationToken.None))
        {
            AddAudit(
                "TAPAL",
                "Interrupted import state unavailable",
                $"{ImportRunKindLabel(handle.Kind)} interruption could not be saved; source details omitted");
        }

        await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
        await RefreshMailImportRollbackAsync(CancellationToken.None);
    }

    private async Task RefreshMailImportRollbackAsync(CancellationToken cancellationToken)
    {
        latestMailImportRollback = await localImportRollbackService.GetLatestPreviewAsync(cancellationToken);
        if (latestMailImportRollback is null)
        {
            IsMailImportRollbackConfirmationOpen = false;
        }

        NotifyMailImportRollbackStateChanged();
    }

    private void NotifyMailImportRollbackStateChanged() => NotifyMailImportRollbackStateChanged(null);

    private void NotifyMailImportRollbackStateChanged(Func<bool>? continuation,
        Innvt.Framework.Avalonia.Presentation.PresentationCleanup? completion = null)
    {
        bool Notify(Action notification)
        {
            if (completion is null)
            {
                if (continuation is not null && !continuation()) return false;
                notification();
            }
            else
            {
                completion.Attempt(() =>
                {
                    if (continuation is null || continuation()) notification();
                });
            }
            return true;
        }

        if (!Notify(() => OnPropertyChanged(nameof(HasMailImportRollback)))) return;
        if (!Notify(() => OnPropertyChanged(nameof(CanRequestMailImportRollback)))) return;
        if (!Notify(() => OnPropertyChanged(nameof(CanConfirmMailImportRollback)))) return;
        if (!Notify(() => OnPropertyChanged(nameof(MailImportRollbackSummary)))) return;
        if (!Notify(() => OnPropertyChanged(nameof(MailImportRollbackConfirmationDetail)))) return;
        if (!Notify(() => RequestMailImportRollbackCommand.NotifyCanExecuteChanged())) return;
        _ = Notify(() => ConfirmMailImportRollbackCommand.NotifyCanExecuteChanged());
    }

    [RelayCommand(CanExecute = nameof(CanRequestMailImportRollback))]
    private void RequestMailImportRollback()
    {
        if (!CanRequestMailImportRollback)
        {
            return;
        }

        IsMailImportRollbackConfirmationOpen = true;
        StatusText = latestMailImportRollback?.IsClosureOnly == true
            ? "Review import completion receipt"
            : "Review local import rollback";
    }

    [RelayCommand]
    private void CancelMailImportRollback()
    {
        IsMailImportRollbackConfirmationOpen = false;
        StatusText = "Import rollback cancelled";
    }

    [RelayCommand(CanExecute = nameof(CanConfirmMailImportRollback))]
    private async Task ConfirmMailImportRollbackAsync()
    {
        if (!AllowsAppEffect(TapalAppEffect.ImportOrCleanup)) return;
        if (!CanConfirmMailImportRollback || latestMailImportRollback is null)
        {
            return;
        }

        var runFingerprint = latestMailImportRollback.RunFingerprint;
        var closureOnly = latestMailImportRollback.IsClosureOnly;
        IsMailImportRollbackRunning = true;
        IsMailImportRollbackConfirmationOpen = false;
        MailImportStatus = closureOnly
            ? "Saving the previous review's completion receipt; no items will be removed again..."
            : "Verifying imported items for rollback; changed or unverified items will be kept...";
        StatusText = closureOnly ? "Closing import review" : "Processing local import rollback";
        Exception? rollbackFailure = null;
        try
        {
            var result = await localImportRollbackService.RollbackAsync(
                runFingerprint,
                CancellationToken.None,
                closureOnly);
            MailImportStatus = closureOnly
                ? "The previous import review is now closed. No items were removed by this completion step."
                :
                $"Removed {result.RemovedCount.ToString(CultureInfo.InvariantCulture)} rollback-owned local item(s); " +
                $"{result.AlreadyMissingCount.ToString(CultureInfo.InvariantCulture)} were already absent; " +
                $"preserved {result.PreservedChangedCount.ToString(CultureInfo.InvariantCulture)} changed item(s). " +
                $"Kept {CountPhrase(result.PreservedUnverifiedMessageCount, "unverified message entry", "unverified message entries")}, " +
                $"{CountPhrase(result.PreservedUnverifiedContactCount, "unverified contact entry", "unverified contact entries")} and " +
                $"{CountPhrase(result.PreservedUnverifiedIdentityCount, "unverified identity entry", "unverified identity entries")} without removal. " +
                "Entries without verified ownership or whose content cannot be verified within current limits remain local. " +
                "The import source and provider accounts were not changed. Re-import the source to restore removed local items.";
            var completedStatus = closureOnly
                ? "Import review closed"
                : result.PreservedCount > 0
                ? "Import rollback processed with preserved items"
                : "Import rollback complete";
            AddAudit(
                "User",
                closureOnly ? "Import review completion saved" : "Local import rollback processed",
                closureOnly
                    ? "Saved the prior review's completion receipt; no item removal repeated; private ids omitted"
                    : $"Removed {result.RemovedCount.ToString(CultureInfo.InvariantCulture)} owned item(s), including {result.MessageCount.ToString(CultureInfo.InvariantCulture)} verified message(s); preserved {result.PreservedChangedCount.ToString(CultureInfo.InvariantCulture)} changed item(s); kept {result.PreservedUnverifiedMessageCount.ToString(CultureInfo.InvariantCulture)} unverified message, {result.PreservedUnverifiedContactCount.ToString(CultureInfo.InvariantCulture)} unverified contact and {result.PreservedUnverifiedIdentityCount.ToString(CultureInfo.InvariantCulture)} unverified identity entries; private ids omitted");
            var contactsReloaded = await LoadContactsAsync(CancellationToken.None);
            await LoadMailRulesAsync(CancellationToken.None);
            var configuredAccounts = await accountConfigurationStore.ListAsync(CancellationToken.None);
            var localAccounts = await queryService.ListAccountsAsync(CancellationToken.None);
            var localIdentityProfiles = await localIdentityStore.ListAsync(CancellationToken.None);
            RebuildComposerIdentities(configuredAccounts, localAccounts, localIdentityProfiles);
            await ReloadAccountsAsync(CancellationToken.None);
            StatusText = contactsReloaded
                ? completedStatus
                : $"{completedStatus}; refresh Contacts";
        }
        catch (OperationCanceledException exception)
        {
            rollbackFailure = exception;
            throw;
        }
        catch (Exception exception)
        {
            rollbackFailure = exception;
            MailImportStatus = $"Import rollback needs attention: {DescribeStartupFailure(exception)}";
            StatusText = "Import rollback needs attention";
            AddAudit("TAPAL", "Local import rollback failed", "Private error detail omitted");
        }
        finally
        {
            IsMailImportRollbackRunning = false;
            if (rollbackFailure is not null)
            {
                // Earlier per-item transactions may already have committed.
                // Refresh displayed mail without retrying rollback or replacing
                // its primary error/cancellation with a secondary refresh error.
                var rollbackStatus = MailImportStatus;
                var rollbackStatusText = StatusText;
                try { await ReloadAccountsAsync(CancellationToken.None); }
                catch (Exception)
                {
                    AddAudit("TAPAL", "Mailbox refresh after rollback failed", "Private error detail omitted");
                }
                finally
                {
                    MailImportStatus = rollbackStatus;
                    StatusText = rollbackStatusText;
                }
            }
            try { await RefreshMailImportRollbackAsync(CancellationToken.None); }
            catch (Exception) when (rollbackFailure is not null)
            {
                AddAudit("TAPAL", "Rollback preview refresh failed", "Primary rollback error retained; private details omitted");
            }
        }
    }

    private bool TryTakeAcceptedImportForRun(AcceptedImportFile selected,
        AcceptedImportFileFormat format, out ActiveAcceptedImportFile? active)
    {
        active = null;
        if (selected.Format != format)
        {
            MailImportStatus = "The selected file belongs to a different import format. Choose its matching import action.";
            StatusText = "Choose matching import";
            return false;
        }
        if (!ReferenceEquals(pendingImportFile, selected))
        {
            MailImportStatus = "The selected import file changed. Choose the file again before importing.";
            StatusText = "Import source changed";
            return false;
        }

        // Transfer ownership synchronously before any await. A later source
        // selection can retire pending grants without closing this run's stream.
        pendingImportFile = null;
        AcceptedImportFileTakeResult result;
        try
        {
            result = selected.TryTake(mailImportSourceGeneration, format, out active);
        }
        catch (Exception)
        {
            MailImportStatus = "The selected import file could not be opened for this run. Choose it again.";
            StatusText = "Import file unavailable";
            AddAudit("TAPAL", "Selected import file transfer failed", "Private source details omitted");
            return false;
        }
        if (result == AcceptedImportFileTakeResult.Ready && active is not null) return true;
        MailImportStatus = result switch
        {
            AcceptedImportFileTakeResult.IncompatibleFormat =>
                "The selected file belongs to a different import format. Choose its matching import action.",
            AcceptedImportFileTakeResult.StaleSelectionCleanupFailed =>
                "The selected import file changed and its grant could not be fully released. Choose the source again.",
            _ => "The selected import file is no longer current. Choose it again before importing."
        };
        StatusText = "Import source changed";
        if (result == AcceptedImportFileTakeResult.StaleSelectionCleanupFailed)
            AddAudit("TAPAL", "Stale import grant cleanup unavailable", "Private source details omitted");
        return false;
    }

    private bool HoldPickedFileForDifferentImport(string sourceKind)
    {
        var selected = pendingImportFile;
        if (selected is null) return false;
        var sourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var detail = $"A picker file is selected. The {sourceKind} action cannot use this selection. " +
            "Choose the matching file import action, or select a supported local source path.";
        var statusVersion = Interlocked.Read(ref mailImportStatusChangeVersion);
        var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        try { MailImportStatus = detail; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Debug.WriteLine($"Import source hold status presentation failed: {exception.GetType().Name}");
        }
        var statusAfter = Interlocked.Read(ref mailImportStatusChangeVersion);
        if (!disposed && ReferenceEquals(pendingImportFile, selected) &&
            Interlocked.Read(ref mailImportSourceGeneration) == sourceGeneration &&
            string.Equals(MailImportStatus, detail, StringComparison.Ordinal) &&
            (statusAfter == statusVersion || statusAfter == statusVersion + 1) &&
            Interlocked.Read(ref forwardStatusAssignmentVersion) == headlineVersion)
            StatusText = "Choose a matching import source";
        return true;
    }

    private void HoldPickedMboxFile()
    {
        var intent = new MailImportSourceSelectionIntent(this);
        var selected = intent.PendingFile;
        if (selected is null || !intent.IsCurrent) return;
        if (!ReferenceEquals(Interlocked.CompareExchange(ref pendingImportFile, null, selected), selected))
            return;

        // We now own this exact removed grant even if invalidation throws or
        // an observer selects another source. Retirement is not a UI decision.
        Exception? firstFailure = null;
        var propagateFailure = false;
        var sourceReserved = false;
        try
        {
            sourceReserved = intent.TryAdvanceGeneration();
            if (sourceReserved && intent.IsCurrent) InvalidateThunderbirdExternalRootReview();
        }
        catch (Exception error)
        {
            firstFailure = error;
            propagateFailure = true;
        }

        var cleanupUncertain = false;
        try { selected.Dispose(); }
        catch (Exception error)
        {
            cleanupUncertain = true;
            firstFailure ??= error;
            // Preserve the original nonfatal cleanup-uncertain held outcome.
            // A fatal cleanup failure still propagates after the exact attempt.
            if (error is OutOfMemoryException) propagateFailure = true;
            else
            {
                try
                {
                    Debug.WriteLine($"MBOX grant cleanup failed: {error.GetType().Name}");
                    AddAudit("TAPAL", "MBOX import grant cleanup unavailable", "Private source details omitted");
                }
                catch (Exception laterFailure)
                {
                    firstFailure ??= laterFailure;
                    propagateFailure = true;
                }
            }
        }

        // Do not replace an invalidation/audit failure with the ordinary held
        // notice. A newer selection owns its own status and pending grant.
        if (!propagateFailure && sourceReserved && intent.IsCurrent && pendingImportFile is null)
        {
            var detail = cleanupUncertain
                ? "The selected MBOX grant could not be confirmed closed. No import was started; review this source before continuing."
                : "A selected MBOX file cannot yet be imported from a picker grant because durable MBOX progress requires a verified local source path. Enter an existing local .mbox path or choose another import type.";
            var headline = cleanupUncertain ? "MBOX picker cleanup needs review" : "MBOX picker source held";
            try { PublishMailImportSourceNotice(intent, detail, headline); }
            catch (Exception error)
            {
                firstFailure ??= error;
                propagateFailure = true;
            }
        }
        if (propagateFailure && firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    [RelayCommand]
    private Task ImportEmlMessagesAsync() =>
        RunOwnedLocalImportAsync(ImportEmlMessagesCoreAsync);

    private async Task ImportEmlMessagesCoreAsync(LocalImportRun ownedRun)
    {
        if (!AllowsAppEffect(TapalAppEffect.ImportOrCleanup)) return;
        var selectedFile = pendingImportFile;
        if (selectedFile is not null && selectedFile.Format != AcceptedImportFileFormat.Eml)
        {
            MailImportStatus = "The selected file is not an EML source. Use its matching import action or choose a .eml file.";
            StatusText = "Choose an EML file";
            return;
        }
        var sourcePath = MailImportPath.Trim();
        if (selectedFile is null && string.IsNullOrWhiteSpace(sourcePath))
        {
            MailImportStatus = "Enter a local .eml file path or a folder containing .eml files before importing.";
            StatusText = "Enter an EML import path";
            return;
        }

        var runSourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var headlineRefreshIntent = Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision);
        if (!TryBeginMailImport(out var importOperation, ownedRun))
        {
            return;
        }
        if (selectedFile is not null &&
            Interlocked.Read(ref mailImportSourceGeneration) != runSourceGeneration)
        {
            EndMailImport(importOperation, ownedRun);
            return;
        }
        ActiveAcceptedImportFile? activeFile = null;
        if (selectedFile is not null &&
            !TryTakeAcceptedImportForRun(selectedFile, AcceptedImportFileFormat.Eml, out activeFile))
        {
            EndMailImport(importOperation, ownedRun);
            return;
        }

        var presentation = new MailImportRunPresentation(this, importOperation, runSourceGeneration, headlineRefreshIntent,
            capturedSourceKindKey: activeFile is null ? "mail.import.eml.source-kind.local-path" : "mail.import.eml.source-kind.eml-file",
            capturedSourceLabel: activeFile?.Name ?? sourcePath);
        AttachMailImportRunPresentation(presentation, ownedRun, presentsEml: true);

        CancellationToken cancellationToken = default;
        ImportRunHandle? importRun = null;
        var imported = 0;
        var duplicates = 0;
        var conflicts = 0;
        var skipped = 0;
        var processed = 0;
        var preservedLegacyCandidates = 0;
        var needsPartialImportRefresh = false;
        try
        {
            cancellationToken = importOperation.Token;
            PublishEmlImportPresentation(presentation);
            ResetMailImportReview(presentation, "EML");
            LocalImportPathSelection? selection = null;
            IReadOnlyList<string?> sources;
            if (activeFile is null)
            {
                presentation.SetStatus("Checking local EML sources...");
                selection = await LocalImportPathDiscovery.DiscoverAsync(sourcePath,
                    path => string.Equals(Path.GetExtension(path), ".eml", StringComparison.OrdinalIgnoreCase), cancellationToken);
                if (!selection.Discovery.IsComplete)
                {
                    presentation.RecordEmlSourceDiscoveryHeld();
                    ShowLocalSourceDiscoveryHold("EML", selection.Discovery, presentation);
                    return;
                }
                sources = selection.Discovery.Files.Select(path => (string?)path).ToArray();
            }
            else sources = new string?[] { null };
            if (sources.Count == 0)
            {
                presentation.RecordEmlEmptySourceSelection();
                presentation.SetStatus("No .eml files found at that path. Choose a single .eml file or a folder containing .eml files.");
                presentation.SetHeadline("No EML files found");
                return;
            }
            // Discovery holds/empty selection return before creating a durable run.
            presentation.SetStatus($"Importing {sources.Count.ToString(CultureInfo.InvariantCulture)} .eml file(s) into Imported Mail...");
            presentation.SetHeadline("Importing EML");
            importRun = await BeginImportRunAsync(ImportRunKind.Eml, requireDurableState: true);
            if (importRun is null)
                throw new IOException("The durable EML import record could not be created. No EML messages were written; check local storage before retrying.");
            await EnsureImportedMailAccountAsync(cancellationToken);

            foreach (var path in sources)
            {
                OwnedMimeImportDocument? document = null;
                try
                {
                    if (activeFile is not null)
                    {
                        // Borrow this exact one-shot native stream; the run's
                        // outer finally owns both stream and picker grant.
                        var source = await activeFile.OpenReadOnceAsync(cancellationToken);
                        document = await BoundedMimeInput.ReadEmlAsync(
                            source, MimeImportLimits.LocalFileDefault, cancellationToken, includeCleaningEvidence: true);
                    }
                    else
                    {
                        await using var source = RegularFileSource.OpenRead(
                            path!, MimeImportLimits.LocalFileDefault.MaximumRawBytes, cancellationToken, selection!.DirectoryLinks);
                        document = await BoundedMimeInput.ReadEmlAsync(
                            source, MimeImportLimits.LocalFileDefault, cancellationToken, includeCleaningEvidence: true);
                    }
                }
                catch (Exception exception) when (
                    (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ObjectDisposedException ||
                     (activeFile is not null && IsAcceptedImportFileSourceFailure(exception))) &&
                    exception is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform })
                {
                    document?.Dispose();
                    document = null;
                    cancellationToken.ThrowIfCancellationRequested();
                    skipped++;
                    presentation.RecordEmlCounts(processed, imported, duplicates, conflicts, skipped, preservedLegacyCandidates);
                    presentation.AddReviewItem("Skipped", "EML import", "Source could not be read completely",
                        "An EML file was unreadable, malformed or exceeded the current import limits. No message was written for this file.",
                        "Keep the source file and check its format, size and read permissions before retrying.");
                }
                catch
                {
                    document?.Dispose();
                    throw;
                }

                using (document)
                {
                    if (document is not null && !document.HasCompleteProjection)
                    {
                        skipped++;
                        presentation.RecordEmlCounts(processed, imported, duplicates, conflicts, skipped, preservedLegacyCandidates);
                        presentation.AddReviewItem("Skipped", "EML import", "Incomplete MIME projection",
                            string.Join("; ", document.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}").Distinct(StringComparer.Ordinal)),
                            "No message was written. Keep the original source and resolve these MIME diagnostics before importing it.");
                    }
                    else if (document is not null)
                    {
                        var identity = await LocalMimeImportIdentity.CreateAsync(document, ImportedMailAccountId,
                            LocalImportMessageIdFamily.Direct, LegacyMimeIdentityMode.BomAwareEml, cancellationToken);
                        using var write = await OwnedMimeImportWrite.CreateAsync(document, identity.CanonicalId,
                            ImportedMailAccountId, ImportedMailFolderId, DateTimeOffset.UnixEpoch,
                            identity.LegacyCandidateIds, importRun.RunFingerprint, DateTimeOffset.UtcNow, cancellationToken);
                        presentation.RecordEmlWriteAttempt();
                        var result = await localStore.ImportMessageBytesAsync(write.Request, cancellationToken);
                        presentation.RecordEmlRawReceipt(result);
                        preservedLegacyCandidates += result.PreservedLegacyCandidateCount;
                        switch (result.Disposition)
                        {
                            case LocalImportMessageWriteDisposition.Created:
                                imported++;
                                presentation.RecordEmlAcknowledgement(result, processed, imported, duplicates, conflicts, skipped, preservedLegacyCandidates);
                                break;
                            case LocalImportMessageWriteDisposition.Duplicate:
                                duplicates++;
                                presentation.RecordEmlAcknowledgement(result, processed, imported, duplicates, conflicts, skipped, preservedLegacyCandidates);
                                break;
                            case LocalImportMessageWriteDisposition.Conflict:
                            case LocalImportMessageWriteDisposition.Ambiguous:
                            case LocalImportMessageWriteDisposition.ContentUnavailable:
                                conflicts++;
                                presentation.RecordEmlAcknowledgement(result, processed, imported, duplicates, conflicts, skipped, preservedLegacyCandidates);
                                presentation.AddReviewItem("Review", "EML import", $"Message held: {result.Disposition}",
                                    result.Disposition switch
                                    {
                                        LocalImportMessageWriteDisposition.Ambiguous => "More than one existing local message matches the source, so no message was written.",
                                        LocalImportMessageWriteDisposition.ContentUnavailable => "Existing local content could not be completely verified, so no message was written.",
                                        _ => "The source conflicts with an existing local identity or content, so no message was written."
                                    },
                                    "Keep the original source and existing local mail for review; neither was overwritten.");
                                break;
                            default:
                                throw new InvalidOperationException("The store returned an unsupported byte import result.");
                        }
                        if (result.PreservedLegacyCandidateCount > 0)
                            presentation.AddReviewItem("Review", "EML legacy candidates", "Existing legacy mail preserved",
                                $"{result.PreservedLegacyCandidateCount.ToString(CultureInfo.InvariantCulture)} candidate observation(s) did not qualify as verified duplicates. Existing local mail was kept; a distinct byte-identified message may have been created. Repeated input files can count the same candidate again.",
                                "Review existing mail alongside the imported source before removing any apparent duplicates.");
                    }
                }
                processed++;
                var progress = new LocalImportProgress(processed, imported, duplicates, conflicts, skipped)
                    { SourceSkippedCount = skipped };
                activeMailImportProgress = progress;
                presentation.RecordEmlProgress(progress, preservedLegacyCandidates);
                var publishProgress = ShouldPublishImportProgress(progress);
                if (publishProgress)
                {
                    PublishEmlImportPresentation(presentation);
                    bool checkpointSaved;
                    try
                    {
                        checkpointSaved = await importRunOutcomeStore.CheckpointAsync(importRun, imported, skipped + duplicates,
                            skipped + conflicts + preservedLegacyCandidates, DateTimeOffset.UtcNow, cancellationToken);
                        presentation.RecordEmlCheckpointReceipt(checkpointSaved);
                    }
                    catch (Exception)
                    {
                        presentation.RecordEmlCheckpointFailure();
                        throw;
                    }
                    if (!checkpointSaved)
                        AddAudit("TAPAL", "EML import checkpoint unavailable", "Confirmed local changes remain; private details omitted");
                }
            }

            try { await RefreshImportedMailFolderCountsAsync(cancellationToken); }
            catch (Exception) { presentation.RecordEmlRefreshFailure(); throw; }
            try
            {
                await ReloadAccountsAsync(cancellationToken,
                    mayPublishHeadline: () => presentation.MayPublishHeadline);
            }
            catch (Exception) { presentation.RecordEmlRefreshFailure(); throw; }

            var importedLabel = imported.ToString(CultureInfo.InvariantCulture);
            var skippedLabel = skipped.ToString(CultureInfo.InvariantCulture);
            presentation.SetStatus(
                $"Imported {importedLabel} .eml message(s) into Imported Mail; skipped {duplicates.ToString(CultureInfo.InvariantCulture)} exact duplicate(s), " +
                $"held {conflicts.ToString(CultureInfo.InvariantCulture)} message(s) for review, and skipped {skippedLabel} incomplete or unreadable file(s). " +
                $"Preserved {preservedLegacyCandidates.ToString(CultureInfo.InvariantCulture)} legacy candidate observation(s). " +
                "Local import only; provider mailboxes were not changed.");
            AddSkippedImportReviewItem(presentation,"EML duplicate messages", duplicates, "message(s)", "The store verified existing raw bytes, message projection and attachments; these messages were not rewritten and no new creation ownership was granted.");
            presentation.SetHeadline("EML message results received");
            AddAudit("User", "Local EML message results received", presentation.RunStatus!);
            await FinishImportRunAsync(
                importRun,
                skipped > 0 || conflicts > 0 || preservedLegacyCandidates > 0 || (imported == 0 && duplicates == 0)
                    ? ImportRunOutcome.NeedsReview
                    : ImportRunOutcome.Completed,
                imported,
                skipped + duplicates,
                skipped + conflicts + preservedLegacyCandidates,
                presentation);
        }
        catch (OperationCanceledException)
        {
            presentation.RecordEmlCancellationObserved();
            needsPartialImportRefresh = importRun is not null;
            presentation.SetStatus(importRun is null ? "EML cancellation was observed before any message write was attempted. Local preparation may already have changed local state." : $"EML cancellation was observed after {imported.ToString(CultureInfo.InvariantCulture)} confirmed import(s) and {duplicates.ToString(CultureInfo.InvariantCulture)} verified duplicate(s). Confirmed local results remain; the current-run panel shows cleanup state.");
            presentation.SetHeadline("EML cancellation observed");
            AddAudit("User", "Local EML cancellation observed", importRun is null ? "Cancellation observed before message writes; private details omitted" : "Partial local results retained; source details omitted");
            if (importRun is not null)
            {
                try
                {
                    var checkpointSaved = await importRunOutcomeStore.CheckpointAsync(importRun, imported, skipped + duplicates,
                        skipped + conflicts + preservedLegacyCandidates, DateTimeOffset.UtcNow, CancellationToken.None);
                    presentation.RecordEmlCheckpointReceipt(checkpointSaved);
                    if (!checkpointSaved)
                        AddAudit("TAPAL", "EML interruption counts unavailable", "Confirmed local changes remain; private details omitted");
                }
                catch (Exception)
                {
                    presentation.RecordEmlCheckpointFailure();
                    AddAudit("TAPAL", "EML interruption counts unavailable", "Confirmed local changes remain; private details omitted");
                }
                try
                {
                    presentation.BeginEmlOutcomeAttempt(ImportRunOutcome.Interrupted);
                    bool interrupted;
                    try
                    {
                        interrupted = await importRunOutcomeStore.InterruptAsync(importRun, DateTimeOffset.UtcNow, CancellationToken.None);
                        presentation.RecordEmlOutcomeReceipt(interrupted);
                    }
                    catch (Exception error)
                    {
                        presentation.RecordEmlOutcomeFailure(error);
                        throw;
                    }
                    if (!interrupted)
                        AddAudit("TAPAL", "EML interruption state unavailable", "Stopped import may require recovery; private details omitted");
                    try
                    {
                        await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
                        await RefreshMailImportRollbackAsync(CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        presentation.RecordEmlOutcomeDeliveryFailure();
                        throw;
                    }
                }
                catch (Exception)
                {
                    AddAudit("TAPAL", "EML interruption state unavailable", "Primary cancellation retained; private details omitted");
                }
            }
        }
        catch (Exception exception)
        {
            presentation.RecordEmlImportFailure(exception);
            needsPartialImportRefresh = importRun is not null;
            presentation.SetStatus(importRun is null ? "EML preparation reported an error before any message write was attempted. Local preparation may already have changed local state; check the source and local storage before retrying." : $"EML import reported an error after {imported.ToString(CultureInfo.InvariantCulture)} confirmed import(s) and {duplicates.ToString(CultureInfo.InvariantCulture)} verified duplicate(s): {DescribeStartupFailure(exception)}");
            presentation.AddReviewItem(
                "Failed",
                "EML import",
                "Import failed",
                DescribeStartupFailure(exception),
                "Check local storage and source permissions, then run the import again.");
            presentation.SetHeadline("EML import failed");
            AddAudit("TAPAL", "Local EML import failed", "Private error detail omitted");
            try
            {
                await FinishImportRunAsync(importRun, ImportRunOutcome.Failed,
                    imported, skipped + duplicates, skipped + conflicts + preservedLegacyCandidates + 1, presentation);
            }
            catch (Exception)
            {
                AddAudit("TAPAL", "EML failure outcome unavailable", "Primary import failure retained; confirmed local changes remain; private details omitted");
            }
        }
        finally
        {
            try
            {
                if (needsPartialImportRefresh)
                {
                    // Earlier atomic message writes may have committed. Refresh
                    // their presentation without retrying the import or masking
                    // its original failure/cancellation with a refresh failure.
                    try
                    {
                        try { await RefreshImportedMailFolderCountsAsync(CancellationToken.None); }
                        catch (Exception)
                        {
                            presentation.RecordEmlRefreshFailure();
                            AddAudit("TAPAL", "EML folder count refresh failed", "Primary import status retained; private details omitted");
                        }
                        try { await ReloadAccountsAsync(CancellationToken.None,
                            mayPublishHeadline: static () => false); }
                        catch (Exception)
                        {
                            presentation.RecordEmlRefreshFailure();
                            AddAudit("TAPAL", "EML mailbox refresh failed", "Primary import status retained; private details omitted");
                        }
                    }
                    finally
                    {
                        presentation.RestoreAfterRefresh();
                    }
                }
            }
            finally
            {
                try
                {
                    if (activeFile is not null) await activeFile.DisposeAsync();
                }
                catch (Exception)
                {
                    presentation.RecordEmlGrantCleanupFailure();
                    AddAudit("TAPAL", "EML import grant cleanup unavailable", "Import status and acknowledged writes retained; private details omitted");
                }
                finally
                {
                    try { EndMailImport(importOperation, ownedRun); }
                    finally { PublishEmlImportPresentation(presentation); }
                }
            }
        }
    }

    [RelayCommand]
    private Task ImportMboxMessagesAsync() =>
        RunOwnedLocalImportAsync(ImportMboxMessagesCoreAsync);

    private async Task ImportMboxMessagesCoreAsync(LocalImportRun ownedRun)
    {
        if (!AllowsAppEffect(TapalAppEffect.ImportOrCleanup)) return;
        if (pendingImportFile?.Format == AcceptedImportFileFormat.Mbox)
        {
            if (IsMailImportRunning || IsMailImportRollbackRunning || IsCalendarImportRunning)
            {
                // Existing run admission owns the busy status and cannot
                // consume the newly selected pending grant.
                TryBeginMailImport(out _);
                return;
            }
            HoldPickedMboxFile();
            return;
        }
        if (HoldPickedFileForDifferentImport("MBOX")) return;
        // Snapshot the explicit choice before the first await or durable write.
        var selectedPolicy = SelectedMboxImportPolicy;
        if (selectedPolicy is not (MboxImportPolicy.StrictMboxRdV1 or MboxImportPolicy.StrictMboxOV1 or
            MboxImportPolicy.ThunderbirdConservativeV1))
        {
            MailImportStatus = "Choose an MBOX interpretation before importing: strict mboxrd, strict mboxo, or Thunderbird conservative.";
            StatusText = "Choose an MBOX interpretation";
            return;
        }
        var options = MboxImportOptions.ForLocalFile(selectedPolicy.Value) with { IncludeCleaningEvidence = true };
        var policyLabel = MboxImportPolicyChoices.First(choice => choice.Policy == selectedPolicy.Value).Label;
        var policy = new LocalImportSourcePolicy(1, (int)options.Policy,
            options.MimeLimits.MaximumRawBytes, options.MimeLimits.MaximumMimeDepth,
            options.MimeLimits.MaximumEntities, options.MimeLimits.MaximumDecodedAttachmentBytes,
            options.MimeLimits.MaximumAggregateDecodedBytes, options.MimeLimits.MaximumProjectedTextCharacters,
            options.WireLimits.MaximumRecordBytes, options.WireLimits.MaximumEnvelopeBytes,
            options.MaximumThunderbirdHeaderBytes);
        var sourcePath = MailImportPath.Trim();
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            MailImportStatus = "Enter a local .mbox file path or a folder containing .mbox files before importing.";
            StatusText = "Enter an MBOX import path";
            return;
        }
        var runSourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var headlineRefreshIntent = Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision);
        if (!TryBeginMailImport(out var importOperation, ownedRun)) return;

        var presentation = new MailImportRunPresentation(this, importOperation, runSourceGeneration, headlineRefreshIntent);
        AttachMailImportRunPresentation(presentation, ownedRun);
        CancellationToken cancellationToken = default;
        ImportRunHandle? importRun = null;
        var created = 0;
        var duplicates = 0;
        var heldRecords = 0;
        var heldRemainders = 0;
        var skippedFiles = 0;
        var warnings = 0;
        var preservedLegacy = 0;
        var processedRecords = 0;
        string? activeSourceId = null;
        long activeOffset = 0;
        var recordPersistenceInProgress = false;

        ImportRunMessageCounts Counts() => new(created, duplicates, heldRecords, heldRemainders,
            skippedFiles, warnings, preservedLegacy);
        string CountLabel() =>
            $"{created.ToString(CultureInfo.InvariantCulture)} confirmed import(s), {duplicates.ToString(CultureInfo.InvariantCulture)} verified duplicate(s), " +
            $"{heldRecords.ToString(CultureInfo.InvariantCulture)} held record(s), {heldRemainders.ToString(CultureInfo.InvariantCulture)} held source remainder(s), " +
            $"{skippedFiles.ToString(CultureInfo.InvariantCulture)} skipped file(s), {warnings.ToString(CultureInfo.InvariantCulture)} warning observation(s), " +
            $"and {preservedLegacy.ToString(CultureInfo.InvariantCulture)} preserved legacy candidate observation(s)";
        async Task CheckpointAsync()
        {
            activeMailImportProgress = new LocalImportProgress(processedRecords, created, duplicates,
                heldRecords, skippedFiles);
            if (!await importRunOutcomeStore.CheckpointMessageImportAsync(importRun!, Counts(),
                    DateTimeOffset.UtcNow, cancellationToken))
                throw new IOException("The durable MBOX progress record could not be saved. Confirmed local changes remain.");
        }
        async Task CompleteAsync(ImportRunOutcome outcome)
        {
            if (importRun is null) return;
            if (!await importRunOutcomeStore.CompleteMessageImportAsync(importRun, outcome, Counts(),
                    DateTimeOffset.UtcNow, CancellationToken.None))
                throw new IOException("The durable MBOX outcome could not be saved. Confirmed local changes remain.");
            try
            {
                await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
                await RefreshMailImportRollbackAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                AddAudit("TAPAL", "MBOX outcome presentation unavailable", "Saved outcome retained; private details omitted");
            }
        }

        try
        {
            cancellationToken = importOperation.Token;
            ResetMailImportReview(presentation, "MBOX");
            presentation.SetStatus("Checking local MBOX sources...");
            var selection = await LocalImportPathDiscovery.DiscoverAsync(sourcePath, IsMboxFile, cancellationToken);
            if (!selection.Discovery.IsComplete)
            {
                ShowLocalSourceDiscoveryHold("MBOX", selection.Discovery, presentation);
                return;
            }
            var paths = selection.Discovery.Files;
            if (paths.Count == 0)
            {
                presentation.SetStatus("No .mbox files found at that path. Choose a single .mbox file or a folder containing .mbox files.");
                presentation.SetHeadline("No MBOX files found");
                return;
            }
            // Policy was captured before discovery; no durable Running row is
            // created for a held/empty source selection.
            presentation.SetStatus($"Importing {paths.Count.ToString(CultureInfo.InvariantCulture)} MBOX file(s) using {policyLabel}...");
            presentation.SetHeadline("Importing MBOX");
            importRun = await importRunOutcomeStore.StartWithSourcePolicyAsync(
                ImportRunKind.Mbox, policy, DateTimeOffset.UtcNow, cancellationToken);
            if (importRun is null)
                throw new IOException("The durable MBOX run could not be started. No messages were written.");
            await EnsureImportedMailAccountAsync(cancellationToken);
            await localStore.RegisterLocalImportSourceRunAsync(new LocalImportSourceRun(
                importRun.RunFingerprint, LocalImportSourceRunKind.Mbox, ImportedMailAccountId,
                policy, importRun.StartedAtUtc), cancellationToken);

            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceId = Guid.NewGuid().ToString("N");
                await localStore.RegisterLocalImportSourceFileAsync(new LocalImportSourceFile(
                    importRun.RunFingerprint, sourceId, LocalImportSourceFileKind.Mbox,
                    path, ImportedMailFolderId, DateTimeOffset.UtcNow), cancellationToken);
                activeSourceId = sourceId;
                activeOffset = 0;
                FileStream? source = null;
                MboxImportReader? reader = null;
                var primaryFileFailure = false;
                try
                {
                    // Admission/read catches never enclose provenance or message writes.
                    try
                    {
                        source = RegularFileSource.OpenRead(path, maximumLength: null, cancellationToken, selection.DirectoryLinks);
                        reader = new MboxImportReader(source, options);
                    }
                    catch (Exception error) when (IsMboxSourceFailure(error))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        skippedFiles++;
                        presentation.AddReviewItem("Skipped", "MBOX import", "Source file unavailable",
                            "A selected file could not be admitted for bounded MBOX reading. No records from this file were written.",
                            "Keep the source and check its file type, availability and permissions.");
                    }
                    if (reader is null)
                    {
                        await CheckpointAsync();
                        continue;
                    }
                    var returnedAnyRecord = false;
                    while (true)
                    {
                        activeOffset = reader.NextRecordOffset;
                        OwnedMboxImportDocument? document = null;
                        Exception? sourceFailure = null;
                        try { document = await reader.ReadNextAsync(cancellationToken); }
                        catch (Exception error) when (IsMboxSourceFailure(error))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            sourceFailure = error;
                        }
                        if (sourceFailure is not null)
                        {
                            // A failed reader is never reused or scanned ahead. This is
                            // one remainder, not an estimate of unseen message count.
                            var detailCode = sourceFailure is ThunderbirdMboxHeldException held
                                ? $"thunderbird.{held.Reason}.at-{held.AmbiguityOffset.ToString(CultureInfo.InvariantCulture)}"
                                : "source-read-or-parse-failure";
                            await localStore.RecordLocalImportSourceObservationAsync(new LocalImportSourceObservation(
                                importRun.RunFingerprint, sourceId, LocalImportSourceObservationKind.HeldRemainder,
                                activeOffset, null, null, null, detailCode), cancellationToken);
                            heldRemainders++;
                            presentation.AddReviewItem("Review", "MBOX import", "Source remainder held",
                                "Reading or framing could not establish the next complete record. Earlier confirmed messages remain; the unread remainder was held without guessing its message count.",
                                "Keep the original source. Review its framing and rerun unchanged bytes with the recorded interpretation.");
                            await CheckpointAsync();
                            break;
                        }
                        if (document is null)
                        {
                            if (!returnedAnyRecord)
                            {
                                skippedFiles++;
                                presentation.AddReviewItem("Skipped", "MBOX import", "Empty source file",
                                    "The selected source contained no MBOX records.", "Choose a source containing messages.");
                                await CheckpointAsync();
                            }
                            break;
                        }
                        using (document)
                        {
                            returnedAnyRecord = true;
                            activeOffset = document.SourceOffset;
                            recordPersistenceInProgress = true;
                            var mime = document.MimeDocument;
                            var detail = document.Warnings.Count == 0 ? "record" :
                                "record." + string.Join(".", document.Warnings.Select(value => value.ToString()));
                            await localStore.RecordLocalImportSourceObservationAsync(new LocalImportSourceObservation(
                                importRun.RunFingerprint, sourceId, LocalImportSourceObservationKind.Record,
                                document.SourceOffset, document.EncodedLength, document.WireFingerprint,
                                mime.RawFingerprint, detail), cancellationToken);
                            warnings = checked(warnings + document.Warnings.Count);
                            if (document.Warnings.Count > 0)
                                presentation.AddReviewItem("Review", "MBOX interpretation", "Source interpretation warning",
                                    string.Join("; ", document.Warnings.Select(value => value switch
                                    {
                                        MboxImportWarning.MboxOQuoteAmbiguity => "Literal and escaped >From lines cannot always be distinguished under mboxo.",
                                        MboxImportWarning.MissingFinalFraming => "The final record lacked the usual trailing empty line; the selected Thunderbird interpretation retained it with this warning.",
                                        _ => "The selected reader reported an interpretation warning."
                                    })),
                                    "Retain the original MBOX; interpreted MIME bytes do not establish unknowable pre-container bytes.");
                            if (!mime.HasCompleteProjection)
                            {
                                heldRecords++;
                                presentation.AddReviewItem("Review", "MBOX import", "Incomplete MIME projection",
                                    string.Join("; ", mime.Diagnostics.Select(value => value.Code).Distinct()),
                                    "This located record was held without a message write. Keep the original source for review.");
                            }
                            else
                            {
                                var identity = await LocalMimeImportIdentity.CreateAsync(mime, ImportedMailAccountId,
                                    LocalImportMessageIdFamily.Direct, LegacyMimeIdentityMode.None, cancellationToken);
                                using var write = await OwnedMimeImportWrite.CreateAsync(mime, identity.CanonicalId,
                                    ImportedMailAccountId, ImportedMailFolderId, DateTimeOffset.UnixEpoch,
                                    identity.LegacyCandidateIds, importRun.RunFingerprint, DateTimeOffset.UtcNow, cancellationToken);
                                var result = await localStore.ImportMessageBytesAsync(write.Request, cancellationToken);
                                preservedLegacy = checked(preservedLegacy + result.PreservedLegacyCandidateCount);
                                switch (result.Disposition)
                                {
                                    case LocalImportMessageWriteDisposition.Created: created++; break;
                                    case LocalImportMessageWriteDisposition.Duplicate: duplicates++; break;
                                    case LocalImportMessageWriteDisposition.Conflict:
                                    case LocalImportMessageWriteDisposition.Ambiguous:
                                    case LocalImportMessageWriteDisposition.ContentUnavailable:
                                        heldRecords++;
                                        presentation.AddReviewItem("Review", "MBOX import", $"Message held: {result.Disposition}",
                                            "The existing local identity or content could not be accepted as a complete verified duplicate. No message was written for this record.",
                                            "Keep the source and existing local messages for review; neither was overwritten.");
                                        break;
                                    default: throw new InvalidOperationException("The store returned an unsupported byte import result.");
                                }
                                if (result.PreservedLegacyCandidateCount > 0)
                                    presentation.AddReviewItem("Review", "MBOX legacy candidates", "Existing legacy mail preserved",
                                        "Candidate observations did not qualify as verified duplicates; existing mail remains. A distinct byte-identified message may have been created.",
                                        "Review possible duplicates before removing mail. Observations are not a count of distinct legacy messages.");
                            }
                            processedRecords++;
                            activeOffset = reader.NextRecordOffset;
                            recordPersistenceInProgress = false;
                            await CheckpointAsync();
                        }
                    }
                }
                catch { primaryFileFailure = true; throw; }
                finally
                {
                    try
                    {
                        try { reader?.Dispose(); }
                        catch (Exception) when (primaryFileFailure)
                        { AddAudit("TAPAL", "MBOX reader cleanup unavailable", "Primary failure retained; private details omitted"); }
                    }
                    finally
                    {
                        try { if (source is not null) await source.DisposeAsync(); }
                        catch (Exception) when (primaryFileFailure)
                        { AddAudit("TAPAL", "MBOX source cleanup unavailable", "Primary failure retained; private details omitted"); }
                    }
                }
                activeSourceId = null;
            }
            presentation.SetStatus($"MBOX import finished with {CountLabel()}. Local import only; provider mailboxes were not changed.");
            var needsReview = heldRecords > 0 || heldRemainders > 0 || skippedFiles > 0 || warnings > 0 || preservedLegacy > 0 ||
                (created == 0 && duplicates == 0);
            presentation.SetHeadline(needsReview ? "MBOX import needs review" : "MBOX import complete");
            await CompleteAsync(needsReview ? ImportRunOutcome.NeedsReview : ImportRunOutcome.Completed);
            AddAudit("User", "Local MBOX import completed", presentation.RunStatus ?? "MBOX import completed; source details omitted");
        }
        catch (OperationCanceledException)
        {
            presentation.SetStatus(importRun is null ? "MBOX import preparation stopped before any message writes began." : $"MBOX import stopped with {CountLabel()}. Rerun the unchanged source with its recorded interpretation to verify and continue.");
            presentation.SetHeadline("MBOX import stopped");
            try { await CompleteAsync(ImportRunOutcome.Interrupted); }
            catch (Exception) { AddAudit("TAPAL", "MBOX interruption outcome unavailable", "Primary cancellation and acknowledged counts retained; private details omitted"); }
        }
        catch (Exception error)
        {
            // This offset identifies a failed attempt, never proves whether an
            // unacknowledged commit happened and grants no creation ownership.
            if (recordPersistenceInProgress && importRun is not null && activeSourceId is not null)
            {
                try
                {
                    await localStore.RecordLocalImportSourceObservationAsync(new LocalImportSourceObservation(
                        importRun.RunFingerprint, activeSourceId, LocalImportSourceObservationKind.HeldRemainder,
                        activeOffset, null, null, null, "persistence-failure"), CancellationToken.None);
                }
                catch (Exception) { AddAudit("TAPAL", "MBOX failure position unavailable", "Primary failure retained; private details omitted"); }
            }
            presentation.SetStatus(importRun is null ? "MBOX import preparation failed before any message writes began. Check the selected source and local storage before retrying." : $"MBOX import failed with {CountLabel()}: {DescribeStartupFailure(error)}");
            presentation.SetHeadline("MBOX import failed");
            presentation.AddReviewItem("Failed", "MBOX import", "Import stopped",
                importRun is null
                    ? "Import preparation failed before any message writes began."
                    : "Source processing or persistence failed. Counts include acknowledged results only; a failed call does not prove that no commit occurred.",
                importRun is null
                    ? "Check the selected source, its permissions and local storage, then retry with your chosen interpretation."
                    : "Keep the source and local mail. Rerun unchanged bytes with the recorded interpretation after resolving the failure.");
            AddAudit("TAPAL", "Local MBOX import failed", "Private error detail omitted");
            try { await CompleteAsync(ImportRunOutcome.Failed); }
            catch (Exception) { AddAudit("TAPAL", "MBOX failure outcome unavailable", "Primary failure and acknowledged counts retained; private details omitted"); }
        }
        finally
        {
            try
            {
                if (importRun is not null)
                {
                    try
                    {
                        try { await RefreshImportedMailFolderCountsAsync(CancellationToken.None); }
                        catch (Exception) { AddAudit("TAPAL", "MBOX folder refresh unavailable", "Primary import status retained; private details omitted"); }
                        try { await ReloadAccountsAsync(CancellationToken.None,
                            mayPublishHeadline: static () => false); }
                        catch (Exception) { AddAudit("TAPAL", "MBOX mailbox refresh unavailable", "Primary import status retained; private details omitted"); }
                    }
                    finally { presentation.RestoreAfterRefresh(); }
                }
            }
            finally { EndMailImport(importOperation); }
        }
    }

    private static bool IsMboxSourceFailure(Exception error) =>
        (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException) &&
        error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform };

    [RelayCommand]
    private Task ImportAppleMailLibraryAsync() =>
        RunOwnedLocalImportAsync(ImportAppleMailLibraryCoreAsync);

    private async Task ImportAppleMailLibraryCoreAsync(LocalImportRun ownedRun)
    {
        if (!AllowsAppEffect(TapalAppEffect.ImportOrCleanup)) return;
        if (HoldPickedFileForDifferentImport("Apple Mail library")) return;
        var sourcePath = MailImportPath.Trim();
        var runSourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var headlineRefreshIntent = Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision);
        if (!TryBeginMailImport(out var importOperation, ownedRun))
        {
            return;
        }

        var presentation = new MailImportRunPresentation(this, importOperation, runSourceGeneration, headlineRefreshIntent);
        AttachMailImportRunPresentation(presentation, ownedRun);
        CancellationToken cancellationToken = default;
        ImportRunHandle? importRun = null;
        var confirmedProgress = new LocalImportProgress(0, 0, 0, 0, 0);
        var confirmedRules = 0;
        var confirmedSignatures = 0;
        var ruleReview = 0;
        var signatureReview = 0;
        var knownSkippedMessages = 0;
        async ValueTask CheckpointAncillaryAsync(CancellationToken token)
        {
            if (importRun is null) return;
            if (!await importRunOutcomeStore.CheckpointAsync(importRun,
                    checked(confirmedProgress.ImportedCount + confirmedRules + confirmedSignatures),
                    checked(confirmedProgress.DuplicateCount + knownSkippedMessages),
                    checked(confirmedProgress.ReviewCount + ruleReview + signatureReview), DateTimeOffset.UtcNow, token))
                throw new IOException("The durable Apple Mail progress record could not be saved. Confirmed local changes remain.");
        }
        var needsPartialImportRefresh = false;
        try
        {
            cancellationToken = importOperation.Token;
            ResetMailImportReview(presentation, "Apple Mail");
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                presentation.SetStatus("Looking for a local Apple Mail version folder...");
                var detected = await new AppleMailLayoutDetector().DetectDetailedAsync(
                    null, LocalSourceTraversalLimits.Default, cancellationToken);
                if (!detected.IsComplete)
                {
                    presentation.SetStatus("Apple Mail folder discovery was incomplete. Select a readable folder and retry; no selected source items were imported.");
                    presentation.SetHeadline("Apple Mail discovery needs review");
                    presentation.AddReviewItem("Review", "Apple Mail discovery", "Folder discovery held",
                        $"{Math.Max(1, detected.ReviewCount).ToString(CultureInfo.InvariantCulture)} source observation(s); no partial selection was imported.",
                        "Check the library path, permissions and source limits before retrying.");
                    return;
                }
                sourcePath = detected.Layout?.RootDirectory ?? string.Empty;
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    presentation.SetStatus("No default Apple Mail folder was found. Select a folder containing the Apple Mail files you want to import, or enter its path.");
                    presentation.SetHeadline("Apple Mail folder not found");
                    return;
                }
            }
            presentation.SetStatus("Checking selected Apple Mail files and copying supported .emlx messages locally...");
            presentation.SetHeadline("Importing Apple Mail");
            importRun = await BeginImportRunAsync(ImportRunKind.AppleMail, requireDurableState: true);
            if (importRun is null)
                throw new IOException("The durable Apple Mail import record could not be created. No Apple Mail items were written; check local storage before retrying.");
            var result = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(
                    sourcePath,
                    OwnershipRunFingerprint: importRun.RunFingerprint),
                localStore,
                cancellationToken,
                async (progress, progressCancellationToken) =>
                {
                    confirmedProgress = progress;
                    knownSkippedMessages = progress.SourceSkippedCount ?? knownSkippedMessages;
                    activeMailImportProgress = progress;
                    if (ShouldPublishImportProgress(progress))
                    {
                        presentation.SetStatus(
                            $"Reading Apple Mail locally: {progress.ProcessedCount.ToString(CultureInfo.InvariantCulture)} item(s) checked; " +
                            $"{progress.ImportedCount.ToString(CultureInfo.InvariantCulture)} imported; " +
                            $"{progress.DuplicateCount.ToString(CultureInfo.InvariantCulture)} duplicate(s); " +
                            $"{progress.ReviewCount.ToString(CultureInfo.InvariantCulture)} review observation(s).");
                        // Apple progress review observations already include its
                        // typed held results; do not count those again as skips.
                        if (!await importRunOutcomeStore.CheckpointAsync(importRun, progress.ImportedCount,
                                progress.DuplicateCount + knownSkippedMessages, progress.ReviewCount, DateTimeOffset.UtcNow, progressCancellationToken))
                            AddAudit("TAPAL", "Apple Mail import checkpoint unavailable", "Confirmed local changes remain; private details omitted");
                    }
                });
            var sourceReviewCount = result.ReviewObservationCount ?? result.Errors.Count;
            knownSkippedMessages = result.SkippedMessages;
            confirmedProgress = confirmedProgress with
            {
                ImportedCount = result.ImportedMessages,
                DuplicateCount = result.DuplicateMessages,
                ConflictCount = result.ConflictMessages,
                ReviewCount = checked(sourceReviewCount + result.UnsupportedRules)
            };
            if (!result.SourceDiscoveryComplete)
            {
                presentation.SetStatus("Apple Mail source discovery was incomplete. No selected source items were imported; review the selected folder and source limits before retrying.");
                presentation.SetHeadline("Apple Mail discovery needs review");
                BuildAppleMailImportReview(presentation, result, 0, 0);
                await FinishImportRunAsync(importRun, ImportRunOutcome.NeedsReview, 0, 0,
                    Math.Max(1, sourceReviewCount));
                return;
            }
            await ReloadAccountsAsync(cancellationToken,
                mayPublishHeadline: () => presentation.MayPublishHeadline);
            var importedRules = confirmedRules = await ImportAppleMailRulesAsync(presentation, result, importRun, cancellationToken,
                async (saved, held, token) =>
                {
                    confirmedRules = saved;
                    ruleReview = held;
                    await CheckpointAncillaryAsync(token);
                });
            var importedSignatures = confirmedSignatures = await ImportAppleMailSignaturesAsync(presentation, result, importRun, cancellationToken,
                async (saved, held, token) =>
                {
                    confirmedSignatures = saved;
                    signatureReview = held;
                    await CheckpointAncillaryAsync(token);
                });
            BuildAppleMailImportReview(presentation, result, importedRules, importedSignatures);

            presentation.SetStatus(
                $"Copied {result.ImportedMessages.ToString(CultureInfo.InvariantCulture)} selected Apple Mail .emlx message(s); the local Apple Mail Import account now lists {result.Folders.Count.ToString(CultureInfo.InvariantCulture)} folder(s), which may include folders from earlier runs; saved {importedRules.ToString(CultureInfo.InvariantCulture)} supported rule(s) after finding {result.RuleFiles.Count.ToString(CultureInfo.InvariantCulture)} rule source candidate(s); saved {importedSignatures.ToString(CultureInfo.InvariantCulture)} signature(s) after finding {result.SignatureFiles.Count.ToString(CultureInfo.InvariantCulture)} signature source candidate(s); {result.UnsupportedRules.ToString(CultureInfo.InvariantCulture)} rule(s) need manual setup; verified {result.VerifiedMessages.ToString(CultureInfo.InvariantCulture)} local write(s); skipped {result.DuplicateMessages.ToString(CultureInfo.InvariantCulture)} duplicate(s) and {result.SkippedMessages.ToString(CultureInfo.InvariantCulture)} incomplete source(s); held {result.ConflictMessages.ToString(CultureInfo.InvariantCulture)} conflict(s), {result.UnavailableMessages.ToString(CultureInfo.InvariantCulture)} unverifiable message(s), and {result.AmbiguousMessages.ToString(CultureInfo.InvariantCulture)} ambiguous message(s); preserved {result.PreservedLegacyCandidateCount.ToString(CultureInfo.InvariantCulture)} legacy candidate observation(s); copied {result.MissingDateImportedMessages.ToString(CultureInfo.InvariantCulture)} message(s) with unknown dates; {checked(sourceReviewCount + ruleReview + signatureReview).ToString(CultureInfo.InvariantCulture)} review observation(s). Only selected supported files were considered; Mail.app account settings and Envelope Index contents were not imported. Apple Mail and provider mailboxes were not changed.");
            if (result.IntentionallyUnselectedMessageCount > 0)
                presentation.AppendStatus($" The selected message limit left {result.IntentionallyUnselectedMessageCount.ToString(CultureInfo.InvariantCulture)} of {result.DiscoveredMessageCount.ToString(CultureInfo.InvariantCulture)} discovered messages unselected.");
            presentation.SetHeadline(result.ImportedMessages == 0 && result.DuplicateMessages == 0 && importedRules == 0 && importedSignatures == 0 ? "Apple Mail import copied no items" : "Apple Mail import results available");
            AddAudit("User", "Selected Apple Mail folder import finished", presentation.RunStatus ?? "Apple Mail import completed; source details omitted");
            var reviewCount = checked(result.UnsupportedRules + sourceReviewCount + ruleReview + signatureReview);
            await FinishImportRunAsync(
                importRun,
                reviewCount > 0 ? ImportRunOutcome.NeedsReview : ImportRunOutcome.Completed,
                result.ImportedMessages + importedRules + importedSignatures,
                result.DuplicateMessages + result.SkippedMessages,
                reviewCount);
        }
        catch (OperationCanceledException)
        {
            needsPartialImportRefresh = importRun is not null;
            presentation.SetStatus(importRun is null ? "Apple Mail import preparation stopped before selected source items were copied." : $"Apple Mail import stopped after {confirmedProgress.ImportedCount.ToString(CultureInfo.InvariantCulture)} confirmed message import(s) and {confirmedProgress.DuplicateCount.ToString(CultureInfo.InvariantCulture)} verified duplicate(s), {confirmedRules.ToString(CultureInfo.InvariantCulture)} saved rule(s) and {confirmedSignatures.ToString(CultureInfo.InvariantCulture)} saved signature(s). Partial local results may remain; review them and the selected source before retrying. A retry may encounter items already copied.");
            presentation.SetHeadline("Apple Mail import stopped");
            AddAudit("User", "Selected Apple Mail folder import stopped", importRun is null ? "Source selection stopped before writes; private details omitted" : "Partial local results may remain; source details omitted");
            if (importRun is not null)
            {
                try
                {
                    if (!await importRunOutcomeStore.CheckpointAsync(importRun,
                            confirmedProgress.ImportedCount + confirmedRules + confirmedSignatures,
                            confirmedProgress.DuplicateCount + knownSkippedMessages, checked(confirmedProgress.ReviewCount + ruleReview + signatureReview),
                            DateTimeOffset.UtcNow, CancellationToken.None))
                        AddAudit("TAPAL", "Apple Mail interruption counts unavailable", "Confirmed local changes remain; private details omitted");
                }
                catch (Exception)
                {
                    AddAudit("TAPAL", "Apple Mail interruption counts unavailable", "Confirmed local changes remain; private details omitted");
                }
                try
                {
                    if (!await importRunOutcomeStore.InterruptAsync(importRun, DateTimeOffset.UtcNow, CancellationToken.None))
                        AddAudit("TAPAL", "Apple Mail interruption state unavailable", "Stopped import may require recovery; private details omitted");
                    await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
                    await RefreshMailImportRollbackAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    AddAudit("TAPAL", "Apple Mail interruption state unavailable", "Primary cancellation retained; private details omitted");
                }
            }
        }
        catch (Exception exception)
        {
            needsPartialImportRefresh = importRun is not null;
            presentation.SetStatus(importRun is null ? "Apple Mail import preparation failed before selected source items were copied. Check the selected source and local storage before retrying." : $"Apple Mail import failed after {confirmedProgress.ImportedCount.ToString(CultureInfo.InvariantCulture)} confirmed message import(s) and {confirmedProgress.DuplicateCount.ToString(CultureInfo.InvariantCulture)} verified duplicate(s), {confirmedRules.ToString(CultureInfo.InvariantCulture)} saved rule(s) and {confirmedSignatures.ToString(CultureInfo.InvariantCulture)} saved signature(s): {DescribeStartupFailure(exception)} Partial local results may remain; review them before retrying.");
            presentation.AddReviewItem(
                "Failed",
                "Apple Mail import",
                "Import failed",
                DescribeStartupFailure(exception),
                "Check the selected Apple Mail folder path and permissions, then review local results before retrying.");
            presentation.SetHeadline("Apple Mail import failed");
            AddAudit("TAPAL", "Selected Apple Mail folder import failed", "Private error detail omitted");
            try
            {
                await FinishImportRunAsync(importRun, ImportRunOutcome.Failed,
                    confirmedProgress.ImportedCount + confirmedRules + confirmedSignatures,
                    confirmedProgress.DuplicateCount + knownSkippedMessages, checked(confirmedProgress.ReviewCount + ruleReview + signatureReview + 1));
            }
            catch (Exception)
            {
                AddAudit("TAPAL", "Apple Mail failure outcome unavailable", "Primary import failure retained; confirmed local changes remain; private details omitted");
            }
        }
        finally
        {
            try
            {
                if (needsPartialImportRefresh)
                {
                    try { await ReloadAccountsAsync(CancellationToken.None,
                        mayPublishHeadline: static () => false); }
                    catch (Exception)
                    {
                        AddAudit("TAPAL", "Apple Mail local account refresh failed", "Primary import status retained; private details omitted");
                    }
                    finally { presentation.RestoreAfterRefresh(); }
                }
            }
            finally { EndMailImport(importOperation, ownedRun); }
        }
    }

    private MailImportRunPresentation? mailImportReviewResetOwner;
    private long? mailImportReviewSourceGeneration;
    private string? mailImportReviewSourceKind;
    private string mailImportReviewSourceContext =
        "Result from a captured import source. The current source field may differ.";

    private void ResetMailImportReview(MailImportRunPresentation presentation, string sourceKind) =>
        presentation.ResetReviewSourceContext(sourceKind);

    private void BuildAppleMailImportReview(
        MailImportRunPresentation presentation,
        AppleMailImportResult result,
        int importedRules,
        int importedSignatures)
    {
        foreach (var rule in result.Rules.Where(rule => !rule.IsSupported))
        {
            presentation.AddReviewItem(
                "Manual",
                $"Apple Mail rule - {ShortSourceLabel(rule.SourceFile, "rule file")}",
                rule.Name,
                string.IsNullOrWhiteSpace(rule.UnsupportedReason)
                    ? "This Apple Mail rule needs manual conversion before Tapal can apply it safely."
                    : rule.UnsupportedReason,
                "Open Settings > Rules and recreate this rule with Tapal's preview/dry-run flow before applying it.");
        }

        foreach (var signature in result.Signatures)
        {
            presentation.AddReviewItem(
                "Imported",
                $"Apple Mail signature - {ShortSourceLabel(signature.SourceFile, "signature file")}",
                signature.Name,
                "Signature imported as a local read-only identity for the Apple Mail Import account.",
                "Use Insert Signature while reviewing imported mail; connect a provider account before sending.");
        }

        if (importedRules > 0)
        {
            presentation.AddReviewItem(
                "Imported",
                "Apple Mail rules",
                $"{importedRules.ToString(CultureInfo.InvariantCulture)} rule(s) imported",
                "Supported Apple Mail rules were converted into local Tapal rule definitions only.",
                "Preview or dry-run imported rules in Settings > Rules before applying them to local mail.");
        }

        if (importedSignatures == 0 && result.SignatureFiles.Count > 0)
        {
            presentation.AddReviewItem(
                "Review",
                "Apple Mail signatures",
                "No signatures imported",
                $"{result.SignatureFiles.Count.ToString(CultureInfo.InvariantCulture)} signature file(s) were detected but none produced usable signature HTML.",
                "Review the exported signature files or recreate the signature in Settings > Composing.");
        }

        AddSkippedImportReviewItem(presentation,
            "Apple Mail duplicate messages",
            result.DuplicateMessages,
            "message(s)",
            "The store verified original MIME bytes, message projection and attachments. Existing messages were not rewritten and no new creation ownership was granted.");

        if (result.PreservedLegacyCandidateCount > 0)
            presentation.AddReviewItem("Review", "Apple Mail legacy candidates", "Existing legacy mail preserved",
                $"{result.PreservedLegacyCandidateCount.ToString(CultureInfo.InvariantCulture)} candidate observation(s) were preserved without being treated as verified duplicates. Repeated sources can observe the same candidate more than once.",
                "Review existing mail alongside the imported source before removing any apparent duplicates.");

        if (result.ConflictMessages > 0)
        {
            presentation.AddReviewItem(
                "Conflict",
                "Apple Mail messages",
                $"{result.ConflictMessages.ToString(CultureInfo.InvariantCulture)} same-id conflict(s)",
                "Tapal found existing local messages with the same id but different content and did not overwrite them.",
                "Review the item details below before deciding whether to keep, export, or re-import from a clean source.");
        }

        foreach (var error in result.Errors.Take(25))
        {
            presentation.AddReviewItem(
                "Review",
                "Apple Mail import",
                "Item needs review",
                SanitizeImportReviewDetail(error),
                "The selected source files were not changed. Review the source item, then retry the selected folder if needed.");
        }

        if (result.Errors.Count > 25)
        {
            presentation.AddReviewItem(
                "Review",
                "Apple Mail import",
                $"{(result.Errors.Count - 25).ToString(CultureInfo.InvariantCulture)} more item(s)",
                "Additional import review items were omitted from this on-screen list to keep Support readable.",
                "Export a redacted support bundle or rerun with a narrower source path if you need to inspect every item.");
        }
    }

    private void AddSkippedImportReviewItem(
        MailImportRunPresentation presentation,
        string source,
        int skipped,
        string unit,
        string detail)
    {
        if (skipped <= 0)
        {
            return;
        }

        presentation.AddReviewItem(
            "Skipped",
            source,
            $"{skipped.ToString(CultureInfo.InvariantCulture)} {unit} skipped",
            detail,
            "No provider mailbox was changed. Review the source export if those items are expected.");
    }

    private void AddImportConflictReviewItem(MailImportRunPresentation presentation, string source, int conflicts)
    {
        if (conflicts <= 0)
        {
            return;
        }

        presentation.AddReviewItem(
            "Conflict",
            source,
            $"{conflicts.ToString(CultureInfo.InvariantCulture)} same-id conflict(s)",
            "Tapal found an existing local item with the same message id but different content and did not overwrite it.",
            "Keep the existing local item, or export and review both sources before retrying from a clean source.");
    }


    private static string SanitizeImportReviewDetail(string detail)
    {
        var separator = detail.IndexOf(": ", StringComparison.Ordinal);
        if (separator <= 0)
        {
            return detail;
        }

        var source = detail[..separator];
        if (!source.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            (Path.AltDirectorySeparatorChar == Path.DirectorySeparatorChar ||
             !source.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal)))
        {
            return detail;
        }

        return $"{ShortSourceLabel(source, "source item")}: {detail[(separator + 2)..]}";
    }

    private static string ShortSourceLabel(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return fallback;
        }

        var fileName = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(fileName) ? fallback : fileName;
    }

    private async Task<int> ImportAppleMailRulesAsync(
        MailImportRunPresentation presentation,
        AppleMailImportResult result,
        ImportRunHandle? importRun,
        CancellationToken cancellationToken,
        Func<int, int, CancellationToken, ValueTask>? acknowledgedProgress = null)
    {
        var migratedRules = result.Rules.Where(rule => rule.IsSupported).ToArray();
        if (migratedRules.Length == 0)
        {
            return 0;
        }

        var rulesSnapshot = await mailRuleService.ReadMutationSnapshotAsync(cancellationToken);
        var existingRules = rulesSnapshot?.Rules.ToList() ?? new List<MailRuleDefinition>();
        var upserted = 0;
        var heldRules = 0;
        var plannedRules = new List<(MailRuleDefinition Rule, string Fingerprint)>();
        foreach (var migratedRule in migratedRules)
        {
            var rule = ToMailRuleDefinition(
                migratedRule,
                result.Account,
                NextPersistedMailRuleOrder(existingRules));
            rule = rule with { Name = rule.Name.Trim(), Pattern = rule.Pattern.Trim() };
            // Source-to-folder authority is not established for Apple move rules.
            if (migratedRule.ActionKind == AppleMailRuleActionKind.MoveToFolder)
            {
                heldRules++;
                presentation.AddReviewItem("Manual", "Apple Mail rules", migratedRule.Name,
                    "The source move destination cannot yet be mapped faithfully. This rule was not imported.",
                    "Choose the intended folder in Settings > Rules and preview the rule before applying it.");
                if (acknowledgedProgress is not null)
                    await acknowledgedProgress(0, heldRules, cancellationToken);
                continue;
            }
            var existingIndex = existingRules.FindIndex(candidate =>
                string.Equals(candidate.Id, rule.Id, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                var existing = existingRules[existingIndex];
                var normalizedIncoming = rule with { Order = existing.Order };
                if (!string.Equals(
                        FingerprintImportedRule(existing),
                        FingerprintImportedRule(normalizedIncoming),
                        StringComparison.Ordinal))
                {
                    heldRules++;
                    if (acknowledgedProgress is not null)
                        await acknowledgedProgress(0, heldRules, cancellationToken);
                    presentation.AddReviewItem(
                        "Conflict",
                        "Apple Mail rules",
                        existing.Name,
                        "A local rule with the same imported id has different content, so Tapal preserved it.",
                        "Review the existing rule and Apple Mail source before replacing either version.");
                }

                continue;
            }

            var fingerprint = FingerprintImportedRule(rule);
            if (importRun is not null)
            {
                await localStore.RecordLocalImportOwnershipAsync(
                    importRun.RunFingerprint,
                    LocalImportOwnedItemKind.Rule,
                    rule.Id,
                    fingerprint,
                    LocalImportOwnedItemState.Planned,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }

            existingRules.Add(rule);
            plannedRules.Add((rule, fingerprint));
            upserted++;
        }

        if (plannedRules.Count == 0)
        {
            return 0;
        }

        if (!await mailRuleService.TrySavePreservingUntouchedAsync(rulesSnapshot, existingRules, cancellationToken))
        {
            await HoldUnpublishedImportRulesAsync(importRun, plannedRules, cancellationToken);
            heldRules += plannedRules.Count;
            foreach (var planned in plannedRules)
                presentation.AddReviewItem("Conflict", "Apple Mail rules", planned.Rule.Name,
                    "The local rules changed after this import read them; this rule was not saved.",
                    "Review the current rules and retry the source import.");
            if (acknowledgedProgress is not null)
                await acknowledgedProgress(0, heldRules, cancellationToken);
            return 0;
        }
        if (acknowledgedProgress is not null)
            await acknowledgedProgress(upserted, heldRules, cancellationToken);

        if (importRun is not null)
        {
            foreach (var planned in plannedRules)
            {
                await localStore.RecordLocalImportOwnershipAsync(
                    importRun.RunFingerprint,
                    LocalImportOwnedItemKind.Rule,
                    planned.Rule.Id,
                    planned.Fingerprint,
                    LocalImportOwnedItemState.Committed,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }
        }

        await LoadMailRulesAsync(cancellationToken);
        return upserted;
    }

    private async Task<int> ImportAppleMailSignaturesAsync(
        MailImportRunPresentation presentation,
        AppleMailImportResult result,
        ImportRunHandle? importRun,
        CancellationToken cancellationToken,
        Func<int, int, CancellationToken, ValueTask>? acknowledgedProgress = null)
    {
        if (result.Signatures.Count == 0)
        {
            return 0;
        }

        var identities = result.Signatures
            .GroupBy(signature => signature.SourceId, StringComparer.OrdinalIgnoreCase)
            .Select((group, index) => ToMailIdentity(result.Account, group.First(), index + 1))
            .ToArray();
        var profiles = await localIdentityStore.ListAsync(cancellationToken);
        var existingProfile = profiles.FirstOrDefault(profile =>
            string.Equals(profile.AccountId, result.Account.Id, StringComparison.Ordinal));
        var mergedIdentities = (existingProfile?.Identities ?? []).ToList();
        var plannedIdentities = new List<(MailIdentity Identity, string Fingerprint)>();
        var heldSignatures = 0;
        foreach (var identity in identities)
        {
            var fingerprint = LocalImportFingerprint.ForIdentity(identity);
            var existing = mergedIdentities.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, identity.Id, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (!string.Equals(
                        LocalImportFingerprint.ForIdentity(existing),
                        fingerprint,
                        StringComparison.Ordinal))
                {
                    heldSignatures++;
                    if (acknowledgedProgress is not null)
                        await acknowledgedProgress(0, heldSignatures, cancellationToken);
                    presentation.AddReviewItem(
                        "Conflict",
                        "Apple Mail signatures",
                        existing.DisplayName,
                        "A local identity with the same imported signature id has different content, so Tapal preserved it.",
                        "Review the existing identity and Apple Mail signature before replacing either version.");
                }

                continue;
            }

            if (importRun is not null)
            {
                await localStore.RecordLocalImportOwnershipAsync(
                    importRun.RunFingerprint,
                    LocalImportOwnedItemKind.Identity,
                    identity.Id,
                    fingerprint,
                    LocalImportOwnedItemState.Planned,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }

            mergedIdentities.Add(identity);
            plannedIdentities.Add((identity, fingerprint));
        }

        if (plannedIdentities.Count == 0)
        {
            return 0;
        }

        if (!await localIdentityStore.TrySaveIfAccountUnchangedAsync(
                existingProfile,
                new LocalIdentityProfile(result.Account.Id, mergedIdentities),
                cancellationToken))
            throw new InvalidOperationException(
                "Local identities changed during signature import. Review the current identities before retrying.");
        if (acknowledgedProgress is not null)
            await acknowledgedProgress(plannedIdentities.Count, heldSignatures, cancellationToken);
        if (importRun is not null)
        {
            foreach (var planned in plannedIdentities)
            {
                await localStore.RecordLocalImportOwnershipAsync(
                    importRun.RunFingerprint,
                    LocalImportOwnedItemKind.Identity,
                    planned.Identity.Id,
                    planned.Fingerprint,
                    LocalImportOwnedItemState.Committed,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }
        }

        var configuredAccounts = await accountConfigurationStore.ListAsync(cancellationToken);
        var localAccounts = await queryService.ListAccountsAsync(cancellationToken);
        var localIdentityProfiles = await localIdentityStore.ListAsync(cancellationToken);
        RebuildComposerIdentities(configuredAccounts, localAccounts, localIdentityProfiles);
        return plannedIdentities.Count;
    }

    private static MailIdentity ToMailIdentity(
        MailAccount account,
        AppleMailSignature signature,
        int index)
    {
        var name = string.IsNullOrWhiteSpace(signature.Name)
            ? $"Signature {index.ToString(CultureInfo.InvariantCulture)}"
            : signature.Name.Trim();
        return new MailIdentity(
            Id: $"apple-mail-signature-{StableLocalImportId(account.Id, signature.SourceId)}",
            AccountId: account.Id,
            EmailAddress: account.PrimaryAddress,
            DisplayName: $"{account.DisplayName}: {name}",
            SignatureHtml: signature.SignatureHtml);
    }

    private static MailRuleDefinition ToMailRuleDefinition(
        AppleMailRule rule,
        MailAccount account,
        int order)
    {
        var target = ResolveAppleRuleTarget(rule, account);
        return new MailRuleDefinition(
            Id: $"apple-mail-rule-{StableLocalImportId(account.Id, rule.SourceId)}",
            Name: rule.Name.StartsWith("Apple Mail:", StringComparison.OrdinalIgnoreCase)
                ? rule.Name
                : $"Apple Mail: {rule.Name}",
            Order: order,
            IsEnabled: rule.IsEnabled,
            MatchField: rule.MatchField switch
            {
                AppleMailRuleMatchField.From => MailRuleMatchField.From,
                AppleMailRuleMatchField.To => MailRuleMatchField.To,
                AppleMailRuleMatchField.Subject => MailRuleMatchField.Subject,
                AppleMailRuleMatchField.Body => MailRuleMatchField.Preview,
                _ => MailRuleMatchField.AnyText
            },
            Pattern: rule.Pattern,
            ActionKind: rule.ActionKind switch
            {
                AppleMailRuleActionKind.MarkRead => MailRuleActionKind.MarkRead,
                AppleMailRuleActionKind.Flag => MailRuleActionKind.Flag,
                AppleMailRuleActionKind.MoveToFolder => MailRuleActionKind.MoveToFolder,
                _ => MailRuleActionKind.MarkRead
            },
            TargetId: target.Id,
            TargetName: target.Name,
            TargetProviderPath: target.ProviderPath,
            TargetAccountId: target.AccountId,
            StopProcessing: rule.StopProcessing)
        {
            MatchAccountId = account.Id
        };
    }

    private static RuleTargetDraft ResolveAppleRuleTarget(
        AppleMailRule rule,
        MailAccount account)
    {
        if (rule.ActionKind != AppleMailRuleActionKind.MoveToFolder)
        {
            return new RuleTargetDraft(null, rule.TargetName, rule.TargetProviderPath, null);
        }

        // The raw Apple destination is not an authority for any Tapal folder.
        // Parsed MOVE rules remain held; if that parser gate changes, this
        // projection still cannot produce an actionable target ID by guessing.
        return new RuleTargetDraft(null, rule.TargetName, rule.TargetProviderPath, account.Id);
    }

    [RelayCommand]
    private Task ImportThunderbirdProfileAsync() =>
        RunOwnedLocalImportAsync(ImportThunderbirdProfileCoreAsync);

    private async Task ImportThunderbirdProfileCoreAsync(LocalImportRun ownedRun)
    {
        if (!AllowsAppEffect(TapalAppEffect.ImportOrCleanup)) return;
        if (HoldPickedFileForDifferentImport("Thunderbird profile")) return;
        if (IsThunderbirdRootReviewRunning)
        {
            MailImportStatus = "Finish reviewing Thunderbird folders before starting this import.";
            return;
        }
        // A profile import names its conservative interpretation independently
        // of the nullable direct-file MBOX selection. Capture before any await.
        var messageOptions = MboxImportOptions.ForLocalFile(MboxImportPolicy.ThunderbirdConservativeV1) with { IncludeCleaningEvidence = true };
        var discoveryLimits = ThunderbirdDiscoveryLimits.Default;
        var policy = new LocalImportSourcePolicy(1, (int)messageOptions.Policy,
            messageOptions.MimeLimits.MaximumRawBytes, messageOptions.MimeLimits.MaximumMimeDepth,
            messageOptions.MimeLimits.MaximumEntities, messageOptions.MimeLimits.MaximumDecodedAttachmentBytes,
            messageOptions.MimeLimits.MaximumAggregateDecodedBytes, messageOptions.MimeLimits.MaximumProjectedTextCharacters,
            messageOptions.WireLimits.MaximumRecordBytes, messageOptions.WireLimits.MaximumEnvelopeBytes,
            messageOptions.MaximumThunderbirdHeaderBytes);
        var sourceInput = MailImportPath.Trim();
        var runSourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var headlineRefreshIntent = Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision);
        if (!TryBeginMailImport(out var importOperation, ownedRun)) return;
        var presentation = new MailImportRunPresentation(this, importOperation, runSourceGeneration, headlineRefreshIntent);
        AttachMailImportRunPresentation(presentation, ownedRun);
        CancellationToken cancellationToken = default;
        ImportRunHandle? importRun = null;
        ThunderbirdExternalRootSelection? selectedExternalRoot = null;
        var messages = ThunderbirdMessageCounts.Empty;
        var importedContacts = 0;
        var importedRules = 0;
        var ancillaryReview = 0;
        var ruleReview = 0;
        var missingDates = 0;
        var processedRecords = 0;
        ImportRunMessageCounts Counts() => new(
            messages.CreatedMessageCount, messages.VerifiedDuplicateMessageCount,
            messages.HeldRecordCount, messages.HeldRemainderCount, messages.SkippedSourceFileCount,
            messages.WarningObservationCount, messages.PreservedLegacyCandidateCount)
        {
            AdditionalImportedItemCount = checked(importedContacts + importedRules),
            AdditionalReviewObservationCount = checked(ancillaryReview + ruleReview)
        };
        string CountLabel() =>
            $"{messages.CreatedMessageCount.ToString(CultureInfo.InvariantCulture)} confirmed message import(s), " +
            $"{messages.VerifiedDuplicateMessageCount.ToString(CultureInfo.InvariantCulture)} verified duplicate(s), " +
            $"{messages.HeldRecordCount.ToString(CultureInfo.InvariantCulture)} held record(s), " +
            $"{messages.HeldRemainderCount.ToString(CultureInfo.InvariantCulture)} held source remainder(s), " +
            $"{messages.SkippedSourceFileCount.ToString(CultureInfo.InvariantCulture)} skipped file(s), " +
            $"{messages.WarningObservationCount.ToString(CultureInfo.InvariantCulture)} warning observation(s), " +
            $"{messages.PreservedLegacyCandidateCount.ToString(CultureInfo.InvariantCulture)} preserved legacy candidate observation(s), " +
            $"{importedContacts.ToString(CultureInfo.InvariantCulture)} imported contact(s), {importedRules.ToString(CultureInfo.InvariantCulture)} saved rule(s), " +
            $"{checked(ancillaryReview + ruleReview).ToString(CultureInfo.InvariantCulture)} other review observation(s)";
        async ValueTask CheckpointAsync(CancellationToken token)
        {
            activeMailImportProgress = new LocalImportProgress(processedRecords, messages.CreatedMessageCount,
                messages.VerifiedDuplicateMessageCount, messages.HeldRecordCount, messages.SkippedSourceFileCount);
            if (!await importRunOutcomeStore.CheckpointMessageImportAsync(importRun!, Counts(), DateTimeOffset.UtcNow, token))
                throw new IOException("The durable Thunderbird progress record could not be saved. Confirmed local changes remain.");
        }
        async Task CompleteAsync(ImportRunOutcome outcome)
        {
            if (importRun is null) return;
            if (!await importRunOutcomeStore.CompleteMessageImportAsync(importRun, outcome, Counts(),
                    DateTimeOffset.UtcNow, CancellationToken.None))
                throw new IOException("The durable Thunderbird outcome could not be saved. Confirmed local changes remain.");
            try
            {
                await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
                await RefreshMailImportRollbackAsync(CancellationToken.None);
            }
            catch (Exception)
            { AddAudit("TAPAL", "Thunderbird outcome presentation unavailable", "Saved outcome retained; private details omitted"); }
        }

        try
        {
            cancellationToken = importOperation.Token;
            ResetMailImportReview(presentation, "Thunderbird");
            presentation.SetStatus("Discovering Thunderbird profiles locally…");
            var sourcePath = await ResolveThunderbirdProfileImportPathAsync(sourceInput, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
            {
                presentation.SetStatus("Choose a Thunderbird profile folder before importing. No profile was selected.");
                presentation.SetHeadline("Thunderbird profile not found");
                return;
            }
            selectedExternalRoot = TakeApprovedThunderbirdExternalRoot(
                sourceInput, sourcePath, runSourceGeneration);
            presentation.SetStatus("Importing configured Thunderbird mailboxes using the Thunderbird conservative interpretation. Uncertain framing holds the remaining source for review.");
            presentation.SetHeadline("Importing Thunderbird");
            importRun = await importRunOutcomeStore.StartWithSourcePolicyAsync(
                ImportRunKind.Thunderbird, policy, DateTimeOffset.UtcNow, cancellationToken);
            if (importRun is null)
                throw new IOException("The durable Thunderbird run could not be started. No profile items were written.");
            var result = await new ThunderbirdImportService().ImportAsync(
                new ThunderbirdImportOptions(sourcePath, OwnershipRunFingerprint: importRun.RunFingerprint)
                {
                    MessageOptions = messageOptions,
                    DiscoveryLimits = discoveryLimits,
                    SelectedExternalRoots = selectedExternalRoot is null
                        ? Array.Empty<ThunderbirdExternalRootSelection>()
                        : new ThunderbirdExternalRootSelection[] { selectedExternalRoot },
                    SourceRunStartedAtUtc = importRun.StartedAtUtc
                },
                localStore, cancellationToken, progress: null,
                detailedProgress: async (progress, progressCancellationToken) =>
                {
                    // Save acknowledgements before any checkpoint await can fail.
                    messages = progress.Messages;
                    importedContacts = progress.ImportedContacts;
                    ancillaryReview = progress.AncillaryReviewCount;
                    missingDates = progress.MissingDateImportedMessages;
                    processedRecords = progress.ProcessedRecords;
                    presentation.SetStatus($"Reading Thunderbird locally: {CountLabel()}.");
                    await CheckpointAsync(progressCancellationToken);
                });
            messages = result.MessageCounts;
            importedContacts = result.ImportedContacts;
            ancillaryReview = result.AncillaryReviewCount;
            missingDates = result.MissingDateImportedMessages;
            await CheckpointAsync(cancellationToken);
            await ImportThunderbirdFilterRulesAsync(presentation, result, importRun, cancellationToken,
                async (savedRules, heldRules, token) =>
                {
                    importedRules = savedRules;
                    ruleReview = heldRules;
                    await CheckpointAsync(token);
                });
            BuildThunderbirdImportReview(presentation, result, importedRules);
            presentation.SetStatus($"Thunderbird import finished with {CountLabel()}; {missingDates.ToString(CultureInfo.InvariantCulture)} newly imported message(s) have an unknown date. Local import only; Thunderbird and provider mailboxes were not changed.");
            var counts = Counts();
            var needsReview = counts.LegacyReviewCount > 0 ||
                (counts.LegacyImportedCount == 0 && counts.VerifiedDuplicateMessageCount == 0);
            presentation.SetHeadline(needsReview ? "Thunderbird import needs review" : "Thunderbird import complete");
            await CompleteAsync(needsReview ? ImportRunOutcome.NeedsReview : ImportRunOutcome.Completed);
            AddAudit("User", "Thunderbird profile import completed", presentation.RunStatus ?? "Thunderbird import completed; source details omitted");
        }
        catch (OperationCanceledException)
        {
            if (importRun is null)
            {
                presentation.SetStatus("Thunderbird profile selection stopped before import began.");
                presentation.SetHeadline("Thunderbird discovery stopped");
                return;
            }
            presentation.SetStatus($"Thunderbird import stopped with {CountLabel()}. Rerun the unchanged profile with the recorded conservative interpretation; the import will verify existing local results again.");
            presentation.SetHeadline("Thunderbird import stopped");
            try { await CompleteAsync(ImportRunOutcome.Interrupted); }
            catch (Exception)
            { AddAudit("TAPAL", "Thunderbird interruption outcome unavailable", "Primary cancellation and acknowledged counts retained; private details omitted"); }
        }
        catch (Exception error)
        {
            var externalRootChanged = selectedExternalRoot is not null && error is InvalidDataException &&
                error.Message.StartsWith("A selected Thunderbird external root changed", StringComparison.Ordinal);
            if (externalRootChanged)
                ThunderbirdRootReviewSummary =
                    "The confirmed folder changed or became unavailable. Review the current Thunderbird profile and confirm the exact folder again before retrying.";
            if (importRun is null)
            {
                presentation.SetStatus(externalRootChanged
                    ? "Thunderbird import did not start because the confirmed external folder changed or became unavailable. Review it again."
                    : $"Thunderbird import could not start: {DescribeStartupFailure(error)}");
                presentation.SetHeadline("Thunderbird import not started");
                presentation.AddReviewItem("Review", "Thunderbird profile selection", "Choose a profile",
                    "Profile selection or durable run setup did not finish. No import item writes began.",
                    "Choose the exact profile folder and check source permissions and local storage before retrying.");
                AddAudit("TAPAL", "Thunderbird import setup failed", "Private source and error details omitted");
                return;
            }
            presentation.SetStatus(externalRootChanged
                ? $"Thunderbird import stopped before imported-item writes because the confirmed external folder changed or became unavailable. {CountLabel()}. Review that folder again."
                : $"Thunderbird import failed with {CountLabel()}: {DescribeStartupFailure(error)}");
            presentation.SetHeadline("Thunderbird import failed");
            presentation.AddReviewItem("Failed", "Thunderbird import", "Import stopped",
                "Processing or persistence failed. Counts include acknowledged results only; a failed call does not prove that no commit occurred.",
                "Keep the source and local mail. Resolve the failure, then rerun unchanged sources with the recorded interpretation.");
            AddAudit("TAPAL", "Thunderbird profile import failed", "Private error detail omitted");
            try { await CompleteAsync(ImportRunOutcome.Failed); }
            catch (Exception)
            { AddAudit("TAPAL", "Thunderbird failure outcome unavailable", "Primary failure and acknowledged counts retained; private details omitted"); }
        }
        finally
        {
            try
            {
                if (importRun is not null)
                {
                    try
                    {
                        // Discovery and each atomic message commit maintain counts.
                        // A failure refresh reads committed state without replaying writes.
                        try { await ReloadAccountsAsync(CancellationToken.None,
                            mayPublishHeadline: static () => false); }
                        catch (Exception)
                        { AddAudit("TAPAL", "Thunderbird mailbox refresh unavailable", "Primary import status retained; private details omitted"); }
                    }
                    finally { presentation.RestoreAfterRefresh(); }
                }
            }
            finally { EndMailImport(importOperation); }
        }
    }

    private async Task<ImportRunHandle?> BeginImportRunAsync(ImportRunKind kind, bool requireDurableState = false)
    {
        var handle = await importRunOutcomeStore.StartAsync(kind, DateTimeOffset.UtcNow, CancellationToken.None);
        if (handle is null)
        {
            AddAudit(
                "TAPAL",
                "Import run state unavailable",
                requireDurableState
                    ? $"{ImportRunKindLabel(kind)} import stopped before message writes because durable outcome state is unavailable; source details omitted"
                    : $"{ImportRunKindLabel(kind)} import continued without durable outcome state; source details omitted");
        }

        return handle;
    }

    private async Task FinishImportRunAsync(
        ImportRunHandle? handle,
        ImportRunOutcome outcome,
        int importedCount,
        int skippedCount,
        int reviewCount,
        MailImportRunPresentation? presentation = null)
    {
        if (handle is null)
        {
            return;
        }

        presentation?.BeginEmlOutcomeAttempt(outcome);
        bool saved;
        try
        {
            saved = await importRunOutcomeStore.CompleteAsync(
                handle,
                outcome,
                importedCount,
                skippedCount,
                reviewCount,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            presentation?.RecordEmlOutcomeReceipt(saved);
        }
        catch (Exception error)
        {
            presentation?.RecordEmlOutcomeFailure(error);
            throw;
        }
        if (!saved)
        {
            AddAudit(
                "TAPAL",
                "Import outcome state unavailable",
                $"{ImportRunKindLabel(handle.Kind)} terminal state could not be saved; source details omitted");
            return;
        }

        try
        {
            await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
            await RefreshMailImportRollbackAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            presentation?.RecordEmlOutcomeDeliveryFailure();
            throw;
        }
    }

    private async ValueTask CheckpointImportRunAsync(
        ImportRunHandle? handle,
        LocalImportProgress progress,
        CancellationToken cancellationToken,
        bool force = false)
    {
        activeMailImportProgress = progress;
        if (handle is null || (!force && !ShouldPublishImportProgress(progress)))
        {
            return;
        }

        if (!await importRunOutcomeStore.CheckpointAsync(
                handle,
                progress.ImportedCount,
                progress.DuplicateCount + progress.ReviewCount,
                progress.ConflictCount + progress.ReviewCount,
                DateTimeOffset.UtcNow,
                cancellationToken))
        {
            AddAudit(
                "TAPAL",
                "Import checkpoint state unavailable",
                $"{ImportRunKindLabel(handle.Kind)} progress could not be saved; source details omitted");
        }
    }

    private static bool ShouldPublishImportProgress(LocalImportProgress progress) =>
        progress.ProcessedCount <= 1 || progress.ProcessedCount % 100 == 0;

    private void BuildThunderbirdImportReview(
        MailImportRunPresentation presentation,
        ThunderbirdImportResult result,
        int importedRules)
    {
        var counts = result.MessageCounts;
        if (counts.HeldRecordCount > 0 || counts.HeldRemainderCount > 0 || counts.SkippedSourceFileCount > 0)
            presentation.AddReviewItem("Review", "Thunderbird messages", "Some source content was held",
                $"Held {counts.HeldRecordCount.ToString(CultureInfo.InvariantCulture)} located record(s) and {counts.HeldRemainderCount.ToString(CultureInfo.InvariantCulture)} source remainder(s); skipped {counts.SkippedSourceFileCount.ToString(CultureInfo.InvariantCulture)} source file(s). A held remainder does not estimate unseen messages.",
                "Keep the original profile and earlier imported mail. Resolve the source issue before rerunning unchanged sources with the conservative interpretation.");
        if (counts.WarningObservationCount > 0 || counts.PreservedLegacyCandidateCount > 0)
            presentation.AddReviewItem("Review", "Thunderbird interpretation", "Interpretation and legacy observations",
                $"Recorded {counts.WarningObservationCount.ToString(CultureInfo.InvariantCulture)} interpretation warning(s) and {counts.PreservedLegacyCandidateCount.ToString(CultureInfo.InvariantCulture)} preserved legacy candidate observation(s). Observations need not identify distinct messages.",
                "Retain the source and review potential legacy duplicates before deleting local mail.");
        if (result.MissingDateImportedMessages > 0)
            presentation.AddReviewItem("Review", "Thunderbird message dates", "Unknown message dates retained",
                $"{result.MissingDateImportedMessages.ToString(CultureInfo.InvariantCulture)} newly imported message(s) did not have a usable source date and display Unknown date.",
                "No current date was invented for these messages.");
        foreach (var diagnostic in result.DiscoveryDiagnostics.Where(value => value.RequiresReview).Take(25))
            presentation.AddReviewItem("Review", "Thunderbird configured sources", "Configured mailbox source needs review",
                diagnostic.Code switch
                {
                    ThunderbirdDiscoveryCode.ExternalRootApprovalRequired => "A configured mailbox root is outside the selected profile and was held for explicit source approval.",
                    ThunderbirdDiscoveryCode.MissingRoot => "A configured mailbox root is missing.",
                    ThunderbirdDiscoveryCode.UnsupportedStore => "A configured mailbox storage format is unsupported.",
                    ThunderbirdDiscoveryCode.SymlinkSkipped => "A linked source was excluded by configured-source discovery policy.",
                    ThunderbirdDiscoveryCode.LimitReached => "Configured-source discovery reached a resource limit; the source list is incomplete.",
                    ThunderbirdDiscoveryCode.PossibleRootAlias => "Configured source paths may be aliases and require review before claiming complete migration.",
                    _ => "A configured mailbox source could not be completely resolved or read. The source profile was retained."
                },
                "Review the profile's configured sources. A partial discovery is not a complete profile migration.");
        foreach (var rule in result.FilterRules.Where(rule => !rule.IsSupported))
        {
            presentation.AddReviewItem(
                "Manual",
                $"Thunderbird filter - {ShortSourceLabel(rule.SourceFile, "filter file")}",
                rule.Name,
                string.IsNullOrWhiteSpace(rule.UnsupportedReason)
                    ? "This Thunderbird filter needs manual conversion before Tapal can apply it safely."
                    : rule.UnsupportedReason,
                "Open Settings > Rules and recreate this filter with Tapal's preview/dry-run flow before applying it.");
        }

        if (importedRules > 0)
        {
            presentation.AddReviewItem(
                "Imported",
                "Thunderbird filters",
                $"{importedRules.ToString(CultureInfo.InvariantCulture)} rule(s) imported",
                "Supported Thunderbird filters were converted into local Tapal rule definitions only.",
                "Preview or dry-run imported rules in Settings > Rules before applying them to local mail.");
        }

        if (result.ImportedContacts > 0)
        {
            presentation.AddReviewItem(
                "Imported",
                "Thunderbird address books",
                $"{result.ImportedContacts.ToString(CultureInfo.InvariantCulture)} contact(s) imported",
                $"{result.AddressBookFiles.Count.ToString(CultureInfo.InvariantCulture)} address book file(s) were imported into Tapal's local Contacts store.",
                "Review imported contacts in Contacts. Thunderbird and provider address books were not changed.");
        }

        if (result.ImportedContacts == 0 && result.AddressBookFiles.Count > 0)
        {
            presentation.AddReviewItem(
                "Info",
                "Thunderbird address books",
                "No new contacts written",
                "No new contacts were written; existing matching contacts may already be present.",
                "See other review observations for source or conflict issues.");
        }

        AddSkippedImportReviewItem(presentation,
            "Thunderbird duplicate messages",
            counts.VerifiedDuplicateMessageCount,
            "message(s)",
            "The store verified raw MIME bytes, projection and attachments; existing messages were not rewritten and no new creation ownership was granted.");

        foreach (var error in result.Errors.Take(25))
        {
            presentation.AddReviewItem(
                "Review",
                "Thunderbird import",
                "Item needs review",
                SanitizeImportReviewDetail(error),
                "The source profile was not changed. Review the source item, then rerun import if needed.");
        }

        if (result.Errors.Count > 25)
        {
            presentation.AddReviewItem(
                "Review",
                "Thunderbird import",
                $"{(result.Errors.Count - 25).ToString(CultureInfo.InvariantCulture)} more item(s)",
                "Additional import review items were omitted from this on-screen list to keep Support readable.",
                "Keep the source and review its configured mailboxes; private paths and wire observations are not included in routine redacted support bundles.");
        }
    }

    private async Task<int> ImportThunderbirdFilterRulesAsync(
        MailImportRunPresentation presentation,
        ThunderbirdImportResult result,
        ImportRunHandle? importRun,
        CancellationToken cancellationToken,
        Func<int, int, CancellationToken, ValueTask>? acknowledgedProgress = null)
    {
        var migratedRules = result.FilterRules.Where(rule => rule.IsSupported).ToArray();
        if (migratedRules.Length == 0)
        {
            return 0;
        }

        var rulesSnapshot = await mailRuleService.ReadMutationSnapshotAsync(cancellationToken);
        var existingRules = rulesSnapshot?.Rules.ToList() ?? new List<MailRuleDefinition>();
        var activeRun = await localStore.ReadActiveThunderbirdImportRunAsync(result.Account.Id, cancellationToken);
        if (importRun is not { } verifiedRun || !string.Equals(activeRun, verifiedRun.RunFingerprint, StringComparison.Ordinal))
        {
            foreach (var migratedRule in migratedRules)
                presentation.AddReviewItem("Manual", "Thunderbird filters", migratedRule.Name,
                    "The completed Thunderbird source generation could not be verified; this rule was not imported.",
                    "Review the source and retry the import before creating a local rule.");
            if (acknowledgedProgress is not null)
                await acknowledgedProgress(0, migratedRules.Length, cancellationToken);
            return 0;
        }
        var upserted = 0;
        var heldRules = 0;
        var plannedRules = new List<(MailRuleDefinition Rule, string Fingerprint)>();
        foreach (var migratedRule in migratedRules)
        {
            var rule = ToMailRuleDefinition(
                migratedRule,
                result.Account,
                result.Folders,
                result.FolderSourceIdentities,
                result.DiscoveryIsComplete,
                NextPersistedMailRuleOrder(existingRules),
                verifiedRun.RunFingerprint);
            // Canonicalize the new row before its ownership fingerprint.
            rule = rule with { Name = rule.Name.Trim(), Pattern = rule.Pattern.Trim() };
            if (rule.MatchFolderIds is not { Count: > 0 })
            {
                heldRules++;
                presentation.AddReviewItem("Manual", "Thunderbird filters", migratedRule.Name,
                    "The rule's exact current source folders could not be preserved as a bounded fixed scope. This rule was not imported.",
                    "Review the source folders and set up the intended rule manually.");
                if (acknowledgedProgress is not null)
                    await acknowledgedProgress(0, heldRules, cancellationToken);
                continue;
            }
            if (migratedRule.ActionKind == ThunderbirdFilterRuleActionKind.MoveToFolder &&
                string.IsNullOrWhiteSpace(rule.TargetId))
            {
                heldRules++;
                presentation.AddReviewItem("Manual", "Thunderbird filters", migratedRule.Name,
                    Uri.TryCreate(migratedRule.TargetProviderPath, UriKind.Absolute, out _)
                        ? "Historical Thunderbird mailbox:// and imap:// authorities are not mapped automatically in this import. This move rule was held for manual setup."
                        : "The move target could not be resolved to exactly one current configured folder. Bare-name matching also requires complete source discovery. This rule was not imported.",
                    "Choose the intended account and folder in Settings > Rules, then preview the rule before applying it.");
                if (acknowledgedProgress is not null)
                    await acknowledgedProgress(0, heldRules, cancellationToken);
                continue;
            }
            var existingIndex = existingRules.FindIndex(candidate =>
                string.Equals(candidate.Id, rule.Id, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                var existing = existingRules[existingIndex];
                if (existingRules.Count(candidate => string.Equals(candidate.Id, rule.Id, StringComparison.Ordinal)) != 1)
                {
                    heldRules++;
                    presentation.AddReviewItem("Conflict", "Thunderbird filters", existing.Name,
                        "Multiple local rules share this imported id, so the source generation cannot be refreshed safely.",
                        "Resolve the duplicate rules in Settings > Rules before re-importing this filter.");
                    if (acknowledgedProgress is not null)
                        await acknowledgedProgress(0, heldRules, cancellationToken);
                    continue;
                }
                var normalizedIncoming = rule with { Order = existing.Order };
                var existingForSourceComparison = existing with
                {
                    ThunderbirdImportCreationToken = null,
                    ThunderbirdImportCustody = false
                };
                var same = (existing.ThunderbirdImportCreationToken is null || existing.ThunderbirdImportCustody) &&
                    string.Equals(FingerprintImportedRule(existingForSourceComparison),
                    FingerprintImportedRule(normalizedIncoming), StringComparison.Ordinal);
                if (same) continue;
                heldRules++;
                presentation.AddReviewItem(
                    "Conflict",
                    "Thunderbird filters",
                    existing.Name,
                    "A local rule with the same imported id has different content, so Tapal preserved it.",
                    "Review the existing rule and Thunderbird filter before replacing either version.");
                if (acknowledgedProgress is not null)
                    await acknowledgedProgress(0, heldRules, cancellationToken);

                continue;
            }

            rule = rule with
            {
                ThunderbirdImportCreationToken = Guid.NewGuid().ToString("N"),
                ThunderbirdImportCustody = true
            };
            var fingerprint = FingerprintImportedRule(rule);
            if (importRun is not null)
            {
                await localStore.RecordThunderbirdRuleOwnershipAsync(
                    importRun.RunFingerprint,
                    rule.Id,
                    result.Account.Id,
                    rule.ThunderbirdImportCreationToken!,
                    fingerprint,
                    LocalImportOwnedItemState.Planned,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }

            existingRules.Add(rule);
            plannedRules.Add((rule, fingerprint));
            upserted++;
        }

        if (plannedRules.Count == 0)
        {
            return 0;
        }

        // Compare and publish under one retained rules-file lease. A definite
        // mismatch makes no rule write; a save exception remains uncertain.
        if (!await mailRuleService.TryAppendThunderbirdImportRulesAsync(rulesSnapshot, existingRules,
                plannedRules.Select(planned => planned.Rule.Id).ToArray(), cancellationToken))
        {
            await HoldUnpublishedImportRulesAsync(importRun, plannedRules, cancellationToken);
            heldRules += plannedRules.Count;
            foreach (var planned in plannedRules)
                presentation.AddReviewItem("Conflict", "Thunderbird filters", planned.Rule.Name,
                    "The local rules changed after this import read them; this rule was not saved.",
                    "Review the current rules and retry the source import.");
            if (acknowledgedProgress is not null)
                await acknowledgedProgress(0, heldRules, cancellationToken);
            return 0;
        }
        if (acknowledgedProgress is not null)
            await acknowledgedProgress(upserted, heldRules, cancellationToken);

        if (importRun is not null)
        {
            foreach (var planned in plannedRules)
            {
                await localStore.RecordThunderbirdRuleOwnershipAsync(
                    importRun.RunFingerprint,
                    planned.Rule.Id,
                    result.Account.Id,
                    planned.Rule.ThunderbirdImportCreationToken!,
                    planned.Fingerprint,
                    LocalImportOwnedItemState.Committed,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }
        }

        await LoadMailRulesAsync(cancellationToken);
        return upserted;
    }

    private static string FingerprintImportedRule(MailRuleDefinition rule) =>
        MailRuleService.FingerprintForImport(rule);

    private async Task HoldUnpublishedImportRulesAsync(ImportRunHandle? importRun,
        IReadOnlyList<(MailRuleDefinition Rule, string Fingerprint)> plannedRules,
        CancellationToken cancellationToken)
    {
        if (importRun is null) return;
        foreach (var planned in plannedRules)
        {
            if (!await localStore.SetLocalImportOwnedItemStateAsync(importRun.RunFingerprint,
                    LocalImportOwnedItemKind.Rule, planned.Rule.Id, planned.Fingerprint,
                    LocalImportOwnedItemState.Planned, LocalImportOwnedItemState.Preserved,
                    DateTimeOffset.UtcNow, cancellationToken))
                throw new InvalidOperationException("A proposed import-rule receipt changed before its unsaved conflict could be recorded.");
        }
    }

    private static MailRuleDefinition ToMailRuleDefinition(
        ThunderbirdFilterRule rule,
        MailAccount account,
        IReadOnlyList<MailFolder> folders,
        IReadOnlyList<ThunderbirdFolderSourceIdentity> sourceIdentities,
        bool discoveryIsComplete,
        int order,
        string runFingerprint)
    {
        var target = ResolveThunderbirdRuleTarget(rule, account, folders, sourceIdentities, discoveryIsComplete);
        return new MailRuleDefinition(
            Id: $"thunderbird-rule-{runFingerprint}-{StableLocalImportId(account.Id, rule.SourceId)}",
            Name: rule.Name.StartsWith("Thunderbird:", StringComparison.OrdinalIgnoreCase)
                ? rule.Name
                : $"Thunderbird: {rule.Name}",
            Order: order,
            IsEnabled: rule.IsEnabled,
            MatchField: rule.MatchField switch
            {
                ThunderbirdFilterRuleMatchField.From => MailRuleMatchField.From,
                ThunderbirdFilterRuleMatchField.To => MailRuleMatchField.To,
                ThunderbirdFilterRuleMatchField.Subject => MailRuleMatchField.Subject,
                ThunderbirdFilterRuleMatchField.Body => MailRuleMatchField.Preview,
                _ => MailRuleMatchField.AnyText
            },
            Pattern: rule.Pattern,
            ActionKind: rule.ActionKind switch
            {
                ThunderbirdFilterRuleActionKind.MarkRead => MailRuleActionKind.MarkRead,
                ThunderbirdFilterRuleActionKind.Flag => MailRuleActionKind.Flag,
                ThunderbirdFilterRuleActionKind.MoveToFolder => MailRuleActionKind.MoveToFolder,
                ThunderbirdFilterRuleActionKind.ApplyLabel => MailRuleActionKind.ApplyLabel,
                _ => MailRuleActionKind.MarkRead
            },
            TargetId: target.Id,
            TargetName: target.Name,
            TargetProviderPath: target.ProviderPath,
            TargetAccountId: target.AccountId,
            StopProcessing: rule.StopProcessing)
        {
            MatchAccountId = account.Id,
            MatchFolderIds = ResolveThunderbirdRuleMatchFolderIds(rule, account, folders, sourceIdentities, discoveryIsComplete),
            ThunderbirdImportRunFingerprint = runFingerprint
        };
    }

    private static IReadOnlyList<string> ResolveThunderbirdRuleMatchFolderIds(
        ThunderbirdFilterRule rule, MailAccount account, IReadOnlyList<MailFolder> folders,
        IReadOnlyList<ThunderbirdFolderSourceIdentity> sourceIdentities, bool discoveryIsComplete)
    {
        if (!discoveryIsComplete || rule.SourceScope != ThunderbirdFilterSourceScope.AccountEquivalentAtImport ||
            rule.SourceRootIdentity is not { State: ThunderbirdFilterSourceAssociationState.ExactRoot, DiscoveryIsComplete: true } source ||
            source.RootKeys.Count != 1 || source.ServerKeys.Count != 1 ||
            !string.Equals(source.SourceFile, rule.SourceFile, StringComparison.Ordinal)) return [];
        if (sourceIdentities.Count == 0 || sourceIdentities.Count > MailRuleService.MaximumFolderScopeCount ||
            sourceIdentities.Any(identity => !string.Equals(identity.RootKey, source.RootKeys[0], StringComparison.Ordinal))) return [];
        var ids = sourceIdentities.Select(identity => identity.FolderId).ToArray();
        var distinct = ids.ToHashSet(StringComparer.Ordinal);
        if (distinct.Count != ids.Length || folders.Count != ids.Length ||
            folders.Any(folder => !string.Equals(folder.AccountId, account.Id, StringComparison.Ordinal) || !distinct.Contains(folder.Id)) ||
            !distinct.SetEquals(folders.Select(folder => folder.Id))) return [];
        Array.Sort(ids, StringComparer.Ordinal);
        return Array.AsReadOnly(ids);
    }

    private static RuleTargetDraft ResolveThunderbirdRuleTarget(
        ThunderbirdFilterRule rule,
        MailAccount account,
        IReadOnlyList<MailFolder> folders,
        IReadOnlyList<ThunderbirdFolderSourceIdentity> sourceIdentities,
        bool discoveryIsComplete)
    {
        if (rule.ActionKind != ThunderbirdFilterRuleActionKind.MoveToFolder)
        {
            return new RuleTargetDraft(null, rule.TargetName, rule.TargetProviderPath, null);
        }

        // Only current configured-source identities can be destinations. Retained
        // historical collapsed rows must not become an accidental sole fallback.
        var identities = sourceIdentities.ToLookup(identity => identity.FolderId, StringComparer.Ordinal);
        var configuredFolders = folders.Where(folder => identities.Contains(folder.Id)).ToArray();
        // Qualified provider identity wins only when exact and unique. Historical
        // Thunderbird URIs need not equal our new root-qualified provider paths.
        MailFolder[] exact = string.IsNullOrWhiteSpace(rule.TargetProviderPath) ? [] : configuredFolders
            .Where(candidate => string.Equals(candidate.ProviderPath, rule.TargetProviderPath, StringComparison.Ordinal))
            .DistinctBy(candidate => candidate.Id, StringComparer.Ordinal).ToArray();
        // This mapping has no Thunderbird URI-authority proof. A unique leaf in
        // another root is not evidence for mailbox:// or imap:// destinations.
        // Bare-name fallback also needs complete discovery and must not discard
        // a supplied path hierarchy. TargetName was segmented then decoded once.
        var providerPath = rule.TargetProviderPath;
        var mayUseLeaf = discoveryIsComplete &&
            (string.IsNullOrWhiteSpace(providerPath) ||
             (providerPath.IndexOfAny(['/', '\\', ':']) < 0 &&
              !Uri.TryCreate(providerPath, UriKind.Absolute, out _)));
        var candidates = exact.Length > 0 ? exact : mayUseLeaf ? configuredFolders.Where(candidate =>
                identities[candidate.Id].Any(identity => MatchesImportedRuleTarget(identity.DisplayName, rule.TargetName)))
            .DistinctBy(candidate => candidate.Id, StringComparer.Ordinal).ToArray() : [];
        var folder = candidates.Length == 1 ? candidates[0] : null;
        return folder is null
            ? new RuleTargetDraft(null, rule.TargetName, rule.TargetProviderPath, account.Id)
            : new RuleTargetDraft(folder.Id, folder.Name, folder.ProviderPath ?? folder.Name, folder.AccountId);
    }

    private static bool MatchesImportedRuleTarget(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record RuleTargetDraft(
        string? Id,
        string? Name,
        string? ProviderPath,
        string? AccountId);

    private void ShowLocalSourceDiscoveryHold(
        string sourceLabel, LocalSourceDiscoveryResult discovery, MailImportRunPresentation presentation)
    {
        if (presentation.IsCurrent)
            MailImportStatus = $"{sourceLabel} source discovery was incomplete. No source files were imported; check the selected path, permissions and source limits before retrying.";
        _ = SetStatusText($"{sourceLabel} discovery needs review",
            _ => presentation.MayPublishHeadline);
        presentation.AddReviewItem("Review", $"{sourceLabel} discovery", "Source selection held",
            $"{Math.Max(1, discovery.ReviewCount).ToString(CultureInfo.InvariantCulture)} source observation(s); no partial directory selection was imported.",
            "Choose a readable source folder within the import limits. Linked directories require a separate local copy.");
    }

    private static async Task<string> ResolveThunderbirdProfileImportPathAsync(
        string sourcePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var detector = new ThunderbirdProfileDetector();
        var limits = ThunderbirdProfileDetectionLimits.Default;
        ThunderbirdProfileDetectionResult discovery;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            discovery = await detector.DetectAsync(null, limits, cancellationToken);
        }
        else
        {
            // An explicit profile keeps its original lexical identity. Only
            // discovery/native source admission normalizes its access path.
            if (File.Exists(Path.Combine(sourcePath, "prefs.js")) ||
                Directory.Exists(Path.Combine(sourcePath, "Mail")) ||
                Directory.Exists(Path.Combine(sourcePath, "ImapMail")))
                return sourcePath;
            if (!File.Exists(Path.Combine(sourcePath, "profiles.ini")) &&
                !Directory.Exists(Path.Combine(sourcePath, "Profiles")))
                return sourcePath;
            discovery = await detector.DetectRootAsync(sourcePath, limits, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!discovery.IsComplete)
            throw new IOException("Thunderbird profile discovery is incomplete. Choose the exact profile folder and review its source permissions or configuration before importing.");
        var defaults = discovery.Profiles.Where(profile => profile.IsDefault).Take(2).ToArray();
        if (defaults.Length == 1) return defaults[0].Path;
        if (defaults.Length == 0 && discovery.Profiles.Count == 1) return discovery.Profiles[0].Path;
        if (discovery.Profiles.Count == 0) return string.Empty;
        throw new IOException("More than one Thunderbird profile could be selected. Choose the exact profile folder before importing.");
    }

    private static bool IsMboxFile(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".mbox", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".mbx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVCardFile(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".vcf", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".vcard", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIcsFile(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".ics", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".ical", StringComparison.OrdinalIgnoreCase);
    }

    private static string StableLocalImportId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)))[..16].ToLowerInvariant();
    }

    private async Task EnsureImportedMailAccountAsync(CancellationToken cancellationToken)
    {
        await localStore.UpsertAccountAsync(
            new MailAccount(
                ImportedMailAccountId,
                "Imported Mail",
                "imported@local.tapal",
                MailProviderKind.Maildir,
                IsEnabled: false),
            cancellationToken);

        await RefreshImportedMailFolderCountsAsync(cancellationToken);
    }

    private async Task RefreshImportedMailFolderCountsAsync(CancellationToken cancellationToken)
    {
        // The store ignores proposed counts and computes both from scoped
        // persisted messages in the same transaction as this folder metadata.
        await localStore.UpsertLocalImportFoldersAsync(
            ImportedMailAccountId,
            [
                new MailFolder(
                    ImportedMailFolderId,
                    ImportedMailAccountId,
                    "Imported",
                    WellKnownFolder.Custom,
                    "Imported",
                    TotalCount: 0,
                    UnreadCount: 0)
            ],
            cancellationToken);
    }

    private static bool TryBuildImportedEmlMessage(
        string raw,
        out MailMessage message,
        out IReadOnlyList<ParsedMimeAttachment> attachments)
    {
        message = null!;
        attachments = [];
        if (!LooksLikeEml(raw))
        {
            return false;
        }

        var fallbackIdentity =
            $"raw-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRawForComparison(raw)))).ToLowerInvariant()}";
        var parsed = SimpleMimeParser.Parse(raw, fallbackIdentity);
        var id = BuildImportedEmlId(parsed.MessageId);
        var providerMessageId = string.Equals(parsed.MessageId, fallbackIdentity, StringComparison.Ordinal)
            ? null
            : parsed.MessageId;
        attachments = parsed.Attachments;
        var subject = string.IsNullOrWhiteSpace(parsed.Subject)
            ? "(No subject)"
            : parsed.Subject.Trim();
        var from = string.IsNullOrWhiteSpace(parsed.From)
            ? "Unknown sender"
            : parsed.From.Trim();
        var plainTextBody = parsed.PlainTextBody.Trim();
        if (string.IsNullOrWhiteSpace(plainTextBody) && !string.IsNullOrWhiteSpace(parsed.HtmlBody))
        {
            plainTextBody = NormalizePreviewText(parsed.HtmlBody);
        }

        if (string.IsNullOrWhiteSpace(plainTextBody) &&
            string.Equals(subject, "(No subject)", StringComparison.Ordinal) &&
            string.Equals(from, "Unknown sender", StringComparison.Ordinal))
        {
            return false;
        }

        var preview = NormalizePreviewText(string.IsNullOrWhiteSpace(plainTextBody) ? subject : plainTextBody);
        if (preview.Length > 240)
        {
            preview = preview[..237].TrimEnd() + "...";
        }

        var summary = new MailMessageSummary(
            id,
            ImportedMailAccountId,
            ImportedMailFolderId,
            from,
            parsed.To,
            parsed.Cc,
            subject,
            preview,
            parsed.Date,
            IsRead: true,
            IsFlagged: false,
            HasAttachments: attachments.Count > 0,
            ThreadId: providerMessageId,
            ProviderMessageId: providerMessageId);

        message = new MailMessage(
            summary,
            plainTextBody,
            parsed.HtmlBody,
            Parts: [],
            Attachments: [],
            IsBodyTruncated: false);
        return true;
    }

    private async Task SaveImportedMimeAttachmentsAsync(
        string messageId,
        IReadOnlyList<ParsedMimeAttachment> attachments,
        CancellationToken cancellationToken)
    {
        foreach (var attachment in attachments)
        {
            if (attachment.Content.Length == 0)
            {
                continue;
            }

            using var content = new MemoryStream(attachment.Content);
            await localStore.SaveAttachmentAsync(
                messageId,
                attachment.FileName,
                attachment.ContentType,
                content,
                cancellationToken);
        }
    }

    private async Task<LocalImportWriteDisposition> SaveImportedMessageIfNeededAsync(
        MailMessage message,
        string raw,
        IReadOnlyList<ParsedMimeAttachment> attachments,
        ImportRunHandle? importRun,
        CancellationToken cancellationToken)
    {
        var normalizedRaw = NormalizeRawForComparison(raw);
        var contentFingerprint = LocalImportFingerprint.ForMessageRaw(raw);
        var canonicalId = message.Summary.Id;
        var resolvedId = await localStore.ResolveLocalImportMessageIdAsync(
            canonicalId,
            LocalImportLegacyMessageIds.Create(
                LocalImportMessageIdFamily.Direct,
                LocalImportLegacyMessageIds.SourceIdentity(message.Summary, raw)),
            message.Summary.AccountId,
            message.Summary.FolderId,
            contentFingerprint,
            DateTimeOffset.UtcNow,
            cancellationToken) ?? canonicalId;
        if (!string.Equals(resolvedId, canonicalId, StringComparison.Ordinal))
        {
            message = message with { Summary = message.Summary with { Id = resolvedId } };
        }

        var existing = await localStore.ReadMessageAsync(resolvedId, cancellationToken);
        if (existing is not null)
        {
            var existingRaw = await localStore.ReadRawMimeAsync(message.Summary.Id, cancellationToken);
            var sameContent = string.IsNullOrWhiteSpace(existingRaw)
                ? HasSameImportedMessageContent(existing, message)
                : string.Equals(
                    NormalizeRawForComparison(existingRaw),
                    normalizedRaw,
                    StringComparison.Ordinal);
            if (!sameContent)
            {
                return LocalImportWriteDisposition.Conflict;
            }

            var expectedAttachmentCount = attachments.Count(attachment => attachment.Content.Length > 0);
            if (!string.IsNullOrWhiteSpace(existingRaw) &&
                existing.Attachments.Count >= expectedAttachmentCount &&
                await AllImportedAttachmentsReadableAsync(existing.Attachments, cancellationToken))
            {
                return LocalImportWriteDisposition.Duplicate;
            }
        }

        if (existing is null && importRun is not null)
        {
            await localStore.RecordLocalImportOwnershipAsync(
                importRun.RunFingerprint,
                LocalImportOwnedItemKind.Message,
                message.Summary.Id,
                contentFingerprint,
                LocalImportOwnedItemState.Planned,
                DateTimeOffset.UtcNow,
                cancellationToken);
        }

        await localStore.UpsertMessageAsync(message, null, cancellationToken);
        using var rawStream = new MemoryStream(Encoding.UTF8.GetBytes(NormalizeEmlForExport(raw)));
        await localStore.SaveRawMimeAsync(message.Summary.Id, rawStream, cancellationToken);
        await SaveImportedMimeAttachmentsAsync(message.Summary.Id, attachments, cancellationToken);
        if (existing is null && importRun is not null)
        {
            await localStore.RecordLocalImportOwnershipAsync(
                importRun.RunFingerprint,
                LocalImportOwnedItemKind.Message,
                message.Summary.Id,
                contentFingerprint,
                LocalImportOwnedItemState.Committed,
                DateTimeOffset.UtcNow,
                cancellationToken);
        }

        return LocalImportWriteDisposition.Imported;
    }

    private async Task<bool> AllImportedAttachmentsReadableAsync(
        IReadOnlyList<AttachmentMetadata> attachments,
        CancellationToken cancellationToken)
    {
        foreach (var attachment in attachments)
        {
            if (await localStore.ReadAttachmentAsync(attachment.Id, cancellationToken) is null)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasSameImportedMessageContent(MailMessage existing, MailMessage incoming) =>
        string.Equals(existing.Summary.Subject, incoming.Summary.Subject, StringComparison.Ordinal) &&
        string.Equals(existing.Summary.From, incoming.Summary.From, StringComparison.Ordinal) &&
        existing.Summary.To.SequenceEqual(incoming.Summary.To, StringComparer.OrdinalIgnoreCase) &&
        existing.Summary.Cc.SequenceEqual(incoming.Summary.Cc, StringComparer.OrdinalIgnoreCase) &&
        string.Equals(existing.PlainTextBody, incoming.PlainTextBody, StringComparison.Ordinal) &&
        existing.Summary.Date.ToUniversalTime() == incoming.Summary.Date.ToUniversalTime();

    private static string NormalizeRawForComparison(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private enum LocalImportWriteDisposition
    {
        Imported,
        Duplicate,
        Conflict
    }

    private static bool LooksLikeEml(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        var headerEnd = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd <= 0)
        {
            return false;
        }

        var headers = normalized[..headerEnd];
        return headers
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(line =>
                line.StartsWith("From:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("To:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Subject:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Date:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Message-ID:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Message-Id:", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildImportedEmlId(string sourceIdentity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{ImportedMailAccountId}\u001f{sourceIdentity}"));
        return "imported-eml-" + Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

}
