// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.App.Services;

// Encrypted local history only. These values issue no source, parser or writer authority.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyWatchPendingReply(
    [property: JsonRequired] string ExpectedVersion,
    [property: JsonRequired] string ProposedVersion,
    [property: JsonRequired] DateTimeOffset ProposedUpdatedAtUtc,
    [property: JsonRequired] MailReplyObservation Reply,
    [property: JsonRequired] long CommitOrder,
    [property: JsonRequired] bool Applied);

// A durable local intent, not native delivery or notification permission. Its key is
// deterministically bound to the exact positive watch, source, reply and commit.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyWatchPositiveAlertIntent([property: JsonRequired] string EventKey);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyWatchProgress(
    [property: JsonRequired] string WatchId,
    [property: JsonRequired] string WatchVersion,
    [property: JsonRequired] string Revision,
    [property: JsonRequired] long LastCommitOrder,
    [property: JsonRequired] bool HasHistoricalGap,
    [property: JsonRequired] long? FirstUnknownCommitOrder,
    [property: JsonRequired] bool OrderUnavailable,
    [property: JsonRequired] MailReplyWatchPendingReply? PendingReply)
{
    // Historical schema5–7 progress did not contain this member. Raw schema8
    // requires its explicit nullable representation before typed decoding.
    public MailReplyWatchPositiveAlertIntent? PositiveAlertIntent { get; init; }
}

internal sealed record MailReplyWatchOverview(IReadOnlyList<MailReplyWatch> Watches,
    IReadOnlyList<MailReplyWatchProgress> Progress, bool AutomationHeld)
{
    internal IReadOnlyList<MailReplyWatchSendRequest> PendingSentWatches { get; init; } = [];
    internal bool PendingSentAdmissionHeld { get; init; }
}
internal sealed record MailReplyWatchTurn(MailReplyWatch Watch, MailReplyWatchProgress Progress);

internal static class MailReplyWatchProgressInput
{
    internal const long MaximumOrder = 9223372036854775806L;
    internal static bool Valid(MailReplyWatchProgress value, MailReplyWatch watch)
    {
        if (value.WatchId != watch.Id || !MailReplyWatchInput.GuidN(value.WatchVersion) ||
            !MailReplyWatchInput.GuidN(value.Revision) || value.LastCommitOrder is < 0 or > MaximumOrder ||
            value.FirstUnknownCommitOrder is < 0 or > MaximumOrder) return false;
        if (value.PendingReply is not { } pending) return value.PositiveAlertIntent is null;
        var validPending = MailReplyWatchInput.GuidN(pending.ExpectedVersion) &&
            MailReplyWatchInput.GuidN(pending.ProposedVersion) && pending.ExpectedVersion!=pending.ProposedVersion &&
            pending.ProposedUpdatedAtUtc.Offset==TimeSpan.Zero &&
            pending.CommitOrder is >= 0 and <= MaximumOrder &&
            MailReplyWatchInput.Reply(pending.Reply,watch.Source.Claim) &&
            (pending.Applied
                ? value.WatchVersion==pending.ProposedVersion && watch.Version==pending.ProposedVersion &&
                  watch.State==MailReplyWatchState.ReplyObserved && watch.UpdatedAtUtc==pending.ProposedUpdatedAtUtc &&
                  watch.Reply==pending.Reply
                : value.WatchVersion==pending.ExpectedVersion);
        var alert = value.PositiveAlertIntent;
        return validPending && (alert is null ||
            pending.Applied && MailReplyWatchPositiveAlertIntentInput.Valid(alert,watch,pending));
    }

    internal static MailReplyWatchProgress Start(MailReplyWatch watch) =>
        new(watch.Id,watch.Version,Guid.NewGuid().ToString("N"),0,true,null,false,null);

    internal static long? Earliest(long? previous,long order) =>
        previous is null ? order : Math.Min(previous.Value,order);
}

internal static class MailReplyWatchPositiveAlertIntentInput
{
    private const string Domain = "tapal.reply-watch.automatic-positive.v1";

    internal static MailReplyWatchPositiveAlertIntent Create(MailReplyWatch watch,
        MailReplyWatchPendingReply applied)
    {
        // Source and incoming claims, raw witnesses, row version, original
        // commit order and the exact positive proposal form one immutable event.
        var source = watch.Source;
        var reply = applied.Reply;
        var joined = string.Join("\u001f", new[] { Domain,watch.Id,watch.Version,
            source.Claim.AccountId,source.Claim.AccountIncarnationId,
            source.Claim.MessageId,source.Claim.MessageLocalIncarnationToken,
            source.RawPointerWitness,source.RawSha256,
            reply.Claim.AccountId,reply.Claim.AccountIncarnationId,
            reply.Claim.MessageId,reply.Claim.MessageLocalIncarnationToken,
            reply.RawPointerWitness,reply.RawSha256,
            applied.CommitOrder.ToString(CultureInfo.InvariantCulture),
            applied.ProposedUpdatedAtUtc.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture) });
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined))).ToLowerInvariant());
    }

    internal static bool Valid(MailReplyWatchPositiveAlertIntent intent, MailReplyWatch watch,
        MailReplyWatchPendingReply applied) =>
        intent.EventKey is { Length: 64 } key &&
        key.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        applied.Applied && watch.State == MailReplyWatchState.ReplyObserved &&
        watch.Version == applied.ProposedVersion && watch.Reply == applied.Reply &&
        string.Equals(key,Create(watch,applied).EventKey,StringComparison.Ordinal);
}

// Refusal before a publication factory. It grants no retry of an entered save.
internal sealed class MailReplyWatchProgressCapacityException : Exception
{
    internal MailReplyWatchProgressCapacityException() : base(
        "New reply-check progress cannot fit. Existing watches were retained and remain readable.") { }
}
