// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Tapal.Ai;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // This is an App-owned provenance attachment to the actual review item,
    // not a second draft producer or a portable execution permission.
    private sealed record AiDraftWorkflowSource(
        ReplyPreparationAdmission Original, long PrivacyGeneration);

    private sealed record AiDraftApproval(
        AiApprovalItemViewModel Item, AiDraftWorkflowSource Source,
        string Subject, string Body);

    private sealed record AiDraftApprovalAttempt(
        AiDraftApproval Approval, long SelectionRevision);

    private long aiApprovalSelectionRevision;

    private readonly ConditionalWeakTable<AiApprovalItemViewModel, AiDraftApproval>
        aiDraftApprovalSources = new();

    private AiDraftWorkflowSource? CaptureAiDraftWorkflowSource(
        AiWorkflowRequest request, long privacyGeneration)
    {
        if (request.Kind != AiWorkflowKind.DraftReply ||
            string.IsNullOrWhiteSpace(request.MessageId) ||
            string.IsNullOrWhiteSpace(request.ExpectedAccountId) ||
            !CanPresentAiResult(privacyGeneration) || startupShutdownRequested)
            return null;
        var source = CaptureReplyPreparation(
            Interlocked.Read(ref replyPreparationIntentRevision),
            Interlocked.Read(ref forwardPreparationVersion),
            Interlocked.Read(ref forwardStatusAssignmentVersion),
            out _, action: "Assistant draft");
        if (source is null ||
            !string.Equals(source.ReaderAdmission.RowMessageId,
                request.MessageId, StringComparison.Ordinal) ||
            !string.Equals(source.ReaderAdmission.RowAccountId,
                request.ExpectedAccountId, StringComparison.Ordinal)) return null;
        return new(source, privacyGeneration);
    }

    private bool OwnsAiDraftWorkflowSource(AiDraftWorkflowSource source) =>
        !startupShutdownRequested && CanPresentAiResult(source.PrivacyGeneration) &&
        OwnsReplyPreparationSource(source.Original);

    private bool OwnsAiDraftApproval(AiDraftApprovalAttempt attempt)
    {
        var approval = attempt.Approval;
        return attempt.SelectionRevision == Interlocked.Read(ref aiApprovalSelectionRevision) &&
            !startupShutdownRequested && CanPresentAiResult(approval.Source.PrivacyGeneration) &&
            ReferenceEquals(SelectedAiApprovalItem, approval.Item) &&
            approval.Item.IsPending && AiApprovalQueue.Contains(approval.Item) &&
            aiDraftApprovalSources.TryGetValue(approval.Item, out var retained) &&
            ReferenceEquals(retained, approval);
    }

    private static bool MatchesAiDraftApprovalSource(
        AiDraftApproval approval, ReplyPreparationAdmission current)
    {
        var original = approval.Source.Original;
        return ReferenceEquals(current.OriginalAccount, original.OriginalAccount) &&
            string.Equals(current.OriginalAccountIncarnationId,
                original.OriginalAccountIncarnationId, StringComparison.Ordinal) &&
            string.Equals(current.ReaderAdmission.RowAccountId,
                original.ReaderAdmission.RowAccountId, StringComparison.Ordinal) &&
            string.Equals(current.ReaderAdmission.RowMessageId,
                original.ReaderAdmission.RowMessageId, StringComparison.Ordinal) &&
            string.Equals(current.ReaderAdmission.RowLocalIncarnationToken,
                original.ReaderAdmission.RowLocalIncarnationToken, StringComparison.Ordinal);
    }

    private void ReportAiDraftHold(
        string detail, Func<bool> owns)
    {
        if (!owns()) return;
        var receipt = AiLoading.TrySetReadyOwned(detail, owns);
        if (receipt.NotificationFailure is { } failure)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void EnqueueAiDraftApproval(
        AiWorkflowResult result, AiDraftWorkflowSource source)
    {
        if (!OwnsAiDraftWorkflowSource(source) ||
            result.Kind != AiWorkflowKind.DraftReply || !result.IsEnabled ||
            result.Suggestions.Count == 0 || result.SourceMessageIds.Count != 1 ||
            !string.Equals(result.SourceMessageIds[0],
                source.Original.ReaderAdmission.RowMessageId, StringComparison.Ordinal))
            return;
        var draft = result.Suggestions.FirstOrDefault(suggestion =>
            suggestion.Contains("Hi,", StringComparison.Ordinal)) ?? result.Summary;
        var item = new AiApprovalItemViewModel(
            $"ai-draft-{Guid.NewGuid():N}", "Draft", result.Title, draft,
            result.SuggestedAction, Array.AsReadOnly(result.SourceMessageIds.ToArray()));
        var approval = new AiDraftApproval(item, source,
            PrefixSubject("Re:", source.Original.Detail.Subject), draft);
        aiDraftApprovalSources.Add(item, approval);
        if (!OwnsAiDraftWorkflowSource(source)) return;
        AiApprovalQueue.Insert(0, item);
        // Collection observers can navigate, revoke privacy, or replace the
        // reader. Keep the suggestion, but never borrow their newer selection.
        if (!OwnsAiDraftWorkflowSource(source) || !AiApprovalQueue.Contains(item)) return;
        SelectedAiApprovalItem = item;
    }

    private bool ApplyAiApprovedReplyOnActor(
        ReplyPreparationAdmission admission, PreparedReplyDraft prepared,
        FilesPageProducerCoordinator.Flight flight, Action<Task> retainRecoverySave)
    {
        Func<bool>? ownsCompletedDraft = null;
        if (admission.AiApproval is not { } attempt ||
            !OwnsAiDraftApproval(attempt) ||
            !ApplyPreparedReplyOnActor(admission, prepared, flight,
                replyAll: false, retainRecoverySave: retainRecoverySave,
                retainCompletedOwnership: current => ownsCompletedDraft = current)) return false;
        // The original Reply finally can notify/reenter after computing its
        // return value. Reuse its exact field/identity/editor closure after
        // that finally, rather than rebuild a weaker text-equality check.
        if (ownsCompletedDraft?.Invoke() != true ||
            IsReplyPreparationNotificationHeld) return false;
        var item = attempt.Approval.Item;
        bool OwnsDispositionPresentation() => !disposed && !startupShutdownRequested &&
            CanPresentAiResult(attempt.Approval.Source.PrivacyGeneration) &&
            attempt.SelectionRevision == Interlocked.Read(ref aiApprovalSelectionRevision) &&
            ReferenceEquals(SelectedAiApprovalItem, item) && AiApprovalQueue.Contains(item) &&
            string.Equals(item.Status, "Approved - editable draft opened", StringComparison.Ordinal);
        // The owned draft is complete. Update the captured original review
        // item once; no subsequent callback can redirect a composer field.
        item.MarkApproved("Approved - editable draft opened");
        if (OwnsDispositionPresentation())
            NotifyAiCompanionChanged(OwnsDispositionPresentation);
        if (OwnsDispositionPresentation())
            AddAudit("User", "Assistant draft approved", "One editable draft");
        return true;
    }
}
