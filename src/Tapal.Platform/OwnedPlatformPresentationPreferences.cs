// SPDX-License-Identifier: Apache-2.0
using System.Runtime.ExceptionServices;
using Innvt.Framework.Abstractions.Presentation;

namespace Tapal.Platform;

// The existing platform owner uses this one lease for its source and compatibility callback.
// It performs no native queries at construction and supplies no UI or preference policy.
internal sealed class OwnedPlatformPresentationPreferences : IDisposable
{
    private readonly object closeGate = new();
    private readonly Action<bool> publishReducedMotion;
    private Task? close;
    internal ISystemPresentationPreferencesSource Source { get; }

    internal OwnedPlatformPresentationPreferences(ISystemPresentationPreferencesSource source,
        Action<bool> publishReducedMotion)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        this.publishReducedMotion = publishReducedMotion;
    }

    // The platform first retains this pure lease, then performs the external add.
    // Its constructor failure path owns every attempted acquisition and this close.
    internal void Start() => Source.Changed += OnChanged;

    private void OnChanged(object? sender, EventArgs args)
    {
        if (Volatile.Read(ref close) is not null) return;
        var reduced = Source.Snapshot.ReducedMotion ?? true;
        if (Volatile.Read(ref close) is null) publishReducedMotion(reduced);
    }

    internal void Refresh()
    {
        if (Volatile.Read(ref close) is null) Source.Refresh();
    }

    public void Dispose() => DisposeAfter(null);

    // Cache the actual synchronous source close before callbacks; a reentrant request does not wait.
    // Native source queued/failed cleanup remains qualified by its own contract, not this task.
    internal void DisposeAfter(Exception? priorFailure, IReadOnlyList<Action>? constructionCleanup = null)
    {
        TaskCompletionSource? completion = null;
        Task actual;
        lock (closeGate)
        {
            if (close is null)
            {
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
            }
            actual = close!;
        }
        if (completion is not null)
        {
            List<Exception>? failures = priorFailure is null ? null : [priorFailure];
            if (constructionCleanup is not null)
                foreach (var cleanup in constructionCleanup)
                    try { cleanup(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
            try { Source.Changed -= OnChanged; }
            catch (Exception error) { (failures ??= []).Add(error); }
            try { Source.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
            if (failures is null) completion.TrySetResult();
            else
            {
                completion.TrySetException(failures.Count == 1 ? failures[0] :
                    new AggregateException("Platform preference cleanup failed.", failures));
                _ = actual.Exception;
            }
        }
        if (completion is null && priorFailure is not null)
        {
            if (actual.IsCompleted)
            {
                try { actual.GetAwaiter().GetResult(); }
                catch (Exception cleanup) { throw new AggregateException(priorFailure, cleanup); }
            }
            ExceptionDispatchInfo.Capture(priorFailure).Throw();
        }
        if (actual.IsCompleted) actual.GetAwaiter().GetResult();
    }
}
