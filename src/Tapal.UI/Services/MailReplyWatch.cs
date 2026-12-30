// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Mime;

namespace Tapal.App.Services;

public enum MailReplyWatchMode { ReplyArrival, NoReplyDeadline }
public enum MailReplyWatchState { Waiting, Completed, Cancelled, ReplyObserved }
public enum MailReplyObservationKind { Direct, Referenced }

// These encrypted values describe a prior local observation. They cannot issue
// parser proof, source admission, provider authority or delivery confirmation.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyWatchSource(
    [property: JsonRequired] MailSourceLifetimeClaim Claim,
    [property: JsonRequired] string RawPointerWitness,
    [property: JsonRequired] string RawSha256,
    [property: JsonRequired] string InternetMessageId,
    [property: JsonRequired] string SenderAddress,
    [property: JsonRequired] IReadOnlyList<string> To,
    [property: JsonRequired] IReadOnlyList<string> Cc,
    [property: JsonRequired] IReadOnlyList<string> Bcc,
    [property: JsonRequired] bool HasBccHeader,
    [property: JsonRequired] DateTimeOffset? HeaderDate,
    [property: JsonRequired] DateTimeOffset CapturedAtUtc);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyObservation(
    [property: JsonRequired] MailSourceLifetimeClaim Claim,
    [property: JsonRequired] string RawPointerWitness,
    [property: JsonRequired] string RawSha256,
    [property: JsonRequired] string InternetMessageId,
    [property: JsonRequired] MailReplyObservationKind Kind,
    [property: JsonRequired] DateTimeOffset ObservedAtUtc);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyWatch(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Version,
    [property: JsonRequired] MailReplyWatchMode Mode,
    [property: JsonRequired] MailReplyWatchState State,
    [property: JsonRequired] DateTimeOffset? DeadlineAtUtc,
    [property: JsonRequired] DateTimeOffset CreatedAtUtc,
    [property: JsonRequired] DateTimeOffset UpdatedAtUtc,
    [property: JsonRequired] string AccountName,
    [property: JsonRequired] string Subject,
    [property: JsonRequired] MailReplyWatchSource Source,
    [property: JsonRequired] MailReplyObservation? Reply);

public sealed record MailReplyWatchWriteResult(bool Written, MailReplyWatch? Watch)
{
    // In-memory prepublication refusal only; not a durable write or wire member.
    [JsonIgnore]
    public bool CapacityHeld { get; init; }
}

