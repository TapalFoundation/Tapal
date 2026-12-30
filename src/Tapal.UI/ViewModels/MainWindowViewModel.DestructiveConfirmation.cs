using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private MessageRowViewModel[]? pendingDeleteTargets;
    private OriginalMoveOrigin? pendingDeleteOrigin;
    private const int MaxDestructiveConfirmationIntentTransitions = 3;
    private bool isDestructiveConfirmationRequestInProgress;
    private bool rejectDestructiveConfirmationReentry;
    private bool hasQueuedDestructiveConfirmationRequest;
    private MessageRowViewModel[]? queuedDeleteTargets;
    private OriginalMoveOrigin? queuedDeleteOrigin;
    private long destructiveConfirmationIntentVersion;
    private long destructiveConfirmationPublicationFailureVersion;

    public DestructiveConfirmationPresentation DestructiveConfirmation { get; } = new();

    public bool IsDestructiveConfirmationOpen => DestructiveConfirmation.IsOpen;

    public string DestructiveConfirmationText => DestructiveConfirmation.Text;

    private bool CanConfirmDestructiveAction =>
        DestructiveConfirmation.CanConfirm && pendingDeleteTargets is not null &&
        pendingDeleteOrigin is not null;

    [RelayCommand]
    private void Delete()
    {
        // The review owns the exact source summaries and account lifetimes.
        // Confirm must never upgrade these rows by looking up today's IDs.
        var reviewVersion = destructiveConfirmationIntentVersion;
        var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var origin = CaptureOriginalMoveOrigin(WellKnownFolder.Trash, null,
            "Move selected mail to Trash");
        RequestDestructiveConfirmation(
            origin?.Items.Select(item => item.Row).ToArray(), origin);
        if (origin is null && IsCurrentOriginalMoveActor &&
            destructiveConfirmationIntentVersion == unchecked(reviewVersion + 1) &&
            !IsDestructiveConfirmationOpen &&
            Interlocked.Read(ref forwardStatusAssignmentVersion) == headlineVersion)
            try
            {
                SetStatusText(
                    "Select mail in a confirmed mailbox view before reviewing deletion. No message was moved.",
                    assignment => assignment == headlineVersion + 1 &&
                        destructiveConfirmationIntentVersion == unchecked(reviewVersion + 1) &&
                        !IsDestructiveConfirmationOpen);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
    }

    [RelayCommand]
    private void CancelDestructiveAction() => ClearPendingDeleteConfirmation();

    private void ClearPendingDeleteConfirmation() => RequestDestructiveConfirmation(null);

    private void RequestDestructiveConfirmation(
        MessageRowViewModel[]? targets, OriginalMoveOrigin? origin = null)
    {
        // A callback from either text or visibility may request another action.
        // Revoke the previous approval immediately; only this owner may publish
        // another approval after the current notification returns.
        unchecked { destructiveConfirmationIntentVersion++; }
        pendingDeleteTargets = null;
        pendingDeleteOrigin = null;
        if (rejectDestructiveConfirmationReentry)
        {
            return;
        }

        if (isDestructiveConfirmationRequestInProgress)
        {
            queuedDeleteTargets = targets;
            queuedDeleteOrigin = origin;
            hasQueuedDestructiveConfirmationRequest = true;
            return;
        }

        isDestructiveConfirmationRequestInProgress = true;
        try
        {
            var nextTargets = targets;
            var nextOrigin = origin;
            for (var transition = 0; transition < MaxDestructiveConfirmationIntentTransitions; transition++)
            {
                hasQueuedDestructiveConfirmationRequest = false;
                queuedDeleteTargets = null;
                queuedDeleteOrigin = null;
                try
                {
                    ApplyDestructiveConfirmationRequest(nextTargets, nextOrigin);
                }
                catch
                {
                    pendingDeleteTargets = null;
                    pendingDeleteOrigin = null;
                    unchecked { destructiveConfirmationPublicationFailureVersion++; }
                    DestructiveConfirmation.Close();
                    // A newer callback intent remains owned by this bounded loop.
                    if (!hasQueuedDestructiveConfirmationRequest) throw;
                }
                if (!hasQueuedDestructiveConfirmationRequest) return;
                nextTargets = queuedDeleteTargets;
                nextOrigin = queuedDeleteOrigin;
            }

            // Alternating open/close callbacks cannot own an unbounded UI turn.
            // A cycle settles closed with no approved move; a later user action
            // can start a fresh turn after these notifications have returned.
            rejectDestructiveConfirmationReentry = true;
            try
            {
                pendingDeleteTargets = null;
                pendingDeleteOrigin = null;
                PublishDestructiveConfirmation(false, string.Empty);
            }
            finally
            {
                rejectDestructiveConfirmationReentry = false;
            }
        }
        catch
        {
            // A throwing observer must never leave an approved destructive move.
            pendingDeleteTargets = null;
            pendingDeleteOrigin = null;
            unchecked { destructiveConfirmationPublicationFailureVersion++; }
            DestructiveConfirmation.Close();
            throw;
        }
        finally
        {
            queuedDeleteTargets = null;
            queuedDeleteOrigin = null;
            hasQueuedDestructiveConfirmationRequest = false;
            isDestructiveConfirmationRequestInProgress = false;
        }
    }

    private void ApplyDestructiveConfirmationRequest(
        MessageRowViewModel[]? targets, OriginalMoveOrigin? origin)
    {
        if (targets is null || origin is null ||
            !AreCurrentDeleteTargets(targets) ||
            !OwnsOriginalMoveOrigin(origin) ||
            targets.Length != origin.Items.Length ||
            targets.Where((row, index) =>
                !ReferenceEquals(row, origin.Items[index].Row)).Any())
        {
            pendingDeleteTargets = null;
            pendingDeleteOrigin = null;
            PublishDestructiveConfirmation(false, string.Empty);
            return;
        }

        // A same-count second review must not inherit the first review's open
        // bar. Close that presentation before installing another source claim.
        if (DestructiveConfirmation.IsOpen)
        {
            if (!PublishDestructiveConfirmation(false, string.Empty) ||
                hasQueuedDestructiveConfirmationRequest ||
                !OwnsOriginalMoveOrigin(origin))
                return;
        }

        pendingDeleteTargets = targets;
        pendingDeleteOrigin = origin;
        var text = targets.Length == 1
            ? "Move this message to Trash?"
            : $"Move {targets.Length} messages to Trash?";
        if (!PublishDestructiveConfirmation(true, text)) return;
        if (hasQueuedDestructiveConfirmationRequest ||
            !ReferenceEquals(pendingDeleteTargets, targets) ||
            !ReferenceEquals(pendingDeleteOrigin, origin) ||
            !AreCurrentDeleteTargets(targets) ||
            !OwnsOriginalMoveOrigin(origin))
        {
            pendingDeleteTargets = null;
            pendingDeleteOrigin = null;
            PublishDestructiveConfirmation(false, string.Empty);
            return;
        }

    }

    private bool PublishDestructiveConfirmation(bool isOpen, string text)
    {
        // Routine no-op closes/opens retain the old setter notification behavior.
        // Emergency Close still rebroadcasts to every subscriber after a fault.
        if (DestructiveConfirmation.IsCurrentState(isOpen, text)) return true;
        // The actual bar and native bridge subscribe to this owned publisher,
        // rather than sharing the main model's potentially throwing event chain.
        if (!DestructiveConfirmation.Publish(isOpen, text))
        {
            pendingDeleteTargets = null;
            pendingDeleteOrigin = null;
            unchecked { destructiveConfirmationPublicationFailureVersion++; }
            return false;
        }

        try
        {
            // Retain the public model notifications for secondary observers.
            // The bound safety UI has already received the owned state.
            OnPropertyChanged(nameof(DestructiveConfirmationText));
            OnPropertyChanged(nameof(IsDestructiveConfirmationOpen));
            ConfirmDestructiveActionCommand.NotifyCanExecuteChanged();
            return true;
        }
        catch
        {
            pendingDeleteTargets = null;
            pendingDeleteOrigin = null;
            unchecked { destructiveConfirmationPublicationFailureVersion++; }
            DestructiveConfirmation.Close();
            return false;
        }
    }

    private bool AreCurrentDeleteTargets(MessageRowViewModel[] targets)
    {
        var currentTargets = TargetRows().ToArray();
        return currentTargets.Length == targets.Length &&
               currentTargets.Select(row => (row.AccountId, row.Id))
                   .SequenceEqual(targets.Select(row => (row.AccountId, row.Id)));
    }

    [RelayCommand(CanExecute = nameof(CanConfirmDestructiveAction))]
    private async Task ConfirmDestructiveActionAsync()
    {
        var approvedTargets = pendingDeleteTargets;
        var approvedOrigin = pendingDeleteOrigin;
        if (isDestructiveConfirmationRequestInProgress ||
            !CanConfirmDestructiveAction || approvedTargets is null ||
            approvedOrigin is null)
        {
            return;
        }

        if (!AreCurrentDeleteTargets(approvedTargets) ||
            !OwnsOriginalMoveOrigin(approvedOrigin))
        {
            var rejectedRevision = destructiveConfirmationIntentVersion;
            ClearPendingDeleteConfirmation();
            if (destructiveConfirmationIntentVersion == unchecked(rejectedRevision + 1))
                StatusText = "Message selection changed. Review deletion again.";
            return;
        }

        var approvedRevision = destructiveConfirmationIntentVersion;
        var approvedPublicationFailureVersion = destructiveConfirmationPublicationFailureVersion;
        ClearPendingDeleteConfirmation();
        // A notification from closing can request a newer Delete or Cancel.
        // That supersedes this approval before any provider effect begins.
        if (destructiveConfirmationIntentVersion != unchecked(approvedRevision + 1) ||
            destructiveConfirmationPublicationFailureVersion != approvedPublicationFailureVersion ||
            IsDestructiveConfirmationOpen || pendingDeleteTargets is not null ||
            pendingDeleteOrigin is not null ||
            !AreCurrentDeleteTargets(approvedTargets) ||
            !OwnsOriginalMoveOrigin(approvedOrigin))
            return;

        await StartOriginalMoveAsync(approvedOrigin);
    }

}
