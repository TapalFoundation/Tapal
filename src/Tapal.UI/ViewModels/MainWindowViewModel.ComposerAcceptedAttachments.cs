using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia.Threading;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Core.Security;

namespace Tapal.App.ViewModels;

// The view retains and disposes the accepted storage item. This delegate opens
// that same item once while its picker/drop grant is still held by the view.
internal sealed record AcceptedComposerAttachmentSource(
    string FileName,
    Func<Task<Stream>> OpenReadAsync);

internal readonly record struct ComposerAttachmentIntakeTicket(
    long Lifetime,
    long RecoveryEpoch,
    ComposeDraftViewModel? Composer);

internal enum ComposerAttachmentIntakeOutcome
{
    Handled,
    StoppedComposerChanged
}

public sealed record ComposerAttachmentIntakeNoticeViewModel(string Text);

public sealed partial class MainWindowViewModel
{
    private const string ExistingComposerAttachmentTextHold =
        "Attachment intake stopped because the current draft state cannot be admitted under secure recovery or message limits. Review the draft; earlier additions remain.";

    private readonly ObservableCollection<ComposerAttachmentIntakeNoticeViewModel> recentComposerAttachmentIntakeNotices = [];
    private ReadOnlyObservableCollection<ComposerAttachmentIntakeNoticeViewModel>? readOnlyComposerAttachmentIntakeNotices;
    private readonly List<OutboundAttachmentSanitizationReceipt> composerAttachmentSanitizationReceipts = [];
    private readonly OutboundAttachmentCustodyPool composerOutboundAttachmentPool = new();
    private readonly List<OutboundAttachmentMemoryLease> composerOutboundAttachmentLeases = [];
    private TapalOutboundAttachmentMetadataSanitizer? outboundAttachmentMetadataSanitizer;
    public ReadOnlyObservableCollection<ComposerAttachmentIntakeNoticeViewModel> RecentComposerAttachmentIntakeNotices =>
        readOnlyComposerAttachmentIntakeNotices ??= new(recentComposerAttachmentIntakeNotices);
    public bool HasRecentComposerAttachmentIntakeNotices => recentComposerAttachmentIntakeNotices.Count > 0;
    public IReadOnlyList<OutboundAttachmentSanitizationReceipt> ComposerAttachmentSanitizationReceipts =>
        composerAttachmentSanitizationReceipts.AsReadOnly();
    public long ComposerOutboundAttachmentReservedBytes => composerOutboundAttachmentPool.CurrentReservedBytes;

    internal bool TryCaptureComposerOutboundAttachmentLease(
        ReadOnlySpan<byte> callerBytes,
        string contentType,
        string fileName,
        out OutboundAttachmentMemoryLease? lease,
        out string? error)
    {
        if (!composerOutboundAttachmentPool.TryCaptureImmutableSnapshot(
                callerBytes, contentType, fileName, out lease, out error) ||
            lease is null)
        {
            return false;
        }

        lock (composerOutboundAttachmentLeases)
        {
            composerOutboundAttachmentLeases.Add(lease);
        }
        return true;
    }

    internal void ReleaseComposerOutboundAttachmentLeases()
    {
        OutboundAttachmentMemoryLease[] snapshot;
        lock (composerOutboundAttachmentLeases)
        {
            if (composerOutboundAttachmentLeases.Count == 0)
                return;
            snapshot = composerOutboundAttachmentLeases.ToArray();
            composerOutboundAttachmentLeases.Clear();
        }

        foreach (var lease in snapshot)
        {
            lease.Dispose();
        }
    }

    internal OutboundAttachmentSanitizationOutcome PrepareSanitizedAttachmentForRoute(
        string attachmentId,
        string fileName,
        string contentType,
        ReadOnlyMemory<byte> sourceBytes,
        OutboundAttachmentRoute route,
        bool stripMetadata = true)
    {
        outboundAttachmentMetadataSanitizer ??= new TapalOutboundAttachmentMetadataSanitizer();
        var outcome = outboundAttachmentMetadataSanitizer.PrepareForRoute(
            attachmentId,
            fileName,
            contentType,
            sourceBytes,
            route,
            DateTimeOffset.UtcNow,
            stripMetadata);
        composerAttachmentSanitizationReceipts.Add(outcome.Receipt);
        return outcome;
    }

