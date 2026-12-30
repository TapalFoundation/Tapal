using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Security;
using Tapal.Mcp;

namespace Tapal.App.ViewModels;

internal sealed class McpClientPresentationHeldException : InvalidOperationException
{
    internal McpClientPresentationHeldException()
        : base("The helper-client presentation owner changed; review the registry before retrying.") { }
}

internal enum McpClientOperation { List, Register, Revoke, Revalidate }
internal enum McpClientRegistryOutcome { NotStarted, Acknowledged, Unconfirmed }
internal enum McpClientPresentationOutcome { Published, Unconfirmed }
internal sealed record McpClientOperationObservation(
    long Id, McpClientOperation Operation, McpClientRegistryOutcome Registry,
    McpClientPresentationOutcome Presentation);

public sealed partial class MainWindowViewModel
{
    // A single admitted producer bounds registry work as well as completed-result
    // retention. Refusals do not queue another producer behind the current one.
    private readonly object mcpClientOperationGate = new();
    private readonly McpOwnedClientCollection mcpOwnedClients;
    private readonly StatusPresentationHeadlessActor? mcpHeadlessHost;
    private ActorResultPublicationHandoff? mcpResultHandoff;
    private McpClientOperationLease? mcpClientOperation;
    private readonly OperationAdmission mcpRegistryAdmission = new(1);
    private readonly OperationAdmission mcpConfigurationAdmission = new(1);
    private McpConfigActionLease? mcpConfigAction;
    private Task? mcpRegistryOutcomeRelay;
    private Task? mcpConfigurationOutcomeRelay;
    private Exception? mcpOwnershipSetupFailure;
    private bool mcpRegistryAdmissionHeld;
    private bool mcpRegistryRefusalAnnounced;
    private bool mcpConfigurationAdmissionHeld;
    private bool mcpConfigurationRefusalAnnounced;
    private Task? mcpClientCloseTask;
    private Task? viewModelPhysicalDisposalTask;
    private Task? viewModelAsyncDisposalTask;
    private bool mcpClientAdmissionClosed;
    private long mcpNextOperationId;
    private long mcpClientIntentRevision;
    private long mcpClientStateRevision;
    private long mcpPresentationAttemptRevision;
    private bool mcpOwnedTokenWriteAllowed;
    private bool mcpOwnedGeneratedConfigWriteAllowed;
    private Func<bool>? mcpProjectionContinuation;
    private McpClientOperationObservation? mcpClientObservation;

    private sealed class McpClientOperationLease(long id, McpClientOperation operation)
    {
        internal long Id { get; } = id;
        internal McpClientOperation Operation { get; } = operation;
        internal readonly TaskCompletionSource<bool> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> RelayStart =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OperationAdmission.Reservation? Reservation;
        internal Task? ActualTask;
        internal Task? OutcomeRelay;
        internal McpHelperDraftSubmission? HelperSubmission;
        internal bool RegistrationMayHaveStarted;
        internal bool RegistrationAcknowledged;
    }

    private sealed class McpConfigActionLease
    {
        internal readonly TaskCompletionSource<bool> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> RelayStart =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OperationAdmission.Reservation? Reservation;
        internal Task? ActualTask;
        internal Task? OutcomeRelay;
        internal bool ClearedRefusal;
    }

    private const string McpHelperDraftInitialName = "My helper";
    private int mcpHelperDraftInputDepth;
    private long mcpHelperDraftReceivedRevision;
    private bool mcpHelperDraftInputCaptureHeld;
    private bool mcpHelperDraftDiscardPresentationPending;
    private bool mcpHelperDraftManagedRefreshHeld;
    private bool mcpHelperDraftInputViewWasBound;
    private McpHelperDraftInputView? mcpHelperDraftInputView;
    private McpHelperDraftReceivedInput? mcpHelperDraftReceivedInput;
    private McpClientOperationLease? mcpHelperDraftRegistration;
    private McpHelperDraftCloseCapture? mcpHelperDraftCloseCapture;

    // Non-secret input and original operation identity only. The actual result,
    // including its pass, remains inside the existing protected task owner.
    private sealed record McpHelperDraftSubmission(string? Name, McpPolicyOptionViewModel Policy);
    private sealed record McpHelperDraftReceivedInput(string? Name, McpPolicyOptionViewModel? Policy, long Revision);
    private sealed record McpHelperDraftCloseCapture(string? Name, McpPolicyOptionViewModel? Policy,
        long Intent, long State, long AccountIntent, long Pane, McpClientOperationLease? Registration,
        McpHelperDraftReceivedInput? ReceivedInput, long ReceivedRevision, McpHelperDraftInputView? InputView);

    private sealed record McpHelperDraftInputView(object View, Func<Func<bool>, bool> Refresh);

    internal void ObserveMcpHelperDraftInputView()
    {
        // Pure original view-context DATA; no callback, assertion, allocation or
        // admission. Failed later attachment cannot be treated as no-view.
        mcpHelperDraftInputViewWasBound = true;
        mcpHelperDraftCloseCapture = null;
    }

    internal object BindMcpHelperDraftInputView(object view, Func<Func<bool>, bool> refresh)
    {
        ObserveMcpHelperDraftInputView();
        AssertMcpClientActor();
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(refresh);
        if (mcpHelperDraftInputView is not null)
        {
            mcpHelperDraftManagedRefreshHeld = true;
            throw new InvalidOperationException("The original helper input view is still bound.");
        }
        var binding = new McpHelperDraftInputView(view, refresh);
        mcpHelperDraftInputView = binding;
        return binding;
    }

    internal void UnbindMcpHelperDraftInputView(object binding)
    {
        if (!ReferenceEquals(mcpHelperDraftInputView, binding)) return;
        mcpHelperDraftInputView = null;
        mcpHelperDraftCloseCapture = null;
    }

    private string McpHelperDraftText(string key) => ShellLocalization["mcp.draft." + key].Text;
    public string McpHelperDraftRetainLabel => McpHelperDraftText("retain");
    public string McpHelperDraftDiscardLabel => McpHelperDraftText("discard");
    public string McpHelperDraftHelp => McpHelperDraftText("help");
    public string McpHelperDraftStatus
    {
        get
        {
            lock (mcpClientOperationGate)
            {
                if (mcpHelperDraftInputCaptureHeld) return ShellLocalization["mcp.registry.admission.held"].Text;
                if (HasUnconfirmedMcpHelperRegistration()) return McpHelperDraftText("unknown");
            }
            return IsMcpHelperDraftAtBaseline ? McpHelperDraftText("empty") : McpHelperDraftText("retained");
        }
    }

    private bool IsMcpHelperDraftAtBaseline => !mcpHelperDraftInputCaptureHeld &&
        !mcpHelperDraftDiscardPresentationPending && !mcpHelperDraftManagedRefreshHeld &&
        string.Equals(mcpNewClientName, McpHelperDraftInitialName, StringComparison.Ordinal) &&
        EqualityComparer<McpPolicyOptionViewModel>.Default.Equals(selectedMcpPolicy, McpPolicyOptions[0]) &&
        (mcpHelperDraftReceivedInput is null ||
         string.Equals(mcpHelperDraftReceivedInput.Name, McpHelperDraftInitialName, StringComparison.Ordinal) &&
         EqualityComparer<McpPolicyOptionViewModel?>.Default.Equals(mcpHelperDraftReceivedInput.Policy, McpPolicyOptions[0]));

