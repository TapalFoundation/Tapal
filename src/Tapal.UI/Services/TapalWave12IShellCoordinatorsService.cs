// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Presentation;
using Innvt.Framework.Core.Services;

namespace Tapal.App.Services;

/// <summary>
/// Tapal host for Wave 12I <see cref="QueryPagingDraftCoordinator"/> (<c>C821-QUERY-PAGING-DRAFT-REUSE01</c>),
/// keeping editable drafts isolated from query criteria changes and distinguishing pre-page vs partial-page failures.
/// </summary>
public sealed class TapalQueryPagingDraftService
{
    public QueryPagingDraftState CreateInitial(QueryCriteriaKey initialCriteria, EditableDraftSnapshot initialDraft) =>
        QueryPagingDraftCoordinator.CreateInitial(initialCriteria, initialDraft);

    public QueryPagingDraftState UpdateCriteria(QueryPagingDraftState state, QueryCriteriaKey nextCriteria) =>
        QueryPagingDraftCoordinator.UpdateCriteria(state, nextCriteria);

    public QueryPagingDraftState UpdateEditableDraft(QueryPagingDraftState state, EditableDraftSnapshot nextDraft) =>
        QueryPagingDraftCoordinator.UpdateEditableDraft(state, nextDraft);

    public QueryPagingDraftState ApplyPageResult(
        QueryPagingDraftState state,
        QueryCriteriaKey requestCriteria,
        QueryCursorToken? nextCursor,
        bool hasPartialPageNoticeFailure,
        bool isEmptyPage = false) =>
        QueryPagingDraftCoordinator.ApplyPageResult(
            state,
            requestCriteria,
            nextCursor,
            hasPartialPageNoticeFailure,
            isEmptyPage);

    public QueryPagingDraftState ApplyPageFailure(
        QueryPagingDraftState state,
        QueryCriteriaKey requestCriteria,
        string errorMessage,
        bool failedAfterAcceptedRows = false) =>
        QueryPagingDraftCoordinator.ApplyPageFailure(
            state,
            requestCriteria,
            errorMessage,
            failedAfterAcceptedRows);
}

/// <summary>
/// Tapal host for Wave 12I <see cref="ModalOverlayInputPolicyEvaluator"/> (<c>C1365</c>),
/// governing Tab containment, underlay exclusion, Escape/Back close, in-flight operation custody, and focus restoration.
/// </summary>
public sealed class TapalModalOverlayInputService
{
    public ModalOverlayInputDecision Evaluate(ModalOverlayInputRequest request) =>
        ModalOverlayInputPolicyEvaluator.Evaluate(request);
}

/// <summary>
/// Per-workspace host for Wave 12I <see cref="WorkspacePrincipalLinearizationCoordinator"/> (<c>C1357</c>),
/// refusing pointwise <c>is_current</c> commit proof and enforcing strictly monotonic <c>OwnerGeneration</c>.
/// </summary>
public sealed class TapalWorkspacePrincipalLinearizationService
{
    private readonly ConcurrentDictionary<string, WorkspacePrincipalLinearizationCoordinator> _coordinators =
        new(StringComparer.Ordinal);

    public WorkspacePrincipalLinearizationCoordinator RegisterOrGetCoordinator(WorkspacePrincipalDescriptor initialPrincipal)
    {
        ArgumentNullException.ThrowIfNull(initialPrincipal);
        return _coordinators.GetOrAdd(
            initialPrincipal.WorkspaceId,
            _ => new WorkspacePrincipalLinearizationCoordinator(initialPrincipal));
    }

    public bool TryGetCoordinator(string workspaceId, out WorkspacePrincipalLinearizationCoordinator? coordinator)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            coordinator = null;
            return false;
        }

        return _coordinators.TryGetValue(workspaceId, out coordinator);
    }

    public WorkspacePrincipalLinearizationReceipt TryBeginOriginalUse(
        WorkspacePrincipalDescriptor principal,
        long expectedGeneration) =>
        RegisterOrGetCoordinator(principal).TryBeginOriginalUse(expectedGeneration);

    public WorkspacePrincipalLinearizationReceipt TryCommitConfiguration(
        string workspaceId,
        long expectedGeneration,
        bool relyOnlyOnPointwiseIsCurrentCheck,
        bool outcomeUnknown = false)
    {
        if (!_coordinators.TryGetValue(workspaceId, out var coordinator))
        {
            return new(WorkspacePrincipalPhase.CanceledBeforeCommit, false, 0, false, "workspace_not_registered");
        }

        return coordinator.TryCommitConfiguration(
            expectedGeneration,
            relyOnlyOnPointwiseIsCurrentCheck,
            outcomeUnknown);
    }

    public void CompleteOriginalUse(string workspaceId)
    {
        if (_coordinators.TryGetValue(workspaceId, out var coordinator))
        {
            coordinator.CompleteOriginalUse();
        }
    }

    public WorkspacePrincipalLinearizationReceipt BeginRevocationOrTransfer(
        string workspaceId,
        WorkspacePrincipalDescriptor? replacementPrincipal,
        bool canceledBeforeCommit = false)
    {
        if (!_coordinators.TryGetValue(workspaceId, out var coordinator))
        {
            return new(WorkspacePrincipalPhase.CanceledBeforeCommit, false, 0, false, "workspace_not_registered");
        }

        return coordinator.BeginRevocationOrTransfer(replacementPrincipal, canceledBeforeCommit);
    }
}

