// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Core.Lifetime;

namespace Tapal.App.Services;

/// <summary>
/// Tapal host around Innvt Framework's <see cref="EncompassingPreludeCoordinator{TOwner}"/>
/// (<c>C1034</c>–<c>C1036</c>), binding full-operation custody into <see cref="OperationAdmission"/>
/// prior to executing the synchronous prelude and retiring prelude cleanups before any tail.
/// </summary>
public sealed class TapalEncompassingOperationHost<TOwner> where TOwner : class
{
    private readonly EncompassingPreludeCoordinator<TOwner> coordinator;

    public TapalEncompassingOperationHost(TOwner owner, int maximumConcurrent = 1)
        : this(owner, new OperationAdmission(maximumConcurrent))
    {
    }

    public TapalEncompassingOperationHost(TOwner owner, OperationAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(admission);
        Owner = owner;
        Admission = admission;
        coordinator = new EncompassingPreludeCoordinator<TOwner>(owner, admission);
    }

    public TOwner Owner { get; }

    public OperationAdmission Admission { get; }

    public Task CloseAdmission() => coordinator.CloseAdmission();

    public Task<EncompassingOperationReceipt<TResult>> RunAsync<TState, TResult>(
        TState state,
        Action<TState, InvocationMarker<TOwner>> synchronousPrelude,
        Func<TState, InvocationMarker<TOwner>, CancellationToken, Task<TResult>> body,
        Action<TState, InvocationMarker<TOwner>>? preludeFinally = null,
        Action<TState>? sameBodyTail = null,
        CancellationToken cancellationToken = default) =>
        coordinator.RunAsync(
            state,
            synchronousPrelude,
            body,
            preludeFinally,
            sameBodyTail,
            cancellationToken);
}
