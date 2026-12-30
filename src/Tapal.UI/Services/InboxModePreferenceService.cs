using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record InboxModePreferenceDocument(
    int SchemaVersion,
    string AllAccounts,
    Dictionary<string, string> AccountModes);

public enum InboxModeCommitStatus { Committed, Superseded, Held }

public sealed class InboxModeCommitReceipt
{
    private readonly InboxModePreferenceDocument? snapshot;

    internal InboxModeCommitReceipt(InboxModeCommitStatus status, long intentOrdinal,
        long commitOrdinal, InboxModePreferenceDocument? document,
        bool EffectUnconfirmed = false, string? FailureType = null)
    {
        Status = status;
        IntentOrdinal = intentOrdinal;
        CommitOrdinal = commitOrdinal;
        snapshot = document is null ? null : Copy(document);
        this.EffectUnconfirmed = EffectUnconfirmed;
        this.FailureType = FailureType;
    }

    public InboxModeCommitStatus Status { get; }
    public long IntentOrdinal { get; }
    public long CommitOrdinal { get; }
    // The persisted document is privately copied on construction. No caller
    // receives that storage: mutation of one returned copy cannot change a
    // later receipt read or the ViewModel's separately copied presentation.
    public InboxModePreferenceDocument? Document => snapshot is null ? null : Copy(snapshot);
    public bool EffectUnconfirmed { get; }
    public string? FailureType { get; }

    private static InboxModePreferenceDocument Copy(InboxModePreferenceDocument source) =>
        new(source.SchemaVersion, source.AllAccounts,
            new Dictionary<string, string>(source.AccountModes, StringComparer.Ordinal));
}

/// <summary>Local, account-scoped list presentation; unrelated to conversation threading.</summary>
public sealed class InboxModePreferenceService
{
    private const int CurrentSchemaVersion = 1;
    private const int MaximumActiveAccountSaveKeys = 1_024;
    private readonly string path;

