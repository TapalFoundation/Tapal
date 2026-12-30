using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record SpecialFolderPolicyDraft(
        AccountNodeViewModel Account, AccountSpecialFolderPolicySnapshot Expected,
        MailSpecialFolderViewPolicy Proposed);

    private bool specialFolderPolicyBusy;
    private bool specialFolderPolicyCleanupHeld;
    private Exception? specialFolderPolicyFailure;
    private readonly OperationAdmission specialFolderPolicyAdmission = new(1);
    private string specialFolderPolicyStatusKey = "mail.special-folders.intro";
    private SpecialFolderPolicyDraft? specialFolderPolicyDraft;
    private long specialFolderPolicyDraftRevision;

    private AccountSpecialFolderPolicySnapshot? SelectedSpecialFolderPolicy =>
        SelectedAccount is { IsUnified: false } account
            ? account.SpecialFolderPolicySnapshot : null;

    private bool OwnsSpecialFolderPolicyDraft(SpecialFolderPolicyDraft draft) =>
        !disposed && ReferenceEquals(SelectedAccount, draft.Account) &&
        Accounts.Contains(draft.Account) &&
        Equals(draft.Account.SpecialFolderPolicySnapshot, draft.Expected);

    private SpecialFolderPolicyDraft? CurrentSpecialFolderPolicyDraft =>
        specialFolderPolicyDraft is { } draft && OwnsSpecialFolderPolicyDraft(draft) ? draft : null;

    private MailSpecialFolderViewPolicy? SelectedSpecialFolderChoice =>
        CurrentSpecialFolderPolicyDraft?.Proposed ?? SelectedSpecialFolderPolicy?.Policy;

    public bool HasSelectedSpecialFolderPolicy => SelectedSpecialFolderPolicy is not null;
    public bool HasSelectedUninitializedSpecialFolderPolicy =>
        SelectedAccount is { IsUnified: false } && SelectedSpecialFolderPolicy is null;

    public bool CanEditSelectedSpecialFolderPolicy =>
        !disposed && !specialFolderPolicyBusy && !specialFolderPolicyCleanupHeld &&
        SelectedSpecialFolderPolicy is not null &&
        queryService is IAccountSpecialFolderPolicyStore;

    public bool ShowSelectedSentFolder =>
        SelectedSpecialFolderChoice?.ShowSentFolder == true;

    public bool ShowSelectedDraftsFolder =>
        SelectedSpecialFolderChoice?.ShowDraftsFolder == true;

    public bool IncludeSelectedJunkInAllMail =>
        SelectedSpecialFolderChoice?.IncludeJunkInAllMail == true;

    public bool IncludeSelectedTrashInAllMail =>
        SelectedSpecialFolderChoice?.IncludeTrashInAllMail == true;

    public bool CanResetSelectedSpecialFolderPolicy =>
        CanEditSelectedSpecialFolderPolicy && SelectedSpecialFolderPolicy is { } snapshot &&
        SelectedSpecialFolderChoice != (snapshot.NewInstallBaseline
            ? MailSpecialFolderViewPolicy.NewInstall
            : MailSpecialFolderViewPolicy.ExistingInstall);

    public bool HasSpecialFolderPolicyPreview => CurrentSpecialFolderPolicyDraft is not null;
    public bool CanApplySelectedSpecialFolderPolicy =>
        CanEditSelectedSpecialFolderPolicy && CurrentSpecialFolderPolicyDraft is not null;
    public bool CanCancelSelectedSpecialFolderPolicy =>
        !disposed && !specialFolderPolicyBusy && CurrentSpecialFolderPolicyDraft is not null;

    public string SpecialFolderPolicyPreviewNavigation => CurrentSpecialFolderPolicyDraft is { } draft
        ? string.Join(" ",
            ShellLocalization[draft.Proposed.ShowSentFolder
                ? "mail.special-folders.preview-sent-visible"
                : "mail.special-folders.preview-sent-hidden"].Text,
            ShellLocalization[draft.Proposed.ShowDraftsFolder
                ? "mail.special-folders.preview-drafts-visible"
                : "mail.special-folders.preview-drafts-hidden"].Text)
        : string.Empty;

    public string SpecialFolderPolicyPreviewAllMail => CurrentSpecialFolderPolicyDraft is { } draft
        ? string.Join(" ",
            ShellLocalization[draft.Proposed.IncludeJunkInAllMail
                ? "mail.special-folders.preview-junk-included"
                : "mail.special-folders.preview-junk-excluded"].Text,
            ShellLocalization[draft.Proposed.IncludeTrashInAllMail
                ? "mail.special-folders.preview-trash-included"
                : "mail.special-folders.preview-trash-excluded"].Text)
        : string.Empty;

    public string SpecialFolderPolicyStatus => ShellLocalization[specialFolderPolicyStatusKey].Text;

    private void NotifySelectedSpecialFolderPolicy() =>
        _ = NotifySelectedSpecialFolderPolicy(() => true);

    private bool NotifySelectedSpecialFolderPolicy(Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        if (specialFolderPolicyDraft is { } draft && !OwnsSpecialFolderPolicyDraft(draft))
        {
            specialFolderPolicyDraft = null;
            specialFolderPolicyDraftRevision = checked(specialFolderPolicyDraftRevision + 1);
            if (!specialFolderPolicyCleanupHeld)
                specialFolderPolicyStatusKey = "mail.special-folders.intro";
        }
        foreach (var name in new[]
        {
            nameof(HasSelectedSpecialFolderPolicy), nameof(HasSelectedUninitializedSpecialFolderPolicy),
            nameof(CanEditSelectedSpecialFolderPolicy), nameof(ShowSelectedSentFolder),
            nameof(ShowSelectedDraftsFolder), nameof(IncludeSelectedJunkInAllMail),
            nameof(IncludeSelectedTrashInAllMail), nameof(CanResetSelectedSpecialFolderPolicy),
            nameof(HasSpecialFolderPolicyPreview), nameof(CanApplySelectedSpecialFolderPolicy),
            nameof(CanCancelSelectedSpecialFolderPolicy), nameof(SpecialFolderPolicyPreviewNavigation),
            nameof(SpecialFolderPolicyPreviewAllMail), nameof(SpecialFolderPolicyStatus),
            nameof(AllMailScopePolicy)
        })
        {
            if (!stillOwns()) return false;
            OnPropertyChanged(name);
        }
        return stillOwns();
    }

    // A completed A save can leave B selected while A's busy flag was true.
    // Refresh only command availability in the same live actor; B's status,
    // staged choice and mail scope are never published by A's old task.
    private void NotifySpecialFolderPolicyAvailabilityAfterBusy(
        StatusPresentationActorBinding? originalActor)
    {
        if (disposed || !ReferenceEquals(statusPresentationActor, originalActor) ||
            originalActor is { IsCurrentActor: false }) return;
        var account = SelectedAccount;
        var accountSnapshot = account?.SpecialFolderPolicySnapshot;
        var accountStorage = selectedAccountStorageRevision;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var draftRevision = specialFolderPolicyDraftRevision;
        bool StillOwnsPresentation() => !disposed && !specialFolderPolicyBusy &&
            ReferenceEquals(statusPresentationActor, originalActor) &&
            (originalActor is null || originalActor.IsCurrentActor) &&
            ReferenceEquals(SelectedAccount, account) &&
            Equals(account?.SpecialFolderPolicySnapshot, accountSnapshot) &&
            selectedAccountStorageRevision == accountStorage &&
            selectedAccountSelectionIntentRevision == accountIntent &&
            specialFolderPolicyDraftRevision == draftRevision;
        foreach (var name in new[]
        {
            nameof(CanEditSelectedSpecialFolderPolicy), nameof(CanResetSelectedSpecialFolderPolicy),
            nameof(CanApplySelectedSpecialFolderPolicy), nameof(CanCancelSelectedSpecialFolderPolicy)
        })
        {
            if (!StillOwnsPresentation()) return;
            OnPropertyChanged(name);
            if (!StillOwnsPresentation()) return;
        }
    }

    // Equal account selections are still new intent. Clear the old draft before
    // notifying so a reentrant callback may create, but cannot lose, a newer one.
    private bool ClearSpecialFolderPolicyDraftForAccountIntent(
        SpecialFolderPolicyDraft expectedDraft, Func<bool> stillOwns)
    {
        // The continuation can synchronously stage a newer draft. Its result
        // does not lend authority to clear anything but the captured draft.
        if (!stillOwns() || !ReferenceEquals(specialFolderPolicyDraft, expectedDraft))
            return false;
        specialFolderPolicyDraft = null;
        var revision = specialFolderPolicyDraftRevision = checked(specialFolderPolicyDraftRevision + 1);
        if (!specialFolderPolicyCleanupHeld)
            specialFolderPolicyStatusKey = "mail.special-folders.intro";
        bool OwnsClearedDraft()
        {
            if (revision != specialFolderPolicyDraftRevision || specialFolderPolicyDraft is not null ||
                !stillOwns()) return false;
            return revision == specialFolderPolicyDraftRevision && specialFolderPolicyDraft is null;
        }
        return NotifySelectedSpecialFolderPolicy(OwnsClearedDraft);
    }

    [RelayCommand]
    private Task ToggleSpecialFolderPolicyAsync(string? choice)
    {
        if (!CanEditSelectedSpecialFolderPolicy ||
            statusPresentationActor is { IsCurrentActor: false } ||
            SelectedAccount is not { IsUnified: false } account ||
            SelectedSpecialFolderPolicy is not { } snapshot ||
            SelectedSpecialFolderChoice is not { } current) return Task.CompletedTask;
        var proposed = choice switch
        {
            "sent" => current with { ShowSentFolder = !current.ShowSentFolder },
            "drafts" => current with { ShowDraftsFolder = !current.ShowDraftsFolder },
            "junk" => current with { IncludeJunkInAllMail = !current.IncludeJunkInAllMail },
            "trash" => current with { IncludeTrashInAllMail = !current.IncludeTrashInAllMail },
            _ => current
        };
        if (proposed != current) StageSpecialFolderPolicy(account, snapshot, proposed);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task ResetSpecialFolderPolicyAsync()
    {
        if (!CanResetSelectedSpecialFolderPolicy ||
            statusPresentationActor is { IsCurrentActor: false } ||
            SelectedAccount is not { IsUnified: false } account ||
            SelectedSpecialFolderPolicy is not { } snapshot) return Task.CompletedTask;
        var baseline = snapshot.NewInstallBaseline
            ? MailSpecialFolderViewPolicy.NewInstall
            : MailSpecialFolderViewPolicy.ExistingInstall;
        StageSpecialFolderPolicy(account, snapshot, baseline);
        return Task.CompletedTask;
    }

    private void StageSpecialFolderPolicy(
        AccountNodeViewModel account, AccountSpecialFolderPolicySnapshot expected,
        MailSpecialFolderViewPolicy proposed)
    {
        var originalActor = statusPresentationActor;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var installed = proposed == expected.Policy ? null : new SpecialFolderPolicyDraft(account, expected, proposed);
        specialFolderPolicyDraft = installed;
        var revision = specialFolderPolicyDraftRevision = checked(specialFolderPolicyDraftRevision + 1);
        specialFolderPolicyStatusKey = specialFolderPolicyDraft is null
            ? "mail.special-folders.intro" : "mail.special-folders.review";
        bool OwnsStage() => !disposed &&
            ReferenceEquals(statusPresentationActor, originalActor) &&
            (originalActor is null || originalActor.IsCurrentActor) &&
            accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(SelectedAccount, account) && Accounts.Contains(account) &&
            Equals(account.SpecialFolderPolicySnapshot, expected) &&
            revision == specialFolderPolicyDraftRevision &&
            ReferenceEquals(specialFolderPolicyDraft, installed);
        _ = NotifySelectedSpecialFolderPolicy(OwnsStage);
    }

    [RelayCommand]
    private Task ApplySpecialFolderPolicyAsync()
    {
        var draft = CurrentSpecialFolderPolicyDraft;
        return !CanApplySelectedSpecialFolderPolicy ||
            statusPresentationActor is { IsCurrentActor: false } || draft is null
            ? Task.CompletedTask : SaveSpecialFolderPolicyAsync(draft);
    }

    [RelayCommand]
    private void CancelSpecialFolderPolicy()
    {
        var draft = CurrentSpecialFolderPolicyDraft;
        if (!CanCancelSelectedSpecialFolderPolicy || draft is null ||
            statusPresentationActor is { IsCurrentActor: false }) return;
        var originalActor = statusPresentationActor;
        var accountIntent = selectedAccountSelectionIntentRevision;
        specialFolderPolicyDraft = null;
        var revision = specialFolderPolicyDraftRevision = checked(specialFolderPolicyDraftRevision + 1);
        specialFolderPolicyStatusKey = specialFolderPolicyCleanupHeld
            ? "mail.special-folders.action-held" : "mail.special-folders.discarded";
        bool OwnsCancel() => !disposed &&
            ReferenceEquals(statusPresentationActor, originalActor) &&
            (originalActor is null || originalActor.IsCurrentActor) &&
            accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(SelectedAccount, draft.Account) && Accounts.Contains(draft.Account) &&
            Equals(draft.Account.SpecialFolderPolicySnapshot, draft.Expected) &&
            revision == specialFolderPolicyDraftRevision && specialFolderPolicyDraft is null;
        _ = NotifySelectedSpecialFolderPolicy(OwnsCancel);
    }

    private Task SaveSpecialFolderPolicyAsync(SpecialFolderPolicyDraft draft)
    {
        var expected = draft.Expected;
        // A command can be invoked without its visual IsEnabled binding.
        if (disposed || specialFolderPolicyCleanupHeld || specialFolderPolicyBusy ||
            statusPresentationActor is { IsCurrentActor: false } ||
            queryService is not IAccountSpecialFolderPolicyStore ||
            SelectedAccount is not { IsUnified: false } account ||
            !ReferenceEquals(account, draft.Account) ||
            !ReferenceEquals(CurrentSpecialFolderPolicyDraft, draft) ||
            !Equals(account.SpecialFolderPolicySnapshot, expected)) return Task.CompletedTask;

        OperationAdmission.Reservation reservation;
        lock (backgroundOwnedWorkGate)
        {
            if (disposed || backgroundOwnedWorkClosed ||
                !specialFolderPolicyAdmission.TryReserve(out reservation!))
                return Task.CompletedTask;
        }

        var accountIntent = selectedAccountSelectionIntentRevision;
        var originalActor = statusPresentationActor;
        var folder = SelectedFolder;
        var folderIntent = selectedFolderSelectionIntentRevision;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunBoundAsync();
        reservation.Bind(actual);
        start.TrySetResult();
        return actual;

        async Task RunBoundAsync()
        {
            await start.Task;
            await InvokeBackgroundOwnedUiTaskAsync(() => SaveSpecialFolderPolicyCoreAsync(
                draft, account, accountIntent, folder, folderIntent, originalActor));
        }
    }

    private async Task SaveSpecialFolderPolicyCoreAsync(
        SpecialFolderPolicyDraft draft,
        AccountNodeViewModel account, long accountIntent, FolderNodeViewModel? folder,
        long folderIntent, StatusPresentationActorBinding? originalActor)
    {
        var expected = draft.Expected;
        var proposed = draft.Proposed;
        bool OwnsOriginalView() => !disposed &&
            ReferenceEquals(statusPresentationActor, originalActor) &&
            (originalActor is null || originalActor.IsCurrentActor) &&
            accountIntent == selectedAccountSelectionIntentRevision &&
            folderIntent == selectedFolderSelectionIntentRevision &&
            ReferenceEquals(SelectedAccount, account) &&
            ReferenceEquals(SelectedFolder, folder) && Accounts.Contains(account);
        bool OwnsDraftForWrite() => OwnsOriginalView() &&
            Equals(account.SpecialFolderPolicySnapshot, expected) &&
            ReferenceEquals(CurrentSpecialFolderPolicyDraft, draft);
        if (specialFolderPolicyBusy || specialFolderPolicyCleanupHeld ||
            !OwnsDraftForWrite() ||
            queryService is not IAccountSpecialFolderPolicyStore store) return;

        specialFolderPolicyBusy = true;
        var observation = new AccountSpecialFolderPolicyWriteObservation();
        AccountSpecialFolderPolicySnapshot? result = null;
        Exception? failure = null;
        var writeStarted = false;
        try
        {
            if (NotifySelectedSpecialFolderPolicy(OwnsDraftForWrite) && OwnsDraftForWrite())
            {
                await using var owner = await accountConfigurationStore.AcquireAccountSyncLeaseAsync(
                    expected.AccountId, CancellationToken.None);
                if (OwnsDraftForWrite())
                {
                    writeStarted = true;
                    result = await store.TrySaveAccountSpecialFolderPolicyAsync(
                        expected, proposed, observation, CancellationToken.None);
                }
            }
        }
        catch (Exception error)
        {
            failure = error;
            specialFolderPolicyFailure ??= error;
            specialFolderPolicyCleanupHeld = true;
        }
        finally
        {
            specialFolderPolicyBusy = false;
        }

        if (!writeStarted && failure is null)
        {
            if (OwnsOriginalView()) NotifySelectedSpecialFolderPolicy();
            else NotifySpecialFolderPolicyAvailabilityAfterBusy(originalActor);
            return;
        }
        var committed = observation.KnownCommittedSnapshot ?? result;
        if (ReferenceEquals(specialFolderPolicyDraft, draft))
        {
            specialFolderPolicyDraft = null;
            specialFolderPolicyDraftRevision = checked(specialFolderPolicyDraftRevision + 1);
        }
        if (committed is not null && Accounts.Contains(account))
            account.TrySetSpecialFolderPolicySnapshot(expected, committed);
        if (!OwnsOriginalView())
        {
            if (failure is not null)
            {
                specialFolderPolicyStatusKey = "mail.special-folders.action-held";
                if (!disposed && (originalActor is null || originalActor.IsCurrentActor))
                    NotifySelectedSpecialFolderPolicy();
            }
            else NotifySpecialFolderPolicyAvailabilityAfterBusy(originalActor);
            return;
        }

        specialFolderPolicyStatusKey = CurrentSpecialFolderPolicyDraft is not null
            ? "mail.special-folders.review" : committed is null
            ? failure is null
                ? "mail.special-folders.changed"
                : "mail.special-folders.unknown"
            : failure is null
                ? "mail.special-folders.saved"
                : "mail.special-folders.cleanup-held";
        NotifySelectedSpecialFolderPolicy();
        // A save changes the next entered scope, not the current verified
        // page. Refresh or a deliberate navigation captures the new cohort.
    }
}
