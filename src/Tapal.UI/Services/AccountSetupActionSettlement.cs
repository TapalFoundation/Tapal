// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Data.Store;

namespace Tapal.App.Services;

// Observations of the ONE original lifecycle helper. No callbacks, disposal,
// account selection, credential access, retry or native authority live here.
internal sealed class AccountSetupActionSettlement
{
    internal Task<ProviderAccountWriterLease>? AcquireTask;
    internal ProviderAccountWriterLease? ActualLease;
    internal Task? BodyTask, DisposeTask;
    internal object? ActualBodyResult;
    internal bool AcquireEntered, AcquireReturned, BodyReturned, DisposeReturned, RefusedBeforeLease;
    internal Exception? AcquireFailure, BodyFailure, DisposeFailure;
    internal bool LeaseRetirementObserved => ActualLease is not null && AcquireReturned &&
        DisposeReturned && DisposeTask is { IsCompletedSuccessfully: true } && DisposeFailure is null;
}
