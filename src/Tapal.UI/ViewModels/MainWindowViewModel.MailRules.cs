using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Shared by visible/keyboard commands and direct native accessibility routes.
    // This is an outer user-action gate; it does not replace the rules-file,
    // selected-account writer, or SQL admission gates.
    private readonly SemaphoreSlim mailRulesActionGate = new(1, 1);
    // A reload is published only if no newer reload request has started.
    private readonly SemaphoreSlim mailRulesLoadCommitGate = new(1, 1);
    private long mailRulesLoadGeneration;

    private bool TryBeginMailRulesAction()
    {
        if (!AllowsAppEffect(TapalAppEffect.Automation)) return false;
        // The native route reserves this before its own queue, so a second
        // native Apply cannot wait behind an older request and run later.
        if (mailRulesActionGate.Wait(0)) return true;
        ReportMailRulesActionBusy();
        return false;
    }

    private void ReportMailRulesActionBusy()
    {
        if (!HasActiveMailRulesApplyOperation())
            MailRuleStatus = "A mail action is in progress. Wait for it to finish before retrying the rule action.";
        StatusText = "Mail-rule action held; another mail action is in progress";
        AddAudit("TAPAL", "Mail rule action held", "Another mail action in progress");
    }

    private async Task RunMailRulesActionAsync(
        Func<Task> action, bool admittedApply = false,
        Func<MailRulesApplyOperationLease, Func<Task>>? captureOwnedApply = null,
        MailRulesEditorOriginalAction? originalAction = null)
    {
        if (originalAction is not null && !OwnsMailRulesEditorOriginalEntry(originalAction))
        { originalAction.ObserveBeforeBodyRefusal(); return; }
        if (!TryBeginMailRulesAction())
        { originalAction?.ObserveBeforeBodyRefusal(); return; }
        if (captureOwnedApply is null)
        {
            try
            {
                using var applyOperation = admittedApply ? BeginMailRulesApplyOperation() : null;
                if (originalAction is null) await action();
                else await RunMailRulesEditorOriginalCoreAsync(originalAction, action);
            }
            finally { mailRulesActionGate.Release(); }
            return;
        }
        MailRulesApplyOperationLease? originalOperation = null; Exception? first = null;
        try
        {
            if (!admittedApply)
                throw new InvalidOperationException("Original Rules capture requires an admitted Apply owner.");
            originalOperation = BeginMailRulesApplyOperation();
            // Pure once-only capture under this exact existing lease precedes
            // every status callback and document await. No Stage/second owner.
            var ownedCore = captureOwnedApply(originalOperation) ??
                throw new InvalidOperationException("Original Rules capture did not return its owned core.");
            if (originalAction is null) await ownedCore();
            else await RunMailRulesEditorOriginalCoreAsync(originalAction, ownedCore);
        }
        catch (Exception error) { first = error; }
        finally
        {
            try { originalOperation?.Dispose(); } catch (Exception error) { first ??= error; }
            try { mailRulesActionGate.Release(); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private Task LoadMailRulesAsync(CancellationToken cancellationToken,
        MailRulesEditorOriginalAction? originalAction = null) =>
        LoadMailRulesGenerationAsync(Interlocked.Increment(ref mailRulesLoadGeneration), cancellationToken,
            originalAction: originalAction);

    private Task LoadMailRulesGenerationAsync(
        long generation, CancellationToken cancellationToken,
        long consumedEditorThroughRevision = 0, bool preserveConsumedOnFailure = false,
        MailRulesEditorOriginalAction? originalAction = null) =>
        TrackMailRulesEditorOriginalLoad(generation, cancellationToken,
            consumedEditorThroughRevision, preserveConsumedOnFailure, originalAction);

    private async Task LoadMailRulesGenerationOriginalCoreAsync(
        long generation, CancellationToken cancellationToken,
        long consumedEditorThroughRevision, bool preserveConsumedOnFailure,
        MailRulesEditorOriginalLoad original)
    {
        try
        {
            original.ReadInvocationEntered = true;
            Task<MailRuleMutationSnapshot?> actualReadTask;
            try
            {
                actualReadTask = mailRuleService.ReadMutationSnapshotAsync(cancellationToken, original.Settlement);
                original.ReadInvocationReturned = true;
            }
            catch (Exception error)
            {
                // Preserve a synchronous admission/producer-entry failure
                // before the existing filtered fallback may handle it.
                original.ReadInvocationFailure ??= error;
                throw;
            }
            original.RetainOriginalReadTask(actualReadTask);
            MailRuleMutationSnapshot? snapshot;
            try { snapshot = await actualReadTask; }
            catch (Exception error) { original.ReadTaskFailure ??= error; throw; }
            original.ObserveOriginalReadReturn(snapshot);
            var rules = MailRuleService.Normalize(snapshot?.Rules ?? []);
            await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
            try
            {
                if (generation != Volatile.Read(ref mailRulesLoadGeneration)) return;
                cancellationToken.ThrowIfCancellationRequested();
                if (disposed || startupLifetimeCancellation.IsCancellationRequested) return;
                var editorToPreserve = EditorIntentToPreserve(consumedEditorThroughRevision);
                var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent();
                loadedMailRuleSnapshot = snapshot;
                loadedMailRuleSnapshotKnown = true;
                mailRuleEditorExplicitNewDraft = false;
                MailRules.Clear();
                foreach (var rule in rules)
                {
                    MailRules.Add(new MailRuleViewModel(rule, () => ShellLocalization));
                }

                if (editorToPreserve is null)
                    _ = ProjectMailRulesEditorSelection(MailRules.FirstOrDefault(), rulesProjectionCurrent);
                else
                    ReconcileMailRuleEditorAfterLoad(editorToPreserve, rulesProjectionCurrent);
                MailRuleStatus = heldMailRuleEditor is not null
                    ? "Saved rules refreshed; a newer editor draft is held for review."
                    : editorToPreserve is not null
                        ? "Saved rules refreshed; your unsaved draft remains in the editor."
                        : rules.Count == 0
                            ? "No mail rules yet. Create one, preview it, then apply."
                            : $"{rules.Count} mail rule(s) loaded.";
            }
            finally
            {
                mailRulesLoadCommitGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
            try
            {
                if (generation == Volatile.Read(ref mailRulesLoadGeneration) &&
                    !disposed && !startupLifetimeCancellation.IsCancellationRequested)
                {
                    var editorToPreserve = EditorIntentToPreserve(0, preserveConsumedForReview: preserveConsumedOnFailure);
                    var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent();
                    loadedMailRuleSnapshot = null;
                    loadedMailRuleSnapshotKnown = false;
                    mailRuleEditorExplicitNewDraft = false;
                    MailRules.Clear();
                    _ = ProjectMailRulesEditorSelection(null, rulesProjectionCurrent);
                    ReconcileMailRuleEditorAfterLoad(editorToPreserve, rulesProjectionCurrent);
                    MailRulePreview.Clear();
                    MailRulePreviewSummary = "The local rules load was interrupted. Reload rules before previewing them.";
                    MailRuleStatus = "The local rules load was interrupted. Reload rules before previewing, dry-running, or exporting them.";
                }
            }
            finally
            {
                mailRulesLoadCommitGate.Release();
            }

            throw;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
            try
            {
                if (generation != Volatile.Read(ref mailRulesLoadGeneration) ||
                    disposed || startupLifetimeCancellation.IsCancellationRequested) return;
                var editorToPreserve = EditorIntentToPreserve(0, preserveConsumedForReview: preserveConsumedOnFailure);
                var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent();
                loadedMailRuleSnapshot = null;
                loadedMailRuleSnapshotKnown = false;
                mailRuleEditorExplicitNewDraft = false;
                MailRules.Clear();
                _ = ProjectMailRulesEditorSelection(null, rulesProjectionCurrent);
                ReconcileMailRuleEditorAfterLoad(editorToPreserve, rulesProjectionCurrent);
                MailRuleStatus =
                    "Private mail rules could not be authenticated. The original file was retained until secure storage is restored.";
                AddAudit("TAPAL", "Mail rules held", exception.GetType().Name);
            }
            finally
            {
                mailRulesLoadCommitGate.Release();
            }
        }
    }

    private readonly record struct MailRulesProposalBase(MailRuleMutationSnapshot? Snapshot, long Generation);

    private readonly record struct MailRulesSaveOutcome(
        bool Saved, long ReloadGeneration, long EditorActionRevision = 0);

    private MailRulesProposalBase? TryCaptureMailRulesProposalBase()
    {
        // A user intent is held while a reload is publishing, never queued
        // to be rebuilt silently against a later rules document.
        if (!mailRulesLoadCommitGate.Wait(0))
        {
            MailRuleStatus = "The local rules are refreshing. Review them and retry this edit.";
            return null;
        }
        try
        {
            if (disposed || startupLifetimeCancellation.IsCancellationRequested) return null;
            if (!loadedMailRuleSnapshotKnown)
            {
                MailRuleStatus = "Reload the local rules before editing them.";
                return null;
            }

            return new(loadedMailRuleSnapshot, Volatile.Read(ref mailRulesLoadGeneration));
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }
    }

    private async Task<MailRulesSaveOutcome> SaveAndReloadMailRulesAsync(
        MailRulesProposalBase proposalBase,
        IReadOnlyList<MailRuleDefinition> rules,
        IReadOnlyList<string> touchedRuleIds,
        CancellationToken cancellationToken,
        long editorActionRevision = 0, MailRulesEditorOriginalAction? originalAction = null,
        string? originalGeneratedRuleId = null)
    {
        await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
        try
        {
            if (disposed || startupLifetimeCancellation.IsCancellationRequested)
                return new(false, 0);
            if (!loadedMailRuleSnapshotKnown ||
                proposalBase.Generation != Volatile.Read(ref mailRulesLoadGeneration) ||
                !ReferenceEquals(proposalBase.Snapshot, loadedMailRuleSnapshot))
            {
                MailRuleStatus = "The local rules changed while preparing this edit. Review the latest rules and retry.";
                StatusText = "Mail rule change held";
                AddAudit("TAPAL", "Mail rule change held", "Proposal snapshot superseded before write");
                return new(false, 0);
            }
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }

        if (originalAction is not null && !OwnsMailRulesEditorOriginalEntry(originalAction))
            return new(false, 0);
        var mutationGeneration = proposalBase.Generation;
        var mutationSnapshot = proposalBase.Snapshot;
        bool saved = false;
        try
        {
            if (originalAction is null)
                saved = await mailRuleService.TrySaveUserMutationAsync(
                    mutationSnapshot, rules, touchedRuleIds, cancellationToken);
            else
            {
                // Retain the same immutable request passed to the real lower
                // owner, before invocation and any admission callbacks.
                var proposedAtEntry = MailRulesEditorDescriptionCopies.Rules(rules);
                var touchedAtEntry = Array.AsReadOnly(touchedRuleIds.ToArray());
                var expectedDescription = mutationSnapshot is { } expected
                    ? new MailRulesDocumentDescription(MailRulesDocumentDescriptionKind.DocumentReturned,
                        expected.Generation, expected.Fingerprint, MailRulesEditorDescriptionCopies.Rules(expected.Rules))
                    : new MailRulesDocumentDescription(MailRulesDocumentDescriptionKind.MissingReturned, null, null, null);
                Exception? firstPublicationFailure = null;
                try
                {
                    originalAction.RetainPublicationRequest(mutationSnapshot, expectedDescription,
                        proposedAtEntry, touchedAtEntry, originalGeneratedRuleId);
                    PreflightMailRulesEditorProspectiveInput(CaptureMailRulesEditorUnfinishedInput());
                    originalAction.ObservePublicationEntry();
                    var actual = mailRuleService.TrySaveUserMutationObservedAsync(
                        mutationSnapshot, proposedAtEntry, touchedAtEntry, cancellationToken,
                        originalAction.OriginalDocumentSettlement!);
                    try { originalAction.RetainPublicationTask(actual); }
                    catch (Exception error)
                    {
                        firstPublicationFailure ??= error;
                        originalAction.ObserveRetirementObservationFailure(error);
                    }
                    // A bookkeeping failure cannot skip the already-created
                    // original lower Task or borrow a later read as its result.
                    try
                    {
                        saved = await actual;
                        originalAction.ObservePublicationReturn(saved);
                    }
                    catch (Exception error)
                    {
                        firstPublicationFailure ??= error;
                        originalAction.ObservePublicationFailure(error);
                    }
                    if (firstPublicationFailure is not null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstPublicationFailure).Throw();
                }
                catch (Exception error)
                {
                    firstPublicationFailure ??= error;
                    originalAction.ObservePublicationFailure(error);
                    throw;
                }
                finally
                {
                    try { originalAction.ObserveManagedDocumentRetirement(); }
                    catch (Exception error)
                    {
                        originalAction.ObserveRetirementObservationFailure(error);
                        if (firstPublicationFailure is null) throw;
                    }
                }
            }
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            // Reserve a recovery reload only if the failed mutation still owns
            // the view it started from. A newer reload must keep its snapshot.
            var recoveryGeneration = unchecked(mutationGeneration + 1);
            var ownsRecovery = Interlocked.CompareExchange(
                ref mailRulesLoadGeneration, recoveryGeneration, mutationGeneration) == mutationGeneration;
            if (ownsRecovery)
            {
                await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
                try
                {
                    if (recoveryGeneration == Volatile.Read(ref mailRulesLoadGeneration) &&
                        !disposed && !startupLifetimeCancellation.IsCancellationRequested)
                    {
                        var editorToPreserve = EditorIntentToPreserve(0);
                        var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent();
                        loadedMailRuleSnapshot = null;
                        loadedMailRuleSnapshotKnown = false;
                        mailRuleEditorExplicitNewDraft = false;
                        MailRules.Clear();
                        _ = ProjectMailRulesEditorSelection(null, rulesProjectionCurrent);
                        ReconcileMailRuleEditorAfterLoad(editorToPreserve, rulesProjectionCurrent);
                        MailRulePreview.Clear();
                        MailRulePreviewSummary = "The mail-rule change could not be confirmed. Reload rules before previewing them.";
                    }
                }
                finally
                {
                    mailRulesLoadCommitGate.Release();
                }

                try { await LoadMailRulesGenerationAsync(recoveryGeneration, CancellationToken.None,
                    originalAction: originalAction); }
                catch (Exception) { /* Keep the original uncertain write failure. */ }
            }

            await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
            try
            {
                if (ownsRecovery && recoveryGeneration == Volatile.Read(ref mailRulesLoadGeneration) &&
                    !disposed && !startupLifetimeCancellation.IsCancellationRequested)
                {
                    MailRuleStatus = "The mail-rule change could not be confirmed. It may have been saved; review the current rules before retrying.";
                    StatusText = "Mail rule change unconfirmed";
                }
            }
            finally
            {
                mailRulesLoadCommitGate.Release();
            }

            if (!disposed && !startupLifetimeCancellation.IsCancellationRequested)
                AddAudit("TAPAL", "Mail rule change unconfirmed", exception.GetType().Name);
            return new(false, 0);
        }

        // A confirmed action settles only the editor revision it admitted.
        // Later user edits retain larger revisions and survive this reload.
        if (saved && editorActionRevision > consumedMailRuleEditorRevision)
            consumedMailRuleEditorRevision = editorActionRevision;
        var reloadGeneration = Interlocked.Increment(ref mailRulesLoadGeneration);
        try { await LoadMailRulesGenerationAsync(
            reloadGeneration, cancellationToken, saved ? editorActionRevision : 0,
            preserveConsumedOnFailure: saved && editorActionRevision > 0, originalAction: originalAction); }
        catch (Exception exception)
        {
            await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
            try
            {
                if (reloadGeneration == Volatile.Read(ref mailRulesLoadGeneration) &&
                    !disposed && !startupLifetimeCancellation.IsCancellationRequested)
                {
                    var editorToPreserve = EditorIntentToPreserve(0, preserveConsumedForReview: saved && editorActionRevision > 0);
                    var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent();
                    loadedMailRuleSnapshot = null;
                    loadedMailRuleSnapshotKnown = false;
                    mailRuleEditorExplicitNewDraft = false;
                    MailRules.Clear();
                    _ = ProjectMailRulesEditorSelection(null, rulesProjectionCurrent);
                    ReconcileMailRuleEditorAfterLoad(editorToPreserve, rulesProjectionCurrent);
                    MailRulePreview.Clear();
                    MailRulePreviewSummary = "The local rules reload was interrupted. Reload before previewing the saved rules.";
                }
            }
            finally
            {
                mailRulesLoadCommitGate.Release();
            }

            if (!disposed && !startupLifetimeCancellation.IsCancellationRequested)
                AddAudit("TAPAL", "Mail rule reload unavailable", exception.GetType().Name);
        }

        await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
        try
        {
            // The persisted write result belongs to this caller, but an older
            // reload cannot classify or publish a newer reload's view state.
            if (reloadGeneration != Volatile.Read(ref mailRulesLoadGeneration) ||
                disposed || startupLifetimeCancellation.IsCancellationRequested)
                return new(saved, reloadGeneration, editorActionRevision);
            if (!saved)
            {
                MailRuleStatus = loadedMailRuleSnapshotKnown
                    ? "Mail rules changed in another operation. The latest rules were loaded; review and retry your edit."
                    : "Mail rules changed in another operation, but the latest rules could not be loaded. Reload before retrying.";
                StatusText = "Mail rule change held";
                return new(false, reloadGeneration, editorActionRevision);
            }
            if (!loadedMailRuleSnapshotKnown)
                MailRuleStatus = "The rule was saved, but the current rules list could not be reloaded. Reload before another edit.";
            return new(true, reloadGeneration, editorActionRevision);
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }
    }

    private async Task PublishSavedMailRulesViewAsync(
        MailRulesSaveOutcome outcome,
        Action<bool, Func<bool>> publish)
    {
        if (!outcome.Saved || outcome.ReloadGeneration == 0) return;
        await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
        try
        {
            if (outcome.ReloadGeneration != Volatile.Read(ref mailRulesLoadGeneration) ||
                disposed || startupLifetimeCancellation.IsCancellationRequested) return;
            if (heldMailRuleEditor is not null) return;
            if (lastUserMailRuleEditorIntent?.UserRevision >
                Math.Max(outcome.EditorActionRevision, consumedMailRuleEditorRevision))
            {
                MailRuleStatus = "Earlier rule action saved; a newer editor draft remains unsaved.";
                return;
            }
            var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent();
            if (rulesProjectionCurrent()) publish(loadedMailRuleSnapshotKnown, rulesProjectionCurrent);
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }
    }

    private static int NextPersistedMailRuleOrder(IReadOnlyList<MailRuleDefinition> rules)
    {
        if (rules.Count == 0) return 1;
        var last = Math.Max(0L, rules.Max(rule => (long)rule.Order));
        if (last >= int.MaxValue) throw new InvalidDataException("The persisted rule order cannot be extended safely.");
        return (int)(last + 1);
    }

    private async Task MoveSelectedMailRuleAsync(int direction, MailRulesEditorOriginalAction? originalAction = null)
    {
        var selectedRule = SelectedMailRule;
        if (selectedRule is null)
        {
            MailRuleStatus = "Select a rule before reordering it.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NeedsSelection);
            return;
        }

        var proposalBase = TryCaptureMailRulesProposalBase();
        if (proposalBase is null)
        {
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }
        if (!ReferenceEquals(SelectedMailRule, selectedRule))
        {
            MailRuleStatus = "The selected rule changed. Review the latest rules before reordering.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }
        var rules = MailRuleService.Normalize(proposalBase.Value.Snapshot?.Rules ?? [])
            .OrderBy(rule => rule.Order).ToList();
        var index = rules.FindIndex(rule => string.Equals(rule.Id, selectedRule.Id, StringComparison.Ordinal));
        var targetIndex = index + direction;
        if (index < 0 || targetIndex < 0 || targetIndex >= rules.Count)
        {
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }

        var selectedId = selectedRule.Id;
        var targetId = rules[targetIndex].Id;
        var persisted = proposalBase.Value.Snapshot?.Rules.ToArray() ?? [];
        // A two-row reorder must not silently normalize hidden legacy rows or
        // renumber unrelated rules. Hold ambiguous old order/identity instead.
        if (persisted.Any(rule => string.IsNullOrWhiteSpace(rule.Name)) ||
            persisted.Select(rule => rule.Order).Distinct().Count() != persisted.Length ||
            persisted.Any(rule => string.IsNullOrWhiteSpace(rule.Id)) ||
            persisted.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != persisted.Length)
        {
            MailRuleStatus = "The persisted rule order or identities are ambiguous. Resolve legacy rows before reordering.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }
        var sourcePosition = Array.FindIndex(persisted, rule => string.Equals(rule.Id, selectedId, StringComparison.Ordinal));
        var targetPosition = Array.FindIndex(persisted, rule => string.Equals(rule.Id, targetId, StringComparison.Ordinal));
        if (sourcePosition < 0 || targetPosition < 0)
        {
            MailRuleStatus = "The selected rule changed. Reload before reordering.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }
        var sourceOrder = persisted[sourcePosition].Order;
        var targetOrder = persisted[targetPosition].Order;
        persisted[sourcePosition] = persisted[sourcePosition] with { Order = targetOrder };
        persisted[targetPosition] = persisted[targetPosition] with { Order = sourceOrder };
        // Reorder publishes positions only. A genuinely edited draft remains
        // unconsumed; an unchanged selected-row observation may be settled.
        var outcome = await SaveAndReloadMailRulesAsync(
            proposalBase.Value,
            persisted,
            [selectedId, targetId],
            CancellationToken.None,
            UnchangedMailRuleEditorRevision(), originalAction);
        if (!outcome.Saved) return;
        RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.ReorderAcknowledged);

        await PublishSavedMailRulesViewAsync(outcome, (listKnown, current) =>
        {
            if (!listKnown)
            {
                AddAudit("User", "Mail rule reordered", "Rule list reload unavailable");
                return;
            }

            if (!ProjectMailRulesEditorSelection(MailRules.FirstOrDefault(rule => rule.Id == selectedId), current)) return;
            MailRuleStatus = "Rule order updated.";
        });
    }

    private int heldThunderbirdRulesForPreview;

    private async Task<IReadOnlyList<MailRulePreview>> BuildMailRulePreviewAsync(
        CancellationToken cancellationToken,
        IReadOnlyList<MailRuleDefinition>? sourceRules = null,
        IReadOnlyList<MailMessageSummary>? sourceMessages = null,
        IReadOnlyList<MailFolder>? sourceFolders = null,
        IReadOnlyList<MailLabel>? sourceLabels = null)
    {
        var folders = sourceFolders ?? await queryService.ListFoldersAsync(null, cancellationToken);
        var labels = sourceLabels ?? await queryService.ListLabelsAsync(null, cancellationToken);
        var rules = sourceRules?.ToArray() ?? MailRules.Select(rule => rule.Rule).ToArray();
        var activeRuns = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var accountId in rules
                     .Where(MailRuleService.RequiresThunderbirdImportRun)
                     .Select(rule => rule.MatchAccountId)
                     .OfType<string>()
                     .Distinct(StringComparer.Ordinal))
            activeRuns[accountId] = await localStore.ReadActiveThunderbirdImportRunAsync(accountId, cancellationToken);
        heldThunderbirdRulesForPreview = rules.Count(rule => rule.IsEnabled &&
            MailRuleService.RequiresThunderbirdImportRun(rule) &&
            !MailRuleService.HasCurrentThunderbirdImportRun(rule, activeRuns));
        var providerKinds = new Dictionary<string, MailProviderKind>(StringComparer.Ordinal);
        foreach (var account in Accounts)
        {
            if (Enum.TryParse<MailProviderKind>(account.Provider, ignoreCase: true, out var providerKind) &&
                Enum.IsDefined(providerKind))
                providerKinds[account.Id] = providerKind;
        }
        return mailRuleService.Preview(
            rules,
            sourceMessages ?? Messages.Select(message => message.Summary).ToArray(),
            folders.ToDictionary(folder => folder.Id, StringComparer.Ordinal),
            labels.ToDictionary(label => label.Id, StringComparer.Ordinal),
            activeRuns,
            providerKinds);
    }

    private void RenderMailRulePreview(IReadOnlyList<MailRulePreview> previews)
    {
        MailRulePreview.Clear();
        foreach (var preview in previews)
        {
            MailRulePreview.Add(new MailRulePreviewViewModel(preview));
        }

        MailRulePreviewSummary = DescribeMailRulePreview(previews, "Preview ready");
    }

    private string DescribeMailRulePreview(
        IReadOnlyList<MailRulePreview> previews,
        string prefix)
    {
        var held = heldThunderbirdRulesForPreview == 0 ? string.Empty :
            $" {heldThunderbirdRulesForPreview} imported rule(s) need source-generation review and were held.";
        if (previews.Count == 0)
        {
            return $"{prefix}: no eligible rules match the current message list. No mail changed.{held}";
        }

        var conflicts = previews.Count(preview => preview.HasConflict);
        var safe = previews.Count - conflicts;
        return $"{prefix}: {safe} safe action(s), {conflicts} conflict(s), no mail changed.{held}";
    }

    private static string DescribeMailRuleMatchField(MailRuleMatchField field) => field switch
    {
        MailRuleMatchField.From => "From",
        MailRuleMatchField.To => "To",
        MailRuleMatchField.Subject => "Subject",
        MailRuleMatchField.Preview => "Preview text",
        MailRuleMatchField.AnyText => "Any message text",
        MailRuleMatchField.ExactFutureListId => "Exact future mailing list",
        _ => field.ToString()
    };

    private static string DescribeMailRuleActionKind(MailRuleActionKind actionKind) => actionKind switch
    {
        MailRuleActionKind.MarkRead => "marks matching mail read",
        MailRuleActionKind.Flag => "flags matching mail",
        MailRuleActionKind.MoveToFolder => "moves matching mail",
        MailRuleActionKind.ApplyLabel => "applies a label/category",
        _ => actionKind.ToString()
    };

    private (string? Id, string? Name, string? ProviderPath, string? AccountId) RuleTarget()
    {
        if (SelectedMailRuleActionKind == MailRuleActionKind.MoveToFolder)
        {
            return (
                SelectedRuleMoveTarget?.FolderId,
                SelectedRuleMoveTarget?.Name,
                SelectedRuleMoveTarget?.ProviderPath,
                SelectedRuleMoveTarget?.AccountId);
        }

        if (SelectedMailRuleActionKind == MailRuleActionKind.ApplyLabel)
        {
            return (
                SelectedRuleLabelTarget?.Id,
                SelectedRuleLabelTarget?.Name,
                SelectedRuleLabelTarget?.ProviderPath,
                SelectedRuleLabelTarget?.AccountId);
        }

        return (null, null, null, null);
    }

}
