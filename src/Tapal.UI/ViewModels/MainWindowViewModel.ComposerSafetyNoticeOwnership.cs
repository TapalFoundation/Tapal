using System.Runtime.ExceptionServices;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long composerAttachmentSafetyNoticeIntentRevision;
    // Derived and raw events are independently owed after the backing value
    // stores. Equal reentrant choices can finish an interrupted publication.
    private int composerAttachmentSafetyNoticeNotificationDebt;
    private int composerAttachmentSafetyNoticeNotificationDepth;
    private Func<bool>? composerAttachmentSafetyNoticeDebtOwner;

    // The ordinary property keeps its existing binding and derived status
    // notifications. A Forward writes through the conditional owner so a
    // reentrant draft cannot receive an older warning after choosing B.
    public string ComposerAttachmentSafetyNotice
    {
        get => composerAttachmentSafetyNotice;
        set => _ = TrySetComposerAttachmentSafetyNoticeOwned(
            value, static () => true);
    }

    private bool TrySetComposerAttachmentSafetyNoticeOwned(
        string value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        var intent = Interlocked.Increment(
            ref composerAttachmentSafetyNoticeIntentRevision);
        bool Current() =>
            intent == Interlocked.Read(
                ref composerAttachmentSafetyNoticeIntentRevision) && owns();
        if (!Current()) return false;
        if (string.Equals(composerAttachmentSafetyNotice, value,
                StringComparison.Ordinal))
        {
            if (composerAttachmentSafetyNoticeNotificationDebt != 0)
                composerAttachmentSafetyNoticeDebtOwner = Current;
            return ReplayCurrentComposerAttachmentSafetyNotice(value, Current);
        }
        OnPropertyChanging(nameof(ComposerAttachmentSafetyNotice));
        if (!Current()) return false;
        composerAttachmentSafetyNotice = value;
        composerAttachmentSafetyNoticeNotificationDebt = 3;
        composerAttachmentSafetyNoticeDebtOwner = Current;
        return ReplayCurrentComposerAttachmentSafetyNotice(value, Current);
    }

    private bool ReplayCurrentComposerAttachmentSafetyNotice(
        string value, Func<bool> current)
    {
        bool SameValue() => string.Equals(composerAttachmentSafetyNotice,
            value, StringComparison.Ordinal);
        if (!current() || !SameValue()) return false;
        // A nested setter transfers the pending notification obligation to
        // its new intent. The outermost publication drains the latest value
        // after the callback unwinds; nested setters never recursively emit.
        if (composerAttachmentSafetyNoticeNotificationDepth != 0) return false;
        composerAttachmentSafetyNoticeNotificationDepth++;
        try
        {
            Exception? firstFailure = null;
            // The finite limit handles normal nested B/C edits without an
            // unbounded observer-driven loop. Remaining debt blocks Send.
            for (var attempt = 0; attempt < 8 &&
                    composerAttachmentSafetyNoticeNotificationDebt != 0;
                 attempt++)
            {
                var owner = composerAttachmentSafetyNoticeDebtOwner;
                if (owner is null || !owner()) break;
                var currentValue = composerAttachmentSafetyNotice;
                bool OwnsCurrentValue() => owner() &&
                    string.Equals(composerAttachmentSafetyNotice, currentValue,
                        StringComparison.Ordinal);
                var revision = Interlocked.Read(
                    ref composerAttachmentSafetyNoticeIntentRevision);
                if ((composerAttachmentSafetyNoticeNotificationDebt & 1) != 0)
                {
                    try
                    {
                        OnPropertyChanged(nameof(ComposerAttachmentStatus));
                        if (OwnsCurrentValue())
                            composerAttachmentSafetyNoticeNotificationDebt &= ~1;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        firstFailure ??= error;
                    }
                }
                if (OwnsCurrentValue() &&
                    (composerAttachmentSafetyNoticeNotificationDebt & 2) != 0)
                {
                    try
                    {
                        OnPropertyChanged(nameof(ComposerAttachmentSafetyNotice));
                        if (OwnsCurrentValue())
                            composerAttachmentSafetyNoticeNotificationDebt &= ~2;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        firstFailure ??= error;
                    }
                }
                if (composerAttachmentSafetyNoticeNotificationDebt == 0)
                {
                    composerAttachmentSafetyNoticeDebtOwner = null;
                    break;
                }
                // Retry only a newly admitted nested intent. A throwing or
                // incomplete observer for the same value stays held until a
                // later owned publication; do not spin it here.
                if (revision == Interlocked.Read(
                        ref composerAttachmentSafetyNoticeIntentRevision))
                    break;
            }
            if (firstFailure is not null)
                ExceptionDispatchInfo.Capture(firstFailure).Throw();
            return current() && SameValue() &&
                composerAttachmentSafetyNoticeNotificationDebt == 0;
        }
        finally { composerAttachmentSafetyNoticeNotificationDepth--; }
    }
}