    private bool HasUntranslatedMcpHelperInput() => mcpHelperDraftInputCaptureHeld ||
        mcpHelperDraftReceivedInput is { } received &&
        (!string.Equals(received.Name, mcpNewClientName, StringComparison.Ordinal) ||
         !EqualityComparer<McpPolicyOptionViewModel?>.Default.Equals(received.Policy, selectedMcpPolicy));

    private void CaptureMcpHelperReceivedInput<T>(string propertyName, T value)
    {
        // DATA receipt, not a replacement backing store/getter. Retain the
        // untouched component, including a prior failed pre-store translation.
        // A real equal setter returned before this point; it creates no epoch.
        mcpHelperDraftInputCaptureHeld = true;
        var revision = checked(mcpHelperDraftReceivedRevision + 1);
        var previous = mcpHelperDraftReceivedInput;
        var name = propertyName == nameof(McpNewClientName)
            ? (string?)(object?)value : previous is null ? mcpNewClientName : previous.Name;
        var policy = propertyName == nameof(SelectedMcpPolicy)
            ? (McpPolicyOptionViewModel?)(object?)value : previous is null ? selectedMcpPolicy : previous.Policy;
        var received = new McpHelperDraftReceivedInput(name, policy, revision);
        mcpHelperDraftReceivedInput = received;
        mcpHelperDraftReceivedRevision = revision;
        mcpHelperDraftInputCaptureHeld = false;
    }

    // All calls are under the ORIGINAL MCP gate. A later List/observation cannot
    // resolve this one Register's uncertain effect or replace its submission.
    private bool HasUnconfirmedMcpHelperRegistration() =>
        mcpHelperDraftRegistration is { RegistrationMayHaveStarted: true, RegistrationAcknowledged: false };

    private bool HasMcpHelperDraftTaskDebt() =>
        mcpClientOperation is not null || mcpConfigAction is not null ||
        mcpRegistryOutcomeRelay is { IsCompleted: false } ||
        mcpConfigurationOutcomeRelay is { IsCompleted: false } || mcpOwnershipSetupFailure is not null;

    private McpHelperDraftCloseCapture CaptureMcpHelperDraft() => new(mcpNewClientName, selectedMcpPolicy,
        mcpClientIntentRevision, mcpClientStateRevision, selectedAccountSelectionIntentRevision,
        senderSettingsPaneRevision, mcpHelperDraftRegistration,
        mcpHelperDraftReceivedInput, mcpHelperDraftReceivedRevision, mcpHelperDraftInputView);

    private bool OwnsMcpHelperDraft(McpHelperDraftCloseCapture capture, long intent, long receivedRevision,
        string? name, McpPolicyOptionViewModel? policy) =>
        IsMcpClientOwnerAvailable && !Volatile.Read(ref startupShutdownRequested) &&
        mcpHelperDraftInputDepth == 0 && !mcpHelperDraftInputCaptureHeld &&
        mcpClientIntentRevision == intent && mcpHelperDraftReceivedRevision == receivedRevision &&
        (receivedRevision == capture.ReceivedRevision
            ? ReferenceEquals(mcpHelperDraftReceivedInput, capture.ReceivedInput)
            : mcpHelperDraftReceivedInput?.Revision == receivedRevision) &&
        selectedAccountSelectionIntentRevision == capture.AccountIntent &&
        senderSettingsPaneRevision == capture.Pane &&
        string.Equals(mcpNewClientName, name, StringComparison.Ordinal) &&
        ReferenceEquals(selectedMcpPolicy, policy) &&
        ReferenceEquals(mcpHelperDraftRegistration, capture.Registration) &&
        ReferenceEquals(mcpHelperDraftInputView, capture.InputView);

    [RelayCommand]
    private void RetainMcpHelperDraft()
    {
        // Pure memory/status observation: never revoke an in-flight Create or
        // config projection by manufacturing another global MCP intent.
        AssertMcpClientActor();
        if (!IsMcpClientOwnerAvailable || Volatile.Read(ref startupShutdownRequested)) return;
        OnPropertyChanged(nameof(McpHelperDraftStatus)); // no post-callback tail
    }

    [RelayCommand]
    private void DiscardMcpHelperDraft()
    {
        AssertMcpClientActor();
        if (!IsMcpClientOwnerAvailable || Volatile.Read(ref startupShutdownRequested)) return;
        McpHelperDraftCloseCapture capture;
        lock (mcpClientOperationGate)
        {
            if (mcpHelperDraftInputDepth != 0 || mcpHelperDraftInputCaptureHeld ||
                mcpHelperDraftDiscardPresentationPending ||
                HasMcpHelperDraftTaskDebt() || HasUnconfirmedMcpHelperRegistration()) return;
            capture = CaptureMcpHelperDraft();
        }
        mcpHelperDraftManagedRefreshHeld = true;
        mcpHelperDraftDiscardPresentationPending = true;
        try
        {
            var intent = capture.Intent;
            var receivedRevision = capture.ReceivedRevision;
            if (!OwnsMcpHelperDraft(capture, intent, receivedRevision, capture.Name, capture.Policy)) return;
            var nameNoOp = string.Equals(capture.Name, McpHelperDraftInitialName, StringComparison.Ordinal);
            var expected = nameNoOp ? intent : checked(intent + 1);
            var expectedReceived = nameNoOp ? receivedRevision : checked(receivedRevision + 1);
            McpNewClientName = McpHelperDraftInitialName;
            if (!OwnsMcpHelperDraft(capture, expected, expectedReceived, McpHelperDraftInitialName, capture.Policy)) return;
            intent = expected;
            receivedRevision = expectedReceived;
            var initialPolicy = McpPolicyOptions[0]; // exact original constructor choice
            var policyNoOp = EqualityComparer<McpPolicyOptionViewModel?>.Default.Equals(capture.Policy, initialPolicy);
            expected = policyNoOp ? intent : checked(intent + 1);
            expectedReceived = policyNoOp ? receivedRevision : checked(receivedRevision + 1);
            var expectedPolicy = policyNoOp ? capture.Policy : initialPolicy;
            // Preserve the ORIGINAL setter's approval/manual-entry invalidation.
            // A genuine value-equal no-op keeps the actual captured reference.
            SelectedMcpPolicy = initialPolicy;
            if (!OwnsMcpHelperDraft(capture, expected, expectedReceived, McpHelperDraftInitialName, expectedPolicy)) return;
            // Only exact explicit local Discard retires any pre-store receipt whose
            // callback failed. No forced stale store or new effect/result authority.
            // Exact property notices preserve the original managed input contract.
            // The received frame/debt remains retained throughout these callouts.
            OnPropertyChanged(nameof(McpNewClientName));
            if (!OwnsMcpHelperDraft(capture, expected, expectedReceived, McpHelperDraftInitialName, expectedPolicy)) return;
            OnPropertyChanged(nameof(SelectedMcpPolicy));
            if (!OwnsMcpHelperDraft(capture, expected, expectedReceived, McpHelperDraftInitialName, expectedPolicy)) return;
            if (capture.InputView is { } inputView)
            {
                if (!inputView.Refresh(() => OwnsMcpHelperDraft(capture, expected, expectedReceived,
                        McpHelperDraftInitialName, expectedPolicy))) return;
            }
            else if (mcpHelperDraftInputViewWasBound) return; // detached is not no-view
            if (!OwnsMcpHelperDraft(capture, expected, expectedReceived, McpHelperDraftInitialName, expectedPolicy)) return;
            mcpHelperDraftCloseCapture = null;
            AdvanceMcpClientState();
            mcpHelperDraftReceivedInput = null;
            mcpHelperDraftManagedRefreshHeld = false;
        }
        finally { mcpHelperDraftDiscardPresentationPending = false; }
        OnPropertyChanged(nameof(McpHelperDraftStatus)); // successful fall-through only; no later tail
    }

