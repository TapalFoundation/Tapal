// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileTransferRestoreEnvelopeOwner
{
    internal sealed partial class RetainedTypedInput
    {
        internal SupportedRestoreComposerCarrier RequireOriginalComposerCarrier()
        {
            ProfileTransferRestoreInputSession.RequireNotCurrent(owner);
            lock (owner.gate)
            {
                owner.RequireRetainedInput(this, actual, false);
                return actual.RequireComposerRestoreCarrier();
            }
        }
        internal Task ConsumeOriginalComposerOnceAsync(SupportedRestoreComposerCarrier carrier,
            Func<ProfileTransferQueuedArchiveEntry,CancellationToken,Task> main,
            Func<ProfileTransferDocumentArchiveEntry,CancellationToken,Task> archive, CancellationToken token)
        {
            ProfileTransferRestoreInputSession.RequireNotCurrent(owner);
            lock (owner.gate)
            {
                owner.RequireRetainedInput(this, actual, false);
                return actual.StartComposerRestoreConsumption(carrier,main,archive,token);
            }
        }
    }
}