    internal bool VerifySanitizedAttachmentCapture(
        ReadOnlyMemory<byte> chosenBytes,
        OutboundAttachmentSanitizationReceipt receipt,
        out string verificationSummary)
    {
        outboundAttachmentMetadataSanitizer ??= new TapalOutboundAttachmentMetadataSanitizer();
        return outboundAttachmentMetadataSanitizer.VerifyAtCapture(
            chosenBytes,
            receipt,
            out verificationSummary);
    }

    internal void RecordStoppedComposerAttachmentIntake(int acknowledgedAdditions)
    {
        if (disposed) return;
        var text = acknowledgedAdditions == 0
            ? "An earlier attachment selection stopped when its draft or selection view was no longer current. No additions were acknowledged before the stop; check the attachment list."
            : $"An earlier attachment selection stopped after at least {acknowledgedAdditions} attachment(s) were added. Check the attachment list; closing that draft may have cleared them.";
        void Publish()
        {
            if (disposed) return;
            // Trim first: a synchronous collection observer can throw after Add
            // has already inserted the new notice.
            while (recentComposerAttachmentIntakeNotices.Count >= 4)
                recentComposerAttachmentIntakeNotices.RemoveAt(0);
            recentComposerAttachmentIntakeNotices.Add(new(text));
            OnPropertyChanged(nameof(HasRecentComposerAttachmentIntakeNotices));
        }
        if (Dispatcher.UIThread.CheckAccess()) Publish();
        else Dispatcher.UIThread.Post(Publish);
    }

    internal bool TryCaptureComposerAttachmentIntake(out ComposerAttachmentIntakeTicket ticket)
    {
        ticket = default;
        if (disposed || !IsComposerOpen || !IsComposerEditable) return false;
        ticket = new(
            Interlocked.Read(ref composerAttachmentIntakeVersion),
            composerRecoveryEpoch,
            Composer);
        return true;
    }

    internal bool IsCurrentComposerAttachmentIntake(ComposerAttachmentIntakeTicket ticket) =>
        !disposed && ticket.Composer is not null &&
        IsComposerOpen && IsComposerEditable &&
        ticket.Lifetime == Interlocked.Read(ref composerAttachmentIntakeVersion) &&
        ticket.RecoveryEpoch == composerRecoveryEpoch &&
        ReferenceEquals(ticket.Composer, Composer);

    internal async Task<ComposerAttachmentIntakeOutcome> AddComposerAcceptedAttachmentsAsync(
        IReadOnlyList<AcceptedComposerAttachmentSource> sources,
        int nonFileCount,
        ComposerAttachmentIntakeTicket ticket,
        Func<bool> sourceViewCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(sourceViewCurrent);
        ArgumentOutOfRangeException.ThrowIfNegative(nonFileCount);
        cancellationToken.ThrowIfCancellationRequested();
        var sendProjectionCache = new ComposerAttachmentSendProjectionCache();
        var added = 0;
        ComposerAttachmentIntakeOutcome Stop()
        {
            RecordStoppedComposerAttachmentIntake(added);
            return ComposerAttachmentIntakeOutcome.StoppedComposerChanged;
        }
        if (!IsCurrentAttachmentIntake()) return Stop();
        using var inputAdmission = ticket.Composer?.TryBeginAttachmentInput();
        if (inputAdmission is null) return Stop();

        if (sources.Count == 0 && nonFileCount == 0)
        {
            StatusText = "No attachment files selected";
            return ComposerAttachmentIntakeOutcome.Handled;
        }

        var ordinarySkipped = 0;
        var oversized = 0;
        var unsafeType = 0;
        var invalidOrMissing = 0;
        var resourceLimited = 0;
        var textLimited = 0;
        var addedLarge = 0;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentAttachmentIntake()) return Stop();

