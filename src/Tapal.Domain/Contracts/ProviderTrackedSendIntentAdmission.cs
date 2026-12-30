// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

// A current original document check before a new marked Gmail effect. A true
// return alone is no provider/claim permission or Graph phase/cleanup receipt.
public interface IProviderTrackedSendIntentAdmission
{
    Task<bool> HasOriginalTrackedSendAdmissionAsync(QueuedMailOperation operation,
        CancellationToken cancellationToken);
}
