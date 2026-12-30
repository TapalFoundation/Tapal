// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public enum MailReplyWatchPendingSentState
{
    Prepared,
    ResponseObserved,
    Activated,
    Cancelled,
    ManualReview,
    // The user withdrew only the optional local reply watch. This does not
    // cancel or establish the outcome of the original Send.
    Stopped
}

// Authenticated local history, not provider authority. A Gmail response ID is
// only a candidate until one complete Sent/raw source is independently observed.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailReplyWatchPendingSent(
    [property: JsonRequired] string OperationId,
    [property: JsonRequired] string Version,
    [property: JsonRequired] string WatchId,
    [property: JsonRequired] QueueCreationIdentity CreationIdentity,
    [property: JsonRequired] DateTimeOffset RequestedAtUtc,
    [property: JsonRequired] MailReplyWatchPendingSentState State,
    [property: JsonRequired] string? GmailResponseMessageId);

internal static class MailReplyWatchPendingSentInput
{
    internal const int MaximumRecords = 512;

    internal static bool Valid(MailReplyWatchPendingSent? value)
    {
        if (value is null || value.OperationId is null ||
            !value.OperationId.StartsWith("send-", StringComparison.Ordinal) ||
            !MailReplyWatchInput.GuidN(value.OperationId[5..]) ||
            !MailReplyWatchInput.GuidN(value.Version) || !MailReplyWatchInput.GuidN(value.WatchId) ||
            value.RequestedAtUtc.Offset != TimeSpan.Zero || !Enum.IsDefined(value.State) ||
            value.CreationIdentity is not { } identity ||
            identity.ProviderKind != MailProviderKind.Gmail ||
            !MailReplyWatchInput.Text(identity.AccountId, 16_384) ||
            !MailReplyWatchInput.GuidN(identity.AccountIncarnationId) ||
            !MailReplyWatchInput.Text(identity.PrimaryAddress, 16_384) ||
            identity.PrincipalIssuer != "https://accounts.google.com" ||
            identity.PrincipalSubject is not { Length: >= 1 and <= 255 } subject ||
            !subject.All(static character => character is >= '!' and <= '~') ||
            identity.PrincipalTenantId is not null || identity.ImapWriterGeneration is not null ||
            identity.ImapAuthorityDigest is not null) return false;
        var hasCandidate = value.GmailResponseMessageId is { } response &&
            MailReplyWatchInput.Text(response, 4096);
        return value.State switch
        {
            MailReplyWatchPendingSentState.Prepared or MailReplyWatchPendingSentState.Cancelled =>
                value.GmailResponseMessageId is null,
            MailReplyWatchPendingSentState.ResponseObserved or MailReplyWatchPendingSentState.Activated =>
                hasCandidate,
            MailReplyWatchPendingSentState.ManualReview or MailReplyWatchPendingSentState.Stopped =>
                value.GmailResponseMessageId is null || hasCandidate,
            _ => false
        };
    }

    internal static bool ValidSet(IReadOnlyList<MailReplyWatchPendingSent>? records)
        => records is { Count: <= MaximumRecords } && records.All(Valid) &&
           records.Select(item => item.OperationId).Distinct(StringComparer.Ordinal).Count() == records.Count &&
           records.Select(item => item.WatchId).Distinct(StringComparer.Ordinal).Count() == records.Count;

}