    public InboxModePreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "inbox-mode-preferences.json");
        ProfileDocumentMutationOwnership.BindConstructedPrivatePreference(platformServices, this);
    }
    private readonly object admissionGate = new();
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly CancellationTokenSource closeCancellation = new();
    private readonly Dictionary<string, long> latestAccountSave = new(StringComparer.Ordinal);
    private readonly HashSet<WriteTicket> admittedTickets = [];
    private readonly Dictionary<Task, IProfileMutationWriter> profileRetirements = [];
    private WriteTicket? runningTicket;
    private Task? pumpTask;
    private TaskCompletionSource<bool>? pumpWake;
    private long latestAllAccountsSave;
    private long latestReset;
    private WriteTicket? latestResetTicket;
    private long intentOrdinal;
    private long commitOrdinal;
    private InboxModeCommitReceipt? unconfirmedPresentationReceipt;
    private long unconfirmedPresentationCommitRevision;
    private Task? closeTask;
    private Task? closeProducerTask;
    private WriteTicket[]? retainedCloseTickets;
    private Exception? ownershipReleaseFailure;
    private bool admissionClosed;
    internal enum TicketState { Inactive, Queued, Running, Settled }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly PreferenceStateFileReader.RequiredField[] RequiredFields =
    [
        new("allAccounts", JsonValueKind.String, 1),
        new("accountModes", JsonValueKind.Object, 1)
    ];

    public static InboxModePreferenceDocument Defaults() =>
        new(CurrentSchemaVersion, nameof(InboxPresentationMode.Classic), new(StringComparer.Ordinal));

    public long CommitRevision
    {
        get { lock (admissionGate) return commitOrdinal; }
    }

    public Task<(InboxModePreferenceDocument Preferences, bool Recovered)> LoadWithStatusAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadWithStatusAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<(InboxModePreferenceDocument Preferences, bool Recovered)> LoadWithStatusAsyncProfileDocumentCore1(
        CancellationToken cancellationToken)
    {
        // A startup snapshot participates in the same document ownership protocol
        // as writers. A lease failure must not be shown as first-use defaults.
        await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
            try
            {
                var text = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
                return text is null ? (Defaults(), false) : (Read(text), false);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                // A damaged or inaccessible document remains untouched until the user repairs it.
                return (Defaults(), true);
            }
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    // Assign only fields while holding the commit gate. Call observable UI
    // notifications after returning; they must never run under this lock.
    public bool TryApplyLoaded(long observedCommitRevision,
        InboxModePreferenceDocument document, bool recovered,
        ref InboxModePreferenceDocument presented,
        ref bool presentedRecovered,
        ref long presentedCommitRevision, bool rejectPendingIntents = false)
    {
        lock (admissionGate)
        {
            if (admissionClosed || unconfirmedPresentationReceipt is not null ||
                commitOrdinal != observedCommitRevision ||
                presentedCommitRevision > observedCommitRevision ||
                rejectPendingIntents && admittedTickets.Count != 0)
                return false;
            presented = document;
            presentedRecovered = recovered;
            presentedCommitRevision = observedCommitRevision;
            return true;
        }
    }

    public bool TryApplyCommitted(InboxModeCommitReceipt receipt,
        ref InboxModePreferenceDocument presented,
        ref bool presentedRecovered,
        ref long presentedCommitRevision, bool rejectNewerPendingIntent = false)
    {
        if (receipt.Status != InboxModeCommitStatus.Committed)
            return false;
        lock (admissionGate)
        {
            if (!CanPresentCommittedUnderGate(receipt, presentedCommitRevision,
                    rejectNewerPendingIntent)) return false;
            var document = receipt.Document;
            if (document is null) return false;
            presented = document;
            presentedRecovered = false;
            presentedCommitRevision = receipt.CommitOrdinal;
            return true;
        }
    }

    public bool CanSettleCommitted(
        InboxModeCommitReceipt receipt, long presentedCommitRevision)
    {
        lock (admissionGate)
            return CanPresentCommittedUnderGate(receipt, presentedCommitRevision,
                rejectNewerPendingIntent: true, allowAlreadyPresented: true);
    }

    private bool CanPresentCommittedUnderGate(
        InboxModeCommitReceipt receipt, long presentedCommitRevision,
        bool rejectNewerPendingIntent, bool allowAlreadyPresented = false)
    {
        if (admissionClosed || unconfirmedPresentationReceipt is not null ||
            receipt.Status != InboxModeCommitStatus.Committed ||
            receipt.CommitOrdinal != commitOrdinal ||
            receipt.CommitOrdinal < presentedCommitRevision ||
            !allowAlreadyPresented && receipt.CommitOrdinal == presentedCommitRevision) return false;
        if (rejectNewerPendingIntent)
            foreach (var ticket in admittedTickets)
                if (ticket.Ordinal > receipt.IntentOrdinal && ticket.State != TicketState.Settled)
                    return false;
        return true;
    }

    public WriteTicket AdmitSave(string? accountId, InboxPresentationMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (accountId is not null && (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 512))
            throw new ArgumentException("The inbox account identity is invalid.", nameof(accountId));
        return Admit(accountId, mode, reset: false);
    }

    public WriteTicket AdmitReset() => Admit(null, InboxPresentationMode.Classic, reset: true);

    private WriteTicket Admit(string? accountId, InboxPresentationMode mode, bool reset)
    {
        var profileIntent = ProfileDocumentMutationOwnership.Reserve(this);
        try { return AdmitProfileTicket(accountId, mode, reset, profileIntent); }
        catch (Exception body)
        {
            profileIntent?.RecordBodyFailure(body);
            // The actual domain retains this close promise even though this
            // synchronous admission has no returned ticket after a failure.
            if (profileIntent is not null)
            {
                try { profileIntent.AbandonSynchronous(); }
                catch (Exception retirement) { profileIntent.RecordRetirementFailure(retirement); }
            }
            throw;
        }
    }

    private WriteTicket AdmitProfileTicket(string? accountId, InboxPresentationMode mode, bool reset,
        IProfileMutationWriter? profileIntent)
    {
        WriteTicket ticket;
        lock (admissionGate)
        {
            if (admissionClosed) throw new ObjectDisposedException(nameof(InboxModePreferenceService));
            var ordinal = checked(++intentOrdinal);
            if (!reset && accountId is not null &&
                !latestAccountSave.ContainsKey(accountId) &&
                latestAccountSave.Count >= MaximumActiveAccountSaveKeys)
            {
                // This distinct account has no admitted write. A completed
                // Held ticket lets the command report capacity without adding
                // a producer, evicting another account, or superseding a save.
                ticket = new WriteTicket(this, ordinal, accountId, mode, reset: false, priorReset: null, profileIntent);
                ticket.Result.TrySetResult(new InboxModeCommitReceipt(
                    InboxModeCommitStatus.Held, ordinal, 0, null,
                    FailureType: "ActiveAccountKeyLimit"));
                ticket.State = TicketState.Settled;
                ticket.RetireUnstartedProfileIntent();
                return ticket;
            }
            ticket = new WriteTicket(this, ordinal, accountId, mode, reset,
                reset ? null : latestResetTicket, profileIntent);
            if (reset)
            {
                latestReset = ordinal;
                latestResetTicket = ticket;
                // Reset supersedes every older account save independently of
                // its key. Do not let unactivated older tickets occupy the
                // distinct-key budget for saves admitted after this reset.
                latestAccountSave.Clear();
                foreach (var prior in admittedTickets.Where(item =>
                             !ReferenceEquals(item, runningTicket)).ToArray())
                    SettleUnderGate(prior, SupersededReceipt(prior));
            }
            else if (accountId is null)
            {
                latestAllAccountsSave = ordinal;
                SettlePendingScopeUnderGate(null);
            }
            else
            {
                latestAccountSave[accountId] = ordinal;
                SettlePendingScopeUnderGate(accountId);
            }
            admittedTickets.Add(ticket);
            if (reset)
            {
                ticket.State = TicketState.Queued;
                EnsurePumpUnderGate();
            }
        }
        return ticket;
    }

    public sealed class WriteTicket
    {
        internal readonly TaskCompletionSource<InboxModeCommitReceipt> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly InboxModePreferenceService owner;
        internal readonly string? AccountId;
        internal readonly InboxPresentationMode Mode;
        internal readonly bool Reset;
        internal readonly long Ordinal;
        internal readonly WriteTicket? PriorReset;
        internal TicketState State { get; set; }
        internal readonly IProfileMutationWriter? ProfileIntent;
        internal Task ProfileRetirement = Task.CompletedTask;
        internal Exception? ProfileFirstFailure;
        internal bool ProfileProducerRetired;

        internal void RetireUnstartedProfileIntent()
        {
            if (ProfileIntent is null || ProfileProducerRetired) return;
            ProfileProducerRetired = true;
            ProfileRetirement = ProfileIntent.AbandonAsync();
            owner.RetainProfileRetirementUnderGate(ProfileRetirement, ProfileIntent);
        }

        internal WriteTicket(InboxModePreferenceService owner, long ordinal,
            string? accountId, InboxPresentationMode mode, bool reset, WriteTicket? priorReset,
            IProfileMutationWriter? profileIntent = null)
        {
            this.owner = owner;
            ProfileIntent = profileIntent;
            Ordinal = ordinal;
            AccountId = accountId;
            Mode = mode;
            Reset = reset;
            PriorReset = priorReset;
        }

        public void Abandon() => owner.Abandon(this);
        public Task<InboxModeCommitReceipt> CommitAsync()
        {
            owner.Activate(this);
            return ProfileIntent is null ? Result.Task : ReadSettledProfileReceiptAsync();
        }

        private async Task<InboxModeCommitReceipt> ReadSettledProfileReceiptAsync()
        {
            var actual = await Result.Task.ConfigureAwait(false);
            try { await ProfileRetirement.ConfigureAwait(false); }
            catch (Exception error) { ProfileFirstFailure ??= error; }
            // Keep the actual committed/superseded/held receipt. The service
            // records cleanup failure separately; it never invents a new write.
            return actual;
        }
    }

    private static InboxModeCommitReceipt SupersededReceipt(WriteTicket ticket) =>
        new(InboxModeCommitStatus.Superseded, ticket.Ordinal, 0, null);

    private void SettlePendingScopeUnderGate(string? accountId)
    {
        foreach (var prior in admittedTickets.Where(item =>
                     !ReferenceEquals(item, runningTicket) && !item.Reset &&
                     string.Equals(item.AccountId, accountId, StringComparison.Ordinal)).ToArray())
            SettleUnderGate(prior, SupersededReceipt(prior));
    }

    private void RetainObservedPresentationEffectUnderGate(
        WriteTicket ticket, InboxModeCommitReceipt receipt)
    {
        if (receipt.Status == InboxModeCommitStatus.Held && receipt.EffectUnconfirmed)
        {
            if (!ReferenceEquals(unconfirmedPresentationReceipt, receipt))
            {
                unconfirmedPresentationReceipt = receipt;
                unconfirmedPresentationCommitRevision = commitOrdinal;
            }
        }
        else if (unconfirmedPresentationReceipt is not null &&
                 ticket.State == TicketState.Running && ReferenceEquals(runningTicket, ticket) &&
                 receipt.Status == InboxModeCommitStatus.Committed &&
                 receipt.CommitOrdinal == commitOrdinal &&
                 receipt.CommitOrdinal > unconfirmedPresentationCommitRevision)
        {
            // Only a later actual commit from this serial pump resolves the
            // retained uncertainty. A read or a newer intent cannot do so.
            unconfirmedPresentationReceipt = null;
            unconfirmedPresentationCommitRevision = 0;
        }
    }

    private void SettleUnderGate(WriteTicket ticket, InboxModeCommitReceipt receipt)
    {
        if (ticket.State == TicketState.Settled) return;
        RetainObservedPresentationEffectUnderGate(ticket, receipt);
        ticket.State = TicketState.Settled;
        admittedTickets.Remove(ticket);
        if (!ticket.Reset && ticket.AccountId is { } accountId &&
            latestAccountSave.TryGetValue(accountId, out var latest) &&
            latest == ticket.Ordinal)
            latestAccountSave.Remove(accountId);
        ticket.RetireUnstartedProfileIntent();
        ticket.Result.TrySetResult(receipt);
    }

    private void Activate(WriteTicket ticket)
    {
        lock (admissionGate)
        {
            if (ticket.State != TicketState.Inactive) return;
            if (admissionClosed)
            {
                SettleUnderGate(ticket, new InboxModeCommitReceipt(
                    InboxModeCommitStatus.Held, ticket.Ordinal, 0, null,
                    FailureType: "ServiceClosed"));
                return;
            }
            ticket.State = TicketState.Queued;
            EnsurePumpUnderGate();
        }
    }

    private void Abandon(WriteTicket ticket)
    {
        lock (admissionGate)
            if (ticket.State == TicketState.Inactive)
                SettleUnderGate(ticket, SupersededReceipt(ticket));
    }

    private void EnsurePumpUnderGate()
    {
        // AdmitSave alone never creates the producer. Once started by an
        // activated ticket or Reset, this one task remains owned until Close.
        // Its reference is never replaced while an earlier pump can run.
        if (pumpTask is null)
        {
            if (admittedTickets.All(ticket => ticket.ProfileIntent is null))
                pumpTask = Task.Run(PumpAsync);
            else
            {
                // The actor is not one encompassing profile writer. Only its
                // exact tickets carry write ownership; an idle actor must not
                // retain a stale caller's execution or block profile capture.
                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pumpTask = started.Task; // real join promise before launching
                try
                {
                    using (ExecutionContext.SuppressFlow())
                        _ = Task.Run(async () =>
                        {
                            try { await PumpAsync().ConfigureAwait(false); started.TrySetResult(true); }
                            catch (Exception error) { started.TrySetException(error); }
                        });
                }
                catch (Exception error) { started.TrySetException(error); throw; }
            }
            return;
        }
        // An idle pump installs its wake while holding admissionGate. A
        // running pump will see the queued ticket on its next iteration.
        pumpWake?.TrySetResult(true);
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            WriteTicket? ticket;
            Task? idleWait = null;
            lock (admissionGate)
            {
                // Clear only while owning the gate, so admission cannot
                // signal an old wake between queue inspection and rearming.
                pumpWake = null;
                ticket = admittedTickets.Where(item => item.State == TicketState.Queued)
                    .MinBy(item => item.Ordinal);
                if (ticket is null)
                {
                    if (admissionClosed) return;
                    pumpWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    idleWait = pumpWake.Task;
                }
                else
                {
                    ticket.State = TicketState.Running;
                    runningTicket = ticket;
                }
            }
            if (idleWait is not null)
            {
                await idleWait.ConfigureAwait(false);
                continue;
            }
            var receipt = await ExecuteTicketAsync(ticket!).ConfigureAwait(false);
            lock (admissionGate)
            {
                runningTicket = null;
                SettleUnderGate(ticket!, receipt);
            }
        }
    }

    private Task<InboxModeCommitReceipt> ExecuteTicketAsync(WriteTicket ticket)
    {
        return ticket.ProfileIntent is null ? ExecuteTicketCoreAsync(ticket) : ExecuteProfileTicketAsync(ticket);
    }

    private async Task<InboxModeCommitReceipt> ExecuteProfileTicketAsync(WriteTicket ticket)
    {
        var intent = ticket.ProfileIntent!;
        InboxModeCommitReceipt? actual = null;
        Exception? first = null;
        try
        {
            await intent.ActivateAsync(closeCancellation.Token).ConfigureAwait(false);
            actual = await intent.RunRetainedAsync(() => ExecuteTicketCoreAsync(ticket),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { intent.RecordBodyFailure(error); first = intent.FirstFailure ?? error; }
        ticket.ProfileProducerRetired = true;
        // Cache the actual retirement task before exposing the receipt or error.
        ticket.ProfileRetirement = ProfileDocumentMutationOwnership.RetireAsync(intent, first);
        lock (admissionGate) RetainProfileRetirementUnderGate(ticket.ProfileRetirement, intent);
        try { await ticket.ProfileRetirement.ConfigureAwait(false); }
        catch (Exception error) { first ??= error; }
        if (first is not null)
        {
            ticket.ProfileFirstFailure ??= first;
            lock (admissionGate) ownershipReleaseFailure ??= intent.RetirementFailures.FirstOrDefault();
            actual ??= new InboxModeCommitReceipt(InboxModeCommitStatus.Held,
                ticket.Ordinal, 0, null, FailureType: first.GetType().Name);
        }
        return actual!;
    }

    private async Task<InboxModeCommitReceipt> ExecuteTicketCoreAsync(WriteTicket ticket)
    {
        var receipt = SupersededReceipt(ticket);
        var moveAttempted = false;
        var gateTaken = false;
        try
        {
            closeCancellation.Token.ThrowIfCancellationRequested();
            if (IsSuperseded(ticket)) return receipt;
            if (ticket.PriorReset is { } priorReset)
            {
                var prior = await priorReset.Result.Task.ConfigureAwait(false);
                if (IsSuperseded(ticket)) return receipt;
                if (prior.Status != InboxModeCommitStatus.Committed)
                {
                    receipt = new InboxModeCommitReceipt(
                        InboxModeCommitStatus.Held, ticket.Ordinal, 0, null,
                        FailureType: "PriorResetUnconfirmed");
                    return receipt;
                }
            }
            // An inactive outer ticket holds no gate: a reentrant Starting
            // callback may synchronously wait for a newer active ticket.
            await mutationGate.WaitAsync(closeCancellation.Token).ConfigureAwait(false);
            gateTaken = true;
            if (IsSuperseded(ticket)) return receipt;
            // The process lease spans the entire read/merge/temporary-write/final
            // rename, so another service instance cannot publish from a stale read.
            var ownership = await MailRuleDocumentLease.AcquireAsync(path, closeCancellation.Token, this).ConfigureAwait(false);
            try
            {
                using var profileDocumentExecution = ownership.EnterProfileExecution();
                // An older ticket may become obsolete while waiting for another
                // instance's writer to release the retained adjacent OS lock.
                if (IsSuperseded(ticket)) return receipt;
                var text = await PreferenceStateFileReader.ReadExistingTextAsync(
                    path, closeCancellation.Token).ConfigureAwait(false);
                var current = text is null ? Defaults() : Read(text);
                InboxModePreferenceDocument updated;
                if (ticket.Reset)
                    updated = Defaults();
                else if (ticket.AccountId is null)
                    updated = current with
                    {
                        AllAccounts = ticket.Mode.ToString(),
                        AccountModes = new(current.AccountModes, StringComparer.Ordinal)
                    };
                else
                {
                    var modes = new Dictionary<string, string>(current.AccountModes, StringComparer.Ordinal)
                    {
                        [ticket.AccountId] = ticket.Mode.ToString()
                    };
                    if (modes.Count > 1_024)
                        throw new InvalidDataException("Inbox mode account capacity was reached; existing settings were retained.");
                    updated = current with { AccountModes = modes };
                }

                long movedRevision = 0;
                var published = await OwnerOnlyFileWriter.WriteAllTextAtomicGuardedAsync(
                    path, AppJsonSerializer.Serialize(updated, JsonOptions) + Environment.NewLine,
                    closeCancellation.Token, admissionGate,
                    () => !admissionClosed && !closeCancellation.IsCancellationRequested &&
                          !IsSupersededUnderGate(ticket),
                    () => { if (commitOrdinal == long.MaxValue) throw new OverflowException(); moveAttempted = true; },
                    () => movedRevision = ++commitOrdinal).ConfigureAwait(false);
                if (published)
                    receipt = new InboxModeCommitReceipt(
                        InboxModeCommitStatus.Committed, ticket.Ordinal, movedRevision, updated);
                else if (!IsSuperseded(ticket))
                    receipt = new InboxModeCommitReceipt(
                        InboxModeCommitStatus.Held, ticket.Ordinal, 0, null,
                        FailureType: "ServiceClosed");
            }
            catch (Exception body)
            {
                ticket.ProfileIntent?.RecordBodyFailure(body);
                ticket.ProfileFirstFailure ??= body;
                throw;
            }
            finally
            {
                try { await ownership.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Publication is already known to have succeeded when a
                    // Committed receipt exists. Preserve it; report release
                    // failure through Close after the pump has been joined.
                    ticket.ProfileIntent?.RecordRetirementFailure(exception);
                    lock (admissionGate) ownershipReleaseFailure ??= exception;
                    if (receipt.Status != InboxModeCommitStatus.Committed) throw;
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ticket.ProfileIntent?.RecordBodyFailure(exception);
            ticket.ProfileFirstFailure ??= exception;
            receipt = new InboxModeCommitReceipt(
                InboxModeCommitStatus.Held, ticket.Ordinal, 0, null,
                EffectUnconfirmed: moveAttempted,
                FailureType: (ticket.ProfileIntent is null ? exception : ticket.ProfileFirstFailure ?? exception).GetType().Name);
        }
        finally
        {
            if (gateTaken) mutationGate.Release();
        }
        // Retain the exact result before the profile caller can retire its
        // producer; settlement repeats this before removal or callbacks.
        lock (admissionGate) RetainObservedPresentationEffectUnderGate(ticket, receipt);
        return receipt;
    }

    private bool IsSuperseded(WriteTicket ticket)
    {
        lock (admissionGate) return IsSupersededUnderGate(ticket);
    }

    private bool IsSupersededUnderGate(WriteTicket ticket) => ticket.Reset
        ? latestReset != ticket.Ordinal
        : latestReset > ticket.Ordinal ||
          (ticket.AccountId is null
              ? latestAllAccountsSave != ticket.Ordinal
              : latestAccountSave.GetValueOrDefault(ticket.AccountId) != ticket.Ordinal);

    public Task CloseAsync()
    {
        var domain = ProfileDocumentMutationOwnership.GetActualRetirementDomain(this);
        if (domain is null) return CloseOrdinaryAsync();
        domain.RequireNotCurrentDomainProducer();
        return CloseSelectedAsync();
    }

    private Task CloseSelectedAsync()
    {
        TaskCompletionSource<bool> completion;
        Task? pump;
        lock (admissionGate)
        {
            if (closeTask is not null) return closeTask;
            // Allocate every close receipt/snapshot/promise before sealing the
            // service. Failure here leaves normal admission fully available.
            var actualTickets = admittedTickets.ToArray();
            var toSettle = actualTickets.Where(ticket => !ReferenceEquals(ticket, runningTicket))
                .Select(ticket => (Ticket: ticket, Receipt: ticket.State == TicketState.Inactive
                    ? SupersededReceipt(ticket)
                    : new InboxModeCommitReceipt(InboxModeCommitStatus.Held,
                        ticket.Ordinal, 0, null, FailureType: "ServiceClosed"))).ToArray();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            retainedCloseTickets = actualTickets;
            closeTask = completion.Task;
            admissionClosed = true;
            foreach (var item in toSettle)
                try { SettleUnderGate(item.Ticket, item.Receipt); }
                catch (Exception body)
                {
                    ownershipReleaseFailure ??= body;
                    item.Ticket.ProfileFirstFailure ??= body;
                    // Exact ticket/intent stays in retainedCloseTickets even if
                    // retirement-task admission failed; preserve the known receipt.
                    item.Ticket.Result.TrySetResult(item.Receipt);
                }
            pumpWake?.TrySetResult(true);
            pump = pumpTask;
        }
        try { closeProducerTask = CloseCoreAsync(pump, completion); }
        catch (Exception body)
        {
            lock (admissionGate) ownershipReleaseFailure ??= body;
            completion.TrySetException(body);
        }
        return completion.Task;
    }

    private Task CloseOrdinaryAsync()
    {
        TaskCompletionSource<bool> completion;
        Task? pump;
        lock (admissionGate)
        {
            if (closeTask is not null) return closeTask;
            admissionClosed = true;
            foreach (var ticket in admittedTickets.Where(item =>
                         !ReferenceEquals(item, runningTicket)).ToArray())
                SettleUnderGate(ticket, ticket.State == TicketState.Inactive
                    ? SupersededReceipt(ticket)
                    : new InboxModeCommitReceipt(InboxModeCommitStatus.Held,
                        ticket.Ordinal, 0, null, FailureType: "ServiceClosed"));
            // Wake an idle lifetime pump so it observes admissionClosed and
            // exits. A running pump exits after its current ticket settles.
            pumpWake?.TrySetResult(true);
            pump = pumpTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closeTask = completion.Task;
        }
        try { closeProducerTask = CloseCoreAsync(pump, completion); }
        catch (Exception body)
        {
            lock (admissionGate) ownershipReleaseFailure ??= body;
            completion.TrySetException(body);
        }
        return completion.Task;
    }

    private async Task CloseCoreAsync(
        Task? pump, TaskCompletionSource<bool> completion)
    {
        Exception? closeError = null;
        var actualProducersJoined = false;
        try
        {
            // No token callback or producer wait runs under admissionGate. Even
            // a faulted cancellation callback cannot skip the actual writer join.
            try { closeCancellation.Cancel(); }
            catch (Exception exception) { closeError = exception; }
            try { if (pump is not null) await pump.ConfigureAwait(false); }
            catch (Exception exception) { closeError ??= exception; }
            if (retainedCloseTickets is { } actualTickets)
            {
                // Join the exact previously admitted intents even if settling a
                // ticket could not cache its own retirement task before closure.
                foreach (var ticket in actualTickets)
                    if (ticket.ProfileIntent is { } intent)
                        try { await intent.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception body)
                        {
                            ticket.ProfileFirstFailure ??= body;
                            closeError ??= intent.RetirementFailures.FirstOrDefault() ?? body;
                        }
            }
            KeyValuePair<Task, IProfileMutationWriter>[] retained;
            lock (admissionGate) retained = profileRetirements.ToArray();
            foreach (var retirement in retained)
                try { await retirement.Key.ConfigureAwait(false); }
                catch (Exception)
                {
                    // A body failure is represented by its actual Held receipt.
                    // Only unresolved physical retirement faults Close.
                    closeError ??= retirement.Value.RetirementFailures.FirstOrDefault();
                }
            actualProducersJoined = true;
            // A confirmed rename stays Committed if releasing its OS lease fails.
            closeError ??= ownershipReleaseFailure;
        }
        catch (Exception body)
        {
            closeError ??= body;
            lock (admissionGate) ownershipReleaseFailure ??= body;
            // Preserve the actual retirement dictionary, tickets, task and gates
            // if snapshot/join plumbing failed; no clean retirement is inferred.
        }
        finally
        {
            if (actualProducersJoined)
            {
                try { mutationGate.Dispose(); }
                catch (Exception exception) { closeError ??= exception; }
                try { closeCancellation.Dispose(); }
                catch (Exception exception) { closeError ??= exception; }
            }
            if (closeError is null) completion.TrySetResult(true);
            else completion.TrySetException(closeError);
        }
    }

    private void RetainProfileRetirementUnderGate(Task actualRetirement, IProfileMutationWriter intent)
    {
        foreach (var prior in profileRetirements.Where(pair => pair.Key.IsCompleted &&
                     pair.Value.RetirementFailures.Count == 0).ToArray())
        {
            _ = prior.Key.Exception; // observe a diagnostic body failure
            profileRetirements.Remove(prior.Key);
        }
        if (!actualRetirement.IsCompleted || intent.RetirementFailures.Count != 0)
            profileRetirements[actualRetirement] = intent;
        else _ = actualRetirement.Exception;
        // Failed domain tickets continue consuming that domain's finite budget;
        // none are evicted to admit a later write or claim a clean capture.
    }

    public static InboxPresentationMode ModeFor(InboxModePreferenceDocument document, string? accountId)
    {
        var stored = string.IsNullOrWhiteSpace(accountId)
            ? document.AllAccounts
            : document.AccountModes.GetValueOrDefault(accountId, nameof(InboxPresentationMode.Classic));
        return ParseMode(stored);
    }

    private static InboxModePreferenceDocument Read(string text)
    {
        PreferenceStateFileReader.ValidateDocument(text, CurrentSchemaVersion, RequiredFields);
        var document = AppJsonSerializer.Deserialize<InboxModePreferenceDocument>(text, JsonOptions)
            ?? throw new JsonException("Inbox modes are incomplete.");
        _ = ParseMode(document.AllAccounts);
        if (document.AccountModes is null || document.AccountModes.Count > 1_024)
            throw new JsonException("Inbox account modes are invalid.");
        foreach (var (accountId, mode) in document.AccountModes)
        {
            if (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 512)
                throw new JsonException("An inbox account mode has no valid account id.");
            _ = ParseMode(mode);
        }
        return document;
    }

    private static InboxPresentationMode ParseMode(string? value) => value switch
    {
        nameof(InboxPresentationMode.Classic) => InboxPresentationMode.Classic,
        nameof(InboxPresentationMode.Focus) => InboxPresentationMode.Focus,
        nameof(InboxPresentationMode.Grouped) => InboxPresentationMode.Grouped,
        _ => throw new JsonException("Inbox mode is invalid.")
    };
}
