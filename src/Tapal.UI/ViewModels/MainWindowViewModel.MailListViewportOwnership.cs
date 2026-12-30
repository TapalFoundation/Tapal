namespace Tapal.App.ViewModels;

// The completion target differs from the pre-Starting source when a command
// enters All Mail or Return. Keep both witnesses rather than recapturing IDs
// inside either posted UI turn.
internal sealed record MailListViewportWitness(
    MailListSelectionWitness Target,
    long ViewGeneration,
    long LoadGeneration,
    long ReaderGeneration);

public sealed partial class MainWindowViewModel
{
    internal MailListViewportWitness? CaptureMailListViewportWitness(MailListSelectionWitness source)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            statusPresentationActor is { IsCurrentActor: false } ||
            source.TransitionId != mailListTransitionGeneration ||
            !IsMailListTransitionAccountCurrent(source))
            return null;

        return new MailListViewportWitness(
            new MailListSelectionWitness(source.TransitionId, selectedAccount, selectedFolder,
                selectedAccountSelectionIntentRevision, selectedFolderSelectionIntentRevision,
                CaptureMailListControlWitness()),
            mailWorkspaceSession.ViewGeneration, mailWorkspaceSession.LoadGeneration,
            mailWorkspaceSession.ReaderGeneration);
    }

    internal bool OwnsMailListViewportWitness(MailListViewportWitness witness) =>
        OwnsMailListTransitionSource(witness.Target) &&
        witness.ViewGeneration == mailWorkspaceSession.ViewGeneration &&
        witness.LoadGeneration == mailWorkspaceSession.LoadGeneration &&
        witness.ReaderGeneration == mailWorkspaceSession.ReaderGeneration;
}
