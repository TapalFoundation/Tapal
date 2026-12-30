using Foundation;
using UIKit;

namespace Tapal.Platform.iOS;

public sealed partial class IosPlatformServices
{
    private readonly object disposalGate = new();
    private Task? nativeDisposalTask;

    public ValueTask DisposeAsync() => new(GetOrStartNativeDisposal());

    public override void Dispose()
    {
        // Compatibility close request only if native UI work is pending. The
        // production DI release observes DisposeAsync and its actual callback.
        var actual = GetOrStartNativeDisposal();
        if (actual.IsCompleted) actual.GetAwaiter().GetResult();
    }

    private Task GetOrStartNativeDisposal()
    {
        TaskCompletionSource<bool> completion;
        lock (disposalGate)
        {
            if (nativeDisposalTask is not null) return nativeDisposalTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            nativeDisposalTask = completion.Task;
        }
        // The shared settlement is installed before scheduling or touching
        // native state. A queued callback is not a positive release receipt.
        try
        {
            if (NSThread.IsMain) CompleteNativeDisposal(completion);
            else UIApplication.SharedApplication.BeginInvokeOnMainThread(
                () => CompleteNativeDisposal(completion));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            _ = completion.Task.Exception;
        }
        return completion.Task;
    }

    private void CompleteNativeDisposal(TaskCompletionSource<bool> completion)
    {
        try
        {
            if (!NSThread.IsMain)
                throw new InvalidOperationException("iOS platform cleanup requires its native main thread.");
            Exception? firstError = null;
            try { ReleaseDocumentHandoff(); }
            catch (Exception error) { firstError = error; }
            try
            {
                if (ReferenceEquals(notificationCenter.Delegate, notificationDelegate))
                    notificationCenter.Delegate = null;
            }
            catch (Exception error) { firstError ??= error; }
            try { notificationDelegate.Dispose(); }
            catch (Exception error) { firstError ??= error; }
            try { base.Dispose(); }
            catch (Exception error) { firstError ??= error; }
            if (firstError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            completion.TrySetResult(true);
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            _ = completion.Task.Exception;
        }
    }
}
