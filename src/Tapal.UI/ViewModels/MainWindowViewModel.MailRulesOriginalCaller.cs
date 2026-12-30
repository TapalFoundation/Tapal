using System.Runtime.ExceptionServices;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // This stage prepares private original source data under the existing Apply
    // lease. A complete v2 no-effect capture may use its separate history
    // producer; no preparation grants mail-effect, replay or Undo authority.
    private enum OriginalRulesPreparationState { PreparedDataOnly, HeldDataOnly, KnownNoEffectCapture, KnownOriginalEffect, UnconfirmedOriginalEffect }

    private sealed record OriginalRulesRowSource(
        MessageRowViewModel Row, MailMessageSummary ObservedSummary,
        long SummaryRevision, MailMessageSummary? Summary, RuleOriginalPreviewSummary? RawSummary,
        string? MessageIncarnationToken,
        AccountNodeViewModel? Account, int AccountMatchCount, bool IsLocalArchive,
        string? ProviderName, string? AccountIncarnationId,
        MailProviderKind? ProviderKind, string? HoldReason);

    private sealed record OriginalRulesCallerCapture(
        MailRulesApplyOperationLease Operation, string ExecutionId,
        StatusPresentationActorBinding? Actor,
        AccountNodeViewModel? Account, long AccountSetterRevision, long AccountIntent,
        FolderNodeViewModel? Folder, long FolderStorageRevision, long FolderIntent,
        long MailSourceRevision, long SearchIntent,
        long ViewGeneration, long LoadGeneration, long ContentGeneration,
        long ReaderGeneration, MailContentListReceipt? Page,
        VerifiedMailReaderReceipt? Reader, int OriginalRowCount,
        IReadOnlyList<OriginalRulesRowSource> Rows, string? HoldReason);

    private sealed record OriginalRulesResultCapacityPreflight(
        int CompleteGroupCount, int CompleteActionCount, int RequiredFactSlots,
        bool OperationSlotReserved, bool CompleteBudgetReservedDuringPreparation);

    private sealed record OriginalRulesPreparedGroup(
        OriginalRulesRowSource Source, IReadOnlyList<MailRulePreview> Preview,
        RuleApplyMessagePlan? Plan, RuleOriginalApplyHeldSource? HeldSource);

    private sealed record OriginalRulesPreparedMetadata(
        IReadOnlyList<AdmittedMailRule> SavedRules,
        IReadOnlyList<MailFolder> Folders, IReadOnlyList<MailLabel> Labels,
        IReadOnlyDictionary<string, string?> ActiveThunderbirdRuns);

    private sealed record OriginalRulesPreparedSource(
        OriginalRulesCallerCapture Caller, OriginalRulesPreparationState State,
        string? DocumentGeneration, string? DocumentFingerprint,
        QueueCreationIdentity? OriginalAccountIdentity,
        IReadOnlyList<OriginalRulesPreparedGroup> CompleteGroups,
        IReadOnlyList<RuleApplyMessagePlan> Plans,
        IReadOnlyList<RuleOriginalApplyHeldSource> HeldSources,
        RuleOriginalEncodedRoster? Roster, string Reason,
        OriginalRulesPreparedMetadata? Metadata = null, Exception? FirstFailure = null,
        OriginalRulesResultCapacityPreflight? CapacityPreflight = null,
        RuleOriginalEncodedPreviewCapture? CompletePreviewCapture = null,
        RuleOriginalPreviewCaptureResult? KnownPreviewCapture = null,
        RuleOriginalApplyResult? KnownOriginalEffect = null);

    // A single private source-stage observation with bounded copied summaries
    // and group arrays. Original row references can retain existing private text;
    // this is not a global memory deadline, committed result, durable marker,
    // acknowledged receipt or current Undo arm. CapacityPreflight is historical
    // once its encompassing Apply lease releases the no-effect reservation.
    private OriginalRulesPreparedSource? lastOriginalRulesPreparedSource;

    private bool OwnsOriginalRulesApplyLease(MailRulesApplyOperationLease operation)
    {
        lock (mailRulesApplyOperationGate)
            return !mailRulesApplyAdmissionClosed && !Volatile.Read(ref disposed) &&
                activeMailRulesApplyOperations.TryGetValue(operation.Id, out var active) &&
                ReferenceEquals(active, operation);
    }

    private OriginalRulesCallerCapture CaptureOriginalRulesCaller(
        MailRulesApplyOperationLease operation)
    {
        // This synchronous call must precede native admission announcements and
        // every rules/document await. No status or collection callback occurs here.
        var actor = statusPresentationActor;
        var page = mailContentListReceipt;
        // The existing typed receipt admits both VerifiedContent and
        // EmptySelection. Whole-list preparation never requires an opened row.
        var reader = CaptureCurrentVerifiedMailReader();
        var originalCount = Messages.Count;
        // Capture context before copying any row. The final comparison never
        // fills witnesses from a context reached after source copying.
        var captured = new OriginalRulesCallerCapture(operation, Guid.NewGuid().ToString("N"), actor,
            selectedAccount, selectedAccountSetterRevision, selectedAccountSelectionIntentRevision,
            selectedFolder, selectedFolderStorageRevision, selectedFolderSelectionIntentRevision,
            selectedMailboxSourceStorageRevision, mailSearchFieldIntentRevision,
            mailWorkspaceSession.ViewGeneration, mailWorkspaceSession.LoadGeneration,
            mailContentPresentationLeaseGate.Generation, mailWorkspaceSession.ReaderGeneration,
            page, reader, originalCount, Array.AsReadOnly(Array.Empty<OriginalRulesRowSource>()), null);
        var rows = new List<OriginalRulesRowSource>();
        string? held = null;
        if (!OwnsOriginalRulesApplyLease(operation) || actor?.IsCurrentActor != true ||
            Volatile.Read(ref startupShutdownRequested) || !MailLoading.IsReady ||
            !mailContentPresentationLeaseGate.CanRead(mailContentPresentationLeaseGate.Generation) ||
            mailWorkspaceSession.IsCurrentLoadCancellationRequested ||
            page is null || !OwnsMailContentListReceipt(page) || reader is null ||
            !OwnsVerifiedMailReaderReceipt(reader))
            held = "Original mailbox source is not released and Ready.";
        else if (originalCount > RuleOriginalExecutionCodec.MaximumGroups)
            held = "The complete original mailbox cohort exceeds the source bound.";
        else
        {
            var textCharacters = 0; var rawTextCharacters = 0;
            var identities = new HashSet<(string AccountId, string MessageId)>();
            // Capacity is reserved before any source copy or public callback.
            rows.Capacity = originalCount;
            for (var index = 0; index < originalCount; index++)
            {
                var row = Messages[index];
                var observed = row.Summary;
                var revision = row.SummaryRevision;
                string? rowHold = null;
                if (!identities.Add((observed.AccountId, observed.Id)))
                    rowHold = "Duplicate original account/message identity.";
                var accounts = Accounts.Where(candidate => !candidate.IsUnified &&
                    string.Equals(candidate.Id, observed.AccountId, StringComparison.Ordinal)).Take(2).ToArray();
                var account = accounts.Length == 1 ? accounts[0] : null;
                MailProviderKind? provider = account is not null &&
                    Enum.TryParse<MailProviderKind>(account.Provider, true, out var parsed) && Enum.IsDefined(parsed)
                    ? parsed : null;
                if (account is null || account.IsLocalArchive || !CanonicalOriginalRulesGeneration(account.AccountIncarnationId) ||
                    provider is null || !CanonicalOriginalRulesGeneration(observed.LocalIncarnationToken))
                    rowHold ??= "Original account/message lifetime is held or unverified.";
                var raw = CopyOriginalRulesRawSummary(observed, ref rawTextCharacters);
                if (raw is not null && (raw.From is null || raw.Subject is null || raw.BodyPreview is null ||
                    raw.To is null || raw.Cc is null || raw.To.Any(value => value is null) || raw.Cc.Any(value => value is null)))
                    rowHold ??= "The original finite summary has missing fields and is unsafe for Rule matching.";
                if (!TryCopyOriginalRulesSummary(observed, ref textCharacters, out var copied))
                {
                    // Retain this row's original reference/revision/identity and
                    // continue the complete bounded cohort. An unsafe summary is
                    // absent, never truncated into an eligible action or prefix.
                    rowHold ??= "Original summary exceeds its finite text/recipient bound.";
                }
                rows.Add(new(row, observed, revision, copied, raw, observed.LocalIncarnationToken, account,
                    accounts.Length, account?.IsLocalArchive ?? false, account?.Provider,
                    account?.AccountIncarnationId, provider, rowHold));
            }
        }
        captured = captured with { Rows = Array.AsReadOnly(rows.ToArray()), HoldReason = held };
        if (held is not null) return captured;
        if (!OwnsOriginalRulesCaller(captured))
            return captured with { HoldReason = "The original source changed during capture." };
        // Reserve one original result operation before an admitted native status
        // callback can reenter. The existing Apply lease retires this data-only
        // reservation even if the native runner is refused before its body starts.
        lock (mailRulesApplyOperationGate)
        {
            if (!OwnsOriginalRulesApplyLease(operation) || operation.OriginalPreparation is not null)
                return captured with { HoldReason = "The original Apply reservation is unavailable." };
            operation.OriginalPreparation = mailRulesApplyResultLedger.TryReserveOriginalPreparation(operation.Id);
        }
        return operation.OriginalPreparation is null
            ? captured with { HoldReason = "Whole original result history capacity is held; no prefix is prepared." }
            : captured;
    }

    private bool OwnsOriginalRulesCaller(OriginalRulesCallerCapture original)
    {
        if (original.HoldReason is not null || !OwnsOriginalRulesApplyLease(original.Operation) ||
            !ReferenceEquals(statusPresentationActor, original.Actor) || original.Actor?.IsCurrentActor != true ||
            Volatile.Read(ref startupShutdownRequested) || !MailLoading.IsReady ||
            mailWorkspaceSession.IsCurrentLoadCancellationRequested ||
            !ReferenceEquals(selectedAccount, original.Account) ||
            selectedAccountSetterRevision != original.AccountSetterRevision ||
            selectedAccountSelectionIntentRevision != original.AccountIntent ||
            !ReferenceEquals(selectedFolder, original.Folder) || selectedFolderStorageRevision != original.FolderStorageRevision ||
            selectedFolderSelectionIntentRevision != original.FolderIntent ||
            selectedMailboxSourceStorageRevision != original.MailSourceRevision || mailSearchFieldIntentRevision != original.SearchIntent ||
            mailWorkspaceSession.ViewGeneration != original.ViewGeneration || mailWorkspaceSession.LoadGeneration != original.LoadGeneration ||
            mailWorkspaceSession.ReaderGeneration != original.ReaderGeneration ||
            mailContentPresentationLeaseGate.Generation != original.ContentGeneration ||
            !mailContentPresentationLeaseGate.CanRead(original.ContentGeneration) ||
            !ReferenceEquals(mailContentListReceipt, original.Page) || original.Page is null || !OwnsMailContentListReceipt(original.Page) ||
            !ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), original.Reader) || original.Reader is null ||
            !OwnsVerifiedMailReaderReceipt(original.Reader) || Messages.Count != original.OriginalRowCount ||
            original.Rows.Count != original.OriginalRowCount) return false;
        for (var index = 0; index < original.Rows.Count; index++)
        {
            var source = original.Rows[index];
            if (!ReferenceEquals(Messages[index], source.Row) || source.Row.SummaryRevision != source.SummaryRevision ||
                !ReferenceEquals(source.Row.Summary, source.ObservedSummary) ||
                !string.Equals(source.Row.Summary.LocalIncarnationToken, source.MessageIncarnationToken, StringComparison.Ordinal))
                return false;
            // Mutable recipient arrays and account presentation objects must not
            // silently change the retained original source after its first copy.
            if (source.RawSummary is { } raw &&
                (!SameOriginalRulesRecipients(source.ObservedSummary.To, raw.To) ||
                 !SameOriginalRulesRecipients(source.ObservedSummary.Cc, raw.Cc))) return false;
            if (source.Summary is { } safeSummary &&
                (!SameOriginalRulesRecipients(source.ObservedSummary.To, safeSummary.To) ||
                 !SameOriginalRulesRecipients(source.ObservedSummary.Cc, safeSummary.Cc))) return false;
            var accounts = Accounts.Where(candidate => !candidate.IsUnified &&
                string.Equals(candidate.Id, source.ObservedSummary.AccountId, StringComparison.Ordinal)).Take(2).ToArray();
            if (accounts.Length != source.AccountMatchCount ||
                source.Account is not null && (accounts.Length != 1 ||
                    !ReferenceEquals(accounts[0], source.Account) ||
                    source.Account.IsLocalArchive != source.IsLocalArchive ||
                    !string.Equals(source.Account.Provider, source.ProviderName, StringComparison.Ordinal) ||
                    !string.Equals(source.Account.AccountIncarnationId, source.AccountIncarnationId, StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    private static bool CanonicalOriginalRulesGeneration(string? value) =>
        value is not null && Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);

    private static bool TryCopyOriginalRulesSummary(MailMessageSummary source, ref int text, out MailMessageSummary? copy)
    {
        copy = null;
        if (source.To is null || source.Cc is null || source.To.Count > RuleOriginalExecutionCodec.MaximumRecipientsPerList ||
            source.Cc.Count > RuleOriginalExecutionCodec.MaximumRecipientsPerList ||
            source.To.Any(value => value is null) || source.Cc.Any(value => value is null)) return false;
        var copiedText = text;
        var strings = new[] { source.Id, source.AccountId, source.FolderId, source.From, source.Subject,
            source.BodyPreview, source.ThreadId, source.ProviderMessageId, source.LocalIncarnationToken };
        foreach (var value in strings.Concat(source.To).Concat(source.Cc))
        {
            if (value is null) continue;
            if (value.Length > RuleOriginalExecutionCodec.MaximumTextCharacters || value.IndexOf('\0') >= 0 ||
                value.Length > RuleOriginalExecutionCodec.MaximumRosterTextCharacters - copiedText) return false;
            copiedText += value.Length;
        }
        // Recipients are copied before the first await; borrowed mutable arrays
        // never become the canonical original source. Evidence is not Rule input.
        copy = source with { To = Array.AsReadOnly(source.To.ToArray()), Cc = Array.AsReadOnly(source.Cc.ToArray()),
            MailingListEvidence = InboxMailingListEvidence.Unknown, CategoryEvidence = InboxCategoryEvidence.Unknown,
            FocusReason = null };
        text = copiedText;
        return true;
    }

    private static OriginalRulesPreparedSource HoldOriginalRulesPreparation(OriginalRulesCallerCapture caller, string reason)
    {
        // Even an unsupported mixed account, lifetime or unsafe summary is a
        // whole held cohort. Original row references/identities remain private;
        // no unsafe text is normalized into a canonical action or public status.
        var groups = caller.Rows.Select(source => new OriginalRulesPreparedGroup(source,
            Array.AsReadOnly(Array.Empty<MailRulePreview>()), null,
            new RuleOriginalApplyHeldSource(source.ObservedSummary.AccountId, source.ObservedSummary.Id,
                source.HoldReason ?? reason))).ToArray();
        return new(caller, OriginalRulesPreparationState.HeldDataOnly, null, null, null,
            Array.AsReadOnly(groups), Array.AsReadOnly(Array.Empty<RuleApplyMessagePlan>()),
            Array.AsReadOnly(groups.Select(group => group.HeldSource!).ToArray()), null, reason);
    }

    private async Task<bool> ProbeOriginalRulesCallerAsync(OriginalRulesCallerCapture caller)
    {
        var current = false;
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        { current = OwnsOriginalRulesCaller(caller); return true; }, CancellationToken.None);
        return current;
    }

    private void RetainOriginalRulesPreparedSource(OriginalRulesPreparedSource source)
    {
        // Callback-free private retention is independent of presentation. Close
        // can reject presentation without replacing or discarding the original.
        lock (mailRulesApplyOperationGate)
            if (activeMailRulesApplyOperations.TryGetValue(source.Caller.Operation.Id, out var active) &&
                ReferenceEquals(active, source.Caller.Operation) &&
                (lastOriginalRulesPreparedSource is null ||
                 lastOriginalRulesPreparedSource.Caller.Operation.Id <= source.Caller.Operation.Id))
                lastOriginalRulesPreparedSource = source;
    }

    private async Task RunOriginalMailRulesCallerStageAsync()
    {
        if (!TryBeginMailRulesAction()) return;
        try
        {
            using var operation = BeginMailRulesApplyOperation();
            var original = CaptureOriginalRulesCaller(operation);
            await PrepareOriginalMailRulesCallerCoreAsync(operation, original);
        }
        finally { mailRulesActionGate.Release(); }
    }

    private async Task PrepareOriginalMailRulesCallerCoreAsync(
        MailRulesApplyOperationLease operation, OriginalRulesCallerCapture original)
    {
        // The same encompassing Apply stays retained through real capture
        // producer/document retirement and exact ordinary result publication.
        Exception? first = null; OriginalRulesPreparedSource? source = null;
        try { source = await PrepareOriginalRulesCallerAsync(operation, original); RetainOriginalRulesPreparedSource(source); }
        catch (Exception error) { first = error; }
        var captured = mailRulesApplyResultLedger.GetOriginalCaptureSlot(operation.Id);
        if (captured is not null)
        {
            try { _ = await PublishOriginalRulesCaptureResultAsync(original, captured); }
            catch (Exception error) { first ??= error; }
        }
        else if (source is not null)
        {
            try { RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.ApplyAdmissionHeld,
                heldCount: source.Caller.OriginalRowCount, reviewRequired: true); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task<OriginalRulesPreparedSource> PrepareOriginalRulesCallerAsync(
        MailRulesApplyOperationLease operation, OriginalRulesCallerCapture original,
        OriginalRulesEffectContext? effectContext = null, MailRulesEditorOriginalAction? unfinished = null)
    {
        if (!ReferenceEquals(original.Operation, operation) || !OwnsOriginalRulesCaller(original))
            return HoldOriginalRulesPreparation(original, original.HoldReason ?? "The original caller is no longer current.");
        if (original.Rows.Any(source => source.RawSummary is null))
            return HoldOriginalRulesPreparation(original,
                "The original raw cohort is incomplete or exceeds its finite representation; history remains unconfirmed.");
        var accountIds = original.Rows.Select(source => source.ObservedSummary.AccountId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (accountIds.Length != 1 || original.Rows.Any(source => source.Summary is null || source.HoldReason is not null))
            return await PrepareOriginalRulesWholeCaptureAsync(original, unfinished);
        MailRuleDocumentAdmission? document = null;
        IRetainedMailRuleDocumentOperation? documentOperation = null;
        IQueueCreationIdentityAdmission? accountWriter = null;
        IDisposable? accountOperation = null;
        Exception? firstFailure = null;
        OriginalRulesPreparedSource? result = null;
        try
        {
            // Actual private issuer reads stay joined in this existing Apply task.
            var observedDocument = await mailRuleService.ReadAdmissionSnapshotAsync(CancellationToken.None);
            if (observedDocument is null)
                return HoldOriginalRulesPreparation(original, "No original saved document is available.");
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "Original source changed after document observation.");
            var selected = await accountConfigurationStore.CaptureCurrentSelectionAsync(accountIds[0], CancellationToken.None);
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "Original source changed after account selection.");
            // Keep the existing document-before-account writer lock order. The
            // detached selected identity above does not retain an account writer.
            document = await mailRuleService.AcquireDocumentAdmissionAsync(observedDocument, CancellationToken.None);
            if (document is null)
                return HoldOriginalRulesPreparation(original, "The original document changed before retained preparation.");
            unfinished?.RetainOriginalPreparationDocument(document);
            documentOperation = ((IRetainedMailRuleDocumentIssuer)mailRuleService).RetainOperation(document);
            unfinished?.RetainOriginalPreparationDocumentOperation(documentOperation);
            // Sequential actual reads avoid losing an already-started sibling task
            // if another metadata admission/read faults. Both issuers stay retained.
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "Original source changed after document admission.");
            accountWriter = await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(selected, CancellationToken.None);
            unfinished?.RetainOriginalPreparationAccountWriter(accountWriter);
            accountOperation = ((IRetainedQueueCreationIdentityIssuer)accountConfigurationStore)
                .RetainOperation(accountWriter, accountIds[0]);
            unfinished?.RetainOriginalPreparationAccountOperation(accountOperation);
            if (accountWriter.Identity != selected.Identity)
                throw new InvalidOperationException("The original account writer no longer matches its detached selection.");
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "Original source changed after account writer admission.");
            if ((long)document.Snapshot.Rules.Count * original.Rows.Count > RuleOriginalExecutionCodec.MaximumActions)
                return HoldOriginalRulesPreparation(original, "The whole document/cohort preview exceeds its finite preparation bound.");
            var folders = await queryService.ListFoldersAsync(accountIds[0], CancellationToken.None);
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "Original source changed after folder metadata read.");
            var labels = await queryService.ListLabelsAsync(accountIds[0], CancellationToken.None);
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "Original source changed after label metadata read.");
            if (folders.Count > 4096 || labels.Count > 4096)
                return HoldOriginalRulesPreparation(original, "The complete original metadata exceeds its finite preparation bound.");
            var activeRuns = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var id in document.Snapshot.Rules.Where(MailRuleService.RequiresThunderbirdImportRun)
                         .Select(rule => rule.MatchAccountId).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                activeRuns[id] = await localStore.ReadActiveThunderbirdImportRunAsync(id, CancellationToken.None);
                if (!await ProbeOriginalRulesCallerAsync(original))
                    return HoldOriginalRulesPreparation(original, "Original source changed after import-run metadata read.");
            }
            var heldImportedRule = document.Snapshot.Rules.Any(rule => rule.IsEnabled &&
                MailRuleService.RequiresThunderbirdImportRun(rule) &&
                !MailRuleService.HasCurrentThunderbirdImportRun(rule, activeRuns));
            var providers = new Dictionary<string, MailProviderKind>(StringComparer.Ordinal);
            foreach (var source in original.Rows)
                if (source.ProviderKind is { } provider) providers[source.Summary!.AccountId] = provider;
            var allPreviews = mailRuleService.Preview(document.Snapshot.Rules,
                original.Rows.Select(source => source.Summary!).ToArray(),
                folders.ToDictionary(folder => folder.Id, StringComparer.Ordinal),
                labels.ToDictionary(label => label.Id, StringComparer.Ordinal), activeRuns, providers);
            var groups = new List<OriginalRulesPreparedGroup>(original.Rows.Count);
            var plans = new List<RuleApplyMessagePlan>();
            var heldSources = new List<RuleOriginalApplyHeldSource>();
            var actionCount = 0;
            foreach (var source in original.Rows)
            {
                var summary = source.Summary!; // Complete cohort admission above.
                var preview = allPreviews.Where(item => item.AccountId == summary.AccountId &&
                    item.MessageId == summary.Id).ToArray();
                var sourceFolders = folders.Where(folder => folder.AccountId == summary.AccountId &&
                    folder.Id == summary.FolderId).Take(2).ToArray();
                var held = source.HoldReason;
                if (held is null && heldImportedRule)
                    held = "The original complete document contains an unverified imported rule; no action prefix is prepared.";
                if (held is null && preview.Length == 0) held = "No action in the original complete document matched this source.";
                if (held is null && preview.Any(item => item.HasConflict)) held = "The original preview contains a conflicted action.";
                if (held is null && sourceFolders.Length != 1) held = "The original source folder is not uniquely verified.";
                if (held is null && (source.ProviderKind is null ||
                    selected.Identity.ProviderKind != source.ProviderKind ||
                    selected.Identity.AccountIncarnationId != source.AccountIncarnationId))
                    held = "The retained account writer differs from the original source lifetime.";
                if (held is null && preview.Length > RuleOriginalExecutionCodec.MaximumActions - actionCount)
                    held = "The whole original action roster exceeds its finite bound.";
                RuleApplyMessagePlan? plan = null;
                RuleOriginalApplyHeldSource? heldSource = null;
                if (held is not null)
                {
                    heldSource = new(summary.AccountId, summary.Id, held);
                    heldSources.Add(heldSource);
                }
                else
                {
                    var actions = preview.Select(item => new RuleApplyActionProposal(item.RuleId, item.RuleName, item.RuleOrder,
                        item.ActionKind switch { MailRuleActionKind.MarkRead => RuleApplyActionKind.MarkRead,
                            MailRuleActionKind.Flag => RuleApplyActionKind.Flag,
                            MailRuleActionKind.MoveToFolder => RuleApplyActionKind.MoveToFolder,
                            MailRuleActionKind.ApplyLabel => RuleApplyActionKind.ApplyLabel,
                            _ => throw new InvalidDataException("Unsupported original Rule action.") },
                        item.TargetId, item.TargetName, item.TargetProviderPath, item.TargetFolderKind)).ToArray();
                    actionCount += actions.Length;
                    plan = new(summary, sourceFolders[0], source.ProviderKind!.Value,
                        Array.AsReadOnly(actions), selected.Identity);
                    plans.Add(plan);
                }
                groups.Add(new(source, Array.AsReadOnly(preview), plan, heldSource));
            }
            if (plans.Count == 0 || heldSources.Count != 0)
            {
                var captured = BuildOriginalRulesWholeCapture(original, documentOperation,
                    Array.AsReadOnly(groups.ToArray()), Array.AsReadOnly(folders.ToArray()),
                    Array.AsReadOnly(labels.ToArray()), activeRuns);
                // The admission permits one retained operation at a time. The
                // same still-held document admission transfers that operation
                // lane to Data; it is never reacquired from a later snapshot.
                var retiringDocumentOperation = documentOperation; documentOperation = null;
                var retirementFailure = RetireOriginalRulesOperationForRecovery(retiringDocumentOperation,
                    isAccount: false, unfinished, first: null);
                if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
                result = await PublishOriginalRulesCapturedHistoryAsync(original, document, captured, unfinished);
                return result;
            }
            RuleOriginalEncodedRoster? roster = null;
            if (plans.Count != 0 && original.Rows.All(source => source.HoldReason is null))
                roster = RuleOriginalExecutionCodec.EncodeRoster(documentOperation.Generation,
                    documentOperation.Fingerprint, selected.Identity.AccountIncarnationId,
                    Array.AsReadOnly(plans.ToArray()), Array.AsReadOnly(heldSources.ToArray()));
            // One aggregate capacity decision covers every eligible action's
            // audit fact, every possible move Undo fact and one terminal summary,
            // never a group prefix. The future consumer must use this same bound.
            // Held/no-action/conflicted sources remain in CompleteGroups and the
            // canonical roster; they are not silently recaptured or omitted.
            var factSlots = checked(actionCount + plans.Sum(plan =>
                plan.Actions.Count(action => action.Kind == RuleApplyActionKind.MoveToFolder)) +
                (plans.Count == 0 ? 0 : 1));
            var reservation = original.Operation.OriginalPreparation;
            var capacityReserved = reservation is { IsActive: true } &&
                reservation.TryReserveCompleteFactBudget(factSlots);
            var capacity = new OriginalRulesResultCapacityPreflight(groups.Count, actionCount, factSlots,
                reservation is { IsActive: true }, capacityReserved);
            result = new(original, capacityReserved && heldSources.Count == 0 && roster is not null
                    ? OriginalRulesPreparationState.PreparedDataOnly : OriginalRulesPreparationState.HeldDataOnly,
                documentOperation.Generation, documentOperation.Fingerprint, selected.Identity,
                Array.AsReadOnly(groups.ToArray()), Array.AsReadOnly(plans.ToArray()), Array.AsReadOnly(heldSources.ToArray()), roster,
                !capacityReserved
                    ? "Whole original result capacity is held; no eligible prefix is an effect request."
                    : heldSources.Count == 0 && roster is not null
                        ? "Original source and whole result capacity prepared as data only; effect/continuity/result/End/acknowledgment cutover is pending."
                        : "The complete original request contains held groups; no eligible prefix is an effect request.",
                new(documentOperation.Rules, Array.AsReadOnly(folders.ToArray()), Array.AsReadOnly(labels.ToArray()),
                    new System.Collections.ObjectModel.ReadOnlyDictionary<string, string?>(activeRuns)),
                CapacityPreflight: capacity);
            // This actor probe is separate from physical issuer authority. It
            // performs no public status/collection callback. The data-only
            // snapshot is retained by the caller after all issuer joins.
            if (!await ProbeOriginalRulesCallerAsync(original)) result = result with { State = OriginalRulesPreparationState.HeldDataOnly,
                Reason = "Original source changed during joined preparation; no original effect was invoked." };
            if (effectContext is not null && result.State == OriginalRulesPreparationState.PreparedDataOnly)
            {
                // Allocate the ownership transfer before clearing any existing
                // local. The same admissions, complete cohort, ID and roster
                // enter the actual whole writer; no document/account recapture.
                var effectOwners = new OriginalRulesEffectOwners(document, documentOperation, accountWriter, accountOperation);
                unfinished?.RetainOriginalPreparationTransfer(effectOwners);
                document = null; documentOperation = null; accountWriter = null; accountOperation = null;
                result = await RunPreparedOriginalRulesEffectAsync(original, result, effectContext, effectOwners, unfinished);
                firstFailure = result.FirstFailure;
                return result;
            }
        }
        catch (Exception error) { firstFailure = error; }
        finally
        {
            // No result callback may skip either original issuer retirement.
            firstFailure = RetireOriginalRulesOperationForRecovery(accountOperation, isAccount: true, unfinished, firstFailure);
            firstFailure = await RetireOriginalRulesAdmissionForRecoveryAsync(accountWriter, isAccount: true, unfinished, firstFailure);
            firstFailure = RetireOriginalRulesOperationForRecovery(documentOperation, isAccount: false, unfinished, firstFailure);
            firstFailure = await RetireOriginalRulesAdmissionForRecoveryAsync(document, isAccount: false, unfinished, firstFailure);
            SettleOriginalRulesCaptureOwners(original.Operation.Id, ref firstFailure);
            if (firstFailure is not null)
            {
                // Retention itself can allocate. An additional retention fault
                // must not replace the first producer/issuer-retirement failure.
                try
                {
                    var actualEffect = ReadOriginalRulesEffectProducer(operation);
                    var held = (result ?? HoldOriginalRulesPreparation(original,
                        "Original preparation faulted before original writer admission.")) with
                        { State = actualEffect is not null
                              ? actualEffect.Outcome.KnownResult is null || !actualEffect.KnownSourceValidated ? OriginalRulesPreparationState.UnconfirmedOriginalEffect : OriginalRulesPreparationState.KnownOriginalEffect
                              : OriginalRulesPreparationState.HeldDataOnly,
                          KnownOriginalEffect = actualEffect?.Outcome.KnownResult,
                          FirstFailure = firstFailure,
                          Reason = actualEffect is not null
                              ? "The actual original result remains retained; caller or retirement failed and review is required."
                              : "Original preparation or issuer retirement faulted before original writer admission." };
                    RetainOriginalRulesPreparedSource(held);
                }
                catch (Exception) { /* Preserve the already recorded earliest failure. */ }
                ExceptionDispatchInfo.Capture(firstFailure).Throw();
            }
        }
        if (result is not null && !await ProbeOriginalRulesCallerAsync(original))
            result = result with { State = OriginalRulesPreparationState.HeldDataOnly,
                Reason = "Original source changed before joined issuer retirement completed; no effect was invoked." };
        return result ?? HoldOriginalRulesPreparation(original, "Original preparation did not produce a complete source result.");
    }
}