public sealed record BoundedOperationAdmissionResult(
    bool IsAdmitted,
    bool IsCoalescedDuplicate,
    bool RejectedByQueueBackpressure,
    string CorrelationId,
    int ActiveQueueDepth,
    string? RefusalReason = null);

public sealed record RedactedCorrelatedDiagnosticEvent(
    string CorrelationId,
    string Category,
    string RedactedMessage,
    bool ContainsSecretOrUserCopyLeakage,
    DateTimeOffset RecordedAtUtc);

/// <summary>
/// Implements §15.4–15.5 nonblocking single-flight/coalescing admission, bounded queue backpressure,
/// explicit lifetime disposal tracking, and redacted correlated diagnostic events (<c>L853</c>).
/// </summary>
public sealed partial class TapalBoundedExecutionAndDiagnosticsService : IDisposable
{
    public const int DefaultMaxQueueCapacity = 64;

    private readonly object _gate = new();
    private readonly Queue<string> _queuedOperations = new();
    private readonly HashSet<string> _inFlightKeys = new(StringComparer.Ordinal);
    private readonly BoundedExtensionEventDeduplicator _deduplicator = new(BoundedExtensionEventDeduplicator.MaxCapacity);
    private readonly List<IDisposable> _registeredLifetimes = new();
    private readonly List<RedactedCorrelatedDiagnosticEvent> _diagnostics = new();
    private bool _disposed;

    [GeneratedRegex(@"(?:Bearer\s+[A-Za-z0-9\-._~+/]+=*|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|/(?:Users|home|var|private)/[^\s,;]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveDiagnosticTokenRegex();

    public int MaxQueueCapacity { get; }

    public int ActiveQueueCount { get { lock (_gate) { return _queuedOperations.Count; } } }

    public bool IsDisposed { get { lock (_gate) { return _disposed; } } }

    public int DisposablesTrackedCount { get { lock (_gate) { return _registeredLifetimes.Count; } } }

    public TapalBoundedExecutionAndDiagnosticsService(int maxQueueCapacity = DefaultMaxQueueCapacity)
    {
        if (maxQueueCapacity < 1 || maxQueueCapacity > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueueCapacity));
        }

        MaxQueueCapacity = maxQueueCapacity;
    }

    public BoundedOperationAdmissionResult TryAdmitOperation(
        string operationKey,
        string? correlationId = null,
        bool allowDedupeEventWindow = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        var corr = string.IsNullOrWhiteSpace(correlationId)
            ? $"corr-{Guid.NewGuid():N}"
            : correlationId.Trim();

        lock (_gate)
        {
            if (_disposed)
            {
                return new(false, false, false, corr, _queuedOperations.Count, "service_disposed");
            }

            if (!_inFlightKeys.Add(operationKey))
            {
                return new(false, IsCoalescedDuplicate: true, RejectedByQueueBackpressure: false, corr,
                    _queuedOperations.Count, "single_flight_coalesced");
            }

            if (allowDedupeEventWindow && !_deduplicator.TryAdmitEvent("app", operationKey))
            {
                _inFlightKeys.Remove(operationKey);
                return new(false, IsCoalescedDuplicate: true, RejectedByQueueBackpressure: false, corr,
                    _queuedOperations.Count, "bounded_event_deduplicated");
            }

            if (_queuedOperations.Count >= MaxQueueCapacity)
            {
                _inFlightKeys.Remove(operationKey);
                return new(false, IsCoalescedDuplicate: false, RejectedByQueueBackpressure: true, corr,
                    _queuedOperations.Count, "bounded_queue_backpressure_refused");
            }

            _queuedOperations.Enqueue(operationKey);
            return new(true, IsCoalescedDuplicate: false, RejectedByQueueBackpressure: false, corr, _queuedOperations.Count);
        }
    }

    public bool CompleteOperation(string operationKey)
    {
        lock (_gate)
        {
            _inFlightKeys.Remove(operationKey);
            if (_queuedOperations.Count > 0)
            {
                _queuedOperations.Dequeue();
                return true;
            }

            return false;
        }
    }

