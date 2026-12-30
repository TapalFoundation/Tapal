// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Mime;

namespace Tapal.App.Services;

internal enum MailReplyWatchMatchKind { SourceHeld, Unknown, ChangedOrLimit, Written, Superseded }
internal sealed record MailReplyWatchMatchResult(MailReplyWatchMatchKind Kind);

internal sealed class MailReplyWatchMatchAttempt(MailReplyWatchMutationObservation mutation)
{
    internal readonly MailReplyWatchMutationObservation Mutation = mutation;
    internal Task<SelectedMessageMimeSecurityReceipt?>? SourceRead, IncomingRead;
    internal Task<MailReplyWatchMatchResult>? FullTask;
    internal MailReplyWatchWriteResult? ReturnedWrite;
    internal MailReplyWatchMutationObservation? ProgressMutation;
}

/// <summary>One used product matcher shared by the explicit command and original provider consumer.</summary>
internal static class MailReplyWatchMatcher
{
    internal static async Task<MailReplyWatchMatchResult> MatchAsync(
        MailReminderService reminders, MailReplyWatch observed,
        MailSourceLifetimeClaim incoming, string incomingPointer,
        IMailSourceLifetimeVerificationService verifier,
        Func<Task<SelectedMessageMimeSecurityReceipt?>> readWatched,
        Func<Task<SelectedMessageMimeSecurityReceipt?>> readIncoming,
        Func<bool> current, Func<Task<bool>> originalAdmission,
        MailReplyWatchMatchAttempt attempt, CancellationToken token,
        string? expectedIncomingRawSha256 = null,
        Func<MailReplyObservation, Task<MailReplyWatchWriteResult>>? publishPositive = null)
    {
        if (!current()) return new(MailReplyWatchMatchKind.Superseded);
        var sentRead = readWatched(); attempt.SourceRead = sentRead;
        var sent = await sentRead;
        if (!current()) return new(MailReplyWatchMatchKind.Superseded);
        if (sent is null || !MailReplyWatchInput.Matches(observed.Source, sent))
            return new(MailReplyWatchMatchKind.SourceHeld);
        var replyRead = readIncoming(); attempt.IncomingRead = replyRead;
        var reply = await replyRead;
        if (!current()) return new(MailReplyWatchMatchKind.Superseded);
        if (reply is null || reply.AccountId != incoming.AccountId || reply.MessageId != incoming.MessageId ||
            reply.LocalIncarnationToken != incoming.MessageLocalIncarnationToken ||
            reply.RawPointerWitness != incomingPointer || expectedIncomingRawSha256 is not null &&
                reply.RawSha256 != expectedIncomingRawSha256)
            return new(MailReplyWatchMatchKind.SourceHeld);
        var relation = MimeReplyRelationClassifier.Classify(sent.ReplyHeaders, reply.ReplyHeaders);
        if (relation == MimeReplyRelation.Unknown) return new(MailReplyWatchMatchKind.Unknown);
        var observation = new MailReplyObservation(incoming, incomingPointer, reply.RawSha256,
            reply.ReplyHeaders.MessageId!, relation == MimeReplyRelation.ObservedDirectReply
                ? MailReplyObservationKind.Direct : MailReplyObservationKind.Referenced, DateTimeOffset.UtcNow);
        var write = publishPositive is null
            ? reminders.ChangeReplyWatchAsync(observed, MailReplyWatchState.ReplyObserved,
                observed.DeadlineAtUtc, observation, verifier, originalAdmission, attempt.Mutation, token)
            : publishPositive(observation) ?? throw new InvalidOperationException("The original positive publisher returned no task.");
        attempt.Mutation.FullTask = write;
        var result = await write;
        attempt.ReturnedWrite = result; // A known returned write survives later UI/currentness loss.
        if (result.Written) return new(MailReplyWatchMatchKind.Written);
        return new(current() ? MailReplyWatchMatchKind.ChangedOrLimit : MailReplyWatchMatchKind.Superseded);
    }
}
