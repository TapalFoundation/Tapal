using System.Runtime.ExceptionServices;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long selectedComposerIdentityIntentRevision;

    // An explicit equal choice still owns an intent. Reply uses the conditional
    // path below; ordinary bindings keep the existing selection side effects.
    public ComposerIdentityViewModel? SelectedComposerIdentity
    {
        get => selectedComposerIdentity;
        set => _ = TrySetSelectedComposerIdentityOwned(
            value, static () => true, deferFromToCaller: false);
    }

    private bool TrySetSelectedComposerIdentityOwned(
        ComposerIdentityViewModel? value, Func<bool> owns,
        bool deferFromToCaller, bool deferRecipientDefaults = false, Action? reserveComposerEdit = null)
    {
        ArgumentNullException.ThrowIfNull(owns);
        var intent = Interlocked.Increment(ref selectedComposerIdentityIntentRevision);
        bool Current() =>
            intent == Interlocked.Read(ref selectedComposerIdentityIntentRevision) &&
            owns();
        if (!Current()) return false;
        if (ReferenceEquals(selectedComposerIdentity, value)) return Current();
        OnPropertyChanging(nameof(SelectedComposerIdentity));
        if (!Current()) return false;
        selectedComposerIdentity = value;

        Exception? firstFailure = null;
        var projected = false;
        try
        {
            // Ordinary selection retains its original hook behavior. An owned
            // Reply must stop every hook tail when a callback admits B.
            projected = ApplyComposerIdentitySelectionEffects(value,
                Current,
                deferFromToCaller, deferRecipientDefaults, reserveComposerEdit);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            firstFailure = error;
        }
        if (Current() && ReferenceEquals(selectedComposerIdentity, value))
        {
            try { OnPropertyChanged(nameof(SelectedComposerIdentity)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                firstFailure ??= error;
            }
        }
        if (firstFailure is not null)
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return projected && Current() &&
            ReferenceEquals(selectedComposerIdentity, value);
    }

    private bool ApplyComposerIdentitySelectionEffects(
        ComposerIdentityViewModel? value, Func<bool> current,
        bool deferFromToCaller, bool deferRecipientDefaults, Action? reserveComposerEdit)
    {
        if (!IsComposerEditable)
        {
            NotifyComposerReadinessChanged(current);
            return current();
        }
        if (forwardComposerMutationExpectation?.MatchesIdentity(value) != true)
            Interlocked.Increment(ref forwardPreparationVersion);
        if (!current()) return false;
        if (!InvalidateComposerSendReview(current)) return false;
        if (!UpdateInsertedComposerSignature(value?.SignatureText, current, reserveComposerEdit)) return false;
        if (value is not null && !deferFromToCaller)
        {
            reserveComposerEdit?.Invoke();
            if (!Composer.TrySetFromOwned(value.EmailAddress, current)) return false;
        }
        if (!current()) return false;
        // Reply/Forward/restore own their exact final field tuples separately.
        if (value is not null && !deferFromToCaller && !deferRecipientDefaults && forwardComposerMutationExpectation is null &&
            Volatile.Read(ref replyPreparationMutationDepth) == 0 &&
            !ApplyComposerRecipientDefaultsSelection(value, current)) return false;
        if (!current()) return false;
        NotifyComposerReadinessChanged(current);
        return current();
    }
}
