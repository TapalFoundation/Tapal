using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Ai;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Mime;
using Tapal.Core.Product;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Release;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool? TryRunNativeSettingsPrivacyAction(string actionId, NativeOnboardingReviewInput? scoped = null)
    {
        bool Current() => scoped is null ? !IsFirstRunOnboardingActive :
            IsCurrentNativeOnboardingReviewInput(scoped) && scoped.Mode == 3 &&
            IsNativeOnboardingReviewActionAllowed(3, actionId);
        if (IsSettingsSection && IsSettingsPrivacySection && Current())
        {
            if (string.Equals(actionId, "settings-privacy-toggle-remote-content", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current()) return false;
                BlockRemoteContent = !BlockRemoteContent;
                if (scoped is not null && !Current()) return true;
                StatusText = BlockRemoteContent
                    ? "Automatic message images blocked except trusted senders"
                    : "Reviewed message images can load automatically";
                return true;
            }

            if (string.Equals(actionId, "settings-privacy-toggle-attachment-confirmation", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current()) return false;
                RequireAttachmentConfirmation = !RequireAttachmentConfirmation;
                if (scoped is not null && !Current()) return true;
                StatusText = RequireAttachmentConfirmation ? "Attachment confirmation on" : "Attachment confirmation off";
                return true;
            }

            if (string.Equals(actionId, "settings-privacy-toggle-local-ai", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current()) return false;
                IsAiEnabled = !IsAiEnabled;
                if (scoped is not null && !Current()) return true;
                StatusText = IsAiEnabled ? "Local Assistant suggestions on" : "Local Assistant suggestions off";
                return true;
            }

            if (string.Equals(actionId, "settings-privacy-toggle-local-embeddings", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current()) return false;
                IsLocalEmbeddingsEnabled = !IsLocalEmbeddingsEnabled;
                if (scoped is not null && !Current()) return true;
                StatusText = IsLocalEmbeddingsEnabled ? "Private meaning search on" : "Private meaning search off";
                return true;
            }

            if (string.Equals(actionId, "settings-privacy-retry-save", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current() || CapturePrivacyRetry() is not { } requested) return false;
                Task RetryOriginal() => Current() ? RetryPrivacyChoicesAsync(requested) : Task.CompletedTask;
                if (scoped is null) QueueNativeMailAction(RetryOriginal, "Retry privacy save");
                else QueueOnboardingLocalReviewNativeAction(scoped,
                    original => RunOnboardingLocalReviewPrivacyNativeActionAsync(original, scoped,
                        RetryOriginal, "Retry privacy save"), "Retry privacy save");
                return true;
            }

            if (string.Equals(actionId, "settings-privacy-reset", StringComparison.OrdinalIgnoreCase))
            {
                if (scoped is null) QueueNativeMailAction(ResetPrivacySettingsAsync, "Reset privacy settings");
                else QueueOnboardingLocalReviewNativeAction(scoped,
                    original => RunOnboardingLocalReviewPrivacyNativeActionAsync(original, scoped, ResetPrivacySettingsAsync, "Reset privacy settings"),
                    "Reset privacy settings");
                return true;
            }

            if (string.Equals(actionId, "settings-privacy-clear-remote-content-trust", StringComparison.OrdinalIgnoreCase))
            {
                if (scoped is null) QueueNativeMailAction(ClearRemoteContentSenderTrustAsync, "Forget trusted image senders");
                else QueueOnboardingLocalReviewNativeAction(scoped,
                    original => RunOnboardingLocalReviewPrivacyNativeActionAsync(original, scoped, ClearRemoteContentSenderTrustAsync, "Forget trusted image senders"),
                    "Forget trusted image senders");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsAccountsAction(string actionId)
    {
        if (IsSettingsSection &&
            IsSettingsAccountsSection &&
            !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-accounts-select-next", StringComparison.OrdinalIgnoreCase))
            {
                var selectableAccounts = Accounts.Where(account => !account.IsUnified).ToArray();
                if (selectableAccounts.Length == 0)
                {
                    return false;
                }

                var selectedIndex = Array.FindIndex(
                    selectableAccounts,
                    account => string.Equals(account.Id, SelectedAccount?.Id, StringComparison.Ordinal));
                SelectAccountForSettings(selectableAccounts[(selectedIndex + 1) % selectableAccounts.Length]);
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-review-downloads", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanReviewProviderContentRecovery) return false;
                QueueNativeMailAction(ReviewProviderContentRecoveryAsync, "Review interrupted downloads");
                return true;
            }
            if (string.Equals(actionId, "settings-accounts-stop-reviewed-downloads", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanStopReviewedProviderContentAttempts) return false;
                QueueNativeMailAction(StopReviewedProviderContentAttemptsAsync, "Stop reviewed download attempts");
                return true;
            }
            if (string.Equals(actionId, "settings-accounts-cancel-download-review", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanCancelProviderContentRecovery) return false;
                CancelProviderContentRecovery();
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-reconnect-selected", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanManageSelectedAccount || IsAccountLifecycleBusy)
                {
                    return false;
                }

                _ = ReconnectSelectedAccountFromNativeAsync();
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-toggle-sync", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanPauseSelectedAccount || IsAccountLifecycleBusy)
                {
                    return false;
                }

                QueueNativeMailAction(ToggleSelectedAccountSyncAsync, "Pause or resume selected account sync");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-review-removal", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanManageSelectedAccount || IsAccountLifecycleBusy)
                {
                    return false;
                }

                QueueNativeMailAction(RequestRemoveSelectedAccountAsync, "Review selected account removal");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-toggle-keep-local", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAccountRemovalConfirmationOpen || !IsAccountRemovalKeepLocalOptionVisible || IsAccountLifecycleBusy)
                {
                    return false;
                }

                KeepLocalMailAfterAccountRemoval = !KeepLocalMailAfterAccountRemoval;
                StatusText = KeepLocalMailAfterAccountRemoval
                    ? "Downloaded mail will remain as a local archive"
                    : "Downloaded local mail will be deleted after confirmation";
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-cancel-removal", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAccountRemovalConfirmationOpen || IsAccountLifecycleBusy)
                {
                    return false;
                }

                CancelAccountRemoval();
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-confirm-removal", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAccountRemovalConfirmationOpen || IsAccountLifecycleBusy)
                {
                    return false;
                }

                QueueNativeMailAction(ConfirmAccountRemovalAsync, "Confirm reviewed account removal");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsAccountNotificationsAction(string actionId)
    {
        if (IsSettingsSection &&
            IsSettingsAccountsSection &&
            !IsFirstRunOnboardingActive &&
            actionId.StartsWith("settings-accounts-notifications-", StringComparison.OrdinalIgnoreCase))
        {
            if (!CanSetSelectedAccountNotificationMode)
            {
                return false;
            }

            if (string.Equals(actionId, "settings-accounts-notifications-focus-global", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(
                    () => SetSelectedAccountFocusNotificationModeAsync(NotificationAccountPolicy.UseGlobal),
                    "Use global account Focus notifications");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-notifications-focus-priority", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(
                    () => SetSelectedAccountFocusNotificationModeAsync(NotificationAccountPolicy.PriorityOnly),
                    "Use priority-only account Focus notifications");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-notifications-focus-quiet", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(
                    () => SetSelectedAccountFocusNotificationModeAsync(NotificationAccountPolicy.Quiet),
                    "Quiet account notifications during Focus");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-notifications-global", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(
                    () => SetSelectedAccountNotificationModeAsync(NotificationAccountPolicy.UseGlobal),
                    "Use global account notifications");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-notifications-priority", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(
                    () => SetSelectedAccountNotificationModeAsync(NotificationAccountPolicy.PriorityOnly),
                    "Use priority-only account notifications");
                return true;
            }

            if (string.Equals(actionId, "settings-accounts-notifications-quiet", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(
                    () => SetSelectedAccountNotificationModeAsync(NotificationAccountPolicy.Quiet),
                    "Quiet account notifications");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsGeneralAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsGeneralSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-general-use-system-interface-language", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanChangeInterfaceLanguage || !UseSystemInterfaceLanguageCommand.CanExecute(null)) return false;
                UseSystemInterfaceLanguageCommand.Execute(null);
                return true;
            }
            if (string.Equals(actionId, "settings-general-use-original-english-interface-language", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanChangeInterfaceLanguage || !UseEnglishInterfaceLanguageCommand.CanExecute(null)) return false;
                UseEnglishInterfaceLanguageCommand.Execute(null);
                return true;
            }
            if (string.Equals(actionId, "settings-general-use-system-theme", StringComparison.OrdinalIgnoreCase))
            {
                UseSystemTheme();
                StatusText = ShellLocalization["appearance.theme.system.name"].Text;
                return true;
            }

            if (string.Equals(actionId, "settings-general-use-light-theme", StringComparison.OrdinalIgnoreCase))
            {
                UseLightTheme();
                StatusText = ShellLocalization["appearance.theme.light.name"].Text;
                return true;
            }

            if (string.Equals(actionId, "settings-general-use-dark-theme", StringComparison.OrdinalIgnoreCase))
            {
                UseDarkTheme();
                StatusText = ShellLocalization["appearance.theme.dark.name"].Text;
                return true;
            }

            if (string.Equals(actionId, "settings-general-toggle-reduced-motion", StringComparison.OrdinalIgnoreCase))
            {
                IsReducedMotionEnabled = !IsReducedMotionEnabled;
                StatusText = IsReducedMotionEnabled ? ShellLocalization["appearance.motion.on.status"].Text : ShellLocalization["appearance.motion.off.status"].Text;
                return true;
            }

            if (string.Equals(actionId, "settings-general-toggle-high-contrast", StringComparison.OrdinalIgnoreCase))
            {
                IsHighContrastEnabled = !IsHighContrastEnabled;
                StatusText = IsHighContrastEnabled ? ShellLocalization["appearance.contrast.on.status"].Text : ShellLocalization["appearance.contrast.off.status"].Text;
                return true;
            }

            if (string.Equals(actionId, "settings-general-reset-appearance", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetAppearanceSettingsAsync, ShellLocalization["appearance.reset.name"].Text);
                return true;
            }

            if (string.Equals(actionId, "settings-general-reset-workspace-layout", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetShellLayoutSettingsAsync, ShellLocalization["workspace.reset.name"].Text);
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsViewingAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsViewingSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-viewing-density-comfortable", StringComparison.OrdinalIgnoreCase))
            {
                UseComfortableDensity();
                StatusText = "Comfortable density";
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-density-compact", StringComparison.OrdinalIgnoreCase))
            {
                UseCompactDensity();
                StatusText = "Compact density";
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-density-high", StringComparison.OrdinalIgnoreCase))
            {
                UseHighDensity();
                StatusText = "High density";
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-preview-none", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(HideMessagePreviewsAsync, "Hide message previews");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-preview-one-line", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseOnePreviewLineAsync, "Use one preview line");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-preview-two-lines", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseTwoPreviewLinesAsync, "Use two preview lines");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-preview-three-lines", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseThreePreviewLinesAsync, "Use three preview lines");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-group-conversations", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseConversationGroupingAsync, "Group conversations");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-show-every-message", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseIndividualMessagesAsync, "Show every message");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-keep-unread", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(KeepUnreadUntilManualAsync, "Keep unread until manual");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-mark-opened-read", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(MarkOpenedMessagesReadAsync, "Mark opened messages read");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-reader-header-compact", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseCompactReaderHeaderAsync, "Use compact reader header");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-reader-header-standard", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseStandardReaderHeaderAsync, "Use standard reader header");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-reader-header-detailed", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseDetailedReaderHeaderAsync, "Use detailed reader header");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-use-smart-addresses", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseSmartAddressesAsync, "Use smart contact names");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-show-raw-addresses", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ShowRawAddressesAsync, "Show raw email addresses");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-use-unread-emphasis", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseUnreadEmphasisAsync, "Use bold unread rows");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-use-quiet-unread", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(UseQuietUnreadRowsAsync, "Use quiet unread rows");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-show-reader-summary", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ShowReaderSummaryPreviewAsync, "Show reader summary preview");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-hide-reader-summary", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(HideReaderSummaryPreviewAsync, "Hide reader summary preview");
                return true;
            }

            if (string.Equals(actionId, "settings-viewing-reset", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetViewingSettingsAsync, "Reset viewing settings");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsMailAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsMailSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-mail-save-reminder-defaults", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveMailReminderDefaultsAsync, "Save reminder defaults");
                return true;
            }

            if (string.Equals(actionId, "settings-mail-reset-reminder-defaults", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetMailReminderDefaultsAsync, "Reset reminder defaults");
                return true;
            }

            if (string.Equals(actionId, "settings-mail-refresh-reminders", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(RefreshMailRemindersAsync, "Refresh reminders");
                return true;
            }

            if (string.Equals(actionId, "settings-mail-complete-selected-reminder", StringComparison.OrdinalIgnoreCase))
            {
                var observedReminder = SelectedMailReminder;
                QueueNativeMailAction(
                    () => CompleteObservedReminderAsync(observedReminder),
                    "Complete selected reminder");
                return true;
            }

            if (string.Equals(actionId, "settings-mail-new-label-category", StringComparison.OrdinalIgnoreCase))
            {
                StartNewLabelCategory();
                return true;
            }

            if (string.Equals(actionId, "settings-mail-save-label-category", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveLabelCategoryAsync, "Save label/category");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsComposingAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsComposingSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-composing-save-identity", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveIdentitySettingsAsync, "Save identity settings");
                return true;
            }

            if (string.Equals(actionId, "settings-composing-insert-signature", StringComparison.OrdinalIgnoreCase))
            {
                InsertSignature();
                return true;
            }

            if (string.Equals(actionId, "settings-composing-save-template", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveComposerTemplateAsync, "Save composer template");
                return true;
            }

            if (string.Equals(actionId, "settings-composing-insert-template", StringComparison.OrdinalIgnoreCase))
            {
                InsertComposerTemplate();
                return true;
            }

            if (string.Equals(actionId, "settings-composing-delete-template", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(DeleteComposerTemplateAsync, "Delete composer template");
                return true;
            }

            if (string.Equals(actionId, "settings-composing-toggle-vacation", StringComparison.OrdinalIgnoreCase))
            {
                VacationReplyEnabled = !VacationReplyEnabled;
                VacationReplyStatus = VacationReplyEnabled
                    ? "Draft-only vacation reply enabled. Save settings before preparing drafts."
                    : "Draft-only vacation reply disabled. Save settings to keep this preference.";
                StatusText = VacationReplyEnabled ? "Vacation reply enabled" : "Vacation reply disabled";
                NotifySettingsOverviewChanged();
                return true;
            }

            if (string.Equals(actionId, "settings-composing-save-vacation", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveVacationReplySettingsAsync, "Save vacation reply settings");
                return true;
            }

            if (string.Equals(actionId, "settings-composing-reset-vacation", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetVacationReplySettingsAsync, "Reset vacation reply settings");
                return true;
            }

            if (string.Equals(actionId, "settings-composing-prepare-vacation-draft", StringComparison.OrdinalIgnoreCase))
            {
                PrepareVacationReplyDraft();
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsRulesAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsRulesSection && !IsFirstRunOnboardingActive)
        {
            if (actionId == "settings-rules-original-load")
            { QueueNativeMailRulesAction(LoadOriginalMailRulesResultsCoreAsync, "Load original Rules results"); return true; }
            if (actionId == "settings-rules-original-next" || actionId == "settings-rules-original-previous")
            { MoveOriginalRulesResultSelection(actionId.EndsWith("next", StringComparison.Ordinal) ? 1 : -1); return true; }
            if (actionId.StartsWith("settings-rules-original-review:", StringComparison.Ordinal))
            {
                var display = actionId["settings-rules-original-review:".Length..];
                if (display != MailRulesOriginalResultDisplayStamp) return true;
                QueueNativeMailRulesAction(async () =>
                { if (display == MailRulesOriginalResultDisplayStamp) await ReviewSelectedOriginalMailRulesResultCoreAsync(requireNativeReadback: true); }, "Review original Rules result");
                return true;
            }
            if (actionId.StartsWith("settings-rules-original-ack:", StringComparison.Ordinal))
            { if (actionId["settings-rules-original-ack:".Length..] == MailRulesOriginalResultDisplayStamp) AcknowledgeOriginalRulesResult(); return true; }

            if(actionId.StartsWith("settings-rules-original-undo:",StringComparison.Ordinal))
            {
                var display=actionId["settings-rules-original-undo:".Length..];
                if(display!=MailRulesOriginalResultDisplayStamp || !CanUndoSelectedOriginalRulesMoves() ||
                    !Tapal.App.Diagnostics.MacNativeAccessibilityBridge.MatchesOriginalRulesResultReadback(
                        MailRulesOriginalResultListText,MailRulesOriginalResultDetails,display))return true;
                QueueNativeMailRulesAction(()=>Task.CompletedTask,"Undo original Rules moves",admittedApply:true,
                    captureOwnedCore:CaptureOriginalRulesUndoNativeAction);
                return true;
            }

            var heldActionSeparator = actionId.IndexOf(':');
            var heldActionBase = heldActionSeparator < 0 ? actionId : actionId[..heldActionSeparator];
            if (heldActionBase.StartsWith("settings-rules-", StringComparison.OrdinalIgnoreCase) &&
                heldActionBase.EndsWith("-held", StringComparison.OrdinalIgnoreCase))
            {
                var canonicalHeldAction = heldActionBase is "settings-rules-review-create-held" or
                    "settings-rules-cancel-create-held" or "settings-rules-confirm-create-held" or
                    "settings-rules-review-copy-held" or "settings-rules-cancel-copy-held" or
                    "settings-rules-confirm-copy-held" or
                    "settings-rules-review-rebase-held" or "settings-rules-cancel-rebase-held" or
                    "settings-rules-confirm-rebase-held" or
                    "settings-rules-review-discard-held" or "settings-rules-cancel-discard-held" or
                    "settings-rules-confirm-discard-held";
                if (!canonicalHeldAction || heldActionSeparator < 0 ||
                    !TryConsumeNativeHeldMailRuleActionToken(actionId[(heldActionSeparator + 1)..]))
                {
                    MailRuleStatus = "This native preserved-draft choice expired. Review the current held draft again.";
                    return true;
                }
                actionId = heldActionBase;
            }

            if (heldMailRuleEditor is not null &&
                (actionId.StartsWith("settings-rules-name:", StringComparison.Ordinal) ||
                 actionId.StartsWith("settings-rules-pattern:", StringComparison.Ordinal) ||
                 string.Equals(actionId, "settings-rules-toggle-enabled", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(actionId, "settings-rules-new", StringComparison.OrdinalIgnoreCase)))
            {
                MailRuleStatus = "A preserved rule draft is held for review; this editor change was not accepted.";
                StatusText = "Mail rule draft held for review";
                return true;
            }
            if (actionId.StartsWith("settings-rules-name:", StringComparison.Ordinal))
            {
                MailRuleName = actionId["settings-rules-name:".Length..];
                MailRuleStatus = string.IsNullOrWhiteSpace(MailRuleName)
                    ? "Name the rule before saving it."
                    : "Rule name updated.";
                StatusText = string.IsNullOrWhiteSpace(MailRuleName)
                    ? "Rule name cleared"
                    : "Rule name updated";
                return true;
            }

            if (actionId.StartsWith("settings-rules-pattern:", StringComparison.Ordinal))
            {
                MailRulePattern = actionId["settings-rules-pattern:".Length..];
                MailRuleStatus = string.IsNullOrWhiteSpace(MailRulePattern)
                    ? "Add match text before saving the rule."
                    : "Rule match text updated.";
                StatusText = string.IsNullOrWhiteSpace(MailRulePattern)
                    ? "Rule match text cleared"
                    : "Rule match text updated";
                return true;
            }

            if (string.Equals(actionId, "settings-rules-new", StringComparison.OrdinalIgnoreCase))
            {
                if (TryNewMailRule()) StatusText = "New rule draft";
                return true;
            }

            if (string.Equals(actionId, "settings-rules-toggle-enabled", StringComparison.OrdinalIgnoreCase))
            {
                MailRuleIsEnabled = !MailRuleIsEnabled;
                MailRuleStatus = MailRuleIsEnabled
                    ? "Rule enabled. Preview it before applying."
                    : "Rule disabled. It will not affect preview or apply results.";
                StatusText = MailRuleIsEnabled ? "Rule enabled" : "Rule disabled";
                return true;
            }

            if (string.Equals(actionId, "settings-rules-save", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.Save,
                    original => SaveMailRuleCoreAsync(original), "Save rule");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-review-create-held", StringComparison.Ordinal))
            {
                RequestCreateHeldMailRuleAsNew();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-cancel-create-held", StringComparison.Ordinal))
            {
                CancelCreateHeldMailRuleAsNew();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-confirm-create-held", StringComparison.Ordinal))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.CreateHeldAsNew,
                    original => CreateHeldMailRuleAsNewCoreAsync(original), "Create preserved rule as new");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-review-copy-held", StringComparison.Ordinal))
            {
                RequestCopyHeldMailRuleAsNew();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-cancel-copy-held", StringComparison.Ordinal))
            {
                CancelCopyHeldMailRuleAsNew();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-confirm-copy-held", StringComparison.Ordinal))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.CopyHeldAsNew,
                    original => CopyHeldMailRuleAsNewCoreAsync(original), "Copy preserved rule as new");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-review-rebase-held", StringComparison.Ordinal))
            {
                RequestRebaseHeldMailRule();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-cancel-rebase-held", StringComparison.Ordinal))
            {
                CancelRebaseHeldMailRule();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-confirm-rebase-held", StringComparison.Ordinal))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.RebaseHeld,
                    original => RebaseHeldMailRuleCoreAsync(original), "Update preserved saved rule");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-review-discard-held", StringComparison.Ordinal))
            {
                RequestDiscardHeldMailRuleEditorDraft();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-cancel-discard-held", StringComparison.Ordinal))
            {
                CancelDiscardHeldMailRuleEditorDraft();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-confirm-discard-held", StringComparison.Ordinal))
            {
                ConfirmDiscardHeldMailRuleEditorDraft();
                return true;
            }

            if (string.Equals(actionId, "settings-rules-delete", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.Delete,
                    original => DeleteMailRuleCoreAsync(original), "Delete selected rule");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-preview", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesAction(PreviewMailRulesCoreAsync, "Preview rules");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-dry-run", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesAction(DryRunMailRulesCoreAsync, "Dry run rules");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-apply", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.Apply,
                    _ => ApplyMailRulesCoreAsync(), "Apply rules", admittedApply: true);
                return true;
            }

            if (string.Equals(actionId, "settings-rules-export", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesAction(ExportMailRulesCoreAsync, "Export rules");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-import", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.Import,
                    original => ImportMailRulesCoreAsync(original), "Import rules");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-move-up", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.MoveUp,
                    original => MoveSelectedMailRuleAsync(-1, original), "Move rule up");
                return true;
            }

            if (string.Equals(actionId, "settings-rules-move-down", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation.MoveDown,
                    original => MoveSelectedMailRuleAsync(1, original), "Move rule down");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsSafetyAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsSafetySection && !IsFirstRunOnboardingActive)
        {
            if (actionId.StartsWith("settings-safety-notification-email:", StringComparison.Ordinal))
            {
                SenderNotificationEmail = actionId["settings-safety-notification-email:".Length..];
                SenderNotificationStatus = string.IsNullOrWhiteSpace(SenderNotificationEmail)
                    ? "Enter a sender email address before saving an interruption."
                    : "Sender interruption email updated.";
                StatusText = string.IsNullOrWhiteSpace(SenderNotificationEmail)
                    ? "Sender interruption email cleared"
                    : "Sender interruption email updated";
                NotifyMailSafetyChanged();
                return true;
            }

            if (actionId.StartsWith("settings-safety-notification-note:", StringComparison.Ordinal))
            {
                SenderNotificationNote = actionId["settings-safety-notification-note:".Length..];
                SenderNotificationStatus = string.IsNullOrWhiteSpace(SenderNotificationNote)
                    ? "Sender interruption note cleared. Saving is still allowed when the email is valid."
                    : "Sender interruption note updated.";
                StatusText = string.IsNullOrWhiteSpace(SenderNotificationNote)
                    ? "Sender interruption note cleared"
                    : "Sender interruption note updated";
                NotifyMailSafetyChanged();
                return true;
            }

            if (string.Equals(actionId, "settings-safety-notification-always", StringComparison.OrdinalIgnoreCase))
            {
                SelectedSenderNotificationMode = NotificationSenderPolicy.AlwaysAlert;
                SenderNotificationStatus = "Always Alert selected. Account and Focus policy still apply.";
                StatusText = "Always Alert selected";
                return true;
            }

            if (string.Equals(actionId, "settings-safety-notification-quiet", StringComparison.OrdinalIgnoreCase))
            {
                SelectedSenderNotificationMode = NotificationSenderPolicy.Quiet;
                SenderNotificationStatus = "Quiet selected. Ordinary new-mail alerts from this sender stay in Tapal.";
                StatusText = "Quiet sender selected";
                return true;
            }

            if (string.Equals(actionId, "settings-safety-notification-save", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveSenderNotificationPreferenceAsync, "Save sender interruption");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-notification-remove", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(RemoveSelectedSenderNotificationPreferenceAsync, "Remove sender interruption");
                return true;
            }

            if (actionId.StartsWith("settings-safety-sender-email:", StringComparison.Ordinal))
            {
                SenderPreferenceEmail = actionId["settings-safety-sender-email:".Length..];
                SenderPreferenceStatus = string.IsNullOrWhiteSpace(SenderPreferenceEmail)
                    ? "Enter a sender email address before saving a safety preference."
                    : "Sender email updated.";
                StatusText = string.IsNullOrWhiteSpace(SenderPreferenceEmail)
                    ? "Sender email cleared"
                    : "Sender email updated";
                NotifyMailSafetyChanged();
                return true;
            }

            if (actionId.StartsWith("settings-safety-sender-note:", StringComparison.Ordinal))
            {
                SenderPreferenceNote = actionId["settings-safety-sender-note:".Length..];
                SenderPreferenceStatus = string.IsNullOrWhiteSpace(SenderPreferenceNote)
                    ? "Sender note cleared. Saving is still allowed when the email is valid."
                    : "Sender note updated.";
                StatusText = string.IsNullOrWhiteSpace(SenderPreferenceNote)
                    ? "Sender note cleared"
                    : "Sender note updated";
                NotifyMailSafetyChanged();
                return true;
            }

            if (string.Equals(actionId, "settings-safety-use-blocked-sender", StringComparison.OrdinalIgnoreCase))
            {
                SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
                SenderPreferenceStatus = "Sender will be saved as blocked. Current mail moves only after Apply Blocked and confirmation.";
                StatusText = "Blocked sender selected";
                NotifyMailSafetyChanged();
                return true;
            }

            if (string.Equals(actionId, "settings-safety-use-safe-sender", StringComparison.OrdinalIgnoreCase))
            {
                SelectedSenderPreferenceKind = SenderPreferenceKind.Safe;
                SenderPreferenceStatus = "Sender will be saved as safe. Safe senders are avoided by cleanup suggestions.";
                StatusText = "Safe sender selected";
                NotifyMailSafetyChanged();
                return true;
            }

            if (string.Equals(actionId, "settings-safety-save-sender", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(SaveSenderPreferenceAsync, "Save sender safety preference");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-remove-selected-sender", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(RemoveSelectedSenderPreferenceAsync, "Remove sender safety preference");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-clear-sender-trust", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ClearSenderPreferencesAsync, "Clear saved sender trust");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-clear-sender-interruptions", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ClearSenderNotificationPreferencesAsync, "Clear sender interruptions");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-clear-contact-merge-learning", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ClearContactMergeLearningAsync, "Clear contact merge learning");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-apply-blocked-senders", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ApplyBlockedSendersAsync, "Apply blocked senders");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-confirm-blocked-cleanup", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsBlockedSenderApplyConfirmationOpen)
                {
                    StatusText = "Blocked sender cleanup is not open";
                    return false;
                }

                QueueNativeMailAction(ConfirmApplyBlockedSendersAsync, "Confirm blocked sender cleanup");
                return true;
            }

            if (string.Equals(actionId, "settings-safety-cancel-blocked-cleanup", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsBlockedSenderApplyConfirmationOpen)
                {
                    StatusText = "Blocked sender cleanup is not open";
                    return false;
                }

                CancelApplyBlockedSenders();
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsNotificationsAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsNotificationsSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-notifications-badge-needs-attention", StringComparison.OrdinalIgnoreCase))
            {
                UseNeedsAttentionBadge();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-badge-priority-unread", StringComparison.OrdinalIgnoreCase))
            {
                UsePriorityUnreadBadge();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-badge-all-unread", StringComparison.OrdinalIgnoreCase))
            {
                UseAllUnreadBadge();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-badge-needs-response", StringComparison.OrdinalIgnoreCase))
            {
                UseNeedsResponseBadge();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-badge-off", StringComparison.OrdinalIgnoreCase))
            {
                UseOffBadge();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-privacy-private", StringComparison.OrdinalIgnoreCase))
            {
                UsePrivateNotificationPrivacy();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-privacy-sender-only", StringComparison.OrdinalIgnoreCase))
            {
                UseSenderOnlyNotificationPrivacy();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-privacy-sender-subject", StringComparison.OrdinalIgnoreCase))
            {
                UseSenderSubjectNotificationPrivacy();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-focus-normal", StringComparison.OrdinalIgnoreCase))
            {
                UseNormalNotificationFocus();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-focus-deep-work", StringComparison.OrdinalIgnoreCase))
            {
                UseDeepWorkNotificationFocus();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-focus-after-hours", StringComparison.OrdinalIgnoreCase))
            {
                UseAfterHoursNotificationFocus();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-toggle-quiet-hours", StringComparison.OrdinalIgnoreCase))
            {
                var effectAtStart = notificationEditorEffectRevision;
                var editor = checked(notificationEditorIntentRevision + 1);
                var soundAtStart = notificationSoundIntentRevision;
                var previewAtStart = notificationEditorPreviewRevision;
                var receiptAtStart = notificationSettingsReceiptRevision;
                var loadAtStart = notificationEditorLoadRevision;
                var enabled = !NotificationQuietHoursEnabled;
                NotificationQuietHoursEnabled = enabled;
                if (!OwnsNotificationEditor(editor) ||
                    effectAtStart != notificationEditorEffectRevision ||
                    soundAtStart != notificationSoundIntentRevision ||
                    previewAtStart != notificationEditorPreviewRevision ||
                    receiptAtStart != notificationSettingsReceiptRevision ||
                    loadAtStart != notificationEditorLoadRevision) return true;
                var preview = checked(++notificationEditorPreviewRevision);
                var owner = CaptureNotificationEditorPresentation();
                bool OwnsAction() => preview == notificationEditorPreviewRevision &&
                    OwnsNotificationEditorPresentation(owner);
                IsNotificationSettingsPreviewOpen = true;
                if (!OwnsAction()) return true;
                NotificationSettingsPreviewStatus = NotificationsSettingsQuietHoursStatus;
                if (!OwnsAction()) return true;
                SetStatusText(enabled ? "Quiet hours preview on" : "Quiet hours preview off",
                    _ => OwnsAction());
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-refresh-permission", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(RefreshNotificationPermissionAsync, "Refresh device notification permission");
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-request-permission", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanRequestNotificationPermission)
                {
                    StatusText = "Device notification permission cannot be requested from the current state";
                    return false;
                }

                QueueNativeMailAction(RequestNotificationPermissionAsync, "Enable device notifications");
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-test-delivery", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanSendTestNotification)
                {
                    StatusText = "A test notification requires device notification permission";
                    return false;
                }

                QueueNativeMailAction(SendTestNotificationAsync, "Send test notification");
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-preview", StringComparison.OrdinalIgnoreCase))
            {
                PreviewNotificationSettings();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-apply", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ApplyNotificationSettingsAsync, "Apply notification settings");
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-cancel-preview", StringComparison.OrdinalIgnoreCase))
            {
                CancelNotificationSettingsPreview();
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-reset", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetNotificationSettingsAsync, "Reset notification settings");
                return true;
            }

            if (string.Equals(actionId, "settings-notifications-reset-daily-brief-learning", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ResetDailyBriefLearningAsync, "Reset Daily Brief learning");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsCleanupAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsCleanupSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-cleanup-scan-all-mail", StringComparison.OrdinalIgnoreCase))
            {
                if (IsCleaningAssistantScanRunning)
                {
                    StatusText = "Cleaning scan already running";
                    return false;
                }

                QueueNativeCleanAction(RefreshCleaningAssistantAsync, "Scan all mail from Cleanup settings");
                return true;
            }

            if (string.Equals(actionId, "settings-cleanup-cancel-scan", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanCancelCleaningAssistantScan())
                {
                    return false;
                }

                CancelCleaningAssistantScan();
                return true;
            }

            if (string.Equals(actionId, "settings-cleanup-open-workspace", StringComparison.OrdinalIgnoreCase))
            {
                OpenCleaningWorkspace();
                StatusText = "Cleaning Assistant workspace";
                return true;
            }

            if (string.Equals(actionId, "settings-cleanup-clear-preferences", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeCleanAction(ClearCleaningPreferencesAsync, "Clear Cleaning Assistant preferences");
                return true;
            }

            if (string.Equals(actionId, "settings-cleanup-pause-latest-replay", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsCleaningReplayPauseAvailable)
                {
                    StatusText = "No Cleaning Assistant replay to pause";
                    return false;
                }

                QueueNativeCleaningReplayAction(PauseLatestCleaningBatchReplayAsync, "Pause latest cleanup replay");
                return true;
            }

            if (string.Equals(actionId, "settings-cleanup-resume-latest-replay", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsCleaningReplayResumeAvailable)
                {
                    StatusText = "No paused Cleaning Assistant replay to resume";
                    return false;
                }

                QueueNativeCleaningReplayAction(ResumeLatestCleaningBatchReplayAsync, "Resume latest cleanup replay");
                return true;
            }

            if (string.Equals(actionId, "settings-cleanup-cancel-latest-replay", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsCleaningReplayCancellationAvailable)
                {
                    StatusText = "No Cleaning Assistant replay to cancel";
                    return false;
                }

                QueueNativeCleaningReplayAction(CancelLatestCleaningBatchReplayAsync, "Cancel latest cleanup replay");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsAgentsAction(string actionId)
    {
        if (IsSettingsSection && IsSettingsAgentsSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "settings-agents-create-access", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(CreateMcpClientAsync, "Create helper access");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-show-manual-entry", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(ShowMcpManualEntryAsync, "Show manual helper entry");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-hide-manual-entry", StringComparison.OrdinalIgnoreCase))
            {
                HideMcpManualEntry();
                return true;
            }

            if (actionId.StartsWith("settings-agents-choice-", StringComparison.Ordinal))
                return MacNativeAccessibilityBridge.TryRunCapturedMcpChoice(this, actionId);

            // Retire raw semantic identifiers: they carry no exact published
            // row/collection/action witness and cannot select a later snapshot.
            if (actionId.StartsWith("settings-agents-client-page-", StringComparison.OrdinalIgnoreCase) ||
                actionId.StartsWith("settings-agents-select-", StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.Equals(actionId, "settings-agents-start-mcp", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(StartMcpLoopbackAsync, "Allow local helpers");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-stop-mcp", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(StopMcpLoopbackAsync, "Pause local helpers");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-preview-app-changes", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(PreviewMcpConnectionsAsync, "Preview helper app changes");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-configure-apps", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(InstallMcpConnectionsAsync, "Configure helper apps");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-rollback-app-configs", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeAgentAction(RollbackMcpConnectionsAsync, "Restore helper app configs");
                return true;
            }

            if (string.Equals(actionId, "settings-agents-clear-access-pass", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasMcpOneTimeToken)
                {
                    StatusText = "No access pass to clear";
                    return false;
                }

                ClearMcpOneTimeToken();
                return true;
            }

            if (string.Equals(actionId, "settings-agents-revoke-client", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasSelectedMcpClient)
                {
                    StatusText = "No helper app selected";
                    return false;
                }

                QueueNativeAgentAction(RevokeMcpClientAsync, "Revoke helper app access");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsDiagnosticsAction(string actionId, NativeOnboardingReviewInput? scoped = null)
    {
        bool Current() => scoped is null ? !IsFirstRunOnboardingActive :
            IsCurrentNativeOnboardingReviewInput(scoped) && scoped.Mode == 2 &&
            IsNativeOnboardingReviewActionAllowed(2, actionId);
        void QueueOriginal(Func<Task> action, string label)
        {
            if (scoped is null) QueueNativeDiagnosticsAction(action, label);
            else QueueOnboardingLocalReviewNativeAction(scoped, _ => action(), label);
        }
        if (IsSettingsSection && IsSettingsDiagnosticsSection && Current())
        {
            if (TryRunMboxPolicyNativeAction(actionId, scoped)) return true;
            if (string.Equals(actionId, "settings-diagnostics-load-more-backlog", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasMoreSyncBacklogItems) return false;
                return QueueNativePublicBacklogAction(
                    "Load more pending mail work",
                    PublicBacklogTaskKind.NativeLoadMore);
            }
            if (string.Equals(actionId, "settings-diagnostics-refresh-backlog", StringComparison.OrdinalIgnoreCase))
            {
                return QueueNativePublicBacklogAction(
                    "Refresh pending mail work",
                    PublicBacklogTaskKind.NativeRefresh);
            }

            if (string.Equals(actionId, "settings-diagnostics-cancel-selected-replay", StringComparison.OrdinalIgnoreCase))
            {
                if (SelectedSyncBacklogItem is null)
                {
                    SyncBacklogSummary = "Select pending mail work before cancelling it.";
                    StatusText = "Select pending work first";
                    return false;
                }

                QueueNativeDiagnosticsAction(CancelSelectedQueuedOperationAsync, "Cancel selected mail work");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-request-reviewed-retry", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanRetrySelectedSyncBacklogItem)
                {
                    StatusText = "No reviewed mail work selected";
                    return false;
                }

                RequestReviewedOperationRetry();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-cancel-reviewed-retry", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsReviewedOperationRetryConfirmationOpen)
                {
                    return false;
                }

                CancelReviewedOperationRetry();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-confirm-reviewed-retry", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsReviewedOperationRetryConfirmationOpen || !CanRetrySelectedSyncBacklogItem)
                {
                    return false;
                }

                QueueNativeDiagnosticsAction(ConfirmReviewedOperationRetryAsync, "Retry reviewed mail work");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-export-bundle", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeDiagnosticsAction(ExportDiagnosticsBundleAsync, "Export redacted support bundle");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-stop-import", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanCancelMailImport)
                {
                    return false;
                }

                if (!Current()) return false;
                CancelMailImport();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-request-import-rollback", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanRequestMailImportRollback || IsMailImportRollbackConfirmationOpen)
                {
                    return false;
                }

                if (!Current()) return false;
                RequestMailImportRollback();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-cancel-import-rollback", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsMailImportRollbackConfirmationOpen)
                {
                    return false;
                }

                if (!Current()) return false;
                CancelMailImportRollback();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-confirm-import-rollback", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanConfirmMailImportRollback)
                {
                    return false;
                }

                QueueOriginal(ConfirmMailImportRollbackAsync, "Rollback local import");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-choose-import-file", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current()) return false;
                ChooseMailImportFile();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-choose-import-folder", StringComparison.OrdinalIgnoreCase))
            {
                if (!Current()) return false;
                ChooseMailImportFolder();
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-import-eml", StringComparison.OrdinalIgnoreCase))
            {
                QueueOriginal(ImportEmlMessagesAsync, "Import EML files");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-import-mbox", StringComparison.OrdinalIgnoreCase))
            {
                QueueOriginal(ImportMboxMessagesAsync, "Import MBOX mailbox");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-import-vcard", StringComparison.OrdinalIgnoreCase))
            {
                QueueOriginal(ImportVCardContactsAsync, "Import vCard contacts");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-import-apple-mail", StringComparison.OrdinalIgnoreCase))
            {
                QueueOriginal(ImportAppleMailLibraryAsync, "Import Apple Mail library");
                return true;
            }

            if (string.Equals(actionId, "settings-diagnostics-import-thunderbird", StringComparison.OrdinalIgnoreCase))
            {
                QueueOriginal(ImportThunderbirdProfileAsync, "Import Thunderbird profile");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsSectionOpenAction(string actionId)
    {
        if (IsSettingsSection && !IsFirstRunOnboardingActive &&
            actionId.StartsWith("settings-open-", StringComparison.OrdinalIgnoreCase))
        {
            var requestedSection = actionId["settings-open-".Length..];
            ShowSettingsSection(requestedSection);
            return true;
        }

        return null;
    }

}
