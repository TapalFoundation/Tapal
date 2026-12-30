using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Data.Store.Blob;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaximumReaderAttachmentActionTargets = 64;
    private const int MaximumReaderAttachmentActionOutcomes = 32;
    private readonly FilesPageProducerCoordinator readerAttachmentActionProducers = new(4);
    private readonly object readerAttachmentActionOutcomeGate = new();
    private readonly List<ReaderAttachmentActionReceipt> readerAttachmentActionOutcomes = [];
    private long readerAttachmentActionIntent;
    private long readerAttachmentActionOutcomeRevision;
    private long readerAttachmentActionReceiptRevision;
    private int readerAttachmentActionTransitionDepth;
    private int readerAttachmentActionOutcomeNotificationDepth;
    private int readerAttachmentActionOutcomeNotificationHeld;
    private ReaderAttachmentOpenArm? readerAttachmentOpenArm;

    private enum ReaderAttachmentActionKind { Save, SaveAll, Preview, Open }
    private enum ReaderAttachmentItemState
    {
        NotStarted, Held, Missing, Blocked, ExportMayHaveStarted, Saved, Unknown
    }
    private enum ReaderAttachmentOsState
    {
        NotRequested, MayHaveStarted, Accepted, Refused, Unknown
    }

    private sealed record ReaderAttachmentActionAdmission(
        VerifiedMailReaderReceipt Reader,
        MailReaderAdmissionWitness ReaderWitness,
        AccountNodeViewModel Account,
        string? AccountIncarnationId,
        LocalArchiveMessageSource? LocalArchiveSource,
        MessageDetailViewModel Detail,
        AttachmentViewModel[] Targets,
        AttachmentMetadata[] Metadata,
        ReaderAttachmentActionKind Kind,
        long Intent,
        long HeadlineVersion);

    private sealed record ReaderAttachmentOpenArm(
        ReaderAttachmentActionAdmission Admission);

    private sealed record ReaderAttachmentActionItem(
        string AttachmentId, string AttachmentRowIncarnationToken,
        string FileName, ReaderAttachmentItemState State,
        string? ExportFileName = null, string? ExportPath = null);

    private sealed record ReaderAttachmentActionReceipt(
        long Revision, ReaderAttachmentActionKind Kind,
        string AccountId, string? AccountIncarnationId,
        string MessageId, string MessageLocalIncarnationToken,
        string AccountLabel, string MessageSubject,
        DateTimeOffset AdmittedAtUtc,
        IReadOnlyList<ReaderAttachmentActionItem> Items,
        ReaderAttachmentOsState OsState,
        bool Completed);

    private readonly record struct ReaderAttachmentRead(
        byte[]? Bytes, ReaderAttachmentItemState State,
        AttachmentContentSafetyResult? Safety);

    public bool HasUnacknowledgedReaderAttachmentActionOutcomes
    {
        get
        {
            lock (readerAttachmentActionOutcomeGate)
                return readerAttachmentActionOutcomes.Count != 0;
        }
    }

    public string ReaderAttachmentActionOutcomeSummary
    {
        get
        {
            lock (readerAttachmentActionOutcomeGate)
            {
                if (readerAttachmentActionOutcomes.Count == 0)
                    return "No attachment export or external-open result needs review.";
                var first = readerAttachmentActionOutcomes[0];
                var saved = first.Items.Count(item => item.State == ReaderAttachmentItemState.Saved);
                var missing = first.Items.Count(item => item.State == ReaderAttachmentItemState.Missing);
                var blocked = first.Items.Count(item => item.State == ReaderAttachmentItemState.Blocked);
                var unknown = first.Items.Count(item => item.State is
                    ReaderAttachmentItemState.Unknown or ReaderAttachmentItemState.ExportMayHaveStarted);
                var held = first.Items.Count(item => item.State is
                    ReaderAttachmentItemState.Held or ReaderAttachmentItemState.NotStarted);
                var scope = first.Kind switch
                {
                    ReaderAttachmentActionKind.SaveAll => "Save all",
                    ReaderAttachmentActionKind.Open => "Open in default app",
                    _ => "Save"
                };
                var os = first.Kind == ReaderAttachmentActionKind.Open
                    ? first.OsState switch
                    {
                        ReaderAttachmentOsState.Accepted =>
                            " The operating system accepted the prepared local file; completion in the default app is not observable.",
                        ReaderAttachmentOsState.Refused =>
                            " The operating system did not accept the prepared local file.",
                        ReaderAttachmentOsState.Unknown or ReaderAttachmentOsState.MayHaveStarted =>
                            " The operating-system handoff is uncertain; do not assume it failed or retry automatically.",
                        _ => " No operating-system handoff started."
                    }
                    : string.Empty;
                return $"Oldest {scope} result from {first.AdmittedAtUtc.ToLocalTime():g} " +
                    $"for {first.AccountLabel}, " +
                    $"message {first.MessageSubject}: {saved} saved, {missing} unavailable, " +
                    $"{blocked} blocked, {held} held, {unknown} uncertain. " +
                    $"{readerAttachmentActionOutcomes.Count} result(s) awaiting review." +
                    (first.Completed ? string.Empty : " Work is still settling.") + os;
            }
        }
    }

    public string ReaderAttachmentActionOutcomeDetails
    {
        get
        {
            lock (readerAttachmentActionOutcomeGate)
            {
                if (readerAttachmentActionOutcomes.Count == 0) return string.Empty;
                var first = readerAttachmentActionOutcomes[0];
                return string.Join(Environment.NewLine, first.Items.Select(item =>
                    $"{item.FileName}: {ReaderAttachmentItemStateLabel(item.State)}" +
                    (item.ExportPath is null ? string.Empty :
                        $". Export {item.State switch
                        {
                            ReaderAttachmentItemState.Saved => "saved at",
                            _ => "attempted path to inspect (an existing file there is not proof this action created it)"
                        }}: {item.ExportPath}")));
            }
        }
    }

    private static string ReaderAttachmentItemStateLabel(
        ReaderAttachmentItemState state) => state switch
    {
        ReaderAttachmentItemState.Saved => "saved inspected export",
        ReaderAttachmentItemState.Missing => "original content unavailable",
        ReaderAttachmentItemState.Blocked => "blocked by safety policy",
        ReaderAttachmentItemState.Unknown or
            ReaderAttachmentItemState.ExportMayHaveStarted =>
            "export outcome uncertain; inspect the local export folder before retrying",
        ReaderAttachmentItemState.Held =>
            "original source changed or could not be verified",
        _ => "not yet settled"
    };

    private bool CanAcknowledgeReaderAttachmentActionOutcome() =>
        !disposed && statusPresentationActor?.IsCurrentActor == true &&
        Volatile.Read(ref readerAttachmentActionOutcomeNotificationHeld) == 0 &&
        CaptureOldestReaderAttachmentActionOutcome() is
            { Completed: true } oldest &&
        oldest.Items.All(item => item.State is not
            (ReaderAttachmentItemState.NotStarted or
                ReaderAttachmentItemState.ExportMayHaveStarted)) &&
        oldest.OsState != ReaderAttachmentOsState.MayHaveStarted;

    [RelayCommand(CanExecute = nameof(CanAcknowledgeReaderAttachmentActionOutcome))]
    private void AcknowledgeReaderAttachmentActionOutcome()
    {
        if (Volatile.Read(ref readerAttachmentActionOutcomeNotificationDepth) != 0 ||
            !CanAcknowledgeReaderAttachmentActionOutcome()) return;
        lock (readerAttachmentActionOutcomeGate)
        {
            if (readerAttachmentActionOutcomes.Count == 0 ||
                readerAttachmentActionOutcomes[0] is not { Completed: true } oldest ||
                oldest.Items.Any(item => item.State is
                    ReaderAttachmentItemState.NotStarted or
                    ReaderAttachmentItemState.ExportMayHaveStarted) ||
                oldest.OsState == ReaderAttachmentOsState.MayHaveStarted) return;
            readerAttachmentActionOutcomes.RemoveAt(0);
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
        _ = TryPresentReaderAttachmentActionOutcomes();
    }

    [RelayCommand]
    private void RefreshReaderAttachmentActionOutcomes() =>
        _ = TryPresentReaderAttachmentActionOutcomes();

    private ReaderAttachmentActionReceipt? CaptureOldestReaderAttachmentActionOutcome()
    {
        lock (readerAttachmentActionOutcomeGate)
            return readerAttachmentActionOutcomes.Count == 0
                ? null : readerAttachmentActionOutcomes[0];
    }

    private bool TryPresentReaderAttachmentActionOutcomes()
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            Interlocked.CompareExchange(
                ref readerAttachmentActionOutcomeNotificationDepth, 1, 0) != 0)
            return false;
        try
        {
            long revision;
            lock (readerAttachmentActionOutcomeGate)
                revision = readerAttachmentActionOutcomeRevision;
            try
            {
                OnPropertyChanged(nameof(HasUnacknowledgedReaderAttachmentActionOutcomes));
                if (!OwnsReaderAttachmentOutcomeRevision(revision)) return false;
                OnPropertyChanged(nameof(ReaderAttachmentActionOutcomeSummary));
                if (!OwnsReaderAttachmentOutcomeRevision(revision)) return false;
                OnPropertyChanged(nameof(ReaderAttachmentActionOutcomeDetails));
                if (!OwnsReaderAttachmentOutcomeRevision(revision)) return false;
                lock (readerAttachmentActionOutcomeGate)
                {
                    if (readerAttachmentActionOutcomeRevision != revision) return false;
                    Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 0);
                }
                AcknowledgeReaderAttachmentActionOutcomeCommand.NotifyCanExecuteChanged();
                if (!OwnsReaderAttachmentOutcomeRevision(revision))
                    Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
                return OwnsReaderAttachmentOutcomeRevision(revision);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Attachment action result presentation held: {error.GetType().Name}");
                Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
                return false;
            }
        }
        finally { Volatile.Write(ref readerAttachmentActionOutcomeNotificationDepth, 0); }
    }

    private bool OwnsReaderAttachmentOutcomeRevision(long revision)
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true) return false;
        lock (readerAttachmentActionOutcomeGate)
            return readerAttachmentActionOutcomeRevision == revision;
    }

    private long RecordReaderAttachmentActionAdmission(
        ReaderAttachmentActionAdmission admission)
    {
        var revision = Interlocked.Increment(ref readerAttachmentActionReceiptRevision);
        var items = admission.Metadata.Select(metadata => new ReaderAttachmentActionItem(
            metadata.Id, metadata.AttachmentRowIncarnationToken!,
            ShortReaderAttachmentActionLabel(metadata.FileName) is { Length: > 0 }
                fileLabel ? fileLabel : "(unnamed attachment)",
            ReaderAttachmentItemState.NotStarted)).ToArray();
        var receipt = new ReaderAttachmentActionReceipt(revision, admission.Kind,
            admission.ReaderWitness.RowAccountId!,
            admission.AccountIncarnationId,
            admission.ReaderWitness.RowMessageId!,
            admission.ReaderWitness.RowLocalIncarnationToken!,
            ShortReaderAttachmentActionLabel(admission.Account.Name) is { Length: > 0 }
                accountLabel ? accountLabel : "original account",
            ShortReaderAttachmentActionLabel(admission.Reader.Completion.Row!.Subject) is
                { Length: > 0 } subject ? subject : "(no subject)",
            DateTimeOffset.UtcNow, Array.AsReadOnly(items),
            ReaderAttachmentOsState.NotRequested, Completed: false);
        lock (readerAttachmentActionOutcomeGate)
        {
            if (readerAttachmentActionOutcomes.Count >= MaximumReaderAttachmentActionOutcomes)
                throw new InvalidOperationException(
                    "Review existing attachment action results before starting another export.");
            readerAttachmentActionOutcomes.Add(receipt);
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
        return revision;
    }

    private static string ShortReaderAttachmentActionLabel(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        // A provider-controlled subject or filename must not make the
        // retained result grow without bound or inject terminal controls.
        var length = Math.Min(value.Length, 96);
        var label = new StringBuilder(length);
        for (var index = 0; index < length; index++)
        {
            var character = value[index];
            if (char.IsHighSurrogate(character) && index + 1 < length &&
                char.IsLowSurrogate(value[index + 1]))
            {
                label.Append(character);
                label.Append(value[++index]);
            }
            else label.Append(char.IsControl(character) || char.IsSurrogate(character)
                ? ' ' : character);
        }
        var normalized = label.ToString().Trim();
        return value.Length > length ? normalized + "…" : normalized;
    }

    private void RecordReaderAttachmentItemState(
        long revision, int itemIndex, ReaderAttachmentItemState state)
    {
        lock (readerAttachmentActionOutcomeGate)
        {
            var index = readerAttachmentActionOutcomes.FindIndex(item => item.Revision == revision);
            if (index < 0) throw new InvalidOperationException(
                "An attachment export result was lost before its effect settled.");
            var prior = readerAttachmentActionOutcomes[index];
            var items = prior.Items.ToArray();
            items[itemIndex] = items[itemIndex] with { State = state };
            readerAttachmentActionOutcomes[index] = prior with
            { Items = Array.AsReadOnly(items) };
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
    }

    private void RecordReaderAttachmentExportCandidate(
        long revision, int itemIndex, string path)
    {
        var canonicalPath = Path.GetFullPath(path);
        var fileName = Path.GetFileName(canonicalPath);
        lock (readerAttachmentActionOutcomeGate)
        {
            var index = readerAttachmentActionOutcomes.FindIndex(item => item.Revision == revision);
            if (index < 0) throw new InvalidOperationException(
                "An attachment export result was lost before the writer started.");
            var prior = readerAttachmentActionOutcomes[index];
            var items = prior.Items.ToArray();
            if (items[itemIndex].State != ReaderAttachmentItemState.ExportMayHaveStarted ||
                items[itemIndex].ExportPath is not null)
                throw new InvalidOperationException(
                    "An attachment export candidate was recorded out of order.");
            items[itemIndex] = items[itemIndex] with
            { ExportFileName = fileName, ExportPath = canonicalPath };
            readerAttachmentActionOutcomes[index] = prior with
            { Items = Array.AsReadOnly(items) };
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
    }

    private void RecordReaderAttachmentExportSaved(
        long revision, int itemIndex, string path)
    {
        lock (readerAttachmentActionOutcomeGate)
        {
            var index = readerAttachmentActionOutcomes.FindIndex(item => item.Revision == revision);
            if (index < 0) throw new InvalidOperationException(
                "An attachment export result was lost after the writer settled.");
            var prior = readerAttachmentActionOutcomes[index];
            var items = prior.Items.ToArray();
            if (items[itemIndex].State != ReaderAttachmentItemState.ExportMayHaveStarted ||
                !string.Equals(items[itemIndex].ExportPath, path,
                    StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "The settled attachment export did not match its admitted candidate.");
            items[itemIndex] = items[itemIndex] with
            { State = ReaderAttachmentItemState.Saved };
            readerAttachmentActionOutcomes[index] = prior with
            { Items = Array.AsReadOnly(items) };
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
    }

    private void RecordReaderAttachmentOsState(
        long revision, ReaderAttachmentOsState state)
    {
        lock (readerAttachmentActionOutcomeGate)
        {
            var index = readerAttachmentActionOutcomes.FindIndex(item => item.Revision == revision);
            if (index < 0) throw new InvalidOperationException(
                "An attachment operating-system result was lost before settlement.");
            readerAttachmentActionOutcomes[index] =
                readerAttachmentActionOutcomes[index] with { OsState = state };
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
    }

    private void CompleteReaderAttachmentAction(long revision)
    {
        lock (readerAttachmentActionOutcomeGate)
        {
            var index = readerAttachmentActionOutcomes.FindIndex(item => item.Revision == revision);
            if (index < 0) throw new InvalidOperationException(
                "An admitted attachment action was lost before completion.");
            var prior = readerAttachmentActionOutcomes[index];
            var items = prior.Items.Select(item => item.State switch
            {
                ReaderAttachmentItemState.NotStarted =>
                    item with { State = ReaderAttachmentItemState.Held },
                ReaderAttachmentItemState.ExportMayHaveStarted =>
                    item with { State = ReaderAttachmentItemState.Unknown },
                _ => item
            }).ToArray();
            readerAttachmentActionOutcomes[index] = prior with
            {
                Items = Array.AsReadOnly(items),
                OsState = prior.OsState == ReaderAttachmentOsState.MayHaveStarted
                    ? ReaderAttachmentOsState.Unknown : prior.OsState,
                Completed = true
            };
            readerAttachmentActionOutcomeRevision++;
            Volatile.Write(ref readerAttachmentActionOutcomeNotificationHeld, 1);
        }
    }

    private ReaderAttachmentActionAdmission? CaptureReaderAttachmentActionAdmission(
        AttachmentViewModel? selected, ReaderAttachmentActionKind kind, long intent,
        long headlineVersion)
    {
        if (kind == ReaderAttachmentActionKind.Open &&
            !AllowsAppEffect(TapalAppEffect.NativeIntegration)) return null;
        if (disposed || Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) != 0 ||
            Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) != 0 ||
            statusPresentationActor?.IsCurrentActor != true ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            reader.Completion.Row is not { } row ||
            reader.Completion.VerifiedDetail is not { } detail ||
            !ReferenceEquals(detail, SelectedMessageDetail) ||
            !ReferenceEquals(row, SelectedMessage) ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken)) return null;
        var accounts = Accounts.Where(node =>
            !node.IsUnified && string.Equals(node.Id, row.AccountId,
                StringComparison.Ordinal)).Take(2).ToArray();
        if (accounts.Length != 1) return null;
        var archive = detail.LocalArchiveSource;
        var accountIncarnation = accounts[0].AccountIncarnationId;
        if (archive is null ? accountIncarnation is null :
            accountIncarnation is not null || detail.SelectedOriginalAccountIncarnationId is not null ||
            !MatchesLocalArchiveReaderCohort(archive, row.AccountId, row.Id,
                row.Summary.FolderId, row.Summary.LocalIncarnationToken)) return null;
        var targets = selected is null
            ? detail.Attachments.ToArray() : [selected];
        if (targets.Length is < 1 or > MaximumReaderAttachmentActionTargets ||
            targets.Any(item => !detail.Attachments.Contains(item) ||
                (archive is not null ? !archive.MatchesAttachment(item.Attachment) :
                    item.Attachment.AttachmentRowIncarnationToken is not { } token ||
                    !Guid.TryParseExact(token, "N", out var parsed) ||
                    parsed == Guid.Empty ||
                    !string.Equals(token, parsed.ToString("N"), StringComparison.Ordinal))))
            return null;
        var admission = new ReaderAttachmentActionAdmission(reader,
            CaptureMailReaderAdmissionWitness(), accounts[0],
            accountIncarnation, archive, detail, targets,
            targets.Select(item => item.Attachment).ToArray(),
            kind, intent, headlineVersion);
        return OwnsReaderAttachmentAction(admission) ? admission : null;
    }

    private bool OwnsReaderAttachmentAction(ReaderAttachmentActionAdmission admission) =>
        (admission.Kind != ReaderAttachmentActionKind.Open ||
            AllowsAppEffect(TapalAppEffect.NativeIntegration)) &&
        !disposed && Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) == 0 &&
        Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) == 0 &&
        statusPresentationActor?.IsCurrentActor == true &&
        Interlocked.Read(ref readerAttachmentActionIntent) == admission.Intent &&
        OwnsMailReaderAdmissionWitness(admission.ReaderWitness) &&
        ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader) &&
        ReferenceEquals(SelectedMessageDetail, admission.Detail) &&
        admission.Reader.Completion.Row is { } row &&
        string.Equals(row.AccountId, admission.Account.Id, StringComparison.Ordinal) &&
        string.Equals(admission.Account.AccountIncarnationId,
            admission.AccountIncarnationId, StringComparison.Ordinal) &&
        ReferenceEquals(admission.Detail.LocalArchiveSource, admission.LocalArchiveSource) &&
        (admission.LocalArchiveSource is null ||
            admission.AccountIncarnationId is null &&
            admission.Detail.SelectedOriginalAccountIncarnationId is null &&
            MatchesLocalArchiveReaderCohort(admission.LocalArchiveSource, row.AccountId, row.Id,
                row.Summary.FolderId, row.Summary.LocalIncarnationToken) &&
            admission.Metadata.All(admission.LocalArchiveSource.MatchesAttachment)) &&
        Accounts.Count(node => !node.IsUnified &&
            string.Equals(node.Id, row.AccountId, StringComparison.Ordinal)) == 1 &&
        Accounts.Contains(admission.Account) &&
        admission.Targets.Length == admission.Metadata.Length &&
        admission.Targets.Select((item, index) =>
            admission.Detail.Attachments.Contains(item) &&
            ReferenceEquals(item.Attachment, admission.Metadata[index])).All(valid => valid);

    private bool IsCurrentReaderAttachmentActionRow(AttachmentViewModel? attachment) =>
        attachment is not null && !disposed &&
        Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) == 0 &&
        statusPresentationActor?.IsCurrentActor == true &&
        CaptureCurrentVerifiedMailReader() is
            { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader &&
        reader.Completion.Row is { } row &&
        ReferenceEquals(reader.Completion.VerifiedDetail, SelectedMessageDetail) &&
        SelectedMessageDetail.Attachments.Contains(attachment) &&
        (SelectedMessageDetail.LocalArchiveSource is { } archive
            ? SelectedMessageDetail.SelectedOriginalAccountIncarnationId is null &&
              MatchesLocalArchiveReaderCohort(archive, row.AccountId, row.Id,
                  row.Summary.FolderId, row.Summary.LocalIncarnationToken) && archive.MatchesAttachment(attachment.Attachment)
            : attachment.Attachment.AttachmentRowIncarnationToken is { } token &&
              Guid.TryParseExact(token, "N", out var parsed) && parsed != Guid.Empty &&
              string.Equals(token, parsed.ToString("N"), StringComparison.Ordinal)) &&
        Accounts.Count(node => !node.IsUnified &&
            string.Equals(node.Id, row.AccountId, StringComparison.Ordinal)) == 1 &&
        Accounts.Any(node => !node.IsUnified &&
            string.Equals(node.Id, row.AccountId, StringComparison.Ordinal) &&
            (SelectedMessageDetail.LocalArchiveSource is not null
                ? node.AccountIncarnationId is null : !string.IsNullOrWhiteSpace(node.AccountIncarnationId)));

    private static bool MatchesLocalArchiveReaderCohort(LocalArchiveMessageSource source, string accountId,
        string messageId, string folderId, string? generation) =>
        LocalArchiveGeneration.IsCanonical(generation) &&
        string.Equals(source.AccountId, accountId, StringComparison.Ordinal) &&
        string.Equals(source.MessageId, messageId, StringComparison.Ordinal) &&
        string.Equals(source.FolderId, folderId, StringComparison.Ordinal) &&
        string.Equals(source.MessageGeneration, generation, StringComparison.Ordinal);

    private AttachmentMemoryItem ExactReaderAttachmentActionItem(
        ReaderAttachmentActionAdmission admission, AttachmentMetadata metadata)
    {
        var row = admission.Reader.Completion.Row!;
        return new AttachmentMemoryItem(metadata, row.Id, row.AccountId,
            admission.Account.Name, admission.Account.Address,
            admission.Account.IsSyncEnabled, row.Subject, row.Summary.From,
            row.Summary.Date, 0, false)
        {
            HasKnownMessageDate = row.Summary.HasKnownDate,
            AccountIncarnationId = admission.AccountIncarnationId,
            SourceMessageLocalIncarnationToken =
                admission.ReaderWitness.RowLocalIncarnationToken,
            AttachmentRowIncarnationToken =
                metadata.AttachmentRowIncarnationToken
        };
    }

    private async Task<ReaderAttachmentRead> ReadReaderAttachmentActionBytesAsync(
        ReaderAttachmentActionAdmission admission, int index, CancellationToken token)
    {
        var attachment = admission.Targets[index];
        var metadata = admission.Metadata[index];
        if (attachment.IsBlocked ||
            AttachmentOpenPolicy.HighProfileDefault.Evaluate(metadata) !=
                AttachmentOpenDecision.AllowWithConfirmation)
            return new(null, ReaderAttachmentItemState.Blocked, null);
        if (admission.LocalArchiveSource is null && localStore is not IAttachmentSourceVerificationService)
            return new(null, ReaderAttachmentItemState.Held, null);
        byte[]? bytes = null;
        var transferred = false;
        try
        {
            if (admission.LocalArchiveSource is { } archive)
            {
                bytes = await localStore.ReadLocalArchiveAttachmentAsync(archive, metadata,
                    DraftRequestCapture.MaximumAttachmentBytes, token);
                if (bytes is null) return new(null, ReaderAttachmentItemState.Held, null);
            }
            else
            {
                var verifier = (IAttachmentSourceVerificationService)localStore;
                var item = ExactReaderAttachmentActionItem(admission, metadata);
                if ((await verifier.VerifyAttachmentSourceAsync(item, token))
                        .Status != AttachmentSourceVerificationStatus.Verified)
                    return new(null, ReaderAttachmentItemState.Held, null);
                bytes = await localStore.ReadAttachmentBytesForOriginalMessageAsync(
                    metadata, item.MessageId, item.AccountId,
                    admission.AccountIncarnationId!,
                    admission.ReaderWitness.RowLocalIncarnationToken!,
                    DraftRequestCapture.MaximumAttachmentBytes, token);
                if ((await verifier.VerifyAttachmentSourceAsync(item, token))
                        .Status != AttachmentSourceVerificationStatus.Verified)
                    return new(null, ReaderAttachmentItemState.Held, null);
            }
            if (bytes is null)
                return new(null, ReaderAttachmentItemState.Missing, null);
            var safety = AttachmentContentSafetyInspector.Inspect(bytes);
            if (!safety.IsAllowed)
                return new(null, ReaderAttachmentItemState.Blocked, safety);
            transferred = true;
            return new(bytes, ReaderAttachmentItemState.NotStarted, safety);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return new(null, ReaderAttachmentItemState.Held, null); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Original-reader attachment bytes held: {error.GetType().Name}");
            return new(null, ReaderAttachmentItemState.Held, null);
        }
        finally
        {
            if (!transferred && bytes is not null)
                CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void RetireReaderAttachmentActionBeforeContentHold()
    {
        readerAttachmentActionProducers.RevokeCurrent();
        Interlocked.Increment(ref readerAttachmentActionIntent);
        var arm = readerAttachmentOpenArm;
        readerAttachmentOpenArm = null;
        if (arm is { Admission.Targets.Length: 1 })
            arm.Admission.Targets[0].RetireOpenConfirmationWithoutNotifications();
    }

    private Task RunReaderAttachmentActionAsync(
        AttachmentViewModel? attachment, ReaderAttachmentActionKind kind)
    {
        if (disposed || readerAttachmentActionTransitionDepth != 0 ||
            Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) != 0 ||
            statusPresentationActor?.IsCurrentActor != true)
            return Task.CompletedTask;
        var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var ingress = CaptureMailReaderAdmissionWitness();
        var intent = Interlocked.Increment(ref readerAttachmentActionIntent);
        var previousArm = readerAttachmentOpenArm;
        var confirming = kind == ReaderAttachmentActionKind.Open &&
            previousArm is { Admission.Targets.Length: 1 } &&
            ReferenceEquals(previousArm.Admission.Targets[0], attachment) &&
            attachment is { IsOpenConfirmationArmed: true } &&
            OwnsReaderAttachmentAction(previousArm.Admission with { Intent = intent });
        // This command is the new intent even if its source is later held.
        // A prior confirmation cannot be consumed by a callback from its own
        // first activation or by another action that intervened.
        readerAttachmentOpenArm = null;
        var admission = confirming
            ? previousArm!.Admission with
                { Intent = intent, HeadlineVersion = headlineVersion }
            : CaptureReaderAttachmentActionAdmission(
                attachment, kind, intent, headlineVersion);
        readerAttachmentActionTransitionDepth++;
        try
        {
            if (previousArm is { Admission.Targets.Length: 1 } &&
                (kind != ReaderAttachmentActionKind.Open || !confirming))
            {
                var oldSource = previousArm.Admission with { Intent = intent };
                var oldAttachment = oldSource.Targets[0];
                if (OwnsReaderAttachmentAction(oldSource))
                {
                    var priorConfirmationIntent =
                        oldAttachment.OpenConfirmationIntentRevision;
                    var disarmed = oldAttachment.TrySetOpenConfirmationOwned(false,
                        () => OwnsReaderAttachmentAction(oldSource) &&
                            readerAttachmentActionTransitionDepth != 0);
                    if (!disarmed.Confirmed)
                    {
                        ReconcileCurrentReaderOpenConfirmation(oldSource,
                            priorConfirmationIntent + 1);
                        return Task.CompletedTask;
                    }
                }
                else if (!IsCurrentReaderAttachmentActionRow(oldAttachment))
                    oldAttachment.RetireOpenConfirmationWithoutNotifications();
            }
            if (admission is null || !OwnsReaderAttachmentAction(admission))
            {
                if (OwnsMailReaderAdmissionWitness(ingress) &&
                    Interlocked.Read(ref forwardStatusAssignmentVersion) ==
                        headlineVersion)
                {
                    try
                    {
                        _ = SetStatusText(
                            "The original reader or attachment-row lifetime is not verified. Refresh the message before this attachment action; no export or app handoff started.",
                            assignment => assignment == headlineVersion + 1 &&
                                OwnsMailReaderAdmissionWitness(ingress));
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { Debug.WriteLine($"Attachment admission notice held: {error.GetType().Name}"); }
                }
                return Task.CompletedTask;
            }
            if (kind == ReaderAttachmentActionKind.Open)
            {
                if (admission.Targets[0].IsBlocked)
                {
                    var blocked = admission.Targets[0].TrySetOpenStatusOwned(
                        "Opening is blocked by the attachment safety policy.",
                        () => OwnsReaderAttachmentAction(admission));
                    if (blocked.Confirmed)
                        TryPublishReaderAttachmentHeadline(admission,
                            "Attachment open blocked");
                    return Task.CompletedTask;
                }
                if (!confirming)
                {
                    ArmReaderAttachmentOpen(admission);
                    return Task.CompletedTask;
                }
                var priorConfirmationIntent =
                    admission.Targets[0].OpenConfirmationIntentRevision;
                var disarmed = admission.Targets[0].TrySetOpenConfirmationOwned(
                    false, () => OwnsReaderAttachmentAction(admission) &&
                        readerAttachmentActionTransitionDepth != 0);
                if (!disarmed.Confirmed || !OwnsReaderAttachmentAction(admission))
                {
                    ReconcileCurrentReaderOpenConfirmation(admission,
                        priorConfirmationIntent + 1);
                    return Task.CompletedTask;
                }
            }
            if (kind != ReaderAttachmentActionKind.Preview)
            {
                bool atCapacity;
                lock (readerAttachmentActionOutcomeGate)
                    atCapacity = readerAttachmentActionOutcomes.Count >=
                        MaximumReaderAttachmentActionOutcomes;
                if (atCapacity)
                {
                    TryReportReaderAttachmentActionHeld(admission,
                        "Attachment result review is full. Review and acknowledge existing exports before retrying; no new export or app handoff started.");
                    return Task.CompletedTask;
                }
            }
            var start = readerAttachmentActionProducers.TryStartLatest(flight =>
                RunReaderAttachmentActionFlightAsync(flight, admission));
            if (start.Admission != FilesPageProducerAdmission.Accepted)
                TryReportReaderAttachmentActionHeld(admission,
                    start.Admission == FilesPageProducerAdmission.Closed
                        ? "Attachment actions have closed. No new export or app handoff started."
                        : "Attachment actions are busy. Wait for earlier work to settle, then retry; no new export or app handoff started.");
            return start.Producer ?? Task.CompletedTask;
        }
        finally { readerAttachmentActionTransitionDepth--; }
    }

    private void ArmReaderAttachmentOpen(ReaderAttachmentActionAdmission admission)
    {
        var attachment = admission.Targets[0];
        const string disclosure =
            "Confirm Open to export an inspected local copy and ask the operating system to open it in the default app. Tapal cannot observe whether that app finishes opening the file.";
        var status = attachment.TrySetOpenStatusOwned(disclosure,
            () => OwnsReaderAttachmentAction(admission));
        if (!status.Confirmed || !OwnsReaderAttachmentAction(admission)) return;
        var arm = new ReaderAttachmentOpenArm(admission);
        readerAttachmentOpenArm = arm;
        var priorConfirmationIntent = attachment.OpenConfirmationIntentRevision;
        var confirmed = attachment.TrySetOpenConfirmationOwned(true,
            () => ReferenceEquals(readerAttachmentOpenArm, arm) &&
                OwnsReaderAttachmentAction(admission));
        if (!confirmed.Confirmed || !OwnsReaderAttachmentAction(admission))
        {
            if (ReferenceEquals(readerAttachmentOpenArm, arm))
                readerAttachmentOpenArm = null;
            ReconcileCurrentReaderOpenConfirmation(admission,
                priorConfirmationIntent + 1);
            return;
        }
        TryPublishReaderAttachmentHeadline(admission,
            "Confirm attachment export and OS handoff");
    }

    private void ReconcileCurrentReaderOpenConfirmation(
        ReaderAttachmentActionAdmission admission,
        long expectedConfirmationIntent)
    {
        var attachment = admission.Targets[0];
        // A newer direct confirmation edit belongs to B. Its property owner
        // must not be overwritten by A's recovery from a failed callback.
        if (attachment.OpenConfirmationIntentRevision != expectedConfirmationIntent)
            return;
        if (!OwnsReaderAttachmentAction(admission))
        {
            // A masked/replaced row can be retired silently. If this same
            // attachment is still current under a newer owner, leave its
            // state to that owner instead of clearing a newer arm.
            if (!IsCurrentReaderAttachmentActionRow(attachment))
                attachment.RetireOpenConfirmationWithoutNotifications();
            return;
        }
        try
        {
            var disarmed = attachment.TrySetOpenConfirmationOwned(false,
                () => OwnsReaderAttachmentAction(admission) &&
                    readerAttachmentActionTransitionDepth != 0);
            if (!disarmed.Confirmed &&
                !IsCurrentReaderAttachmentActionRow(attachment))
                attachment.RetireOpenConfirmationWithoutNotifications();
            // If a current-row observer faults again, the attachment keeps
            // its raw-event debt. No private arm remains, so a future click
            // can only re-disclose and replay; it cannot start the OS effect.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Attachment confirmation display held: {error.GetType().Name}"); }
    }

    private void TryReportReaderAttachmentActionHeld(
        ReaderAttachmentActionAdmission admission, string copy)
    {
        if (!OwnsReaderAttachmentAction(admission)) return;
        var attachment = admission.Targets[0];
        var status = admission.Kind == ReaderAttachmentActionKind.Open
            ? attachment.TrySetOpenStatusOwned(copy,
                () => OwnsReaderAttachmentAction(admission))
            : attachment.TrySetSaveStatusOwned(copy,
                () => OwnsReaderAttachmentAction(admission));
        if (status.Confirmed && OwnsReaderAttachmentAction(admission))
            TryPublishReaderAttachmentHeadline(admission, copy);
    }

    private void TryPublishReaderAttachmentHeadline(
        ReaderAttachmentActionAdmission admission, string copy)
    {
        var version = admission.HeadlineVersion;
        if (!OwnsReaderAttachmentAction(admission) ||
            Interlocked.Read(ref forwardStatusAssignmentVersion) != version) return;
        try
        {
            _ = SetStatusText(copy, assignment =>
                assignment == version + 1 &&
                OwnsReaderAttachmentAction(admission));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Attachment headline held: {error.GetType().Name}"); }
    }

    private async Task RunReaderAttachmentActionFlightAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderAttachmentActionAdmission admission)
    {
        if (!flight.IsCurrent || !OwnsReaderAttachmentAction(admission)) return;
        if (admission.Kind == ReaderAttachmentActionKind.Preview)
        {
            await RunReaderAttachmentPreviewAsync(flight, admission)
                .ConfigureAwait(false);
            return;
        }
        long revision;
        try { revision = RecordReaderAttachmentActionAdmission(admission); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Attachment result admission held: {error.GetType().Name}");
            TryReportReaderAttachmentActionHeld(admission,
                "Attachment result review is full or unavailable. Review existing results before retrying; no export or app handoff started.");
            return;
        }
        try
        {
            for (var index = 0; index < admission.Targets.Length; index++)
            {
                if (!flight.IsCurrent) break;
                await ProcessReaderAttachmentExportAsync(
                    flight, admission, revision, index).ConfigureAwait(false);
                if (admission.Kind == ReaderAttachmentActionKind.Open) break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Attachment export outcome held: {error.GetType().Name}");
        }
        finally
        {
            CompleteReaderAttachmentAction(revision);
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    _ = TryPresentReaderAttachmentActionOutcomes();
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Debug.WriteLine($"Attachment result display held: {error.GetType().Name}"); }
        }
    }

    private async Task ProcessReaderAttachmentExportAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderAttachmentActionAdmission admission,
        long revision, int index)
    {
        var read = await ReadReaderAttachmentActionBytesAsync(
            admission, index, flight.Token).ConfigureAwait(false);
        var bytes = read.Bytes;
        try
        {
            if (read.State != ReaderAttachmentItemState.NotStarted || bytes is null)
            {
                RecordReaderAttachmentItemState(revision, index, read.State);
                await PublishReaderAttachmentItemStatusAsync(
                    flight, admission, index, read.State, null, read.Safety)
                    .ConfigureAwait(false);
                return;
            }
            Task<(string Path, string FileName)>? writeTask = null;
            var admitted = false;
            var exportMayHaveStarted = false;
            try
            {
                admitted = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (!flight.IsCurrent || !OwnsReaderAttachmentAction(admission) ||
                        admission.Targets[index].IsBlocked) return false;
                    RecordReaderAttachmentItemState(revision, index,
                        ReaderAttachmentItemState.ExportMayHaveStarted);
                    exportMayHaveStarted = true;
                    // This actor turn is the irrevocable logical export start.
                    // Its callback-free may-start receipt precedes the actual
                    // writer Task, which the producer joins even if publication
                    // later reports a fault or the reader changes.
                    writeTask = Task.Run(() => ExportReaderAttachmentBytesAsync(
                        admission, revision, index, bytes));
                    return true;
                }, flight.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Debug.WriteLine($"Attachment export admission held: {error.GetType().Name}"); }
            if (writeTask is null)
            {
                RecordReaderAttachmentItemState(revision, index,
                    exportMayHaveStarted
                        ? ReaderAttachmentItemState.Unknown
                        : ReaderAttachmentItemState.Held);
                return;
            }
            if (!admitted)
                Debug.WriteLine("Attachment export actor receipt unconfirmed after effect start.");
            (string Path, string FileName) exported;
            try
            {
                exported = await writeTask.ConfigureAwait(false);
                RecordReaderAttachmentExportSaved(revision, index, exported.Path);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Attachment export result uncertain: {error.GetType().Name}");
                RecordReaderAttachmentItemState(revision, index,
                    ReaderAttachmentItemState.Unknown);
                return;
            }
            if (admission.Kind == ReaderAttachmentActionKind.Open)
                await OpenExportedReaderAttachmentAsync(
                    flight, admission, revision, exported.Path, exported.FileName)
                    .ConfigureAwait(false);
            else
                await PublishReaderAttachmentItemStatusAsync(
                    flight, admission, index, ReaderAttachmentItemState.Saved,
                    exported.FileName, null).ConfigureAwait(false);
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<(string Path, string FileName)> ExportReaderAttachmentBytesAsync(
        ReaderAttachmentActionAdmission admission, long revision, int index,
        byte[] bytes)
    {
        var directory = Path.Combine(platformServices.Paths.DataDirectory,
            "exports", "attachments",
            admission.Kind == ReaderAttachmentActionKind.Open ? "open" : string.Empty);
        Directory.CreateDirectory(directory);
        var fileName = AttachmentBlobStore.SafeFileName(
            admission.Metadata[index].FileName);
        var path = Path.GetFullPath(UniqueExportPath(directory, fileName));
        // The exact candidate is retained before the filesystem effect. If
        // the writer faults after starting, review can inspect this path
        // without guessing from the original attachment's filename.
        RecordReaderAttachmentExportCandidate(revision, index, path);
        // CreateNew preserves the chosen export if another action races the
        // name lookup. A failure after may-start remains uncertain to the UI.
        await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
            path, bytes, CancellationToken.None).ConfigureAwait(false);
        return (path, Path.GetFileName(path));
    }

    private async Task OpenExportedReaderAttachmentAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderAttachmentActionAdmission admission,
        long revision, string path, string fileName)
    {
        Task<Tapal.Platform.LocalFileLaunchResult>? handoff = null;
        var admitted = false;
        try
        {
            admitted = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent || !OwnsReaderAttachmentAction(admission))
                    return false;
                RecordReaderAttachmentOsState(revision,
                    ReaderAttachmentOsState.MayHaveStarted);
                handoff = platformServices.OpenLocalFileAsync(
                    path, CancellationToken.None);
                return true;
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Attachment OS handoff admission held: {error.GetType().Name}"); }
        if (handoff is null) return;
        if (!admitted)
            Debug.WriteLine("Attachment OS handoff actor receipt unconfirmed after effect start.");
        ReaderAttachmentOsState state;
        try
        {
            var result = await handoff.ConfigureAwait(false);
            state = result is null ? ReaderAttachmentOsState.Unknown :
                result.Succeeded ? ReaderAttachmentOsState.Accepted :
                    ReaderAttachmentOsState.Refused;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Attachment OS handoff result unknown: {error.GetType().Name}");
            state = ReaderAttachmentOsState.Unknown;
        }
        RecordReaderAttachmentOsState(revision, state);
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsReaderAttachmentAction(admission) || !flight.IsCurrent)
                    return false;
                var attachment = admission.Targets[0];
                var copy = state switch
                {
                    ReaderAttachmentOsState.Accepted =>
                        $"The operating system accepted {fileName} for the default app; app completion is not observable.",
                    ReaderAttachmentOsState.Refused =>
                        $"The operating system did not accept {fileName}. The inspected export remains in Tapal's attachments/open folder.",
                    _ =>
                        $"The default-app handoff for {fileName} is uncertain. Review the retained result before trying again."
                };
                var status = attachment.TrySetOpenStatusOwned(copy,
                    () => OwnsReaderAttachmentAction(admission) && flight.IsCurrent);
                if (!status.Confirmed || !OwnsReaderAttachmentAction(admission))
                    return false;
                TryPublishReaderAttachmentHeadline(admission, copy);
                if (OwnsReaderAttachmentAction(admission))
                    AddAudit(state == ReaderAttachmentOsState.Accepted ? "User" : "TAPAL",
                        "Attachment OS handoff observed", "One inspected local export");
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Attachment OS result display held: {error.GetType().Name}"); }
    }

    private async Task PublishReaderAttachmentItemStatusAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderAttachmentActionAdmission admission,
        int index, ReaderAttachmentItemState state,
        string? exportedName, AttachmentContentSafetyResult? safety)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                var attachment = admission.Targets[index];
                bool Owns() => flight.IsCurrent && OwnsReaderAttachmentAction(admission);
                if (safety is { IsAllowed: false })
                    attachment.BlockUnsafeContent(safety.Detail, Owns);
                if (!Owns()) return false;
                var copy = state switch
                {
                    ReaderAttachmentItemState.Saved =>
                        $"Saved an inspected local copy as {exportedName}.",
                    ReaderAttachmentItemState.Missing =>
                        "The original attachment content is unavailable. Check Recovery can offer a separately confirmed full account sync.",
                    ReaderAttachmentItemState.Blocked =>
                        "The attachment is blocked by the safety policy.",
                    ReaderAttachmentItemState.Unknown =>
                        "The local export result is uncertain. Review retained results before trying again.",
                    _ =>
                        "The original attachment changed or could not be verified. Refresh the reader before retrying."
                };
                var status = admission.Kind == ReaderAttachmentActionKind.Open
                    ? attachment.TrySetOpenStatusOwned(copy, Owns)
                    : attachment.TrySetSaveStatusOwned(copy, Owns);
                if (!status.Confirmed || !Owns()) return false;
                TryPublishReaderAttachmentHeadline(admission, copy);
                if (Owns())
                    AddAudit(state == ReaderAttachmentItemState.Saved ? "User" : "TAPAL",
                        admission.Kind == ReaderAttachmentActionKind.Open
                            ? "Attachment inspected export prepared"
                            : "Attachment save result observed",
                        "One original attachment");
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Attachment status display held: {error.GetType().Name}"); }
    }

    private async Task RunReaderAttachmentPreviewAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderAttachmentActionAdmission admission)
    {
        var read = await ReadReaderAttachmentActionBytesAsync(
            admission, 0, flight.Token).ConfigureAwait(false);
        var bytes = read.Bytes;
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                var attachment = admission.Targets[0];
                bool Owns() => flight.IsCurrent && OwnsReaderAttachmentAction(admission);
                if (read.Safety is { IsAllowed: false } safety)
                    attachment.BlockUnsafeContent(safety.Detail, Owns);
                if (!Owns()) return false;
                Bitmap? image = null;
                string text = string.Empty;
                string status;
                if (read.State == ReaderAttachmentItemState.Missing)
                    status = "Original attachment content is unavailable. Check Recovery before previewing it.";
                else if (read.State == ReaderAttachmentItemState.Blocked)
                    status = "Preview blocked by the attachment safety policy.";
                else if (read.State == ReaderAttachmentItemState.Held || bytes is null)
                    status = "The original attachment changed or could not be verified. Refresh the reader before previewing it.";
                else if (IsTextPreviewAttachment(attachment))
                {
                    // Decode only the display budget; a 25 MiB local blob
                    // must not allocate a second full-size text copy merely
                    // to render a two-thousand-character preview.
                    const int maximumPreviewBytes = 4_096;
                    text = Encoding.UTF8.GetString(bytes.AsSpan(
                        0, Math.Min(bytes.Length, maximumPreviewBytes)));
                    if (text.Length > 2_000 || bytes.Length > maximumPreviewBytes)
                        text = text[..Math.Min(text.Length, 2_000)] +
                            Environment.NewLine + "[Preview truncated]";
                    status = $"Preview loaded for {attachment.Name}.";
                }
                else if (IsImagePreviewAttachment(attachment))
                {
                    try
                    {
                        image = BoundedImagePreview.TryDecode(bytes);
                        if (image is not null)
                            status = $"Image preview loaded for {attachment.Name}.";
                        else
                        {
                            text = $"{attachment.Name}{Environment.NewLine}" +
                                $"{attachment.ContentType}{Environment.NewLine}{attachment.SizeLabel}";
                            status = "Image preview exceeds the display budget or could not be decoded; file metadata is shown instead.";
                        }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        text = $"{attachment.Name}{Environment.NewLine}" +
                            $"{attachment.ContentType}{Environment.NewLine}{attachment.SizeLabel}";
                        status = "Image preview is unavailable; file metadata is shown instead.";
                    }
                }
                else
                {
                    text = $"{attachment.Name}{Environment.NewLine}" +
                        $"{attachment.ContentType}{Environment.NewLine}{attachment.SizeLabel}";
                    status = "Binary preview is limited to metadata; save locally to inspect it.";
                }
                if (image is not null && !TryAdmitAttachmentPreviewBitmapBudget(attachment, image, Owns))
                {
                    image.Dispose();
                    return false;
                }
                var publication = attachment.TryPublishPreviewOwned(
                    image, text, status, Owns);
                if (!publication.Stored && image is not null)
                    image.Dispose();
                if (!publication.Confirmed || !Owns()) return false;
                TryPublishReaderAttachmentHeadline(admission,
                    read.State == ReaderAttachmentItemState.NotStarted
                        ? "Attachment preview loaded" : status);
                if (Owns()) AddAudit("User", "Attachment preview result", "One original attachment");
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Attachment preview presentation held: {error.GetType().Name}"); }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }
}
