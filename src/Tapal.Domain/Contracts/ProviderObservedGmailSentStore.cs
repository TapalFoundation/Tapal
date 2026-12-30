// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public enum ProviderObservedGmailSentKind { SendUnconfirmed, AwaitingSent, UniqueComplete, Ambiguous }

// A point-in-time local snapshot. It does not issue provider authority, raw
// parser proof, profile publication permission, or a later source lease.
public sealed record ProviderObservedGmailSentReceipt(
    ProviderObservedGmailSentKind Kind,
    MailSourceLifetimeClaim? Source = null,
    string? RawPointerWitness = null,
    string? RawSha256 = null,
    string? AccountName = null,
    string? Subject = null);

public interface IProviderObservedGmailSentStore
{
    Task<ProviderObservedGmailSentReceipt> ObserveUniqueCompleteGmailSentAsync(
        string operationId, QueueCreationIdentity creationIdentity,
        string gmailResponseMessageId, CancellationToken cancellationToken);
}