internal static class MailReplyWatchInput
{
    internal const int MaximumWatches = 512;
    internal static bool GuidN(string? value) => TrackedSendOperationPayloads.IsCanonicalCorrelation(value);
    internal static bool Text(string? value, int bytes, bool allowEmpty = false) =>
        MailWireTextInput.Valid(value, bytes, allowEmpty);
    internal static bool Claim(MailSourceLifetimeClaim? claim) => claim is not null &&
        Text(claim.AccountId, 1000) && Text(claim.MessageId, 1000) &&
        GuidN(claim.AccountIncarnationId) && GuidN(claim.MessageLocalIncarnationToken);
    internal static bool Sha(string? value) => MailAssetRestoreOutcomeCodec.Hex(value, 64);
    private static bool Addresses(IReadOnlyList<string>? addresses) =>
        addresses is not null && addresses.Count <= 256 &&
        addresses.All(address => Text(address, 1024));
    internal static bool Source(MailReplyWatchSource? source) => source is not null &&
        Claim(source.Claim) && Text(source.RawPointerWitness, 4096) && Sha(source.RawSha256) &&
        Text(source.InternetMessageId, 1024) && Text(source.SenderAddress, 1024) &&
        Addresses(source.To) && Addresses(source.Cc) && Addresses(source.Bcc) &&
        source.To.Count + source.Cc.Count + source.Bcc.Count is > 0 and <= 256 &&
        source.CapturedAtUtc.Offset == TimeSpan.Zero &&
        (source.HeaderDate is null || source.HeaderDate.Value.Offset == TimeSpan.Zero);
    internal static bool Valid(MailReplyWatch? watch) => watch is not null &&
        GuidN(watch.Id) && GuidN(watch.Version) && Enum.IsDefined(watch.Mode) &&
        Enum.IsDefined(watch.State) && Source(watch.Source) &&
        Text(watch.AccountName, 1000, true) && Text(watch.Subject, 4096, true) &&
        watch.CreatedAtUtc.Offset == TimeSpan.Zero && watch.UpdatedAtUtc.Offset == TimeSpan.Zero &&
        watch.UpdatedAtUtc >= watch.CreatedAtUtc &&
        (watch.Mode == MailReplyWatchMode.NoReplyDeadline ? watch.DeadlineAtUtc is not null : watch.DeadlineAtUtc is null) &&
        (watch.DeadlineAtUtc is null || watch.DeadlineAtUtc.Value.Offset == TimeSpan.Zero) &&
        (watch.State == MailReplyWatchState.ReplyObserved
            ? Reply(watch.Reply, watch.Source.Claim)
            : watch.Reply is null);
    internal static bool Reply(MailReplyObservation? reply, MailSourceLifetimeClaim source) =>
        reply is not null && Claim(reply.Claim) && reply.Claim.AccountId == source.AccountId &&
        reply.Claim.AccountIncarnationId == source.AccountIncarnationId &&
        Text(reply.RawPointerWitness,4096) && Sha(reply.RawSha256) &&
        Text(reply.InternetMessageId,1024) && Enum.IsDefined(reply.Kind) &&
        reply.ObservedAtUtc.Offset == TimeSpan.Zero;
    internal static bool SequenceMatches(IReadOnlyList<MailReplyWatch> actual, IReadOnlyList<MailReplyWatch> submitted) =>
        actual.Count == submitted.Count && actual.Zip(submitted).All(pair =>
            (pair.First with { Source = pair.Second.Source }) == pair.Second &&
            (pair.First.Source with { To = pair.Second.Source.To, Cc = pair.Second.Source.Cc,
                Bcc = pair.Second.Source.Bcc }) == pair.Second.Source &&
            pair.First.Source.To.SequenceEqual(pair.Second.Source.To) &&
            pair.First.Source.Cc.SequenceEqual(pair.Second.Source.Cc) &&
            pair.First.Source.Bcc.SequenceEqual(pair.Second.Source.Bcc));
    internal static MailReplyWatchSource Capture(MailSourceLifetimeClaim claim,
        SelectedMessageMimeSecurityReceipt receipt, DateTimeOffset now)
    {
        var headers = receipt.ReplyHeaders;
        if (!headers.IsKnown || headers.Sender is null || headers.MessageId is null ||
            claim.AccountId != receipt.AccountId || claim.MessageId != receipt.MessageId ||
            claim.MessageLocalIncarnationToken != receipt.LocalIncarnationToken)
            throw new ArgumentException("The original reply headers are unavailable.");
        var source = new MailReplyWatchSource(claim, receipt.RawPointerWitness,
            receipt.RawSha256, headers.MessageId, headers.Sender.Address,
            Array.AsReadOnly(headers.To.Select(value => value.Address).ToArray()),
            Array.AsReadOnly(headers.Cc.Select(value => value.Address).ToArray()),
            Array.AsReadOnly(headers.Bcc.Select(value => value.Address).ToArray()),
            headers.HasBccHeader, headers.Date?.ToUniversalTime(), now.ToUniversalTime());
        if (!Source(source)) throw new ArgumentException("The original reply source exceeds the watch limits.");
        return source;
    }
    internal static bool Matches(MailReplyWatchSource stored, SelectedMessageMimeSecurityReceipt fresh)
    {
        if (!Source(stored)) return false;
        try
        {
            var actual = Capture(stored.Claim, fresh, stored.CapturedAtUtc);
            return actual.RawPointerWitness == stored.RawPointerWitness &&
                actual.RawSha256 == stored.RawSha256 && actual.InternetMessageId == stored.InternetMessageId &&
                actual.SenderAddress == stored.SenderAddress && actual.HasBccHeader == stored.HasBccHeader &&
                actual.HeaderDate == stored.HeaderDate && actual.To.SequenceEqual(stored.To) &&
                actual.Cc.SequenceEqual(stored.Cc) && actual.Bcc.SequenceEqual(stored.Bcc);
        }
        catch (ArgumentException) { return false; }
    }
}
