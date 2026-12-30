// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class MailReminderService
{
    private static MailReplyWatch CreateChangedReplyWatch(MailReplyWatch observed, MailReplyWatchState state,
        DateTimeOffset? deadline, MailReplyObservation? reply, string version, DateTimeOffset updatedAt) =>
        observed with { Version=version, State=state,
            Mode=deadline is null ? MailReplyWatchMode.ReplyArrival : MailReplyWatchMode.NoReplyDeadline,
            DeadlineAtUtc=deadline?.ToUniversalTime(), Reply=reply, UpdatedAtUtc=updatedAt.ToUniversalTime() };

    internal Task<MailReplyWatchOverview> ReadReplyWatchOverviewAsync(CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole=await document.ReadAsync(token);
            return new MailReplyWatchOverview(Array.AsReadOnly(whole.ReplyWatches!.ToArray()),
                Array.AsReadOnly(whole.ReplyWatchProgress!.ToArray()),replyWatchProgressAdmissionHeld)
            {
                PendingSentWatches = ProjectSendRequests(whole),
                PendingSentAdmissionHeld = pendingSentAdmissionHeld
            };
        },token),token);

    internal Task<MailReplyWatchTurn?> TakeNextReplyWatchTurnAsync(IReadOnlySet<string> excluded,
        MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        if (excluded.Count>8) throw new ArgumentException("The reply-watch turn budget is invalid.");
        var omitted=excluded.ToHashSet(StringComparer.Ordinal); // At most8, captured before document entry.
        return ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync<MailReplyWatchTurn?>(async document =>
        {
            var whole=await document.ReadAsync(token);
            var replyWatches=RequireReplyWatchRecords(whole);
            var eligible=replyWatches.Where(watch=>watch.State==MailReplyWatchState.Waiting && !omitted.Contains(watch.Id))
                .OrderBy(watch=>watch.Id,StringComparer.Ordinal).ToArray();
            if (eligible.Length==0) return null;
            var selected=eligible.FirstOrDefault(watch=>StringComparer.Ordinal.Compare(watch.Id,whole.ReplyWatchLastVisitedId)>0) ?? eligible[0];
            var replyProgress=RequireReplyWatchProgressRecords(whole);
            var progress=replyProgress.SingleOrDefault(item=>item.WatchId==selected.Id)
                ?? MailReplyWatchProgressInput.Start(selected);
            // A stale or interrupted version remains explicit; no inferred resumption.
            var updated=replyProgress.Where(item=>item.WatchId!=selected.Id).Append(progress).ToArray();
            await document.WriteReplyWatchStateAsync(replyWatches,updated,selected.Id,token,
                MailReplyWatchPublicationPurpose.ReplyWatchProgress);
            return new MailReplyWatchTurn(selected,progress);
        },token,observation),token,observation.ProfileSettlement);
    }

    internal Task<MailReplyWatchProgress?> AdvanceReplyWatchProgressAsync(MailReplyWatch observed,
        MailReplyWatchProgress expected, long consideredOrder, bool unknown, bool orderUnavailable,
        Func<bool> current, MailReplyWatchMutationObservation observation, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync<MailReplyWatchProgress?>(async document =>
        {
            if (!current() || consideredOrder<expected.LastCommitOrder || consideredOrder>MailReplyWatchProgressInput.MaximumOrder)
                return null;
            var whole=await document.ReadAsync(token);
            var replyWatches=RequireReplyWatchRecords(whole);
            var watch=replyWatches.SingleOrDefault(item=>item.Id==observed.Id && item.Version==observed.Version && item.State==MailReplyWatchState.Waiting);
            var replyProgress=RequireReplyWatchProgressRecords(whole);
            var retained=replyProgress.SingleOrDefault(item=>item.WatchId==observed.Id && item.Revision==expected.Revision);
            if (!current() || watch is null || retained is null || retained.WatchVersion!=watch.Version ||
                retained.PendingReply is { Applied:false }) return null;
            var next=retained with { Revision=Guid.NewGuid().ToString("N"), LastCommitOrder=consideredOrder,
                FirstUnknownCommitOrder=unknown ? MailReplyWatchProgressInput.Earliest(retained.FirstUnknownCommitOrder,consideredOrder) : retained.FirstUnknownCommitOrder,
                OrderUnavailable=retained.OrderUnavailable || orderUnavailable };
            var updated=replyProgress.Select(item=>item.WatchId==next.WatchId ? next : item).ToArray();
            await document.WriteReplyWatchStateAsync(replyWatches,updated,whole.ReplyWatchLastVisitedId!,token,
                MailReplyWatchPublicationPurpose.ReplyWatchProgress);
            return next;
        },token,observation),token,observation.ProfileSettlement);

    // The exact proposed identity exists BEFORE the first profile/document entry.
    // A prepared survivor is never automatically reissued. Cancel/manual source
    // checks remain explicit existing user actions; a new watch gets a new ID.
    internal Task<MailReplyWatchWriteResult> ObserveReceivedReplyAsync(MailReplyWatch observed,
        ProviderCommittedInboxOriginal incoming, MailReplyObservation reply,
        IMailSourceLifetimeVerificationService verifier, Func<Task<bool>> originalAdmission,
        MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        var prepared=new MailReplyWatchPendingReply(observed.Version,Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,reply,incoming.CommitOrder,false);
        return UnderReplyWatchMailRouteAsync(() => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => WithMailReminderDocumentAsync<MailReplyWatchWriteResult>(async document =>
        {
            if (!await AdmitOriginalAsync(originalAdmission,observation)) return new MailReplyWatchWriteResult(false,null);
            var whole=await document.ReadAsync(token);
            var replyWatches=RequireReplyWatchRecords(whole);
            var actual=replyWatches.SingleOrDefault(watch=>watch.Id==observed.Id && watch.Version==observed.Version && watch.State==MailReplyWatchState.Waiting);
            if (actual is null || !MailReplyWatchInput.SequenceMatches([actual],[observed])) return new(false,null);
            var replyProgress=RequireReplyWatchProgressRecords(whole);
            var progress=replyProgress.SingleOrDefault(item=>item.WatchId==actual.Id) ?? MailReplyWatchProgressInput.Start(actual);
            if (progress.WatchVersion!=actual.Version || progress.PendingReply is { Applied:false } ||
                prepared.ProposedUpdatedAtUtc<actual.UpdatedAtUtc ||
                !MailReplyWatchInput.Reply(reply,actual.Source.Claim)) return new(false,null);
            var target=CreateChangedReplyWatch(actual,MailReplyWatchState.ReplyObserved,actual.DeadlineAtUtc,
                reply,prepared.ProposedVersion,prepared.ProposedUpdatedAtUtc);
            if (!MailReplyWatchInput.Valid(target)) return new(false,null);
            var intent=progress with { Revision=Guid.NewGuid().ToString("N"),PendingReply=prepared };
            var preparedProgress=replyProgress.Where(item=>item.WatchId!=actual.Id).Append(intent).ToArray();
            await document.WriteReplyWatchStateAsync(replyWatches,preparedProgress,whole.ReplyWatchLastVisitedId!,token,
                MailReplyWatchPublicationPurpose.ReplyWatchProgress);
            // Preparation and its exact full readback returned. A later refusal
            // leaves a durable Prepared hold instead of pretending no write ran.
            var sent=await verifier.VerifyMailSourceLifetimeAsync(actual.Source.Claim,token);
            var received=await verifier.VerifyMailSourceLifetimeAsync(reply.Claim,token);
            if (sent.Status!=MailSourceLifetimeVerificationStatus.Verified || received.Status!=MailSourceLifetimeVerificationStatus.Verified ||
                !await AdmitOriginalAsync(originalAdmission,observation)) return new(false,null);
            var applied=intent with { WatchVersion=target.Version,Revision=Guid.NewGuid().ToString("N"),
                LastCommitOrder=Math.Max(intent.LastCommitOrder,incoming.CommitOrder),
                FirstUnknownCommitOrder=incoming.CommitOrder>intent.LastCommitOrder+1
                    ? MailReplyWatchProgressInput.Earliest(intent.FirstUnknownCommitOrder,intent.LastCommitOrder+1)
                    : intent.FirstUnknownCommitOrder,
                OrderUnavailable=intent.OrderUnavailable || incoming.CommitOrder==0,
                PendingReply=prepared with { Applied=true },
                PositiveAlertIntent=MailReplyWatchPositiveAlertIntentInput.Create(target,prepared with { Applied=true }) };
            var updatedWatches=replyWatches.Select(watch=>watch.Id==target.Id ? target : watch).ToArray();
            var updatedProgress=preparedProgress.Select(item=>item.WatchId==target.Id ? applied : item).ToArray();
            // The positive watch and its applied receipt/cursor publish atomically
            // in the SAME whole document. No SQLite/document cross-store ACK.
            await document.WriteReplyWatchStateAsync(updatedWatches,updatedProgress,whole.ReplyWatchLastVisitedId!,token,
                MailReplyWatchPublicationPurpose.ReplyWatches);
            return new(true,target);
        },token,observation),token,observation.ProfileSettlement),token);
    }
}