    internal bool PrepareMcpHelperDraftOrdinaryDesktopClose()
    {
        mcpHelperDraftCloseCapture = null;
        if (!IsMcpClientOwnerAvailable || Volatile.Read(ref startupShutdownRequested)) return false;
        bool held;
        McpHelperDraftCloseCapture capture;
        lock (mcpClientOperationGate)
        {
            capture = CaptureMcpHelperDraft();
            held = mcpHelperDraftInputDepth != 0 || HasMcpHelperDraftTaskDebt() ||
                HasUnconfirmedMcpHelperRegistration() || !IsMcpHelperDraftAtBaseline;
            if (!held) mcpHelperDraftCloseCapture = capture;
        }
        if (held) ReportMcpHelperDraftCloseHeld(capture);
        return !held; // refusal precedes admission/Close; the original form stays usable
    }

    internal void ReportMcpHelperDraftOrdinaryDesktopCloseHeld()
    {
        if (!IsMcpClientOwnerAvailable || Volatile.Read(ref startupShutdownRequested)) return;
        // A refused final consume cannot extend its old clean approval. Capture
        // only the current original form for reporting; this grants no admission.
        McpHelperDraftCloseCapture capture;
        lock (mcpClientOperationGate) capture = CaptureMcpHelperDraft();
        ReportMcpHelperDraftCloseHeld(capture);
    }