            if (source is null || source.FileName is null ||
                source.FileName.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                string.IsNullOrWhiteSpace(source.FileName) ||
                source.FileName.Contains('/') || source.FileName.Contains('\\'))
            {
                RecordPolicySkip(AttachmentOpenDecision.BlockInvalidName);
                continue;
            }

            var fileName = source.FileName;
            var contentType = GuessComposerAttachmentContentType(fileName);
            var safetyCheck = new AttachmentMetadata(
                Id: $"composer-{Guid.NewGuid():N}",
                FileName: fileName,
                ContentType: contentType,
                SizeBytes: 0,
                ContentHash: string.Empty,
                StorageKey: string.Empty);
            // A provider stream need not support Length. Check name/type before
            // opening, then enforce size from bytes read through the shared cap.
            var initialDecision = AttachmentOpenPolicy.HighProfileDefault.Evaluate(safetyCheck);
            if (initialDecision != AttachmentOpenDecision.AllowWithConfirmation)
            {
                RecordPolicySkip(initialDecision);
                continue;
            }

            if (Composer.Attachments.Count >= DraftRequestCapture.MaximumAttachments ||
                Composer.AttachmentBytes >= DraftRequestCapture.MaximumAggregateAttachmentBytes)
            {
                RecordResourceSkip();
                continue;
            }
            var textAdmission = EvaluateComposerAttachmentMetadata(
                fileName, contentType, sendProjectionCache, cancellationToken);
            if (textAdmission == ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable)
            {
                StatusText = ExistingComposerAttachmentTextHold;
                return ComposerAttachmentIntakeOutcome.Handled;
            }
            if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata)
            {
                RecordPolicySkip(AttachmentOpenDecision.BlockInvalidName);
                continue;
            }
            if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget)
            {
                RecordTextSkip();
                continue;
            }

            byte[]? content = null;
            ComposerAttachmentViewModel? attachment = null;
            var attachmentOwner = Composer.Attachments;
            var transferred = false;
            try
            {
                try
                {
                    await using var stream = await source.OpenReadAsync()
                        ?? throw new IOException("The selected attachment stream is unavailable.");
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentAttachmentIntake()) return Stop();

                    content = await ReadComposerAttachmentFileBoundedAsync(stream, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           NotSupportedException or ArgumentException or InvalidOperationException or
                           System.Security.SecurityException)
                {
                    if (!IsCurrentAttachmentIntake()) return Stop();
                    ordinarySkipped++;
                    invalidOrMissing++;
                    AddAudit("TAPAL", "Attachment skipped", "Accepted file stream unavailable");
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentAttachmentIntake()) return Stop();
                if (content is null)
                {
                    ordinarySkipped++;
                    oversized++;
                    AddAudit("TAPAL", "Attachment blocked", "One attachment exceeded size limit while reading");
                    continue;
                }

                var finalDecision = AttachmentOpenPolicy.HighProfileDefault.Evaluate(
                    safetyCheck with { SizeBytes = content.LongLength });
                if (finalDecision != AttachmentOpenDecision.AllowWithConfirmation)
                {
                    RecordPolicySkip(finalDecision);
                    continue;
                }

                if (Composer.Attachments.Count >= DraftRequestCapture.MaximumAttachments ||
                    content.LongLength > DraftRequestCapture.MaximumAggregateAttachmentBytes - Composer.AttachmentBytes)
                {
                    RecordResourceSkip();
                    continue;
                }

                var contentSafety = AttachmentContentSafetyInspector.Inspect(content);
                if (!contentSafety.IsAllowed)
                {
                    ordinarySkipped++;
                    unsafeType++;
                    AddAudit("TAPAL", "Attachment content blocked", $"One attachment: {contentSafety.Decision}");
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentAttachmentIntake()) return Stop();

                textAdmission = EvaluateComposerAttachmentMetadata(
                    fileName, contentType, sendProjectionCache, cancellationToken);
                if (textAdmission == ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable)
                {
                    StatusText = ExistingComposerAttachmentTextHold;
                    return ComposerAttachmentIntakeOutcome.Handled;
                }
                if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata)
                {
                    RecordPolicySkip(AttachmentOpenDecision.BlockInvalidName);
                    continue;
                }
                if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget)
                {
                    RecordTextSkip();
                    continue;
                }

                // Attachment content can change without the recovery epoch.
                // Re-read the live draft budget immediately before transfer.
                if (Composer.Attachments.Count >= DraftRequestCapture.MaximumAttachments ||
                    content.LongLength > DraftRequestCapture.MaximumAggregateAttachmentBytes - Composer.AttachmentBytes)
                {
                    RecordResourceSkip();
                    continue;
                }

                attachment = new ComposerAttachmentViewModel(
                    fileName, contentType, content, RemoveComposerAttachment);
                attachmentOwner.Add(attachment);
                transferred = true;
                if (attachment.IsLarge) addedLarge++;
                added++;
                AddAudit("User", "Attachment added", "One accepted attachment");
            }
            finally
            {
                // An observable-collection callback may throw after the add.
                // The composer owns any array already present in its list.
                if (!transferred && content is not null &&
                    (attachment is null || !attachmentOwner.Contains(attachment)))
                    CryptographicOperations.ZeroMemory(content);
            }
        }

        if (!IsCurrentAttachmentIntake()) return Stop();
        var notice = BuildComposerAttachmentSafetyNotice(
            addedLarge, oversized, unsafeType, invalidOrMissing);
        if (resourceLimited > 0)
            notice += " The draft attachment count or total-size limit was reached; some selected files were skipped.";
        if (textLimited > 0)
            notice += " The draft text limit was reached; some selected files were skipped.";
        ComposerAttachmentSafetyNotice = notice;
        if (!IsCurrentAttachmentIntake()) return Stop();

        var summary = BuildComposerAttachmentImportSummary(
            added, ordinarySkipped, oversized, unsafeType, invalidOrMissing, addedLarge);
        if (resourceLimited > 0)
            summary += $" {CountPhrase(resourceLimited, "file was", "files were")} skipped because the draft attachment count or total-size limit was reached.";
        if (textLimited > 0)
            summary += $" {CountPhrase(textLimited, "file was", "files were")} skipped because attachment metadata would exceed the draft text limit.";
        if (nonFileCount > 0)
            summary += $" {CountPhrase(nonFileCount, "non-file selection was", "non-file selections were")} not attached.";
        StatusText = summary;
        return ComposerAttachmentIntakeOutcome.Handled;

        void RecordPolicySkip(AttachmentOpenDecision decision)
        {
            ordinarySkipped++;
            switch (decision)
            {
                case AttachmentOpenDecision.BlockOversized:
                    oversized++;
                    break;
                case AttachmentOpenDecision.BlockInvalidName:
                    invalidOrMissing++;
                    break;
                default:
                    unsafeType++;
                    break;
            }

            AddAudit("TAPAL", "Attachment blocked", $"One accepted attachment: {decision}");
        }

        void RecordResourceSkip()
        {
            resourceLimited++;
            AddAudit("TAPAL", "Attachment blocked", "Draft attachment resource limit");
        }

        void RecordTextSkip()
        {
            textLimited++;
            AddAudit("TAPAL", "Attachment blocked", "Draft attachment text limit");
        }

        bool IsCurrentAttachmentIntake() =>
            sourceViewCurrent() && IsCurrentComposerAttachmentIntake(ticket);
    }

    public async Task AddComposerAttachmentFilesAsync(
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        if (!IsComposerOpen || !IsComposerEditable) return;
        using var inputAdmission = Composer.TryBeginAttachmentInput();
        if (inputAdmission is null) return;
        var sendProjectionCache = new ComposerAttachmentSendProjectionCache();
        var attachmentEpoch = composerRecoveryEpoch;
        var attachmentLifetime = Interlocked.Read(ref composerAttachmentIntakeVersion);
        var attachmentComposer = Composer;
        var added = 0;
        bool CurrentIntake() => !disposed && IsComposerOpen && IsComposerEditable &&
            attachmentEpoch == composerRecoveryEpoch &&
            attachmentLifetime == Interlocked.Read(ref composerAttachmentIntakeVersion) &&
            ReferenceEquals(attachmentComposer, Composer);
        void StopStaleIntake() => RecordStoppedComposerAttachmentIntake(added);
        const int maximumPathCharacters = 32 * 1024;
        const int maximumBatchPathCharacters = 1024 * 1024;
        var paths = new List<string>(DraftRequestCapture.MaximumAttachments);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var suppliedEntries = 0;
        var suppliedCharacters = 0;
        foreach (var path in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++suppliedEntries > DraftRequestCapture.MaximumAttachments)
            {
                if (!CurrentIntake()) { StopStaleIntake(); return; }
                StatusText = "Too many attachment paths were provided (limit 256). No files from this selection were attached.";
                return;
            }

            // Bound raw input before whitespace scanning or Trim can copy it.
            if (path is not null &&
                (path.Length > maximumPathCharacters ||
                 path.Length > maximumBatchPathCharacters - suppliedCharacters))
            {
                if (!CurrentIntake()) { StopStaleIntake(); return; }
                StatusText = "Attachment path input is too long. No files from this selection were attached.";
                return;
            }

            suppliedCharacters += path?.Length ?? 0;
            if (string.IsNullOrWhiteSpace(path)) continue;
            var trimmed = path.Trim();
            if (seenPaths.Add(trimmed)) paths.Add(trimmed);
        }

        if (!CurrentIntake()) { StopStaleIntake(); return; }
        if (paths.Count == 0)
        {
            StatusText = "No attachment files selected";
            return;
        }

        var skipped = 0;
        var oversized = 0;
        var unsafeType = 0;
        var invalidOrMissing = 0;
        var capacityLimited = 0;
        var textLimited = 0;
        var addedLarge = 0;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CurrentIntake()) { StopStaleIntake(); return; }
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName) ||
                fileName.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                !File.Exists(path) || Directory.Exists(path))
            {
                skipped++;
                invalidOrMissing++;
                AddAudit("TAPAL", "Attachment skipped", "Invalid or unavailable file");
                continue;
            }

            if (!TryObserveComposerAttachmentBudget(out var attachmentCount, out _))
            {
                StatusText = "Attachment intake stopped because the current draft attachment list could not be verified. Review the attachment list; earlier additions remain.";
                return;
            }

            if (attachmentCount >= DraftRequestCapture.MaximumAttachments)
            {
                capacityLimited++;
                AddAudit("TAPAL", "Attachment blocked", "Draft attachment resource limit");
                continue;
            }

            var contentType = GuessComposerAttachmentContentType(fileName);
            var textAdmission = EvaluateComposerAttachmentMetadata(
                fileName, contentType, sendProjectionCache, cancellationToken);
            if (textAdmission == ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable)
            {
                StatusText = ExistingComposerAttachmentTextHold;
                return;
            }
            if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata)
            {
                skipped++;
                invalidOrMissing++;
                AddAudit("TAPAL", "Attachment blocked", "One attachment: invalid metadata");
                continue;
            }
            if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget)
            {
                RecordTextSkip();
                continue;
            }
            var attachmentOwner = Composer.Attachments;
            byte[]? content = null;
            ComposerAttachmentViewModel? attachment = null;
            var transferred = false;
            try
            {
                AttachmentMetadata safetyCheck;
                try
                {
                    await using (var stream = new FileStream(
                                     path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                     bufferSize: 64 * 1024,
                                     options: FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        safetyCheck = new AttachmentMetadata(
                            Id: $"composer-{Guid.NewGuid():N}",
                            FileName: fileName,
                            ContentType: contentType,
                            SizeBytes: stream.Length,
                            ContentHash: string.Empty,
                            StorageKey: string.Empty);
                        var decision = AttachmentOpenPolicy.HighProfileDefault.Evaluate(safetyCheck);
                        if (decision != AttachmentOpenDecision.AllowWithConfirmation)
                        {
                            skipped++;
                            switch (decision)
                            {
                                case AttachmentOpenDecision.BlockOversized:
                                    oversized++;
                                    break;
                                case AttachmentOpenDecision.BlockInvalidName:
                                    invalidOrMissing++;
                                    break;
                                default:
                                    unsafeType++;
                                    break;
                            }

                            AddAudit("TAPAL", "Attachment blocked", $"One attachment: {decision}");
                            continue;
                        }

                        if (!TryObserveComposerAttachmentBudget(out attachmentCount, out var attachmentBytes))
                        {
                            StatusText = "Attachment intake stopped because the current draft attachment list could not be verified. Review the attachment list; earlier additions remain.";
                            return;
                        }

                        if (attachmentCount >= DraftRequestCapture.MaximumAttachments ||
                            stream.Length > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes)
                        {
                            capacityLimited++;
                            AddAudit("TAPAL", "Attachment blocked", "Draft attachment resource limit");
                            continue;
                        }

                        content = await ReadComposerAttachmentFileBoundedAsync(stream, cancellationToken);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           NotSupportedException or ArgumentException or System.Security.SecurityException)
                {
                    skipped++;
                    invalidOrMissing++;
                    AddAudit("TAPAL", "Attachment skipped", "Invalid or unavailable file");
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!CurrentIntake()) { StopStaleIntake(); return; }
                if (content is null)
                {
                    skipped++;
                    oversized++;
                    AddAudit("TAPAL", "Attachment blocked", "One attachment: grew beyond size limit while reading");
                    continue;
                }

                var finalDecision = AttachmentOpenPolicy.HighProfileDefault.Evaluate(
                    safetyCheck with { SizeBytes = content.LongLength });
                if (finalDecision != AttachmentOpenDecision.AllowWithConfirmation)
                {
                    skipped++;
                    switch (finalDecision)
                    {
                        case AttachmentOpenDecision.BlockOversized:
                            oversized++;
                            break;
                        case AttachmentOpenDecision.BlockInvalidName:
                            invalidOrMissing++;
                            break;
                        default:
                            unsafeType++;
                            break;
                    }

                    AddAudit("TAPAL", "Attachment blocked", $"One attachment: {finalDecision}");
                    continue;
                }

                var contentSafety = AttachmentContentSafetyInspector.Inspect(content);
                if (!contentSafety.IsAllowed)
                {
                    skipped++;
                    unsafeType++;
                    AddAudit("TAPAL", "Attachment content blocked", $"One attachment: {contentSafety.Decision}");
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!CurrentIntake()) { StopStaleIntake(); return; }
                textAdmission = EvaluateComposerAttachmentMetadata(
                    fileName, contentType, sendProjectionCache, cancellationToken);
                if (textAdmission == ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable)
                {
                    StatusText = ExistingComposerAttachmentTextHold;
                    return;
                }
                if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata)
                {
                    skipped++;
                    invalidOrMissing++;
                    AddAudit("TAPAL", "Attachment blocked", "One attachment: invalid metadata");
                    continue;
                }
                if (textAdmission == ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget)
                {
                    RecordTextSkip();
                    continue;
                }
                if (!TryObserveComposerAttachmentBudget(out attachmentCount, out var currentAttachmentBytes))
                {
                    StatusText = "Attachment intake stopped because the current draft attachment list could not be verified. Review the attachment list; earlier additions remain.";
                    return;
                }

                if (attachmentCount >= DraftRequestCapture.MaximumAttachments ||
                    content.LongLength > DraftRequestCapture.MaximumAggregateAttachmentBytes - currentAttachmentBytes)
                {
                    capacityLimited++;
                    AddAudit("TAPAL", "Attachment blocked", "Draft attachment resource limit");
                    continue;
                }

                attachment = new ComposerAttachmentViewModel(
                    fileName,
                    contentType,
                    content,
                    RemoveComposerAttachment);
                attachmentOwner.Add(attachment);
                transferred = true;
                if (attachment.IsLarge)
                {
                    addedLarge++;
                }

                added++;
                AddAudit("User", "Attachment added", "One attachment");
            }
            finally
            {
                // A collection callback can throw after insertion. Retained arrays
                // belong to the composer even if Add did not return normally.
                if (!transferred && content is not null &&
                    (attachment is null || !attachmentOwner.Contains(attachment)))
                    CryptographicOperations.ZeroMemory(content);
            }
        }

        if (!CurrentIntake()) { StopStaleIntake(); return; }
        var notice = BuildComposerAttachmentSafetyNotice(
            addedLarge,
            oversized,
            unsafeType,
            invalidOrMissing);
        if (capacityLimited > 0)
            notice += " Draft attachment capacity reached (256 files or 32 MiB total); some selected files were skipped.";
        if (textLimited > 0)
            notice += " The draft text limit was reached; some selected files were skipped.";
        ComposerAttachmentSafetyNotice = notice;
        if (!CurrentIntake()) { StopStaleIntake(); return; }

        var summary = BuildComposerAttachmentImportSummary(
            added,
            skipped,
            oversized,
            unsafeType,
            invalidOrMissing,
            addedLarge);
        if (capacityLimited > 0)
            summary += $" {CountPhrase(capacityLimited, "file was", "files were")} skipped because draft attachment capacity was reached (256 files or 32 MiB total).";
        if (textLimited > 0)
            summary += $" {CountPhrase(textLimited, "file was", "files were")} skipped because attachment metadata would exceed the draft text limit.";
        StatusText = summary;

        void RecordTextSkip()
        {
            textLimited++;
            AddAudit("TAPAL", "Attachment blocked", "Draft attachment text limit");
        }
    }

    private bool TryObserveComposerAttachmentBudget(out int count, out long aggregateBytes)
    {
        count = Composer.Attachments.Count;
        aggregateBytes = 0;
        if (count > DraftRequestCapture.MaximumAttachments) return false;

        foreach (var attachment in Composer.Attachments)
        {
            if (attachment is null || attachment.Content is null ||
                string.IsNullOrWhiteSpace(attachment.FileName) ||
                attachment.FileName.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                string.IsNullOrWhiteSpace(attachment.ContentType) ||
                attachment.ContentType.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                attachment.Content.LongLength > DraftRequestCapture.MaximumAttachmentBytes ||
                attachment.Content.LongLength > DraftRequestCapture.MaximumAggregateAttachmentBytes - aggregateBytes)
                return false;

            aggregateBytes += attachment.Content.LongLength;
        }

        return true;
    }

    private ComposerAttachmentMetadataAdmission EvaluateComposerAttachmentMetadata(
        string fileName,
        string contentType,
        ComposerAttachmentSendProjectionCache sendProjectionCache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recovery = EvaluateComposerRecoveryAttachmentText(fileName, contentType);
        if (recovery == ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable)
            return recovery;

        var send = ComposerDraftSaveCapture.EvaluateAttachmentMetadata(
            Composer, fileName, contentType, sendProjectionCache, cancellationToken);
        if (send == ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable)
            return send;
        if (recovery == ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata ||
            send == ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata)
            return ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata;
        if (recovery == ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget ||
            send == ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget)
            return ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget;
        return ComposerAttachmentMetadataAdmission.Allowed;
    }

    private ComposerAttachmentMetadataAdmission EvaluateComposerRecoveryAttachmentText(
        string fileName,
        string contentType)
    {
        try
        {
            AdmitComposerRecoverySource();
        }
        catch (InvalidOperationException)
        {
            return ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable;
        }

        long remaining = DraftRequestCapture.MaximumTextCharacters;
        foreach (var value in new[]
                 {
                     Composer.From, Composer.To, Composer.Cc, Composer.Bcc,
                     Composer.Subject, Composer.Body, composerRecoveryId
                 })
            remaining -= value.Length;
        foreach (var attachment in Composer.Attachments)
            remaining -= attachment.FileName.Length + attachment.ContentType.Length;

        return fileName.Length + contentType.Length <= remaining
            ? ComposerAttachmentMetadataAdmission.Allowed
            : ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget;
    }

    private static async Task<byte[]?> ReadComposerAttachmentFileBoundedAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        const int chunkSize = 64 * 1024;
        var chunk = new byte[chunkSize];
        using var content = new MemoryStream(chunkSize);
        try
        {
            while (true)
            {
                var remaining = ComposerAttachmentLimitBytes - content.Length;
                var readSize = (int)Math.Min(chunk.Length, remaining + 1);
                var read = await stream.ReadAsync(chunk.AsMemory(0, readSize), cancellationToken);
                if (read == 0) return content.ToArray();
                if (read > remaining) return null;
                content.Write(chunk, 0, read);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            CryptographicOperations.ZeroMemory(content.GetBuffer());
        }
    }

    private void RemoveComposerAttachment(ComposerAttachmentViewModel attachment)
    {
        if (!IsComposerEditable) return;
        if (!Composer.Attachments.Remove(attachment))
        {
            return;
        }

        RetireUnretainedAttachmentArrays([attachment.Content]);
        StatusText = $"Removed attachment {attachment.FileName}";
        if (!Composer.HasAttachments)
        {
            ComposerAttachmentSafetyNotice = DefaultComposerAttachmentSafetyNotice;
        }

        AddAudit("User", "Attachment removed", "One attachment");
    }

    private static string BuildComposerAttachmentImportSummary(
        int added,
        int skipped,
        int oversized,
        int unsafeType,
        int invalidOrMissing,
        int addedLarge)
    {
        var parts = new List<string>
        {
            CountPhrase(added, "attachment added", "attachments added")
        };

        if (skipped > 0)
        {
            parts.Add($"{CountPhrase(skipped, "file skipped", "files skipped")} ({BuildComposerAttachmentSkipReason(oversized, unsafeType, invalidOrMissing)})");
        }

        if (addedLarge > 0)
        {
            parts.Add($"{CountPhrase(addedLarge, "large attachment", "large attachments")} needs recipient/provider review");
        }

        return string.Join("; ", parts) + ".";
    }

    private static string BuildComposerAttachmentSafetyNotice(
        int addedLarge,
        int oversized,
        int unsafeType,
        int invalidOrMissing)
    {
        var parts = new List<string>();
        if (addedLarge > 0)
        {
            parts.Add($"{CountPhrase(addedLarge, "large attachment", "large attachments")} added; some providers may reject big messages");
        }

        if (oversized > 0)
        {
            parts.Add($"{CountPhrase(oversized, "file", "files")} over {ComposerAttachmentLimitLabel} skipped");
        }

        if (unsafeType > 0)
        {
            parts.Add($"{CountPhrase(unsafeType, "unsafe file type", "unsafe file types")} skipped");
        }

        if (invalidOrMissing > 0)
        {
            parts.Add($"{CountPhrase(invalidOrMissing, "missing or invalid file", "missing or invalid files")} skipped");
        }

        return parts.Count == 0
            ? DefaultComposerAttachmentSafetyNotice
            : string.Join("; ", parts) + ".";
    }

    private static string BuildComposerAttachmentSkipReason(
        int oversized,
        int unsafeType,
        int invalidOrMissing)
    {
        var reasons = new List<string>();
        if (oversized > 0)
        {
            reasons.Add($"{CountPhrase(oversized, "oversized file", "oversized files")} over {ComposerAttachmentLimitLabel}");
        }

        if (unsafeType > 0)
        {
            reasons.Add(CountPhrase(unsafeType, "unsafe type", "unsafe types"));
        }

        if (invalidOrMissing > 0)
        {
            reasons.Add(CountPhrase(invalidOrMissing, "missing/invalid file", "missing/invalid files"));
        }

        return reasons.Count == 0 ? "blocked by safety policy" : string.Join("; ", reasons);
    }

    private static string GuessComposerAttachmentContentType(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".csv" => "text/csv",
            ".gif" => "image/gif",
            ".htm" or ".html" => "text/html",
            ".ics" => "text/calendar",
            ".jpeg" or ".jpg" => "image/jpeg",
            ".json" => "application/json",
            ".md" => "text/markdown",
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".rtf" => "application/rtf",
            ".txt" => "text/plain",
            ".vcf" => "text/vcard",
            ".webp" => "image/webp",
            ".xml" => "application/xml",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };
}
