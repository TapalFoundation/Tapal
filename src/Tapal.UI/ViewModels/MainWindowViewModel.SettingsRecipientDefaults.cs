// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record IdentityRecipientDefaultsReview(
        SelectedAccountFlight Account, long AccountIntent, long EditRevision,
        long ContextRevision, long PaneRevision, string Section,
        string IdentityId, string EmailAddress, string Cc, string Bcc, string DocumentRevision,
        string? ExpectedIdentityIncarnation, string? ExpectedDefaultsRevision);
    private IdentityRecipientDefaultsReview? identityRecipientDefaultsReview;
    private bool identityRecipientDefaultsReviewNoticeDebt;
    private string RecipientDefaultsText(string key) => ShellLocalization["mail.recipient-defaults." + key].Text;

    private static string OriginalSettingsDefaultsIdentityId(SettingsIdentityConfigurationSnapshot? original) =>
        original is null ? string.Empty : original.Identities?.FirstOrDefault()?.Id ?? $"{original.AccountId}:primary";
    private static MailIdentityRecipientDefaults? FindSettingsRecipientDefaults(SettingsIdentityConfigurationSnapshot? original, string identityId)
    {
        var matches = original?.RecipientDefaults?.Where(item => item.IdentityId == identityId).Take(2).ToArray();
        return matches is { Length: 1 } ? matches[0] : null;
    }
    private static MailIdentityRecipientDefaults? OriginalSettingsDefaults(SettingsIdentityConfigurationSnapshot? original) =>
        FindSettingsRecipientDefaults(original, OriginalSettingsDefaultsIdentityId(original));

    public IReadOnlyList<ComposerIdentityViewModel> SettingsRecipientIdentityChoices =>
        settingsIdentityReadBaseline.Configuration is { } original && selectedAccount is { } account &&
        original.AccountId == account.Id && original.AccountIncarnationId == account.AccountIncarnationId
            ? ComposerIdentities.Where(item => item.AccountId == original.AccountId &&
                item.AccountIncarnationId == original.AccountIncarnationId).ToArray() : [];

    public bool CanSelectSettingsRecipientIdentity => CanSaveIdentitySettings &&
        (!settingsIdentityRawDirty || string.IsNullOrEmpty(ClientSettings.RecipientIdentityId));

    public ComposerIdentityViewModel? SelectedSettingsRecipientIdentity
    {
        get
        {
            var matches = SettingsRecipientIdentityChoices.Where(item => item.Id == ClientSettings.RecipientIdentityId).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        set
        {
            if (value is null || !CanSelectSettingsRecipientIdentity || !SettingsRecipientIdentityChoices.Contains(value)) return;
            // Never overwrite one identity's unfinished recipient edits to show
            // another. Missing schema1 selection can be resolved explicitly.
            if (settingsIdentityRawDirty && !string.IsNullOrEmpty(ClientSettings.RecipientIdentityId) &&
                ClientSettings.RecipientIdentityId != value.Id) return;
            var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
            var context = settingsIdentityContextRevision; var expectedEdit = ClientSettings.IdentityEditRevision;
            var original = settingsIdentityReadBaseline.Configuration;
            if (original is null || !OwnsSelectedAccountFlight(account)) return;
            var defaults = FindSettingsRecipientDefaults(original, value.Id);
            // Selecting a missing identity in retained input never overwrites
            // its raw copy fields, including malformed/null recovered values.
            var keepRaw = settingsIdentityRawDirty;
            var selectedCc = keepRaw ? ClientSettings.AutomaticCc : defaults?.Cc ?? string.Empty;
            var selectedBcc = keepRaw ? ClientSettings.AutomaticBcc : defaults?.Bcc ?? string.Empty;
            var startedClean = !settingsIdentityRawDirty;
            var originalCloseProofInvalidated = settingsIdentityCloseProofInvalidated;
            bool Owns() => CanAdmitSettingsIdentityRecovery && OwnsSelectedAccountFlight(account) &&
                selectedAccountSelectionIntentRevision == accountIntent && settingsIdentityContextRevision == context &&
                ClientSettings.IdentityEditRevision == expectedEdit && SettingsRecipientIdentityChoices.Contains(value);
            settingsIdentityRecoveryProjectionDepth++;
            try
            {
                _ = ClientSettings.TryPublishRecipientDefaults(value.Id, selectedCc,
                    selectedBcc, expectedEdit, Owns, revision => expectedEdit = revision, () =>
                    {
                        if (!startedClean || !Owns()) return;
                        // All saved fields were accepted by the SAME transition.
                        // Faulted/partial/reentrant edits never reach this credit.
                        settingsIdentityRawDirty = false;
                        settingsIdentityAcceptedInput = null;
                        settingsIdentityCloseProofInvalidated = originalCloseProofInvalidated;
                    });
            }
            finally { settingsIdentityRecoveryProjectionDepth--; }
            if (Owns()) NotifySettingsIdentityRecovery(Owns);
        }
    }

    private bool IdentityDefaultsReviewIsCurrent(IdentityRecipientDefaultsReview review) =>
        CanAdmitSettingsIdentityRecovery && !ClientSettings.IsIdentityInputTransitionInProgress &&
        OwnsSelectedAccountFlight(review.Account) && selectedAccountSelectionIntentRevision == review.AccountIntent &&
        ClientSettings.IdentityEditRevision == review.EditRevision && settingsIdentityContextRevision == review.ContextRevision &&
        senderSettingsPaneRevision == review.PaneRevision && SelectedSettingsSection == review.Section &&
        ClientSettings.RecipientIdentityId == review.IdentityId && ClientSettings.AutomaticCc == review.Cc && ClientSettings.AutomaticBcc == review.Bcc;
    private IdentityRecipientDefaultsReview? CurrentIdentityDefaultsReview(IdentitySettingsSaveIngress ingress) =>
        identityRecipientDefaultsReview is { } review && !identityRecipientDefaultsReviewNoticeDebt &&
        IdentityDefaultsReviewIsCurrent(review) && review.EditRevision == ingress.EditRevision &&
        review.AccountIntent == ingress.AccountIntent ? review : null;
    public bool IsIdentityDefaultsReviewOpen => identityRecipientDefaultsReview is { } review && IdentityDefaultsReviewIsCurrent(review);
    public string IdentityDefaultsReviewAddress => IsIdentityDefaultsReviewOpen ? identityRecipientDefaultsReview!.EmailAddress : string.Empty;
    public string IdentityDefaultsReviewCc => IsIdentityDefaultsReviewOpen ? identityRecipientDefaultsReview!.Cc : string.Empty;
    public string IdentityDefaultsReviewBcc => IsIdentityDefaultsReviewOpen ? identityRecipientDefaultsReview!.Bcc : string.Empty;
    public string IdentityDefaultsApplyLabel => IsIdentityDefaultsReviewOpen && !identityRecipientDefaultsReviewNoticeDebt
        ? RecipientDefaultsText("apply") : RecipientDefaultsText("preview");
    public bool CanResetIdentityRecipientDefaults => CanSaveIdentitySettings && !string.IsNullOrWhiteSpace(ClientSettings.RecipientIdentityId);

    [RelayCommand(CanExecute = nameof(CanResetIdentityRecipientDefaults))]
    private void ResetIdentityRecipientDefaults()
    {
        if (!CanResetIdentityRecipientDefaults) return;
        var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
        var expectedEdit = ClientSettings.IdentityEditRevision; var identityId = ClientSettings.RecipientIdentityId;
        bool Owns() => CanAdmitSettingsIdentityRecovery && OwnsSelectedAccountFlight(account) &&
            selectedAccountSelectionIntentRevision == accountIntent && ClientSettings.IdentityEditRevision == expectedEdit &&
            ClientSettings.RecipientIdentityId == identityId;
        settingsIdentityRecoveryProjectionDepth++;
        try { _ = ClientSettings.TryPublishRecipientDefaults(identityId, string.Empty, string.Empty, expectedEdit,
            Owns, revision => expectedEdit = revision); }
        finally { settingsIdentityRecoveryProjectionDepth--; }
        if (Owns()) NotifySettingsIdentityRecovery(Owns);
    }

    [RelayCommand]
    private void CancelIdentityDefaultsReview()
    {
        if (!CanAdmitSettingsIdentityRecovery) return;
        identityRecipientDefaultsReview = null; identityRecipientDefaultsReviewNoticeDebt = false;
        _ = NotifyIdentityRecipientDefaults(() => CanAdmitSettingsIdentityRecovery);
    }

    private bool NotifyIdentityRecipientDefaults(Func<bool> owns)
    {
        foreach (var property in new[] { nameof(SettingsRecipientIdentityChoices), nameof(SelectedSettingsRecipientIdentity), nameof(CanSelectSettingsRecipientIdentity),
            nameof(IsIdentityDefaultsReviewOpen), nameof(IdentityDefaultsReviewAddress), nameof(IdentityDefaultsReviewCc),
            nameof(IdentityDefaultsReviewBcc), nameof(IdentityDefaultsApplyLabel), nameof(CanResetIdentityRecipientDefaults) })
        {
            if (!owns()) return false;
            OnPropertyChanged(property);
        }
        if (!owns()) return false;
        ResetIdentityRecipientDefaultsCommand.NotifyCanExecuteChanged();
        if (!owns()) return false;
        CancelIdentityDefaultsReviewCommand.NotifyCanExecuteChanged();
        return owns();
    }
}
