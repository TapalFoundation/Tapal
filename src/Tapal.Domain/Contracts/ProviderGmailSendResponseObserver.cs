// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Optional local history of the actual Gmail send response. An observer must
/// never treat this receipt as a complete Sent source or control send replay.
/// </summary>
public interface IProviderGmailSendResponseObserver
{
    Task ObserveGmailSendResponseAsync(QueuedMailOperation operation,
        string providerMessageId, CancellationToken cancellationToken);
}