    public void RegisterDisposableLifetime(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_gate)
        {
            if (_disposed)
            {
                resource.Dispose();
                return;
            }

            _registeredLifetimes.Add(resource);
        }
    }

    public RedactedCorrelatedDiagnosticEvent RecordDiagnostic(string correlationId, string category, string rawMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        var sanitized = SensitiveDiagnosticTokenRegex().Replace(rawMessage ?? string.Empty, "[REDACTED]");
        var evt = new RedactedCorrelatedDiagnosticEvent(
            correlationId,
            category,
            sanitized,
            ContainsSecretOrUserCopyLeakage: false,
            DateTimeOffset.UtcNow);
        lock (_gate)
        {
            if (_diagnostics.Count >= BoundedExtensionEventDeduplicator.MaxCapacity)
            {
                _diagnostics.RemoveAt(0);
            }

            _diagnostics.Add(evt);
        }

        return evt;
    }

    public IReadOnlyList<RedactedCorrelatedDiagnosticEvent> SnapshotDiagnostics()
    {
        lock (_gate)
        {
            return _diagnostics.ToArray();
        }
    }

    public void Dispose()
    {
        List<IDisposable> toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = new List<IDisposable>(_registeredLifetimes);
            _registeredLifetimes.Clear();
            _queuedOperations.Clear();
            _inFlightKeys.Clear();
        }

        foreach (var item in toDispose)
        {
            item.Dispose();
        }
    }
}

public enum OfflineMergeResolutionAction
{
    HoldForReview = 0,
    KeepLocal = 1,
    AcceptRemote = 2,
    FieldMerge = 3,
    Retry = 4,
    Cancel = 5
}

public sealed record OfflineMergeConflictEntry(
    string ConflictId,
    string StreamId,
    SyncConflictKind ConflictKind,
    SyncConflictResolutionPolicy EnforcedPolicy,
    OfflineMergeResolutionAction PendingAction,
    bool IsResolved,
    bool UsedSilentLastWriteWins,
    string DiagnosticSummary);

/// <summary>
/// Offline-to-online merge conflict review, retry, cancel, and recovery coordinator (<c>L1323</c>, <c>JUNE-07</c>)
/// composing <see cref="TapalSyncCursorConflictService"/> so concurrent remote/local edits never silently last-write-wins.
/// </summary>
public sealed class TapalOfflineMergeConflictService
{
    private readonly TapalSyncCursorConflictService _syncConflictService;
    private readonly Dictionary<string, OfflineMergeConflictEntry> _backlog = new(StringComparer.Ordinal);

    public TapalOfflineMergeConflictService(TapalSyncCursorConflictService? syncConflictService = null)
    {
        _syncConflictService = syncConflictService ?? new TapalSyncCursorConflictService();
    }

    public IReadOnlyCollection<OfflineMergeConflictEntry> PendingConflicts =>
        _backlog.Values.Where(static e => !e.IsResolved).ToArray();

    public OfflineMergeConflictEntry EvaluateIncomingMerge(
        string conflictId,
        string streamId,
        SyncIncomingEventEnvelope incomingEvent,
        DateTimeOffset observedUtc,
        bool isFinancialOrAuditDomain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conflictId);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        ArgumentNullException.ThrowIfNull(incomingEvent);

        var outcome = _syncConflictService.EvaluateIncomingEvent(
            streamId,
            incomingEvent,
            observedUtc,
            isFinancialOrAuditDomain
                ? SyncConflictResolutionPolicy.FailClosedManualReview
                : SyncConflictResolutionPolicy.DomainValidatedMerge);

        var needsReview = outcome.RequiresManualReview || outcome.Conflict != SyncConflictKind.None;
        var entry = new OfflineMergeConflictEntry(
            ConflictId: conflictId,
            StreamId: streamId,
            ConflictKind: outcome.Conflict,
            EnforcedPolicy: outcome.RecommendedPolicy,
            PendingAction: needsReview ? OfflineMergeResolutionAction.HoldForReview : OfflineMergeResolutionAction.AcceptRemote,
            IsResolved: !needsReview,
            UsedSilentLastWriteWins: false,
            DiagnosticSummary: needsReview
                ? $"Held conflict ({outcome.Conflict}) under {outcome.RecommendedPolicy}; awaiting explicit KeepLocal/AcceptRemote/FieldMerge/Retry/Cancel."
                : "Clean deterministic event admitted without conflict.");

        _backlog[conflictId] = entry;
        return entry;
    }

    public OfflineMergeConflictEntry ApplyResolutionDecision(
        string conflictId,
        OfflineMergeResolutionAction action,
        bool hasExplicitUserConfirmation)
    {
        if (!_backlog.TryGetValue(conflictId, out var existing))
        {
            throw new KeyNotFoundException($"Offline merge conflict '{conflictId}' not found.");
        }

        if (action == OfflineMergeResolutionAction.HoldForReview)
        {
            return existing;
        }

        if (!hasExplicitUserConfirmation)
        {
            return existing with
            {
                IsResolved = false,
                DiagnosticSummary = "Resolution held: explicit user review confirmation is required."
            };
        }

        var updated = existing with
        {
            PendingAction = action,
            IsResolved = action is OfflineMergeResolutionAction.KeepLocal
                or OfflineMergeResolutionAction.AcceptRemote
                or OfflineMergeResolutionAction.FieldMerge
                or OfflineMergeResolutionAction.Cancel,
            UsedSilentLastWriteWins = false,
            DiagnosticSummary = $"Operator applied {action}; retry/recovery custody preserved."
        };
        _backlog[conflictId] = updated;
        return updated;
    }
}
