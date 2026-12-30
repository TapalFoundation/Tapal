using Avalonia.Threading;
using Tapal.App.ViewModels;

namespace Tapal.App.Services;

/// <summary>
/// A construction-time affinity witness. The live Avalonia dispatcher belongs
/// to the platform lifetime; a headless worker is owned by its separate host.
/// </summary>
public sealed class StatusPresentationActorBinding
{
    private readonly Dispatcher? dispatcher;
    private readonly StatusPresentationSerialActor? headlessActor;

    private StatusPresentationActorBinding(Dispatcher dispatcher) => this.dispatcher = dispatcher;

    internal StatusPresentationActorBinding(StatusPresentationSerialActor headlessActor) =>
        this.headlessActor = headlessActor;

    public static StatusPresentationActorBinding ForCurrentUiThread()
    {
        var dispatcher = Dispatcher.UIThread;
        if (!dispatcher.CheckAccess())
            throw new InvalidOperationException("A live status actor must be bound on the UI thread.");
        return new StatusPresentationActorBinding(dispatcher);
    }

    public bool IsHeadless => headlessActor is not null;

    internal bool IsCurrentActor => headlessActor?.IsActorThread ?? dispatcher!.CheckAccess();

    internal void Dispatch(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (headlessActor is not null)
        {
            if (!headlessActor.IsActorThread)
                throw new StatusPresentationAffinityException();
            action();
            return;
        }

        if (dispatcher!.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Post(action);
    }
}