    private void ReportMcpHelperDraftCloseHeld(McpHelperDraftCloseCapture capture)
    {
        // Guard the original global status owner across every reporting callout.
        // An equal or ABA headline still reserves a newer original assignment.
        var expectedStatus = unchecked(Interlocked.Read(ref forwardStatusAssignmentVersion) + 1);
        bool Owns() => OwnsMcpHelperDraft(capture, capture.Intent, capture.ReceivedRevision,
            capture.Name, capture.Policy) && capture.State == mcpClientStateRevision;
        if (!Owns()) return;
        Exception? first = null;
        try { OnPropertyChanged(nameof(McpHelperDraftStatus)); }
        catch (Exception error) { first = error; }
        try
        {
            if (Owns())
                SetStatusText(McpHelperDraftText("close-held"), assignment => assignment == expectedStatus && Owns());
        }
        catch (Exception error)
        { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    internal bool TryConsumeMcpHelperDraftOrdinaryDesktopClose()
    {
        // Final App caller places this after every callback/await, immediately
        // before original shutdown admission. This entire check is callback-free.
        var capture = mcpHelperDraftCloseCapture;
        if (capture is null || !OwnsMcpHelperDraft(capture, capture.Intent, capture.ReceivedRevision, capture.Name, capture.Policy) ||
            capture.State != mcpClientStateRevision || !IsMcpHelperDraftAtBaseline) return false;
        lock (mcpClientOperationGate)
            return !HasMcpHelperDraftTaskDebt() && !HasUnconfirmedMcpHelperRegistration();
    }

    internal void ReleaseMcpHelperDraftOrdinaryDesktopClose() => mcpHelperDraftCloseCapture = null;

    private void CaptureMcpHelperSubmission(McpClientOperationLease lease, string? name,
        McpPolicyOptionViewModel policy)
    {
        AssertMcpClientMutation();
        lock (mcpClientOperationGate)
        {
            if (!ReferenceEquals(mcpClientOperation, lease) || lease.Operation != McpClientOperation.Register ||
                HasUnconfirmedMcpHelperRegistration()) throw new McpClientPresentationHeldException();
            lease.HelperSubmission = new(name, policy);
            mcpHelperDraftRegistration = lease;
        }
    }

    public string McpClientOperationStatus => Volatile.Read(ref mcpRegistryAdmissionHeld)
        ? ShellLocalization["mcp.registry.admission.held"].Text
        : Volatile.Read(ref mcpClientObservation) switch
    {
        { Operation: McpClientOperation.Register, Registry: McpClientRegistryOutcome.Acknowledged,
            Presentation: McpClientPresentationOutcome.Published } =>
            "The helper registry readback observed current active access and its presentation returned.",
        { Operation: McpClientOperation.Revoke, Registry: McpClientRegistryOutcome.Acknowledged,
            Presentation: McpClientPresentationOutcome.Published } =>
            "The helper registry readback observed current revoked access and its presentation returned.",
        { Registry: McpClientRegistryOutcome.Acknowledged,
            Presentation: McpClientPresentationOutcome.Published } =>
            "The local helper registry acknowledged the operation and its current presentation returned.",
        { Operation: McpClientOperation.Register or McpClientOperation.Revoke,
            Registry: McpClientRegistryOutcome.Acknowledged } =>
            "The helper registry readback observed current access, but its presentation could not be confirmed. Review stored access before retrying.",
        { Registry: McpClientRegistryOutcome.Acknowledged } =>
            "The local helper registry acknowledged the operation; its presentation could not be confirmed. Review stored access before retrying.",
        { Registry: McpClientRegistryOutcome.Unconfirmed } =>
            "The local helper registry outcome could not be confirmed. Review stored access before retrying.",
        _ => "No helper registry operation has been acknowledged in this session."
    };

    internal McpClientOperationObservation? LastMcpClientOperationObservation =>
        Volatile.Read(ref mcpClientObservation);

    private void InitializeMcpResultHandoff()
    {
        if (statusPresentationActor is { IsHeadless: false } live)
            mcpResultHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
        else if (mcpHeadlessHost is not null)
            mcpResultHandoff = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
        // Unbound design VMs keep their legacy direct publication policy. A
        // binding-only headless VM has affinity but no host admission capability;
        // its asynchronous registry commands are held rather than bypassing it.
    }

    private void AssertMcpClientActor()
    {
        if (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor)
            throw new StatusPresentationAffinityException();
    }

    private bool IsMcpClientOwnerAvailable =>
        !Volatile.Read(ref disposed) && !Volatile.Read(ref mcpClientAdmissionClosed) &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);

    private bool CanContinueMcpProjection =>
        IsMcpClientOwnerAvailable && (mcpProjectionContinuation?.Invoke() ?? true);

    private void AssertMcpClientMutation()
    {
        AssertMcpClientActor();
        if (!CanContinueMcpProjection) throw new McpClientPresentationHeldException();
    }

    private long AdvanceMcpClientState() => checked(++mcpClientStateRevision);

    private long BeginMcpClientIntent()
    {
        AssertMcpClientMutation();
        AdvanceMcpClientState();
        return checked(++mcpClientIntentRevision);
    }

    private bool IsMcpClientIntentCurrent(long revision) =>
        IsMcpClientOwnerAvailable && revision == mcpClientIntentRevision;

    private sealed class McpProjectionScope(MainWindowViewModel owner, Func<bool>? previous) : IDisposable
    {
        public void Dispose() => owner.mcpProjectionContinuation = previous;
    }

    private IDisposable EnterMcpProjection(Func<bool> current)
    {
        var previous = mcpProjectionContinuation;
        mcpProjectionContinuation = previous is null ? current : () => previous() && current();
        return new McpProjectionScope(this, previous);
    }

    private void RunMcpClientIntent(Action action)
    {
        AssertMcpClientActor();
        if (!IsMcpClientOwnerAvailable) throw new McpClientPresentationHeldException();
        var previous = mcpProjectionContinuation;
        mcpProjectionContinuation = null;
        try
        {
            var intent = BeginMcpClientIntent();
            using var scope = EnterMcpProjection(() => IsMcpClientIntentCurrent(intent));
            action();
        }
        finally { mcpProjectionContinuation = previous; }
    }

    private void SetMcpChoice<T>(ref T storage, T value, string propertyName, Action? changed = null)
    {
        AssertMcpClientActor();
        if (!IsMcpClientOwnerAvailable) throw new McpClientPresentationHeldException();
        if (EqualityComparer<T>.Default.Equals(storage, value)) return;
        // A nested public choice is a newer intent, not an extension of the
        // older projection which happened to raise its callback. Restore that
        // older predicate afterward so its remaining writes are then refused.
        var draftInput = propertyName is nameof(McpNewClientName) or nameof(SelectedMcpPolicy);
        if (draftInput) mcpHelperDraftInputDepth = checked(mcpHelperDraftInputDepth + 1);
        mcpHelperDraftCloseCapture = null;
        var previous = mcpProjectionContinuation;
        mcpProjectionContinuation = null;
        try
        {
            if (draftInput) CaptureMcpHelperReceivedInput(propertyName, value);
            var intent = BeginMcpClientIntent();
            OnPropertyChanging(propertyName);
            if (!IsMcpClientIntentCurrent(intent)) return;
            storage = value;
            OnPropertyChanged(propertyName);
            if (!IsMcpClientIntentCurrent(intent)) return;
            using var scope = EnterMcpProjection(() => IsMcpClientIntentCurrent(intent));
            changed?.Invoke();
            if (draftInput && IsMcpClientIntentCurrent(intent))
                OnPropertyChanged(nameof(McpHelperDraftStatus));
        }
        finally
        {
            if (draftInput) mcpHelperDraftInputDepth--;
            mcpProjectionContinuation = previous;
        }
    }

    private void SetMcpPresentation(ref string storage, string value, string propertyName, Action? changed = null)
    {
        AssertMcpClientMutation();
        if (string.Equals(storage, value, StringComparison.Ordinal)) return;
        var intent = mcpClientIntentRevision;
        var attempt = checked(++mcpPresentationAttemptRevision);
        AdvanceMcpClientState();
        OnPropertyChanging(propertyName);
        if (attempt != mcpPresentationAttemptRevision || !IsMcpClientIntentCurrent(intent) || !CanContinueMcpProjection)
            throw new McpClientPresentationHeldException();
        storage = value;
        OnPropertyChanged(propertyName);
        if (attempt != mcpPresentationAttemptRevision || !IsMcpClientIntentCurrent(intent) || !CanContinueMcpProjection)
            throw new McpClientPresentationHeldException();
        using var scope = EnterMcpProjection(() => IsMcpClientIntentCurrent(intent));
        changed?.Invoke();
    }

    public string McpNewClientName
    {
        get => mcpNewClientName;
        set => SetMcpChoice(ref mcpNewClientName, value, nameof(McpNewClientName));
    }

    public McpPolicyOptionViewModel SelectedMcpPolicy
    {
        get => selectedMcpPolicy;
        set
        {
            AssertMcpClientActor();
            if (statusPresentationActor is not null && !McpPolicyOptions.Any(item => ReferenceEquals(item, value)))
                throw new InvalidOperationException("Choose a helper policy owned by this view model.");
            SetMcpChoice(ref selectedMcpPolicy, value, nameof(SelectedMcpPolicy), OnMcpChoiceChanged);
        }
    }

    public McpConfigTargetViewModel? SelectedMcpConfigTarget
    {
        get => selectedMcpConfigTarget;
        set
        {
            AssertMcpClientActor();
            if (statusPresentationActor is not null && value is not null &&
                !McpConfigTargets.Any(item => ReferenceEquals(item, value)))
                throw new InvalidOperationException("Choose a helper target owned by this view model.");
            SetMcpChoice(ref selectedMcpConfigTarget, value, nameof(SelectedMcpConfigTarget), OnMcpChoiceChanged);
        }
    }

    public McpClientViewModel? SelectedMcpClient
    {
        get => selectedMcpClient;
        set
        {
            AssertMcpClientActor();
            if (statusPresentationActor is not null && value is not null && !mcpOwnedClients.Contains(value))
                throw new InvalidOperationException("Choose a helper client owned by this view model.");
            SetMcpChoice(ref selectedMcpClient, value, nameof(SelectedMcpClient), () =>
            {
                InvalidateMcpConfigApproval();
                AssertMcpClientMutation();
                HideMcpManualEntryCore();
                AssertMcpClientMutation();
                SetMcpOwnedToken(value?.OneTimeToken ?? string.Empty);
                AssertMcpClientMutation();
                NotifyMcpCompanionChanged();
            });
        }
    }

    private void OnMcpChoiceChanged()
    {
        InvalidateMcpConfigApproval();
        AssertMcpClientMutation();
        HideMcpManualEntryCore();
        AssertMcpClientMutation();
        NotifyMcpCompanionChanged();
    }

    public string McpOneTimeToken
    {
        get => mcpOneTimeToken;
        set
        {
            AssertMcpClientMutation();
            var authorized = mcpOwnedTokenWriteAllowed;
            mcpOwnedTokenWriteAllowed = false;
            if (statusPresentationActor is not null && !authorized)
                throw new InvalidOperationException("The helper presentation owner controls its one-time token.");
            SetMcpPresentation(ref mcpOneTimeToken, value, nameof(McpOneTimeToken), OnMcpChoiceChanged);
        }
    }

    private void SetMcpOwnedToken(string value)
    {
        AssertMcpClientMutation();
        mcpOwnedTokenWriteAllowed = true;
        try { McpOneTimeToken = value; }
        finally { mcpOwnedTokenWriteAllowed = false; }
    }

    public string McpGeneratedConfig
    {
        get => mcpGeneratedConfig;
        set
        {
            AssertMcpClientMutation();
            var authorized = mcpOwnedGeneratedConfigWriteAllowed;
            mcpOwnedGeneratedConfigWriteAllowed = false;
            if (statusPresentationActor is not null && !authorized)
                throw new InvalidOperationException("The helper presentation owner controls its generated entry.");
            SetMcpPresentation(ref mcpGeneratedConfig, value, nameof(McpGeneratedConfig), NotifyMcpCompanionChanged);
        }
    }

    private void SetMcpOwnedGeneratedConfig(string value)
    {
        AssertMcpClientMutation();
        mcpOwnedGeneratedConfigWriteAllowed = true;
        try { McpGeneratedConfig = value; }
        finally { mcpOwnedGeneratedConfigWriteAllowed = false; }
    }
    public string McpManualEntryStatus
    {
        get => Volatile.Read(ref mcpRegistryAdmissionHeld)
            ? ShellLocalization["mcp.registry.admission.held"].Text : mcpManualEntryStatus;
        set => SetMcpPresentation(ref mcpManualEntryStatus, value, nameof(McpManualEntryStatus));
    }
    public string McpConfigPreview
    {
        get => mcpConfigPreview;
        set => SetMcpPresentation(ref mcpConfigPreview, value, nameof(McpConfigPreview), NotifyMcpCompanionChanged);
    }
    public string McpTokenHandoffStatus
    {
        get => mcpTokenHandoffStatus;
        set => SetMcpPresentation(ref mcpTokenHandoffStatus, value, nameof(McpTokenHandoffStatus));
    }
    public string McpInstallStatus
    {
        get => Volatile.Read(ref mcpConfigurationAdmissionHeld)
            ? ShellLocalization["mcp.config.admission.held"].Text : mcpInstallStatus;
        set => SetMcpPresentation(ref mcpInstallStatus, value, nameof(McpInstallStatus), NotifyMcpCompanionChanged);
    }

    private McpClientOperationLease? TryAdmitMcpClientOperation(McpClientOperation operation,
        out bool ownershipHeld)
    {
        AssertMcpClientActor();
        ownershipHeld = false;
        lock (mcpClientOperationGate)
        {
            if (mcpClientAdmissionClosed || disposed || mcpClientOperation is not null ||
                statusPresentationActor is { IsHeadless: true } && mcpResultHandoff is null)
                return null;
            if (operation == McpClientOperation.Register &&
                (HasUnconfirmedMcpHelperRegistration() || HasUntranslatedMcpHelperInput() ||
                 mcpHelperDraftDiscardPresentationPending || mcpHelperDraftManagedRefreshHeld))
            {
                ownershipHeld = true;
                mcpRegistryAdmissionHeld = true;
                return null; // no unknown overwrite or Create from stale input backing
            }
            var id = checked(mcpNextOperationId + 1);
            var lease = new McpClientOperationLease(id, operation);
            if (mcpRegistryOutcomeRelay is { IsCompleted: false } ||
                !mcpRegistryAdmission.TryReserve(out var reservation))
            {
                ownershipHeld = true;
                mcpRegistryAdmissionHeld = true;
                return null;
            }
            lease.Reservation = reservation;
            mcpNextOperationId = id;
            mcpRegistryAdmissionHeld = false;
            mcpRegistryRefusalAnnounced = false;
            mcpClientOperation = lease;
            return lease;
        }
    }

    private void ReportMcpRegistryAdmissionHeld()
    {
        AssertMcpClientActor();
        long state;
        lock (mcpClientOperationGate)
        {
            if (!mcpRegistryAdmissionHeld || mcpRegistryRefusalAnnounced || mcpClientAdmissionClosed || disposed) return;
            mcpRegistryRefusalAnnounced = true;
            state = mcpClientStateRevision;
        }
        try
        {
            if (!IsMcpClientOwnerAvailable) return;
            OnPropertyChanged(nameof(McpManualEntryStatus));
            if (!IsMcpClientOwnerAvailable || state != mcpClientStateRevision) return;
            OnPropertyChanged(nameof(McpClientOperationStatus));
        }
        catch (Exception reporting)
        {
            lock (mcpClientOperationGate) mcpOwnershipSetupFailure ??= reporting;
            AppStartupTrace.WriteException("Helper request refusal could not be presented", reporting);
        }
    }

    private Task TrackMcpClientOperation(McpClientOperationLease lease, Func<Task> body)
    {
        // Lease/reservation and the public outcome were published before any
        // BeginIntent, credential retirement or injected registry callback.
        try
        {
            // Prepare the product result observer before invoking external work.
            var relay = RelayMcpRegistryOutcomeAsync(lease);
            lock (mcpClientOperationGate)
            {
                lease.OutcomeRelay = relay;
                mcpRegistryOutcomeRelay = relay;
            }
            var actual = body();
            lock (mcpClientOperationGate) lease.ActualTask = actual;
            if (actual is null) throw new InvalidOperationException(ShellLocalization["mcp.registry.admission.held"].Text);
            try { lease.Reservation!.Bind(actual); }
            catch (Exception setup) { lock (mcpClientOperationGate) mcpOwnershipSetupFailure ??= setup; }
            lease.RelayStart.TrySetResult(true);
        }
        catch (Exception setup)
        {
            // No Task/null/unknown invocation never supplies an abandonment proof.
            lock (mcpClientOperationGate)
            {
                mcpOwnershipSetupFailure ??= setup;
                mcpRegistryAdmissionHeld = true;
            }
            if (lease.ActualTask is null)
            {
                lease.Result.TrySetException(setup);
                _ = lease.Result.Task.Exception;
            }
            // An actual task's outcome is never replaced by observer setup failure.
            ReportMcpRegistryAdmissionHeld();
        }
        return lease.Result.Task;
    }

    private async Task RelayMcpRegistryOutcomeAsync(McpClientOperationLease lease)
    {
        await lease.RelayStart.Task.ConfigureAwait(false);
        var actual = lease.ActualTask!;
        OperationCanceledException? canceled = null;
        bool failed = false;
        try { await actual.ConfigureAwait(false); }
        catch (OperationCanceledException error) when (actual.IsCanceled) { canceled = error; }
        catch (Exception) { failed = true; }
        lock (mcpClientOperationGate)
            if (ReferenceEquals(mcpClientOperation, lease)) mcpClientOperation = null;
        if (canceled is not null) lease.Result.TrySetCanceled(canceled.CancellationToken);
        else if (failed) lease.Result.TrySetException(actual.Exception!.InnerExceptions);
        else lease.Result.TrySetResult(true);
    }

    private sealed class McpOwnedProjection(MainWindowViewModel owner, McpClientOperationLease lease, long intent)
    {
        private long currentIntent = intent;
        internal bool IsCurrent => owner.IsMcpClientIntentCurrent(currentIntent) &&
            ReferenceEquals(Volatile.Read(ref owner.mcpClientOperation), lease);
        internal void Select(McpClientViewModel? client)
        {
            owner.AssertMcpClientMutation();
            var expected = ReferenceEquals(owner.selectedMcpClient, client)
                ? currentIntent : checked(currentIntent + 1);
            owner.SelectedMcpClient = client;
            // The setter itself owns its Changing/store/Changed sequence.
            // Only its one intended revision may extend this projection; a
            // callback's newer choice never becomes this older result's owner.
            if (owner.mcpClientIntentRevision != expected || !ReferenceEquals(owner.selectedMcpClient, client))
                throw new McpClientPresentationHeldException();
            currentIntent = expected;
            owner.AssertMcpClientMutation();
        }
    }

    private async Task RunMcpRegistryResultAsync<T>(McpClientOperationLease lease,
        McpOwnedProjection projection, Func<Task<T>> execute, Action<T> publish,
        bool propagateRegistryFailure = false)
    {
        var acknowledged = false;
        var presented = false;
        try
        {
            T result;
            try
            {
                if (lease.Operation == McpClientOperation.Register)
                {
                    lock (mcpClientOperationGate)
                    {
                        if (lease.HelperSubmission is null || !ReferenceEquals(mcpHelperDraftRegistration, lease))
                            throw new McpClientPresentationHeldException();
                        // Conservative entry BEFORE the actual protected witness call.
                        lease.RegistrationMayHaveStarted = true;
                    }
                }
                result = await execute().ConfigureAwait(false);
                acknowledged = true;
                if (lease.Operation == McpClientOperation.Register)
                {
                    // SAME lease and genuine full witness return, before optional
                    // presentation. No pass/hash/result object enters draft data.
                    lock (mcpClientOperationGate) lease.RegistrationAcknowledged = true;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                RecordMcpClientObservation(lease, McpClientRegistryOutcome.Unconfirmed,
                    McpClientPresentationOutcome.Unconfirmed);
                if (propagateRegistryFailure) throw;
                await PublishMcpClientResultAsync(() =>
                {
                    using var scope = EnterMcpProjection(() => projection.IsCurrent);
                    AssertMcpClientMutation();
                    McpManualEntryStatus = "The helper registry outcome could not be confirmed. Review stored access before retrying.";
                    AssertMcpClientMutation();
                }).ConfigureAwait(false);
                return;
            }
            RecordMcpClientObservation(lease, McpClientRegistryOutcome.Acknowledged,
                McpClientPresentationOutcome.Unconfirmed);
            presented = await PublishMcpClientResultAsync(() =>
            {
                AssertMcpClientMutation();
                publish(result);
            }).ConfigureAwait(false);
        }
        finally
        {
            // The first actor receipt has settled before Published is recorded.
            // A second actor turn reports that final observation only while this
            // exact lease and its (possibly Select-advanced) intent still own it.
            RecordMcpClientObservation(lease, acknowledged
                ? McpClientRegistryOutcome.Acknowledged : McpClientRegistryOutcome.Unconfirmed,
                presented ? McpClientPresentationOutcome.Published : McpClientPresentationOutcome.Unconfirmed,
                writeTrace: true);
            await PublishMcpClientResultAsync(() =>
            {
                AssertMcpClientActor();
                if (!projection.IsCurrent) return;
                using var scope = EnterMcpProjection(() => projection.IsCurrent);
                AssertMcpClientMutation();
                if (Volatile.Read(ref mcpClientObservation)?.Id != lease.Id) return;
                OnPropertyChanged(nameof(McpClientOperationStatus));
                AssertMcpClientMutation();
                OnPropertyChanged(nameof(McpHelperDraftStatus));
                AssertMcpClientMutation();
                OnPropertyChanged(nameof(McpManualEntryStatus));
                AssertMcpClientMutation();
            }).ConfigureAwait(false);
        }
    }

    private Task ReloadMcpClientsAsync(CancellationToken cancellationToken)
    {
        var lease = TryAdmitMcpClientOperation(McpClientOperation.List, out var ownershipHeld);
        if (lease is null)
        {
            if (ownershipHeld)
            {
                ReportMcpRegistryAdmissionHeld();
                return Task.FromException(new InvalidOperationException(ShellLocalization["mcp.registry.admission.held"].Text));
            }
            return Task.FromException(new McpClientPresentationHeldException());
        }
        return TrackMcpClientOperation(lease, async () =>
        {
            var intent = BeginMcpClientIntent();
            using (EnterMcpProjection(() => IsMcpClientIntentCurrent(intent)))
            {
                var retirement = QuietRetireMcpPassPresentation(SnapshotOwnedMcpRowsForRetirement());
                NotifyMcpCredentialRetirement(retirement);
                AssertMcpClientMutation();
                InvalidateMcpConfigApproval();
                AssertMcpClientMutation();
            }
            var projection = new McpOwnedProjection(this, lease, intent);
            await RunMcpRegistryResultAsync(lease, projection,
                () => mcpClientRegistry.ListAsync(cancellationToken), clients =>
                {
                    using var scope = EnterMcpProjection(() => projection.IsCurrent);
                    AssertMcpClientMutation();
                    // An injected registry result has already been materialized.
                    // Admit its complete bounded graph before sorting, row
                    // construction, or replacing the old presentation.
                    AgentClient[] admitted;
                    try { admitted = McpClientPresentationAdmission.AdmitList(clients); }
                    catch (InvalidDataException)
                    {
                        // The foreign result supplied no trusted actor witness.
                        // Preserve a real loss of this owner before surfacing
                        // the helper's fixed malformed-result refusal.
                        AssertMcpClientMutation();
                        throw;
                    }
                    AssertMcpClientMutation();
                    var rows = admitted.OrderByDescending(client => client.CreatedAt)
                        .Select(client => (Row: new McpClientViewModel(client, "stored", string.Empty),
                            Hash: client.TokenHash)).ToArray();
                    AssertMcpClientMutation();
                    // Retire any old issued passes before replacing the
                    // snapshot; a list result never recreates plaintext.
                    var retirement = QuietRetireMcpPassPresentation(SnapshotOwnedMcpRowsForRetirement());
                    NotifyMcpCredentialRetirement(retirement);
                    AssertMcpClientMutation();
                    mcpOwnedClients.ClearOwned();
                    AssertMcpClientMutation();
                    foreach (var row in rows)
                    {
                        AssertMcpClientMutation();
                        mcpOwnedClients.InsertOwned(mcpOwnedClients.Count,
                            row.Row, row.Hash);
                        AssertMcpClientMutation();
                    }
                    projection.Select(mcpOwnedClients.FirstOrDefault());
                    if (selectedMcpClient is not null)
                        McpTokenHandoffStatus = "Stored clients no longer expose plaintext tokens. Revoke and create a new client for a fresh token.";
                    AssertMcpClientMutation();
                }, propagateRegistryFailure: true).ConfigureAwait(false);
        });
    }

    private McpClientViewModel[] SnapshotOwnedMcpRowsForRetirement()
    {
        AssertMcpClientMutation();
        var count = mcpOwnedClients.Count;
        if (count < 0 || count > McpClientPresentationAdmission.MaximumClients)
            throw new McpClientPresentationHeldException();
        var rows = mcpOwnedClients.ToArray();
        if (rows.Length != count || mcpOwnedClients.Count != count)
            throw new McpClientPresentationHeldException();
        return rows;
    }

    private void RecordMcpClientObservation(McpClientOperationLease lease,
        McpClientRegistryOutcome registry, McpClientPresentationOutcome presentation, bool writeTrace = false)
    {
        var observation = new McpClientOperationObservation(lease.Id, lease.Operation, registry, presentation);
        lock (mcpClientOperationGate)
        {
            if (mcpClientObservation is null || lease.Id >= mcpClientObservation.Id)
                Volatile.Write(ref mcpClientObservation, observation);
        }
        // This content-free receipt remains available after VM close. Never
        // log a result, row identity, user name, token preview or issued pass.
        if (writeTrace && presentation == McpClientPresentationOutcome.Unconfirmed)
            AppStartupTrace.Write(registry == McpClientRegistryOutcome.Acknowledged
                ? lease.Operation is McpClientOperation.Register or McpClientOperation.Revoke
                    ? "MCP registry readback observed current access; presentation unconfirmed. Review stored access before retrying."
                    : "MCP registry operation acknowledged; presentation unconfirmed. Review stored access before retrying."
                : "MCP registry operation outcome unconfirmed. Review stored access before retrying.");
    }

    private async Task<bool> PublishMcpClientResultAsync(Action action)
    {
        if (statusPresentationActor is null)
        {
            // Compatibility only: no live/headless actor claim for unbound VMs.
            try { action(); return true; }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        }
        if (mcpResultHandoff is null) return false;
        var submission = mcpResultHandoff.TrySubmit(action);
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null) return false;
        try
        {
            return await submission.Receipt.Settlement.ConfigureAwait(false) == StatusActorTurnOutcome.Completed;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    internal Task CloseMcpClientOwnership()
    {
        TaskCompletionSource<(Task Registry, Task Configuration, Task Publication, Exception? Error)> inputs;
        McpClientOperationLease? registry;
        McpConfigActionLease? configuration;
        Task? registryRelay;
        Task? configurationRelay;
        ActorResultPublicationHandoff? handoff;
        Task close;
        lock (mcpClientOperationGate)
        {
            if (mcpClientCloseTask is not null) return mcpClientCloseTask;
            Volatile.Write(ref mcpClientAdmissionClosed, true);
            registry = mcpClientOperation;
            configuration = mcpConfigAction;
            registryRelay = mcpRegistryOutcomeRelay;
            configurationRelay = mcpConfigurationOutcomeRelay;
            handoff = mcpResultHandoff;
            inputs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // This genuine close Task is retained before handoff callbacks.
            mcpClientCloseTask = close = JoinMcpOwnershipCloseAsync(inputs.Task,
                registry, configuration, registryRelay, configurationRelay);
        }
        var registryDrain = mcpRegistryAdmission.CloseAdmission();
        var configurationDrain = mcpConfigurationAdmission.CloseAdmission();
        var publication = handoff?.Completion ?? Task.CompletedTask;
        Exception? closeFailure = null;
        try { publication = handoff?.CloseAdmission() ?? publication; }
        catch (Exception error) when (error is not OutOfMemoryException) { closeFailure = error; }
        inputs.TrySetResult((registryDrain, configurationDrain, publication, closeFailure));
        return close;
    }

    private async Task JoinMcpOwnershipCloseAsync(
        Task<(Task Registry, Task Configuration, Task Publication, Exception? Error)> inputs,
        McpClientOperationLease? registry, McpConfigActionLease? configuration,
        Task? registryRelay, Task? configurationRelay)
    {
        var joins = await inputs.ConfigureAwait(false);
        Exception? first = joins.Error;
        try { await Task.WhenAll(joins.Registry, joins.Configuration, joins.Publication).ConfigureAwait(false); }
        catch (Exception error) { first ??= error; }
        // Registry/config lifetime close was neutral to their already-observed
        // operation failures. Preserve that policy; public result aliases keep
        // original fault/cancel outcomes, while every actual relay is joined.
        if (registry is not null)
        {
            try { await registry.Result.Task.ConfigureAwait(false); } catch (Exception) { }
            registryRelay = registry.OutcomeRelay;
        }
        if (configuration is not null)
        {
            try { await configuration.Result.Task.ConfigureAwait(false); } catch (Exception) { }
            configurationRelay = configuration.OutcomeRelay;
        }
        try
        {
            await Task.WhenAll(registryRelay ?? Task.CompletedTask,
                configurationRelay ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (Exception error) { first ??= error; }
        lock (mcpClientOperationGate) first ??= mcpOwnershipSetupFailure;
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private Task GetOrStartViewModelAsyncDisposal()
    {
        TaskCompletionSource<bool> completion;
        lock (mcpClientOperationGate)
        {
            if (viewModelAsyncDisposalTask is not null) return viewModelAsyncDisposalTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModelAsyncDisposalTask = completion.Task;
        }
        _ = RunViewModelAsyncDisposalAsync(completion);
        return completion.Task;
    }

    private async Task RunViewModelAsyncDisposalAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            // This awaits the full returned cleanup task, including its
            // independent Undo/helper/owned-installer attempts and first fault.
            await DisposeViewModelCoreAsync().ConfigureAwait(false);
            completion.TrySetResult(true);
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            _ = completion.Task.Exception;
        }
    }

    internal Task CaptureFaultedMcpCloseJoin(Exception error) =>
        Task.WhenAll(CloseMcpClientOwnership(), Task.FromException(error));

    private Task DisposeOnMcpClientActorAsync()
    {
        TaskCompletionSource<bool> completion;
        lock (mcpClientOperationGate)
        {
            if (viewModelPhysicalDisposalTask is not null) return viewModelPhysicalDisposalTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModelPhysicalDisposalTask = completion.Task;
        }
        // Install the one actual settlement before any cleanup callback or
        // scheduling. Concurrent unbound/repeated callers join that same task;
        // an earlier physical-cleanup fault remains a fault on every retry.
        _ = RunViewModelPhysicalDisposalAsync(completion);
        return completion.Task;
    }

    private async Task RunViewModelPhysicalDisposalAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            if (statusPresentationActor is null || statusPresentationActor.IsCurrentActor)
                CompleteViewModelDisposalOnActor();
            else if (mcpHeadlessHost is not null)
            {
                mcpHeadlessHost.StopNormalAdmission();
                var submission = mcpHeadlessHost.TrySubmitTeardown(CompleteViewModelDisposalOnActor);
                if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null ||
                    await submission.Receipt.Settlement.ConfigureAwait(false) != StatusActorTurnOutcome.Completed)
                    throw new InvalidOperationException("Helper view-model teardown did not settle on its headless actor.");
            }
            else if (statusPresentationActor.IsHeadless)
                throw new StatusPresentationAffinityException();
            else
                await Dispatcher.UIThread.InvokeAsync(CompleteViewModelDisposalOnActor,
                    DispatcherPriority.Background).GetTask().ConfigureAwait(false);
            completion.TrySetResult(true);
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            _ = completion.Task.Exception;
        }
    }

    private void RetireMcpOwnedPresentation()
    {
        AssertMcpClientActor();
        // Admission and all producers/publications are closed/joined before
        // async disposal reaches this actor-owned, callback-free retirement.
        AdvanceMcpClientState();
        mcpConfigApprovalRevision++;
        mcpConfigTicketRevision = 0;
        mcpConfigApprovalTicket = null;
        mcpConfigApprovalClient = null;
        lock (mcpManualEntrySync)
        {
            mcpManualShowGeneration++;
            mcpManualEntryPresentation = null;
            mcpGeneratedConfig = string.Empty;
        }
        mcpOneTimeToken = string.Empty;
        foreach (var client in mcpOwnedClients) client.ForgetOwnedOneTimeToken(this);
    }

    internal sealed record McpNativeChoiceSnapshot(
        object Collection, long CollectionRevision, long StateRevision, long IntentRevision,
        McpClientViewModel[] Clients, McpPolicyOptionViewModel[] Policies,
        McpConfigTargetViewModel[] Targets, McpClientViewModel? SelectedClient,
        McpPolicyOptionViewModel SelectedPolicy, McpConfigTargetViewModel? SelectedTarget);

    internal bool IsMcpNativeChoiceOwnerEligible =>
        statusPresentationActor is { IsHeadless: false } && IsMcpClientOwnerAvailable &&
        Dispatcher.UIThread.CheckAccess();

    internal McpNativeChoiceSnapshot? CaptureMcpNativeChoiceSnapshot()
    {
        AssertMcpClientActor();
        if (!IsMcpNativeChoiceOwnerEligible) return null;
        var collectionRevision = mcpOwnedClients.Revision;
        var stateRevision = mcpClientStateRevision;
        var intentRevision = mcpClientIntentRevision;
        var clientCount = mcpOwnedClients.Count;
        // The native bridge pages only twelve rows, but ToArray copies the
        // complete owned collection. Refuse an oversized source first; never
        // turn a truncated visible page into authority for an oversized list.
        if (clientCount < 0 || clientCount > McpClientPresentationAdmission.MaximumClients)
            return null;
        var clients = mcpOwnedClients.ToArray();
        // Policy and target membership are fixed, code-owned read-only arrays.
        var policies = McpPolicyOptions.ToArray();
        var targets = McpConfigTargets.ToArray();
        if (!IsMcpNativeChoiceOwnerEligible || clients.Length != clientCount ||
            mcpOwnedClients.Count != clientCount || mcpOwnedClients.Revision != collectionRevision ||
            mcpClientStateRevision != stateRevision || mcpClientIntentRevision != intentRevision)
            return null;
        return new McpNativeChoiceSnapshot(mcpOwnedClients, collectionRevision,
            stateRevision, intentRevision, clients, policies, targets, selectedMcpClient,
            selectedMcpPolicy, selectedMcpConfigTarget);
    }

    internal bool IsMcpNativeChoiceSnapshotCurrent(McpNativeChoiceSnapshot snapshot) =>
        IsMcpNativeChoiceOwnerEligible && ReferenceEquals(snapshot.Collection, mcpOwnedClients) &&
        snapshot.CollectionRevision == mcpOwnedClients.Revision &&
        snapshot.StateRevision == mcpClientStateRevision &&
        snapshot.IntentRevision == mcpClientIntentRevision;

    internal bool TryApplyMcpNativeChoice(McpNativeChoiceSnapshot snapshot,
        McpClientViewModel? client, McpPolicyOptionViewModel? policy, McpConfigTargetViewModel? target)
    {
        AssertMcpClientActor();
        if (!IsMcpNativeChoiceSnapshotCurrent(snapshot)) return false;
        if (client is not null)
        {
            if (!snapshot.Clients.Any(item => ReferenceEquals(item, client))) return false;
            SelectedMcpClient = client;
            return ReferenceEquals(selectedMcpClient, client) && IsMcpClientOwnerAvailable;
        }
        if (policy is not null)
        {
            if (!snapshot.Policies.Any(item => ReferenceEquals(item, policy))) return false;
            SelectedMcpPolicy = policy;
            return ReferenceEquals(selectedMcpPolicy, policy) && IsMcpClientOwnerAvailable;
        }
        if (target is null || !snapshot.Targets.Any(item => ReferenceEquals(item, target))) return false;
        SelectedMcpConfigTarget = target;
        return ReferenceEquals(selectedMcpConfigTarget, target) && IsMcpClientOwnerAvailable;
    }

    private sealed class McpOwnedClientCollection(MainWindowViewModel owner) : ObservableCollection<McpClientViewModel>
    {
        private enum Mutation { None, Insert, Clear }
        private Mutation authorized;
        internal long Revision { get; private set; }

        internal void InsertOwned(int index, McpClientViewModel client, string tokenHash)
        {
            owner.AssertMcpClientMutation();
            if (Count >= McpClientPresentationAdmission.MaximumClients)
                throw new McpClientPresentationHeldException();
            client.BindMcpOwner(owner, owner.statusPresentationActor is not null);
            client.BindMcpRegistryTokenHash(owner, tokenHash);
            authorized = Mutation.Insert;
            try { Insert(index, client); }
            finally { authorized = Mutation.None; }
        }
        internal void ClearOwned()
        {
            owner.AssertMcpClientMutation();
            authorized = Mutation.Clear;
            try { Clear(); }
            finally { authorized = Mutation.None; }
        }
        private void BeforeMutation(Mutation mutation)
        {
            owner.AssertMcpClientMutation();
            var allowed = authorized == mutation && mutation != Mutation.None;
            authorized = Mutation.None; // consume before any subscriber callback
            if (owner.statusPresentationActor is not null && !allowed)
                throw new InvalidOperationException("Only the helper-client owner may mutate its bound collection.");
            Revision = checked(Revision + 1);
            owner.AdvanceMcpClientState();
        }
        protected override void InsertItem(int index, McpClientViewModel item)
        {
            BeforeMutation(Mutation.Insert);
            item.BindMcpOwner(owner, owner.statusPresentationActor is not null);
            base.InsertItem(index, item);
        }
        protected override void ClearItems()
        {
            BeforeMutation(Mutation.Clear);
            base.ClearItems();
        }
        protected override void RemoveItem(int index)
        {
            BeforeMutation(Mutation.None);
            base.RemoveItem(index);
        }
        protected override void SetItem(int index, McpClientViewModel item)
        {
            BeforeMutation(Mutation.None);
            item.BindMcpOwner(owner, owner.statusPresentationActor is not null);
            base.SetItem(index, item);
        }
        protected override void MoveItem(int oldIndex, int newIndex)
        {
            BeforeMutation(Mutation.None);
            base.MoveItem(oldIndex, newIndex);
        }
        protected override void OnPropertyChanged(PropertyChangedEventArgs args)
        {
            owner.AssertMcpClientMutation();
            base.OnPropertyChanged(args);
        }
        protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs args)
        {
            owner.AssertMcpClientMutation();
            base.OnCollectionChanged(args);
        }
    }

    internal void AssertOwnedMcpRowMutation() => AssertMcpClientMutation();
    internal void AssertOwnedMcpRetirement() => AssertMcpClientActor();
    internal void RecordOwnedMcpRowMutation() => AdvanceMcpClientState();
    internal bool CanContinueOwnedMcpRowMutation => CanContinueMcpProjection;
}

public sealed partial class McpClientViewModel
{
    // The hash is a private identity witness for duplicate-result admission.
    // It is never bound to the screen, native rows, or an audit message.
    private string? mcpRegistryTokenHash;

    internal string? McpRegistryTokenHash => mcpRegistryTokenHash;

    internal void BindMcpRegistryTokenHash(MainWindowViewModel owner, string tokenHash)
    {
        owner.AssertOwnedMcpRowMutation();
        if (!ReferenceEquals(mcpOwner, owner) || mcpRegistryTokenHash is not null)
            throw new InvalidOperationException("A helper row already has a registry identity owner.");
        mcpRegistryTokenHash = tokenHash;
    }

    internal bool IsBoundToMcpOwner(MainWindowViewModel owner) => ReferenceEquals(mcpOwner, owner);
}
