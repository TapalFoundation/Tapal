using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

internal static class ProviderSyncPresentation
{
    internal static ProviderSyncSummary? Progress(Exception error) => error switch
    {
        ProviderSyncFailedException failed => failed.Summary,
        ProviderSyncCanceledException canceled => canceled.Summary,
        _ => null
    };

    internal static Exception Cause(Exception error) => error is ProviderSyncFailedException or ProviderSyncCanceledException
        ? error.InnerException ?? error : error;

    internal static string Describe(ProviderSyncSummary? summary)
    {
        if (summary is null) return string.Empty;
        summary.Validate();
        var basic = $"{summary.FoldersDiscovered} folder(s), {summary.MessagesImported} message-summary acknowledgement(s)." +
            (summary.NotAppliedMessageSummaries > 0
                ? $" {summary.NotAppliedMessageSummaries} not applied to local mail; review provider identity and queued actions."
                : string.Empty) +
            (summary.UnverifiedMessageLabels > 0
                ? $" {summary.UnverifiedMessageLabels} message label set(s) could not be verified from the provider response; saved labels were retained."
                : string.Empty) +
            (summary.IncompleteMailboxWindows > 0
                ? $" {summary.IncompleteMailboxWindows} mailbox folder(s) show bounded or query-scoped message windows; displayed counts are observations, not complete provider totals."
                : string.Empty) +
            (summary.HasRetainedImapDestinationScanIntent
                ? " A retained IMAP destination recovery case remains open for review."
                : string.Empty);
        if (summary.ReplyWatchChecks is { } replies)
            basic += $" Reply tracking: {replies.RepliesObserved} watch(es) updated; " +
                $"{replies.CheckedOriginals} message(s) checked; {replies.HeldOriginals} message(s) need review; " +
                $"{replies.IncompleteOriginals} message(s) not fully checked. Only some mail is checked." +
                (replies.OriginalObservationUnavailable ? " Some reply checks were unavailable." : string.Empty);
        if (summary.ContentOutcomes is not { } content) return basic;
        return basic + $" Content: {content.CompleteCommitted} newly complete; {content.RawRetainedCommitted} original-only; " +
            $"{content.AlreadyCommitted} previously committed; {content.Held} held; {content.NotAdmitted} not admitted; " +
            $"{content.Pending} pending; {content.Uncertain} unconfirmed; {content.Unsupported} unsupported; " +
            $"{content.FailedBeforePublication} stopped before publication." +
            (content.RecoveryReviewRequired ? " Account content recovery needs review; no target count was inferred." : string.Empty);
    }

    internal static SyncHealth WithProgress(SyncHealth health, ProviderSyncSummary? summary)
    {
        if (summary is null) return health;
        var description = Describe(summary);
        var attention = summary.ContentOutcomes?.RequiresAttention == true;
        var recovery = RequiresRecovery(summary);
        var review = RequiresSummaryReview(summary);
        var retainedIntent = summary.HasRetainedImapDestinationScanIntent;
        var unapplied = summary.NotAppliedMessageSummaries > 0;
        var unverifiedLabels = summary.UnverifiedMessageLabels > 0;
        var summaryOnlyReview = review && health.State == SyncHealthState.Connected &&
            health.UserAction is null && health.LastError is null;
        var contentOnlyReview = attention && health.State == SyncHealthState.Connected &&
            health.UserAction is null && health.LastError is null;
        var retryPrefix = recovery ? "Review retained content publication state before retrying. " :
            summaryOnlyReview ? (retainedIntent ? "Retained IMAP destination recovery needs review. " :
                unverifiedLabels ? "Provider label verification is incomplete. " :
                "IMAP summary application is incomplete. ") :
            contentOnlyReview ? "Content progress requires review. " :
            health.RetryStatus + " ";
        return health with
        {
            ProviderSyncProgress = summary,
            State = recovery || ((attention || review) && health.State == SyncHealthState.Connected)
                ? SyncHealthState.ManualActionRequired : health.State,
            UserAction = recovery ? "Review retained content publication state before retrying this account." :
                health.UserAction ?? (retainedIntent ? "Open Settings > Diagnostics to review the retained IMAP destination recovery case." :
                    unverifiedLabels ? "Review provider category availability and sync this account again." :
                    unapplied ? "Review provider identity and queued mail actions, then sync again." :
                    attention ? "Review message content availability before retrying held work." : null),
            LastError = health.LastError ?? (retainedIntent ? "A retained IMAP destination recovery case remains unresolved." :
                unverifiedLabels ? "Some provider message labels could not be verified." :
                unapplied ? "Some IMAP summaries were not applied to local mail." :
                attention ? "Some message content needs review." : null),
            NextRetryAt = recovery || summaryOnlyReview ? null : health.NextRetryAt,
            RetryStatus = (retryPrefix + description).Trim()
        };
    }

    internal static bool RequiresRecovery(ProviderSyncSummary? summary) =>
        summary?.ContentOutcomes is { } content &&
        (content.RecoveryReviewRequired || content.Pending != 0 || content.Uncertain != 0);

    internal static bool RequiresSummaryReview(ProviderSyncSummary? summary) =>
        summary is not null &&
        (summary.NotAppliedMessageSummaries > 0 || summary.UnverifiedMessageLabels > 0 ||
         summary.HasRetainedImapDestinationScanIntent);

    // Call only with a successfully returned, account-validated provider summary.
    // Exception-carried summaries describe partial progress, never completion.
    internal static DateTimeOffset? SuccessfulCompletion(ProviderSyncSummary? returnedSummary) =>
        returnedSummary is not null && !RequiresRecovery(returnedSummary) && !RequiresSummaryReview(returnedSummary)
            ? returnedSummary.CompletedAt : null;

    internal static ProviderSyncSummary? SafeProgress(Exception error, ProviderSyncSummary? returnedSummary, string accountId) =>
        TryForAccount(Progress(error), accountId) ?? TryForAccount(returnedSummary, accountId);

    private static ProviderSyncSummary? TryForAccount(ProviderSyncSummary? summary, string accountId)
    {
        try { return ForAccount(summary, accountId); }
        catch (Exception invalidProgress) when (invalidProgress is ArgumentException or InvalidOperationException or OverflowException)
        {
            // Malformed/foreign telemetry must not replace the original failure
            // or expose another account's counters while handling that failure.
            return null;
        }
    }

    internal static ProviderSyncSummary? ForAccount(ProviderSyncSummary? summary, string accountId)
    {
        if (summary is null) return null;
        summary.Validate();
        if (!string.Equals(summary.AccountId, accountId, StringComparison.Ordinal))
            throw new InvalidOperationException("Provider progress does not belong to this account.");
        return summary;
    }
}
