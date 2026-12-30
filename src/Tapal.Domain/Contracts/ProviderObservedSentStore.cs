// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public enum ProviderObservedSentKind { SendUnconfirmed, AwaitingSent, UniqueComplete, Ambiguous }

// A local source snapshot, not provider, restored, readback or lifetime authority.
public sealed record ProviderObservedSentReceipt(ProviderObservedSentKind Kind,
    MailSourceLifetimeClaim? Source = null, string? RawPointerWitness = null,
    string? RawSha256 = null, string? AccountName = null, string? Subject = null);

public interface IProviderObservedSentStore
{
    Task<ProviderObservedSentReceipt> ObserveUniqueCompleteSentAsync(string operationId,
        QueueCreationIdentity creationIdentity, string originalProviderMessageId,
        CancellationToken cancellationToken);
}
