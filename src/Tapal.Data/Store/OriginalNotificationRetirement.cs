// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store;

// INTERNAL optional-notification observation for the two original lease
// owners. This is not a dispatcher/admission API and cannot accept a caller's
// successful Task. Only their own actual disposal producers publish here.
internal sealed class OriginalNotificationRetirement
{
    private readonly TaskCompletionSource start=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? producer;
    internal Task Start=>start.Task;
    internal Task Producer=>Volatile.Read(ref producer) ??
        throw new InvalidOperationException("The original retirement producer was not published.");
    internal void Publish(Task actualProducer)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        if(Interlocked.CompareExchange(ref producer,actualProducer,null) is not null)
            throw new InvalidOperationException("The original retirement producer was already published.");
        // Actual producer is stored BEFORE it can enter its original body.
        start.TrySetResult();
    }
}
