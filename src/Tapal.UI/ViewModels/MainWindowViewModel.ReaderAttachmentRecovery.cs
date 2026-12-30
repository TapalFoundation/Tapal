using System.Diagnostics;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaximumReaderRecoveryTargets = 64;
    private const int MaximumReaderRecoveryOutcomes = 32;
    private const string DefaultReaderRecoveryNotice =
        "Check Recovery examines the original local attachment. A full account sync requires a separate confirmation and may replay queued provider actions.";
    private readonly FilesPageProducerCoordinator readerAttachmentRecoveryProducers = new(4);
    private readonly object readerRecoveryEffectGate = new();
    private readonly List<ReaderRecoveryEffectReceipt> readerRecoveryEffects = [];
    private long readerRecoveryIntent;
    private long readerRecoveryEffectRevision;
    private long readerRecoveryOutcomeRevision;
    private int readerRecoveryTransitionDepth;
    private int readerRecoveryOutcomeNotificationDepth;
    private int readerRecoveryOutcomeNotificationHeld;
    private ReaderRecoveryArm? readerRecoveryArm;
    private string readerRecoveryActionNotice = DefaultReaderRecoveryNotice;
    private ReaderRecoveryAdmission? readerRecoveryNoticeOwner;
    private Func<bool>? readerRecoveryGenericNoticeOwns;
    private int readerRecoveryNoticeHeld;

    public string ReaderRecoveryActionNotice => readerRecoveryActionNotice;

    private bool TryPublishReaderRecoveryAdmissionHold(long intent, string value)
    {
        var account = selectedAccount;
        var accountSetter = selectedAccountSetterRevision;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var row = selectedMessage;
        var rowSetter = selectedMessageSetterRevision;
        var rowStorage = selectedMessageStorageRevision;
        var readerGeneration = mailWorkspaceSession.ReaderGeneration;
        var contentGeneration = mailContentPresentationLeaseGate.Generation;
        bool Owns() => !disposed &&
            statusPresentationActor?.IsCurrentActor == true &&
            Interlocked.Read(ref readerRecoveryIntent) == intent &&
            ReferenceEquals(selectedAccount, account) &&
            selectedAccountSetterRevision == accountSetter &&
            selectedAccountSelectionIntentRevision == accountIntent &&
            ReferenceEquals(selectedMessage, row) &&
            selectedMessageSetterRevision == rowSetter &&
            selectedMessageStorageRevision == rowStorage &&
            mailWorkspaceSession.ReaderGeneration == readerGeneration &&
            mailContentPresentationLeaseGate.Generation == contentGeneration;
        if (!Owns()) return false;
        readerRecoveryTransitionDepth++;
        try
        {
            try { OnPropertyChanging(nameof(ReaderRecoveryActionNotice)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader recovery admission held: {error.GetType().Name}");
                Volatile.Write(ref readerRecoveryNoticeHeld, 1);
                return false;
            }
            if (!Owns()) return false;
            readerRecoveryActionNotice = value;
            readerRecoveryNoticeOwner = null;
            readerRecoveryGenericNoticeOwns = Owns;
            Volatile.Write(ref readerRecoveryNoticeHeld, 1);
            try { OnPropertyChanged(nameof(ReaderRecoveryActionNotice)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader recovery admission notice held: {error.GetType().Name}");
                return false;
            }
            if (!Owns()) return false;
            Volatile.Write(ref readerRecoveryNoticeHeld, 0);
            return true;
        }
        finally { readerRecoveryTransitionDepth--; }
    }

    private bool TryPublishReaderRecoveryNotice(
        ReaderRecoveryAdmission admission, string value)
    {
        if (!OwnsReaderRecoveryAdmission(admission)) return false;
        readerRecoveryTransitionDepth++;
        try
        {
            try { OnPropertyChanging(nameof(ReaderRecoveryActionNotice)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader recovery notice held: {error.GetType().Name}");
                Volatile.Write(ref readerRecoveryNoticeHeld, 1);
                return false;
            }
            if (!OwnsReaderRecoveryAdmission(admission)) return false;
            readerRecoveryActionNotice = value;
            readerRecoveryNoticeOwner = admission;
            readerRecoveryGenericNoticeOwns = null;
            Volatile.Write(ref readerRecoveryNoticeHeld, 1);
            try { OnPropertyChanged(nameof(ReaderRecoveryActionNotice)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader recovery notice held: {error.GetType().Name}");
                return false;
            }
            if (!OwnsReaderRecoveryAdmission(admission)) return false;
            Volatile.Write(ref readerRecoveryNoticeHeld, 0);
            return true;
        }
        finally { readerRecoveryTransitionDepth--; }
    }

    [RelayCommand]
    private void RefreshReaderRecoveryActionNotice()
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            Volatile.Read(ref readerRecoveryNoticeHeld) == 0) return;
        var owner = readerRecoveryNoticeOwner;
        var generic = readerRecoveryGenericNoticeOwns;
        bool OwnsNotice() => owner is not null
            ? ReferenceEquals(readerRecoveryNoticeOwner, owner) &&
                OwnsReaderRecoveryAdmission(owner)
            : generic is not null &&
                ReferenceEquals(readerRecoveryGenericNoticeOwns, generic) &&
                generic();
        if (!OwnsNotice()) return;
        readerRecoveryTransitionDepth++;
        try
        {
            OnPropertyChanged(nameof(ReaderRecoveryActionNotice));
            if (OwnsNotice())
                Volatile.Write(ref readerRecoveryNoticeHeld, 0);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Reader recovery notice replay held: {error.GetType().Name}"); }
        finally { readerRecoveryTransitionDepth--; }
    }

    private sealed record ReaderRecoveryAdmission(
        VerifiedMailReaderReceipt Reader,
        MailReaderAdmissionWitness ReaderWitness,
        AccountNodeViewModel Account,
        string AccountIncarnationId,
        MessageDetailViewModel Detail,
        AttachmentViewModel[] Targets,
        AttachmentMetadata[] Metadata,
        bool IsBulk,
        long Intent);

    private sealed record ReaderRecoveryArm(
        ReaderRecoveryAdmission Admission,
        OriginalAccountSyncClaim Claim);

    internal sealed record ReaderRecoveryAttachmentSource(
        string AttachmentId, string AttachmentRowIncarnationToken);

    internal sealed record ReaderRecoveryEffectReceipt(
        long Revision, string AccountId, string AccountIncarnationId,
        string AccountLabel, string MessageId,
        string MessageLocalIncarnationToken, string MessageSubject,
        IReadOnlyList<ReaderRecoveryAttachmentSource> Attachments,
        DateTimeOffset AdmittedAtUtc, DateTimeOffset? SettledAtUtc,
        OriginalAccountSyncResult? Result,
        DateTimeOffset? ContentObservedAtUtc,
        ReaderRecoveryContentState? ContentObservation);

    internal IReadOnlyList<ReaderRecoveryEffectReceipt> CaptureReaderRecoveryEffectReceipts()
    {
        lock (readerRecoveryEffectGate) return readerRecoveryEffects.ToArray();
    }

    public bool HasUnacknowledgedReaderRecoveryOutcomes
    {
        get { lock (readerRecoveryEffectGate) return readerRecoveryEffects.Count != 0; }
    }

    public string ReaderRecoveryOutcomeSummary
    {
        get
        {
            lock (readerRecoveryEffectGate)
            {
                if (readerRecoveryEffects.Count == 0)
                    return "No full-account attachment recovery result needs review.";
                var first = readerRecoveryEffects[0];
                var result = first.Result;
                var outcome = result is null
                    ? "Full account sync admitted; its result is not yet confirmed"
                    : result.Outcome switch
                    {
                        OriginalAccountSyncOutcome.SettledAfterEffectAdmission =>
                            "Full account sync returned a health result; this does not prove the original bytes were recovered",
                        OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission =>
                            "Full account sync outcome is unknown; provider work or queued replay may have started",
                        _ => "Full account sync was held before provider work"
                    };
                var detail = result?.Detail is { Length: > 0 } message
                    ? " " + (message.Length <= 400 ? message : message[..400] + "…")
                    : string.Empty;
                var content = first.ContentObservation switch
                {
                    ReaderRecoveryContentState.Available =>
                        " Original attachment rows and bytes were reverified and allowed locally.",
                    ReaderRecoveryContentState.Missing =>
                        " The original attachment rows still exist, but at least one original blob is missing.",
                    ReaderRecoveryContentState.Blocked =>
                        " Original attachment content was blocked by safety inspection.",
                    ReaderRecoveryContentState.Held =>
                        " Original attachment rows or bytes changed or could not be verified. Refresh the reader to inspect any newer source; no same-ID replacement was adopted.",
                    _ => " Original attachment verification is pending or unconfirmed."
                };
                var scope = result is null
                    ? " " + OriginalAccountSyncResult.EffectScope
                    : string.Empty;
                return $"Oldest: {outcome} for {first.Attachments.Count} attachment(s) " +
                    $"from {first.AccountLabel}, message {first.MessageSubject}, " +
                    $"at {first.AdmittedAtUtc.ToLocalTime():g}. " +
                    $"{readerRecoveryEffects.Count} result(s) awaiting acknowledgment." +
                    detail + content + scope;
            }
        }
    }

    public string ReaderRecoveryBulkActionLabel =>
        readerRecoveryArm is { Admission.IsBulk: true } arm &&
        OwnsReaderRecoveryAdmission(arm.Admission)
            ? "Confirm Full Account Sync" : "Check Recovery";

    private ReaderRecoveryAdmission? CaptureReaderRecoveryAdmission(
        AttachmentViewModel? selectedAttachment,
        string? expectedAccountId, string? expectedMessageId,
        long intent)
    {
        if (disposed || Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) != 0 ||
            Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) != 0 ||
            statusPresentationActor?.IsCurrentActor != true ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            reader.Completion.Row is not { } row ||
            reader.Completion.VerifiedDetail is not { } detail ||
            !ReferenceEquals(detail, SelectedMessageDetail) ||
            !ReferenceEquals(row, SelectedMessage) ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken) ||
            expectedAccountId is not null &&
                !string.Equals(expectedAccountId, row.AccountId, StringComparison.Ordinal) ||
            expectedMessageId is not null &&
                !string.Equals(expectedMessageId, row.Id, StringComparison.Ordinal))
            return null;
        var accounts = Accounts.Where(node =>
            !node.IsUnified && string.Equals(node.Id, row.AccountId,
                StringComparison.Ordinal)).Take(2).ToArray();
        if (accounts.Length != 1 ||
            accounts[0].AccountIncarnationId is not { } accountIncarnationId)
            return null;
        var targets = selectedAttachment is null
            ? detail.Attachments.Where(item => !item.IsBlocked).ToArray()
            : [selectedAttachment];
        if (targets.Length is < 1 or > MaximumReaderRecoveryTargets ||
            targets.Any(item => item.IsBlocked ||
                !detail.Attachments.Contains(item) ||
                item.Attachment.AttachmentRowIncarnationToken is not { } token ||
                !Guid.TryParseExact(token, "N", out var parsed) ||
                parsed == Guid.Empty ||
                !string.Equals(token, parsed.ToString("N"), StringComparison.Ordinal)))
            return null;
        var metadata = targets.Select(item => item.Attachment).ToArray();
        var admission = new ReaderRecoveryAdmission(reader,
            CaptureMailReaderAdmissionWitness(), accounts[0],
            accountIncarnationId, detail, targets, metadata,
            selectedAttachment is null, intent);
        return OwnsReaderRecoveryAdmission(admission) ? admission : null;
    }

    private bool OwnsReaderRecoveryAdmission(ReaderRecoveryAdmission admission)
    {
        if (disposed || Volatile.Read(ref readerAttachmentEligibilityNotificationHeld) != 0 ||
            Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) != 0 ||
            statusPresentationActor?.IsCurrentActor != true ||
            Interlocked.Read(ref readerRecoveryIntent) != admission.Intent ||
            !OwnsMailReaderAdmissionWitness(admission.ReaderWitness) ||
            !ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader) ||
            !ReferenceEquals(SelectedMessageDetail, admission.Detail) ||
            admission.Reader.Completion.Row is not { } row ||
            !string.Equals(row.AccountId, admission.Account.Id, StringComparison.Ordinal) ||
            !string.Equals(admission.Account.AccountIncarnationId,
                admission.AccountIncarnationId, StringComparison.Ordinal) ||
            Accounts.Count(node => !node.IsUnified &&
                string.Equals(node.Id, row.AccountId, StringComparison.Ordinal)) != 1 ||
            !Accounts.Contains(admission.Account) ||
            admission.Targets.Length != admission.Metadata.Length) return false;
        for (var index = 0; index < admission.Targets.Length; index++)
            if (!admission.Detail.Attachments.Contains(admission.Targets[index]) ||
                admission.Targets[index].IsBlocked ||
                !ReferenceEquals(admission.Targets[index].Attachment,
                    admission.Metadata[index])) return false;
        return true;
    }

    private AttachmentMemoryItem ExactReaderRecoveryItem(
        ReaderRecoveryAdmission admission, AttachmentMetadata metadata)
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

    internal enum ReaderRecoveryContentState { Held, Available, Missing, Blocked }

    private async Task<ReaderRecoveryContentState> ReadOriginalReaderRecoveryContentAsync(
        ReaderRecoveryAdmission admission, CancellationToken token)
    {
        if (localStore is not IAttachmentSourceVerificationService verifier)
            return ReaderRecoveryContentState.Held;
        try
        {
            var missing = false;
            foreach (var metadata in admission.Metadata)
            {
                token.ThrowIfCancellationRequested();
                var item = ExactReaderRecoveryItem(admission, metadata);
                if ((await verifier.VerifyAttachmentSourceAsync(item, token))
                        .Status != AttachmentSourceVerificationStatus.Verified)
                    return ReaderRecoveryContentState.Held;
                var bytes = await localStore.ReadAttachmentBytesForOriginalMessageAsync(
                    metadata, item.MessageId, item.AccountId,
                    admission.AccountIncarnationId,
                    admission.ReaderWitness.RowLocalIncarnationToken!,
                    DraftRequestCapture.MaximumAttachmentBytes, token);
                try
                {
                    if ((await verifier.VerifyAttachmentSourceAsync(item, token))
                            .Status != AttachmentSourceVerificationStatus.Verified)
                        return ReaderRecoveryContentState.Held;
                    if (bytes is null) { missing = true; continue; }
                    if (!AttachmentContentSafetyInspector.Inspect(bytes).IsAllowed)
                        return ReaderRecoveryContentState.Blocked;
                }
                finally
                {
                    if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                }
            }
            return missing ? ReaderRecoveryContentState.Missing :
                ReaderRecoveryContentState.Available;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Original reader attachment content held: {error.GetType().Name}");
            return ReaderRecoveryContentState.Held;
        }
    }

    private long RecordReaderRecoveryAdmission(ReaderRecoveryAdmission admission)
    {
        var revision = Interlocked.Increment(ref readerRecoveryEffectRevision);
        var sources = admission.Metadata.Select(item =>
            new ReaderRecoveryAttachmentSource(item.Id,
                item.AttachmentRowIncarnationToken!)).ToArray();
        var receipt = new ReaderRecoveryEffectReceipt(revision,
            admission.ReaderWitness.RowAccountId!,
            admission.AccountIncarnationId,
            ShortReaderRecoveryLabel(admission.Account.Name),
            admission.ReaderWitness.RowMessageId!,
            admission.ReaderWitness.RowLocalIncarnationToken!,
            ShortReaderRecoveryLabel(admission.Reader.Completion.Row!.Subject),
            Array.AsReadOnly(sources), DateTimeOffset.UtcNow, null, null,
            null, null);
        lock (readerRecoveryEffectGate)
        {
            if (readerRecoveryEffects.Count >= MaximumReaderRecoveryOutcomes)
                throw new InvalidOperationException(
                    "Review existing attachment recovery results before another full account sync.");
            readerRecoveryEffects.Add(receipt);
            readerRecoveryOutcomeRevision++;
            Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 1);
        }
        return revision;
    }

    private static string ShortReaderRecoveryLabel(string value) =>
        value.Length <= 96 ? value : value[..96] + "…";

    private void RecordReaderRecoveryResult(long revision, OriginalAccountSyncResult result)
    {
        lock (readerRecoveryEffectGate)
        {
            var index = readerRecoveryEffects.FindIndex(item => item.Revision == revision);
            if (index < 0) return;
            readerRecoveryEffects[index] = readerRecoveryEffects[index] with
            { SettledAtUtc = DateTimeOffset.UtcNow, Result = result };
            readerRecoveryOutcomeRevision++;
            Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 1);
        }
    }

    private void RecordReaderRecoveryContentObservation(
        long revision, ReaderRecoveryContentState state)
    {
        lock (readerRecoveryEffectGate)
        {
            var index = readerRecoveryEffects.FindIndex(item => item.Revision == revision);
            if (index < 0)
                throw new InvalidOperationException(
                    "The original account sync result was lost before content verification.");
            readerRecoveryEffects[index] = readerRecoveryEffects[index] with
            { ContentObservedAtUtc = DateTimeOffset.UtcNow, ContentObservation = state };
            readerRecoveryOutcomeRevision++;
            Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 1);
        }
    }

    [RelayCommand]
    private void RefreshReaderRecoveryOutcomes() =>
        _ = TryPresentReaderRecoveryOutcomes();

    private bool CanAcknowledgeReaderRecoveryOutcome() =>
        !disposed && statusPresentationActor?.IsCurrentActor == true &&
        Volatile.Read(ref readerRecoveryOutcomeNotificationHeld) == 0 &&
        HasUnacknowledgedReaderRecoveryOutcomes &&
        CaptureReaderRecoveryEffectReceipts()[0] is
            { Result: not null, ContentObservation: not null };

    [RelayCommand(CanExecute = nameof(CanAcknowledgeReaderRecoveryOutcome))]
    private void AcknowledgeReaderRecoveryOutcome()
    {
        if (Volatile.Read(ref readerRecoveryOutcomeNotificationDepth) != 0 ||
            !CanAcknowledgeReaderRecoveryOutcome()) return;
        lock (readerRecoveryEffectGate)
        {
            if (readerRecoveryEffects.Count == 0 ||
                readerRecoveryEffects[0] is not
                    { Result: not null, ContentObservation: not null }) return;
            readerRecoveryEffects.RemoveAt(0);
            readerRecoveryOutcomeRevision++;
            Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 1);
        }
        _ = TryPresentReaderRecoveryOutcomes();
    }

    private bool TryPresentReaderRecoveryOutcomes()
    {
        if (disposed || statusPresentationActor?.IsCurrentActor != true ||
            Interlocked.CompareExchange(
                ref readerRecoveryOutcomeNotificationDepth, 1, 0) != 0)
            return false;
        try
        {
            long revision;
            lock (readerRecoveryEffectGate)
                revision = readerRecoveryOutcomeRevision;
            try
            {
                OnPropertyChanged(nameof(HasUnacknowledgedReaderRecoveryOutcomes));
                if (disposed || statusPresentationActor?.IsCurrentActor != true ||
                    !OwnsReaderRecoveryOutcomeRevision(revision)) return false;
                OnPropertyChanged(nameof(ReaderRecoveryOutcomeSummary));
                if (disposed || statusPresentationActor?.IsCurrentActor != true ||
                    !OwnsReaderRecoveryOutcomeRevision(revision)) return false;
                lock (readerRecoveryEffectGate)
                {
                    if (readerRecoveryOutcomeRevision != revision) return false;
                    Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 0);
                }
                AcknowledgeReaderRecoveryOutcomeCommand.NotifyCanExecuteChanged();
                lock (readerRecoveryEffectGate)
                {
                    var current = !disposed &&
                        statusPresentationActor?.IsCurrentActor == true &&
                        readerRecoveryOutcomeRevision == revision;
                    if (!current)
                        Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 1);
                    return current;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader recovery result presentation held: {error.GetType().Name}");
                Volatile.Write(ref readerRecoveryOutcomeNotificationHeld, 1);
                return false;
            }
        }
        finally { Volatile.Write(ref readerRecoveryOutcomeNotificationDepth, 0); }
    }

    private bool OwnsReaderRecoveryOutcomeRevision(long revision)
    {
        lock (readerRecoveryEffectGate)
            return readerRecoveryOutcomeRevision == revision;
    }

    private void RetireReaderRecoveryArmWithoutNotifications()
    {
        // Original-reader attachment actions share this exact pre-notification
        // content-retirement boundary. Their already-admitted file/OS effects
        // remain retained and joined by their separate producer owner.
        RetireReaderAttachmentActionBeforeContentHold();
        readerAttachmentRecoveryProducers.RevokeCurrent();
        var old = readerRecoveryArm;
        readerRecoveryArm = null;
        readerRecoveryActionNotice = DefaultReaderRecoveryNotice;
        readerRecoveryNoticeOwner = null;
        readerRecoveryGenericNoticeOwns = null;
        Volatile.Write(ref readerRecoveryNoticeHeld, 0);
        if (old is { Admission.IsBulk: false })
            old.Admission.Targets[0].RetireRecoveryConfirmationWithoutNotifications();
    }

    private Task RunReaderAttachmentRecoveryAsync(
        AttachmentViewModel? selectedAttachment,
        string? expectedAccountId, string? expectedMessageId)
    {
        if (disposed || readerRecoveryTransitionDepth != 0 ||
            Volatile.Read(ref readerAttachmentEligibilityPublicationDepth) != 0 ||
            statusPresentationActor?.IsCurrentActor != true)
            return Task.CompletedTask;

        var ingress = CaptureMailReaderAdmissionWitness();
        var previous = readerRecoveryArm;
        var confirming = previous is not null &&
            previous.Admission.IsBulk == (selectedAttachment is null) &&
            (selectedAttachment is null ||
                previous.Admission.Targets.Length == 1 &&
                ReferenceEquals(previous.Admission.Targets[0], selectedAttachment)) &&
            OwnsReaderRecoveryAdmission(previous.Admission) &&
            (selectedAttachment is null || selectedAttachment.IsRecoveryConfirmationArmed);
        var intent = Interlocked.Increment(ref readerRecoveryIntent);
        // Pin the clicked original reader/cohort before old-arm PropertyChanged
        // callbacks can select a different message. A later actor turn may
        // revalidate this admission, never recapture whichever B became current.
        var ingressAdmission = confirming ? previous!.Admission with { Intent = intent } :
            CaptureReaderRecoveryAdmission(selectedAttachment,
                expectedAccountId, expectedMessageId, intent);
        readerRecoveryArm = null;
        readerRecoveryTransitionDepth++;
        try
        {
            if (previous is { Admission.IsBulk: false } prior &&
                (!confirming || selectedAttachment is not null))
            {
                if (OwnsReaderRecoveryAdmission(prior.Admission with { Intent = intent }))
                {
                    var cleared = prior.Admission.Targets[0]
                        .TrySetRecoveryConfirmationOwned(false,
                            () => Interlocked.Read(ref readerRecoveryIntent) == intent &&
                                OwnsMailReaderAdmissionWitness(prior.Admission.ReaderWitness));
                    if (!cleared.Confirmed)
                    {
                        if (OwnsMailReaderAdmissionWitness(prior.Admission.ReaderWitness))
                            _ = TryPublishReaderRecoveryAdmissionHold(intent,
                                "The prior recovery confirmation could not be retired cleanly. No account sync was started; refresh the reader before retrying.");
                        return Task.CompletedTask;
                    }
                }
                else prior.Admission.Targets[0]
                    .RetireRecoveryConfirmationWithoutNotifications();
            }
            if (previous is { Admission.IsBulk: true })
            {
                try { OnPropertyChanged(nameof(ReaderRecoveryBulkActionLabel)); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Reader recovery arm retirement held: {error.GetType().Name}");
                    if (OwnsMailReaderAdmissionWitness(previous.Admission.ReaderWitness))
                        _ = TryPublishReaderRecoveryAdmissionHold(intent,
                            "The prior recovery confirmation could not be retired cleanly. No account sync was started; refresh the reader before retrying.");
                    return Task.CompletedTask;
                }
            }
        }
        finally { readerRecoveryTransitionDepth--; }

        var admission = ingressAdmission;
        if (admission is null || !OwnsReaderRecoveryAdmission(admission))
        {
            if (OwnsMailReaderAdmissionWitness(ingress))
                _ = TryPublishReaderRecoveryAdmissionHold(intent,
                    "The original reader, account, message or attachment row is no longer verified. No provider work was started. Refresh the reader before retrying.");
            return Task.CompletedTask;
        }
        if (confirming && (!string.Equals(previous!.Claim.AccountId,
                admission.ReaderWitness.RowAccountId, StringComparison.Ordinal) ||
            !string.Equals(previous.Claim.AccountIncarnationId,
                admission.AccountIncarnationId, StringComparison.Ordinal)))
        {
            if (OwnsMailReaderAdmissionWitness(ingress))
                _ = TryPublishReaderRecoveryAdmissionHold(intent,
                    "The original account claim changed before confirmation. No provider work was started. Check Recovery again after refreshing the reader.");
            return Task.CompletedTask;
        }
        var start = readerAttachmentRecoveryProducers.TryStartLatest(flight =>
            RunReaderRecoveryFlightAsync(flight, admission,
                confirming ? previous!.Claim : null));
        if (start.Admission != FilesPageProducerAdmission.Accepted)
        {
            _ = TryPublishReaderRecoveryNotice(admission,
                start.Admission == FilesPageProducerAdmission.Closed
                    ? "Attachment recovery has closed. No provider work was started."
                    : "Attachment recovery is busy. Wait for the current original-source check, then retry. No provider work was started for this attempt.");
        }
        return start.Producer ?? Task.CompletedTask;
    }

    private async Task RunReaderRecoveryFlightAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderRecoveryAdmission admission, OriginalAccountSyncClaim? confirmedClaim)
    {
        try
        {
            if (confirmedClaim is null)
                await PrepareReaderAttachmentRecoveryAsync(flight, admission)
                    .ConfigureAwait(false);
            else
                await RunConfirmedReaderAttachmentRecoveryAsync(
                    flight, admission, confirmedClaim).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Original-reader attachment recovery held: {error.GetType().Name}");
            if (!flight.IsCurrent) return;
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                    TryPublishReaderRecoveryNotice(admission,
                        "The original attachment check or its result could not be confirmed. Review retained full-account sync results before retrying."),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception followup) when (followup is not OutOfMemoryException)
            { Debug.WriteLine($"Reader recovery hold publication failed: {followup.GetType().Name}"); }
        }
    }

    private async Task PrepareReaderAttachmentRecoveryAsync(
        FilesPageProducerCoordinator.Flight flight, ReaderRecoveryAdmission admission)
    {
        var content = await ReadOriginalReaderRecoveryContentAsync(
            admission, flight.Token).ConfigureAwait(false);
        if (!flight.IsCurrent) return;
        if (content != ReaderRecoveryContentState.Missing)
        {
            var copy = content switch
            {
                ReaderRecoveryContentState.Available =>
                    "The original attachment content is already available locally. No account sync was started.",
                ReaderRecoveryContentState.Blocked =>
                    "The original content is blocked by the attachment safety policy. No account sync was started.",
                _ => "The original account, message or attachment lifetime could not be confirmed. No account sync was started. Refresh the reader before retrying."
            };
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                TryPublishReaderRecoveryNotice(admission, copy),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (syncCoordinator is not BackgroundSyncCoordinator originalSync)
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                TryPublishReaderRecoveryNotice(admission,
                    "Original-account sync is unavailable here. No provider work was started."),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        OriginalAccountSyncClaim? claim;
        try
        {
            claim = await originalSync.CaptureOriginalAccountSyncClaimAsync(
                admission.ReaderWitness.RowAccountId!,
                admission.AccountIncarnationId, flight.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        { return; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Original account claim held: {error.GetType().Name}");
            claim = null;
        }
        if (!flight.IsCurrent) return;
        if (claim is null)
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                TryPublishReaderRecoveryNotice(admission,
                    "The original account configuration or lifetime could not be confirmed. No provider work was started."),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!flight.IsCurrent || !OwnsReaderRecoveryAdmission(admission)) return false;
            readerRecoveryTransitionDepth++;
            try
            {
                const string disclosure =
                    "Content is missing. Confirm to start a full sync of this original account. It may replay queued provider actions; it is not an attachment-only or read-only download.";
                if (!TryPublishReaderRecoveryNotice(admission, disclosure)) return false;
                var armedReceipt = new ReaderRecoveryArm(admission, claim);
                if (!admission.IsBulk)
                {
                    var target = admission.Targets[0];
                    var status = target.TrySetPreviewStatusOwned(disclosure,
                        () => flight.IsCurrent && OwnsReaderRecoveryAdmission(admission));
                    if (status.NotificationFault is { } statusFault) throw statusFault;
                    if (!status.Confirmed || !OwnsReaderRecoveryAdmission(admission)) return false;
                    readerRecoveryArm = armedReceipt;
                    var armed = target.TrySetRecoveryConfirmationOwned(true,
                        () => flight.IsCurrent && OwnsReaderRecoveryAdmission(admission));
                    if (armed.NotificationFault is not null ||
                        !armed.Confirmed || !OwnsReaderRecoveryAdmission(admission))
                    {
                        if (ReferenceEquals(readerRecoveryArm, armedReceipt))
                        {
                            readerRecoveryArm = null;
                            target.RetireRecoveryConfirmationWithoutNotifications();
                        }
                        if (armed.NotificationFault is { } fault) throw fault;
                        return false;
                    }
                }
                else
                {
                    readerRecoveryArm = armedReceipt;
                    try { OnPropertyChanged(nameof(ReaderRecoveryBulkActionLabel)); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        if (ReferenceEquals(readerRecoveryArm, armedReceipt))
                        {
                            readerRecoveryArm = null;
                            Volatile.Write(ref readerRecoveryNoticeHeld, 1);
                        }
                        Debug.WriteLine($"Reader recovery confirmation held: {error.GetType().Name}");
                        return false;
                    }
                    if (!OwnsReaderRecoveryAdmission(admission))
                    {
                        if (ReferenceEquals(readerRecoveryArm, armedReceipt))
                            readerRecoveryArm = null;
                        return false;
                    }
                }
                return true;
            }
            finally { readerRecoveryTransitionDepth--; }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunConfirmedReaderAttachmentRecoveryAsync(
        FilesPageProducerCoordinator.Flight flight,
        ReaderRecoveryAdmission admission, OriginalAccountSyncClaim claim)
    {
        var before = await ReadOriginalReaderRecoveryContentAsync(
            admission, flight.Token).ConfigureAwait(false);
        if (!flight.IsCurrent) return;
        if (!string.Equals(claim.AccountId,
                admission.ReaderWitness.RowAccountId, StringComparison.Ordinal) ||
            !string.Equals(claim.AccountIncarnationId,
                admission.AccountIncarnationId, StringComparison.Ordinal)) return;
        if (before != ReaderRecoveryContentState.Missing)
        {
            var copy = before == ReaderRecoveryContentState.Available
                ? "The original content became available locally. No account sync was started."
                : "Original attachment content or lifetime could not be confirmed for sync. No provider work was started.";
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                TryPublishReaderRecoveryNotice(admission, copy),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (syncCoordinator is not BackgroundSyncCoordinator originalSync)
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                TryPublishReaderRecoveryNotice(admission,
                    "The original-account sync capability is unavailable. No provider work was started for this confirmation."),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        long effectRevision = 0;
        var capacityHeld = false;
        Task<OriginalAccountSyncResult>? effectTask = null;
        var admitted = false;
        try { admitted = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!flight.IsCurrent || !OwnsReaderRecoveryAdmission(admission)) return false;
            if (CaptureReaderRecoveryEffectReceipts().Count >= MaximumReaderRecoveryOutcomes)
            {
                capacityHeld = true;
                return false;
            }
            effectRevision = RecordReaderRecoveryAdmission(admission);
            // This is the exact second-activation effect start. The original
            // account/configuration claim remains bound at the coordinator's
            // writer lease, while a later reader change cannot precede this
            // actual Task invocation or erase its retained may-start receipt.
            try { effectTask = originalSync.SyncOriginalAccountAsync(claim, flight.Token); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader account sync invocation uncertain: {error.GetType().Name}");
                effectTask = Task.FromResult(UnknownReaderRecoveryEffectResult());
            }
            effectTask ??= Task.FromResult(UnknownReaderRecoveryEffectResult());
            return true;
        }, flight.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Reader account sync admission held: {error.GetType().Name}"); }
        // The callback may have started the actual effect even if its actor
        // receipt later faulted. Always join and settle an issued receipt.
        if (effectRevision == 0)
        {
            if (capacityHeld)
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                    TryPublishReaderRecoveryNotice(admission,
                        "The retained recovery-result list is full. No account sync was started for this confirmation. Review and acknowledge existing full-account sync results, then check the original attachment again."),
                    CancellationToken.None).ConfigureAwait(false);
            return;
        }
        effectTask ??= Task.FromResult(UnknownReaderRecoveryEffectResult());
        if (!admitted)
            Debug.WriteLine("Reader account sync actor receipt unconfirmed after effect start.");
        OriginalAccountSyncResult result;
        try
        {
            OriginalAccountSyncResult? observed = await effectTask.ConfigureAwait(false);
            result = observed ?? UnknownReaderRecoveryEffectResult();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reader original-account sync result unknown: {error.GetType().Name}");
            result = UnknownReaderRecoveryEffectResult();
        }
        RecordReaderRecoveryResult(effectRevision, result);
        // Start an early result display without letting its actor callbacks
        // block or veto the actual post-sync old-row/content observation.
        var earlyPresentation = PublishMailContentRefreshProjectionAsync(() =>
            !disposed && statusPresentationActor?.IsCurrentActor == true &&
                TryPresentReaderRecoveryOutcomes(),
            CancellationToken.None);

        ReaderRecoveryContentState after;
        try { after = await ReadOriginalReaderRecoveryContentAsync(
            admission, flight.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Post-sync original attachment held: {error.GetType().Name}");
            after = ReaderRecoveryContentState.Held;
        }
        // Callback-free custody is committed even if the original reader was
        // superseded, the attachment-row token rotated during provider upsert,
        // or an early result-display observer faulted or closed its actor.
        RecordReaderRecoveryContentObservation(effectRevision, after);
        try { _ = await earlyPresentation.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Debug.WriteLine($"Early recovery result display held: {error.GetType().Name}"); }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!disposed && statusPresentationActor?.IsCurrentActor == true)
                _ = TryPresentReaderRecoveryOutcomes();
            if (!OwnsReaderRecoveryAdmission(admission)) return false;
            var effect = result.Outcome switch
            {
                OriginalAccountSyncOutcome.SettledAfterEffectAdmission =>
                    "Full account sync returned a health result. It may also have replayed queued provider actions. ",
                OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission =>
                    "Full account sync outcome is uncertain; provider work or queued replay may have started. ",
                _ => "No provider work started for this original-account claim. "
            };
            var content = after switch
            {
                ReaderRecoveryContentState.Available =>
                    "The original attachment remains available locally and passed inspection. Refresh the reader for any newer provider copy.",
                ReaderRecoveryContentState.Missing =>
                    "The original attachment bytes are still missing. Review account health and refresh the reader.",
                ReaderRecoveryContentState.Blocked =>
                    "The original attachment is blocked by content safety inspection.",
                _ => "The original attachment lifetime changed or could not be verified. Refresh the reader to review the new source; the old source was not silently adopted."
            };
            return TryPublishReaderRecoveryNotice(admission, effect + content);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static OriginalAccountSyncResult UnknownReaderRecoveryEffectResult() =>
        new(OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission,
            null, true, true,
            "Full account sync outcome needs review; provider work or queued replay may have started.");
}
