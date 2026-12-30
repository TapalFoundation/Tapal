namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Native accessibility row actions are resolved against the live page, never
    // an index or the shortened display identity. SQL applies its own exact
    // ID/account/presentation-generation fence after this UI check.
    internal bool TryCancelNativeHeldSendReview(
        HeldSendReviewItemViewModel item, string id, string accountId, string generation)
    {
        AssertNativeAccessibilityActor();
        if (disposed || IsFirstRunOnboardingActive || IsCommandPaletteOpen ||
            !HeldSendReviewItems.Any(current => ReferenceEquals(current, item)) ||
            !string.Equals(item.Id, id, StringComparison.Ordinal) ||
            !string.Equals(item.AccountId, accountId, StringComparison.Ordinal) ||
            !string.Equals(item.PresentationGeneration, generation, StringComparison.Ordinal) ||
            !item.CanCancel || !item.CancelCommand.CanExecute(null))
            return false;

        TrackNativeAccessibilityAction(item.CancelCommand.ExecuteAsync(null));
        return true;
    }

    internal bool TrySelectNativeSyncBacklogReview(
        SyncBacklogItemViewModel item, string id, string accountId, string? generation)
    {
        AssertNativeAccessibilityActor();
        if (disposed || IsCommandPaletteOpen || !IsSettingsSection || !IsSettingsDiagnosticsSection ||
            IsFirstRunOnboardingActive ||
            !SyncBacklog.Any(current => ReferenceEquals(current, item)) ||
            !string.Equals(item.Id, id, StringComparison.Ordinal) ||
            !string.Equals(item.AccountId, accountId, StringComparison.Ordinal) ||
            !string.Equals(item.PresentationGeneration, generation, StringComparison.Ordinal))
            return false;

        SelectedSyncBacklogItem = item;
        return true;
    }
}
