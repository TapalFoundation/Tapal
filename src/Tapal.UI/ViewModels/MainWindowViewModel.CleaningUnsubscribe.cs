using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task<bool> TryPrepareCleaningMailtoUnsubscribeDraftAsync()
    {
        var group = SelectedCleaningGroup;
        if (group?.MailtoUnsubscribeOption is not { } option ||
            !TryParseMailto(option.Target, out var recipient, out var subject, out var body))
        {
            CleaningAssistantPreview = "No mailto unsubscribe header is available for this group yet.";
            return false;
        }

        var action = SelectedCleaningAction;
        var preparationVersion = cleaningActionPreparationVersion;
        var sourceAccount = SelectedAccount; var accountIntent = selectedAccountSelectionIntentRevision;
        if (!ResetComposerForNewDraft()) return false;
        var epoch = composerRecoveryEpoch; var recoveryId = composerRecoveryId;
        bool OwnsSource() => !disposed && IsComposerEditable && epoch == composerRecoveryEpoch && recoveryId == composerRecoveryId &&
            ReferenceEquals(group, SelectedCleaningGroup) && ReferenceEquals(action, SelectedCleaningAction) &&
            preparationVersion == cleaningActionPreparationVersion &&
            ReferenceEquals(sourceAccount, SelectedAccount) && accountIntent == selectedAccountSelectionIntentRevision;
        if (!OwnsSource() || !SelectComposerIdentityForAccount(sourceAccount is { IsUnified: false } ? sourceAccount.Id : null,
                OwnsSource, deferRecipientDefaults: true)) return false;
        var expectedEdit = Composer.EditRevision;
        var sender = SelectedComposerIdentity;
        var senderIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        bool OwnsDraft() => OwnsSource() && Composer.EditRevision == expectedEdit &&
            ReferenceEquals(sender, SelectedComposerIdentity) && senderIntent == Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        bool SetField(string name, string value, Func<string, Func<bool>, bool> setter) =>
            SetRecipientDefaultsField(name, value, setter, OwnsDraft, () => expectedEdit = checked(expectedEdit + 1));
        if (string.IsNullOrWhiteSpace(Composer.From) &&
            !SetField(nameof(ComposeDraftViewModel.From),
                Accounts.FirstOrDefault(account => !account.IsUnified)?.Address ?? string.Empty,
                Composer.TrySetFromOwned)) return false;
        if (!SetField(nameof(ComposeDraftViewModel.To), recipient, Composer.TrySetToOwned) ||
            !SetField(nameof(ComposeDraftViewModel.Subject), string.IsNullOrWhiteSpace(subject) ? $"Unsubscribe from {group.Title}" : subject, Composer.TrySetSubjectOwned) ||
            !SetField(nameof(ComposeDraftViewModel.Body), string.IsNullOrWhiteSpace(body)
                ? $"Please unsubscribe this address from {group.Title}.{Environment.NewLine}{Environment.NewLine}" +
                  "Prepared by Tapal Cleaning Assistant from a List-Unsubscribe mailto header. No message has been sent yet."
                : body, Composer.TrySetBodyOwned) ||
            sender is not null && !ApplyPreparedComposerRecipientDefaults(sender, OwnsDraft, SetField,
                () => expectedEdit = checked(expectedEdit + 1))) return false;
        IsComposerOpen = true;
        if (!OwnsDraft()) return false;
        CleaningAssistantPreview = $"Prepared a visible unsubscribe draft to {recipient}. Review it before sending.{BuildMailtoUnsubscribeFollowUpNotice(SelectedCleaningAction?.ActionKey)}";
        StatusText = "Review unsubscribe draft before sending";
        AddAudit("User", "Cleaning Assistant unsubscribe draft prepared", "One unsubscribe draft");
        await RecordCleaningUnsubscribeHistoryAsync(
            group,
            option,
            CleaningUnsubscribeState.Deferred,
            $"Prepared unsubscribe draft to {recipient}; user must review and send manually.",
            null,
            CancellationToken.None);
        _ = RefreshRecipientSuggestionsAsync(CancellationToken.None);
        return true;
    }

    private sealed record PendingManualWebConfirmation(
        CleaningGroupViewModel Group,
        CleaningActionOptionViewModel Action,
        CleaningUnsubscribeOptionViewModel Option,
        CleaningUnsubscribeApproval Approval);

    private PendingManualWebConfirmation? pendingManualWebConfirmation;

    public bool HasPendingManualWebUnsubscribeConfirmation => pendingManualWebConfirmation is not null;

    [RelayCommand]
    private async Task PrepareCleaningManualWebUnsubscribeAsync()
    {
        var group = SelectedCleaningGroup;
        var action = SelectedCleaningAction;
        if (group is null || action is null)
        {
            return;
        }

        var rows = await ResolveCleaningGroupRowsAsync(group, CancellationToken.None);
        cleaningActionPreparationVersion++;
        _ = await PrepareCleaningManualWebUnsubscribeConfirmationAsync(
            group, action, rows, cleaningActionPreparationVersion);
    }

    [RelayCommand(CanExecute = nameof(HasPendingManualWebUnsubscribeConfirmation))]
    private async Task ConfirmManualWebUnsubscribeAsync()
    {
        var pending = pendingManualWebConfirmation;
        if (pending is null)
        {
            return;
        }

        pendingManualWebConfirmation = null;
        OnPropertyChanged(nameof(HasPendingManualWebUnsubscribeConfirmation));
        ConfirmManualWebUnsubscribeCommand.NotifyCanExecuteChanged();
        AddAudit("User", "Cleaning Assistant manual web unsubscribe confirmed", pending.Option.Target);
        await RecordCleaningUnsubscribeHistoryAsync(
            pending.Group,
            pending.Option,
            CleaningUnsubscribeState.Confirmed,
            $"User confirmed manual unsubscribe completion for {pending.Option.Target}; local cleanup choices preserved.",
            null,
            CancellationToken.None);
        StatusText = "Manual web unsubscribe confirmed";
        CleaningAssistantPreview =
            $"Recorded manual unsubscribe confirmation for {pending.Group.Title}. " +
            $"Current cleanup choice '{pending.Action.Label}' and local mail remain under your control.";
    }

    private async Task<bool> PrepareCleaningOneClickUnsubscribeConfirmationAsync(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        IReadOnlyList<MessageRowViewModel> approvedRows,
        long preparationVersion)
    {
        var option = group.OneClickUnsubscribeOption;
        if (option is null)
        {
            return false;
        }

        StatusText = "Checking exact unsubscribe scope";
        var approval = await CleaningUnsubscribeApproval.CaptureAsync(
            group,
            action,
            option,
            approvedRows);
        var scopeIsCurrent = approval is not null &&
            await IsCleaningUnsubscribeApprovalCurrentAsync(approval, group, action, option, expectOneClick: true);
        if (preparationVersion != cleaningActionPreparationVersion ||
            !ReferenceEquals(SelectedCleaningGroup, group) ||
            !ReferenceEquals(SelectedCleaningAction, action))
        {
            return true;
        }

        if (!scopeIsCurrent)
        {
            pendingCleaningConfirmationAction = null;
            pendingCleaningUnsubscribeOption = null;
            pendingCleaningUnsubscribeApproval = null;
            IsCleaningActionConfirmationOpen = false;
            CleaningAssistantPreview = "The cleanup group or its eligible message scope changed. Refresh the scan and review this group before sending an unsubscribe request.";
            StatusText = "Unsubscribe scope needs review";
            return true;
        }

        pendingCleaningConfirmationAction = "one-click-unsubscribe";
        pendingCleaningUnsubscribeOption = option;
        pendingCleaningUnsubscribeApproval = approval;
        var destination = Uri.TryCreate(option.Target, UriKind.Absolute, out var unsubscribeUri)
            ? unsubscribeUri.IdnHost
            : "an invalid header URL";
        CleaningActionConfirmationText =
            $"Send one-click unsubscribe request for {group.CountLabel} in '{group.Title}'? " +
            $"Approved scope: {group.EligibilityLabel} across {group.ScopeLabel}; {group.Risk} risk. " +
            $"Tapal will POST List-Unsubscribe=One-Click to the header destination {destination} after you confirm." +
            BuildPostUnsubscribeConfirmationClause(action.ActionKey);
        IsCleaningActionConfirmationOpen = true;
        StatusText = "Confirm one-click unsubscribe";
        CleaningAssistantPreview = "One-click unsubscribe is ready for explicit approval. Tapal will not open or scrape unsubscribe pages.";
        return true;
    }

    private async Task<bool> PrepareCleaningManualWebUnsubscribeConfirmationAsync(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        IReadOnlyList<MessageRowViewModel> approvedRows,
        long preparationVersion)
    {
        var option = group.WebUnsubscribeOption;
        if (option is null)
        {
            return false;
        }

        if (!Uri.TryCreate(option.Target, UriKind.Absolute, out var webUri) ||
            !string.Equals(webUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            pendingCleaningConfirmationAction = null;
            pendingCleaningUnsubscribeOption = null;
            pendingCleaningUnsubscribeApproval = null;
            IsCleaningActionConfirmationOpen = false;
            StatusText = "Manual web unsubscribe requires HTTPS destination";
            CleaningAssistantPreview = "Only HTTPS web unsubscribe destinations can be reviewed and opened in an external browser.";
            return true;
        }

        StatusText = "Checking exact unsubscribe scope";
        var approval = await CleaningUnsubscribeApproval.CaptureAsync(
            group,
            action,
            option,
            approvedRows);
        var scopeIsCurrent = approval is not null &&
            await IsCleaningUnsubscribeApprovalCurrentAsync(approval, group, action, option, expectOneClick: false);
        if (preparationVersion != cleaningActionPreparationVersion ||
            !ReferenceEquals(SelectedCleaningGroup, group) ||
            !ReferenceEquals(SelectedCleaningAction, action))
        {
            return true;
        }

        if (!scopeIsCurrent)
        {
            pendingCleaningConfirmationAction = null;
            pendingCleaningUnsubscribeOption = null;
            pendingCleaningUnsubscribeApproval = null;
            IsCleaningActionConfirmationOpen = false;
            CleaningAssistantPreview = "The cleanup group or its eligible message scope changed. Refresh the scan and review this group before opening the unsubscribe page.";
            StatusText = "Unsubscribe scope needs review";
            return true;
        }

        pendingCleaningConfirmationAction = "manual-web-unsubscribe";
        pendingCleaningUnsubscribeOption = option;
        pendingCleaningUnsubscribeApproval = approval;
        CleaningActionConfirmationText =
            $"Open manual HTTPS unsubscribe destination for {group.CountLabel} in '{group.Title}'? " +
            $"Exact HTTPS destination: {webUri.AbsoluteUri}. " +
            $"Sender/list risk: {group.Risk} risk across {group.ScopeLabel} ({group.EligibilityLabel}). " +
            "External-site consequence: opening this link outside Tapal can share your IP address or browser details and requires completing unsubscribe manually on that external website. " +
            "Tapal will never scrape or auto-submit the page, and current cleanup choices remain preserved.";
        IsCleaningActionConfirmationOpen = true;
        StatusText = "Confirm manual web unsubscribe";
        CleaningAssistantPreview =
            $"Review exact HTTPS destination {webUri.AbsoluteUri} ({group.Risk} risk) before opening externally.";
        return true;
    }

    private async Task ExecuteCleaningManualWebUnsubscribeAsync()
    {
        RequireAppEffect(TapalAppEffect.ImportOrCleanup);
        var option = pendingCleaningUnsubscribeOption;
        var approval = pendingCleaningUnsubscribeApproval;
        var group = SelectedCleaningGroup;
        var action = SelectedCleaningAction;
        pendingCleaningConfirmationAction = null;
        pendingCleaningUnsubscribeOption = null;
        pendingCleaningUnsubscribeApproval = null;
        if (group is null || action is null || option is null || approval is null ||
            !Uri.TryCreate(option.Target, UriKind.Absolute, out var webUri) ||
            !string.Equals(webUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !await IsCleaningUnsubscribeApprovalCurrentAsync(approval, group, action, option, expectOneClick: false))
        {
            StatusText = "Unsubscribe selection changed; confirm again";
            CleaningAssistantPreview = "The approved group, eligible message scope, action, risk, or HTTPS destination changed. Nothing was opened.";
            return;
        }

        bool opened;
        string launchDetail;
        try
        {
            var launch = await platformServices.OpenExternalUriAsync(webUri, CancellationToken.None);
            opened = launch.Succeeded;
            launchDetail = launch.Detail;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            opened = false;
            launchDetail = error.Message;
        }

        if (opened)
        {
            pendingManualWebConfirmation = new(group, action, option, approval);
            OnPropertyChanged(nameof(HasPendingManualWebUnsubscribeConfirmation));
            ConfirmManualWebUnsubscribeCommand.NotifyCanExecuteChanged();
            AddAudit("User", "Cleaning Assistant manual web unsubscribe opened", option.Target);
            await RecordCleaningUnsubscribeHistoryAsync(
                group,
                option,
                CleaningUnsubscribeState.Opened,
                $"Opened HTTPS destination {webUri.AbsoluteUri} externally; confirm once finished on the site.",
                null,
                CancellationToken.None);
            StatusText = "Manual unsubscribe link opened; confirm when finished";
            CleaningAssistantPreview =
                $"Opened {webUri.AbsoluteUri} in external browser without scraping or auto-submitting. " +
                "Confirm manual unsubscribe completion when finished; current cleanup choices stay preserved.";
            return;
        }

        pendingManualWebConfirmation = null;
        OnPropertyChanged(nameof(HasPendingManualWebUnsubscribeConfirmation));
        ConfirmManualWebUnsubscribeCommand.NotifyCanExecuteChanged();
        AddAudit("TAPAL", "Cleaning Assistant manual web unsubscribe failed", launchDetail);
        await RecordCleaningUnsubscribeHistoryAsync(
            group,
            option,
            CleaningUnsubscribeState.Failed,
            $"External browser handoff failed for {webUri.AbsoluteUri}: {launchDetail}",
            null,
            CancellationToken.None);
        StatusText = "Manual web unsubscribe link failed to open";
        CleaningAssistantPreview = $"Tapal could not open {webUri.AbsoluteUri}: {launchDetail}";
    }

    private async Task ExecuteCleaningOneClickUnsubscribeAsync()
    {
        RequireAppEffect(TapalAppEffect.ImportOrCleanup);
        var option = pendingCleaningUnsubscribeOption;
        var approval = pendingCleaningUnsubscribeApproval;
        var group = SelectedCleaningGroup;
        var action = SelectedCleaningAction;
        pendingCleaningConfirmationAction = null;
        pendingCleaningUnsubscribeOption = null;
        pendingCleaningUnsubscribeApproval = null;
        if (group is null || action is null || option is null || approval is null ||
            !await IsCleaningUnsubscribeApprovalCurrentAsync(approval, group, action, option, expectOneClick: true))
        {
            StatusText = "Unsubscribe selection changed; confirm again";
            CleaningAssistantPreview = "The approved group, eligible message scope, action, risk, or header destination changed. Nothing was sent. Refresh the scan and confirm again.";
            return;
        }

        if (isCleaningOneClickUnsubscribeSending)
        {
            StatusText = "Wait for the current one-click unsubscribe result";
            return;
        }

        isCleaningOneClickUnsubscribeSending = true;
        NotifyCleaningDecisionQueueChanged();
        try
        {
            CleaningLoading.SetLoading("Sending one-click unsubscribe request...");
            var result = await cleaningUnsubscribeService.ExecuteOneClickAsync(option.Target, CancellationToken.None);
            if (result.Succeeded)
            {
                AddAudit("User", "Cleaning Assistant one-click unsubscribe requested", "One unsubscribe request");
                await RecordCleaningUnsubscribeHistoryAsync(
                    group,
                    option,
                    CleaningUnsubscribeState.Requested,
                    result.Detail,
                    result.StatusCode,
                    CancellationToken.None);

                var cleanupDetail = await ExecutePostUnsubscribeCleanupAsync(
                    group,
                    action,
                    approval,
                    CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(cleanupDetail))
                {
                    StatusText = cleanupDetail.StartsWith("Follow-up cleanup held", StringComparison.Ordinal)
                        ? "One-click unsubscribe requested; cleanup held"
                        : IsCleaningUnsubscribeArchiveAction(action.ActionKey)
                            ? "One-click unsubscribe requested and archived"
                            : "One-click unsubscribe requested and marked read";
                    CleaningAssistantPreview = $"One-click unsubscribe requested for {group.Title}. {result.Detail} {cleanupDetail}";
                    CleaningLoading.SetReady(CleaningAssistantSummary);
                    return;
                }

                StatusText = "One-click unsubscribe requested";
                CleaningAssistantPreview = $"One-click unsubscribe requested for {group.Title}. {result.Detail}";
                CleaningLoading.SetReady(CleaningAssistantSummary);
                return;
            }

            var isUncertain = result.Outcome == CleaningUnsubscribeOutcome.Uncertain;
            StatusText = isUncertain
                ? "One-click unsubscribe status unknown"
                : "One-click unsubscribe rejected";
            CleaningAssistantPreview = result.Detail;
            if (isUncertain)
            {
                // The generic error panel offers Try Again, which is unsafe after an ambiguous POST.
                CleaningLoading.SetReady(CleaningAssistantSummary);
            }
            else
            {
                CleaningLoading.SetError(result.Detail);
            }

            AddAudit("TAPAL", isUncertain
                ? "Cleaning Assistant one-click unsubscribe uncertain"
                : "Cleaning Assistant one-click unsubscribe rejected", "Unsubscribe result needs review");
            await RecordCleaningUnsubscribeHistoryAsync(
                group,
                option,
                isUncertain ? CleaningUnsubscribeState.Uncertain : CleaningUnsubscribeState.Failed,
                result.Detail,
                result.StatusCode,
                CancellationToken.None);
        }
        finally
        {
            isCleaningOneClickUnsubscribeSending = false;
            NotifyCleaningDecisionQueueChanged();
        }
    }

    private async Task<bool> IsCleaningUnsubscribeApprovalCurrentAsync(
        CleaningUnsubscribeApproval approval,
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        CleaningUnsubscribeOptionViewModel? option,
        bool expectOneClick = true)
    {
        var currentOption = expectOneClick ? group.OneClickUnsubscribeOption : group.WebUnsubscribeOption;
        if (!ReferenceEquals(SelectedCleaningGroup, group) ||
            !CleaningGroups.Contains(group) ||
            !approval.MatchesGroupScalars(group, action, option) ||
            !await approval.MatchesGroupAsync(group, SelectedCleaningAction, currentOption))
        {
            return false;
        }

        return ReferenceEquals(SelectedCleaningGroup, group) &&
               CleaningGroups.Contains(group) &&
               approval.MatchesGroupScalars(group, action, option) &&
               approval.MatchesGroupScalars(group, SelectedCleaningAction, currentOption);
    }

    private async Task RecordCleaningUnsubscribeHistoryAsync(
        CleaningGroupViewModel group,
        CleaningUnsubscribeOptionViewModel option,
        CleaningUnsubscribeState state,
        string detail,
        int? statusCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await cleaningUnsubscribeHistoryStore.AppendAsync(
                group.Id,
                group.Title,
                option.Kind,
                state,
                option.Target,
                detail,
                statusCode,
                cancellationToken);
            var history = await cleaningUnsubscribeHistoryStore.ListRecentAsync(cancellationToken);
            CleaningUnsubscribeHistorySummary = BuildCleaningUnsubscribeHistorySummary(history);
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            CleaningUnsubscribeHistorySummary =
                "The unsubscribe outcome may not be in private history until secure storage is restored. Check the subscription before any manual retry.";
            AddAudit("TAPAL", "Unsubscribe history held", exception.GetType().Name);
        }
    }

    private static bool IsCleaningUnsubscribeAction(string? actionKey) =>
        string.Equals(actionKey, "unsubscribe", StringComparison.OrdinalIgnoreCase) ||
        IsCleaningUnsubscribeArchiveAction(actionKey) ||
        IsCleaningUnsubscribeMarkReadAction(actionKey);

    private static bool IsCleaningUnsubscribeArchiveAction(string? actionKey) =>
        string.Equals(actionKey, "unsubscribe-archive", StringComparison.OrdinalIgnoreCase);

    private static bool IsCleaningUnsubscribeMarkReadAction(string? actionKey) =>
        string.Equals(actionKey, "unsubscribe-mark-read", StringComparison.OrdinalIgnoreCase);

    private static string BuildPostUnsubscribePreviewClause(string? actionKey) =>
        IsCleaningUnsubscribeArchiveAction(actionKey)
            ? ", then archive eligible local messages if the request succeeds"
            : IsCleaningUnsubscribeMarkReadAction(actionKey)
                ? ", then mark eligible local messages read if the request succeeds"
                : string.Empty;

    private static string BuildPostUnsubscribeConfirmationClause(string? actionKey) =>
        IsCleaningUnsubscribeArchiveAction(actionKey)
            ? " If the request succeeds, Tapal will archive eligible local messages in this group."
            : IsCleaningUnsubscribeMarkReadAction(actionKey)
                ? " If the request succeeds, Tapal will mark eligible local messages in this group read."
                : string.Empty;

    private static string BuildMailtoUnsubscribeFollowUpNotice(string? actionKey) =>
        IsCleaningUnsubscribeArchiveAction(actionKey)
            ? " Tapal did not archive this group automatically because the unsubscribe is only a draft."
            : IsCleaningUnsubscribeMarkReadAction(actionKey)
                ? " Tapal did not mark this group read automatically because the unsubscribe is only a draft."
                : string.Empty;
}
