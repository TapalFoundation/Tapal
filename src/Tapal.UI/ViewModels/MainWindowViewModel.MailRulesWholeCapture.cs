using System.Runtime.ExceptionServices;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot? lastOriginalRulesCaptureOutcome;

    private void SettleOriginalRulesCaptureOwners(long operationId, ref Exception? firstFailure)
    {
        var slot = mailRulesApplyResultLedger.GetOriginalCaptureSlot(operationId);
        if (slot is null) return;
        if (firstFailure is not null) try { slot.RecordFirstFailure(firstFailure); } catch (Exception error) { firstFailure ??= error; }
        try { slot.MarkActualCallerProducerComplete(); } catch (Exception error) { firstFailure ??= error; }
        try { slot.MarkOwnersSettled(firstFailure); } catch (Exception error) { firstFailure ??= error; }
    }

    private static bool SameOriginalRulesRecipients(IReadOnlyList<string>? observed, IReadOnlyList<string?>? captured) =>
        (observed is null) == (captured is null) && (observed is null ||
            observed.SequenceEqual(captured!, StringComparer.Ordinal));

    private static RuleOriginalPreviewSummary? CopyOriginalRulesRawSummary(MailMessageSummary source, ref int aggregate)
    {
        // Preserve null versus empty and every original finite string exactly.
        // Malformed UTF16/oversize means genuinely incomplete, never truncation.
        var count = aggregate;
        bool Text(string? value)
        {
            if (value is null) return true;
            if (value.Length > RuleOriginalExecutionCodec.MaximumTextCharacters ||
                value.Length > RuleOriginalExecutionCodec.MaximumRosterTextCharacters - count) return false;
            for (var index = 0; index < value.Length; index++)
            {
                if (char.IsLowSurrogate(value[index])) return false;
                if (char.IsHighSurrogate(value[index]) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))) return false;
            }
            count += value.Length; return true;
        }
        foreach (var value in new[] { source.Id, source.AccountId, source.FolderId, source.From, source.Subject,
            source.BodyPreview, source.ThreadId, source.ProviderMessageId, source.LocalIncarnationToken })
            if (!Text(value)) return null;
        IReadOnlyList<string?>? Copy(IReadOnlyList<string>? values)
        {
            if (values is null) return null;
            if (values.Count > RuleOriginalExecutionCodec.MaximumRecipientsPerList) throw new InvalidDataException();
            var copied = new string?[values.Count];
            for (var index = 0; index < copied.Length; index++)
            { if (!Text(values[index])) throw new InvalidDataException(); copied[index] = values[index]; }
            return Array.AsReadOnly(copied);
        }
        try
        {
            var to = Copy(source.To); var cc = Copy(source.Cc);
            var result = new RuleOriginalPreviewSummary(source.Id, source.AccountId, source.FolderId, source.From,
                to, cc, source.Subject, source.BodyPreview, source.Date, source.IsRead, source.IsFlagged,
                source.HasAttachments, source.ThreadId, source.ProviderMessageId, source.HasKnownDate, source.LocalIncarnationToken);
            aggregate = count; return result;
        }
        catch (InvalidDataException) { return null; }
    }

    private async Task<OriginalRulesPreparedSource> PrepareOriginalRulesWholeCaptureAsync(
        OriginalRulesCallerCapture original, MailRulesEditorOriginalAction? unfinished = null)
    {
        MailRuleDocumentAdmission? document = null; IRetainedMailRuleDocumentOperation? documentOperation = null;
        Exception? firstFailure = null; OriginalRulesPreparedSource? result = null;
        try
        {
            if (!OwnsOriginalRulesCaller(original) || original.Rows.Count != original.OriginalRowCount ||
                original.Rows.Any(source => source.RawSummary is null))
                return HoldOriginalRulesPreparation(original, "The complete original raw source is unconfirmed.");
            var observed = await mailRuleService.ReadAdmissionSnapshotAsync(CancellationToken.None);
            if (observed is null || !await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "The original saved document/source is unavailable.");
            document = await mailRuleService.AcquireDocumentAdmissionAsync(observed, CancellationToken.None);
            if (document is null) return HoldOriginalRulesPreparation(original, "The original saved document changed.");
            unfinished?.RetainOriginalPreparationDocument(document);
            documentOperation = ((IRetainedMailRuleDocumentIssuer)mailRuleService).RetainOperation(document);
            unfinished?.RetainOriginalPreparationDocumentOperation(documentOperation);
            if (!await ProbeOriginalRulesCallerAsync(original))
                return HoldOriginalRulesPreparation(original, "The original source changed after document admission.");
            if (documentOperation.Rules.Count > RuleOriginalExecutionCodec.MaximumActions ||
                (long)document.Snapshot.Rules.Count * original.Rows.Count > RuleOriginalExecutionCodec.MaximumActions)
                return HoldOriginalRulesPreparation(original, "The complete saved document/preview exceeds its finite bound.");
            var folders = new List<MailFolder>(); var labels = new List<MailLabel>();
            var activeRuns = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var id in document.Snapshot.Rules.Where(MailRuleService.RequiresThunderbirdImportRun)
                .Select(rule => rule.MatchAccountId).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                activeRuns[id] = await localStore.ReadActiveThunderbirdImportRunAsync(id, CancellationToken.None);
                if (!await ProbeOriginalRulesCallerAsync(original))
                    return HoldOriginalRulesPreparation(original, "The original source changed after import-run observation.");
            }
            var groups = new List<OriginalRulesPreparedGroup>(original.Rows.Count);
            var accountMetadata = new Dictionary<string, (MailFolder[] Folders, MailLabel[] Labels)>(StringComparer.Ordinal);
            // All account/source lifetimes below are immutable historical data.
            // No aggregate account selection/writer or effect prefix is invented.
            foreach (var source in original.Rows)
            {
                var accountFolders = Array.Empty<MailFolder>(); var accountLabels = Array.Empty<MailLabel>();
                if (source.AccountMatchCount == 1 && source.Account is not null && source.Summary is not null)
                {
                    if (accountMetadata.TryGetValue(source.ObservedSummary.AccountId, out var priorMetadata))
                    { accountFolders = priorMetadata.Folders; accountLabels = priorMetadata.Labels; }
                    else
                    {
                    accountFolders = (await queryService.ListFoldersAsync(source.ObservedSummary.AccountId, CancellationToken.None)).ToArray();
                    if (!await ProbeOriginalRulesCallerAsync(original))
                        return HoldOriginalRulesPreparation(original, "The original source changed after account folder observation.");
                    accountLabels = (await queryService.ListLabelsAsync(source.ObservedSummary.AccountId, CancellationToken.None)).ToArray();
                    if (!await ProbeOriginalRulesCallerAsync(original))
                        return HoldOriginalRulesPreparation(original, "The original source changed after account label observation.");
                    if (accountFolders.Length > 4096 - folders.Count || accountLabels.Length > 4096 - labels.Count)
                        return HoldOriginalRulesPreparation(original, "The complete original account metadata exceeds its finite bound.");
                    folders.AddRange(accountFolders); labels.AddRange(accountLabels);
                    accountMetadata.Add(source.ObservedSummary.AccountId, (accountFolders, accountLabels));
                    }
                }
                var previews = source.Summary is null ? Array.Empty<MailRulePreview>() :
                    mailRuleService.Preview(document.Snapshot.Rules, [source.Summary!],
                        accountFolders.ToDictionary(folder => folder.Id, StringComparer.Ordinal),
                        accountLabels.ToDictionary(label => label.Id, StringComparer.Ordinal), activeRuns,
                        source.ProviderKind is { } provider ? new Dictionary<string, MailProviderKind>(StringComparer.Ordinal)
                            { [source.ObservedSummary.AccountId] = provider } : new Dictionary<string, MailProviderKind>(StringComparer.Ordinal)).ToArray();
                var reason = source.HoldReason;
                if (source.Summary is null) reason ??= "The complete finite raw summary is unsafe for Rule matching.";
                if (previews.Any(preview => preview.HasConflict)) reason ??= "The original preview contains a conflicted action.";
                if (accountFolders.Count(folder => folder.AccountId == source.ObservedSummary.AccountId &&
                    folder.Id == source.ObservedSummary.FolderId) != 1) reason ??= "The original source folder is not uniquely verified.";
                var held = reason is null ? null : new RuleOriginalApplyHeldSource(source.ObservedSummary.AccountId,
                    source.ObservedSummary.Id, reason);
                groups.Add(new(source, Array.AsReadOnly(previews), null, held));
            }
            result = BuildOriginalRulesWholeCapture(original, documentOperation, Array.AsReadOnly(groups.ToArray()),
                Array.AsReadOnly(folders.ToArray()), Array.AsReadOnly(labels.ToArray()), activeRuns);
            var retiring = documentOperation; documentOperation = null;
            var retirementFailure = RetireOriginalRulesOperationForRecovery(retiring,
                isAccount: false, unfinished, first: null);
            if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
            result = await PublishOriginalRulesCapturedHistoryAsync(original, document, result, unfinished);
        }
        catch (Exception error) { firstFailure = error; }
        finally
        {
            firstFailure = RetireOriginalRulesOperationForRecovery(documentOperation, isAccount: false, unfinished, firstFailure);
            firstFailure = await RetireOriginalRulesAdmissionForRecoveryAsync(document, isAccount: false, unfinished, firstFailure);
            SettleOriginalRulesCaptureOwners(original.Operation.Id, ref firstFailure);
            if (firstFailure is not null)
            {
                try { RetainOriginalRulesPreparedSource((result ?? HoldOriginalRulesPreparation(original,
                    "Original complete capture faulted; history is unconfirmed.")) with { FirstFailure = firstFailure }); }
                catch (Exception) { /* Preserve the first producer/retirement failure. */ }
                ExceptionDispatchInfo.Capture(firstFailure).Throw();
            }
        }
        return result ?? HoldOriginalRulesPreparation(original, "No complete original capture was retained.");
    }

    private OriginalRulesPreparedSource BuildOriginalRulesWholeCapture(OriginalRulesCallerCapture original,
        IRetainedMailRuleDocumentOperation document, IReadOnlyList<OriginalRulesPreparedGroup> groups,
        IReadOnlyList<MailFolder> folders, IReadOnlyList<MailLabel> labels, IReadOnlyDictionary<string, string?> activeRuns)
    {
        if (groups.Count != original.OriginalRowCount || original.Rows.Count != groups.Count ||
            original.Rows.Any(source => source.RawSummary is null))
            return HoldOriginalRulesPreparation(original, "The original raw cohort is incomplete; history is unconfirmed.");
        var savedRules = document.Rules.Select(rule => new RuleOriginalPreviewDocumentRule(rule.Id, rule.Name, rule.Order,
            rule.IsEnabled, (int)rule.MatchField, rule.Pattern, (int)rule.ActionKind, rule.TargetId, rule.TargetName,
            rule.TargetProviderPath, rule.TargetAccountId, rule.StopProcessing, rule.MatchAccountId,
            rule.MatchFolderIds is null ? null : Array.AsReadOnly(rule.MatchFolderIds.ToArray()), rule.ThunderbirdImportRunFingerprint,
            rule.ThunderbirdImportCreationToken, rule.ThunderbirdImportCustody)
            { FutureListRoutingScope = rule.FutureListRoutingScope }).ToArray();
        var heldRules = document.Rules.Where(rule => rule.IsEnabled &&
            (rule.ThunderbirdImportRunFingerprint is not null || rule.MatchFolderIds is not null &&
                rule.Id.StartsWith("thunderbird-rule-", StringComparison.Ordinal)) &&
            (rule.ThunderbirdImportRunFingerprint is null || rule.MatchAccountId is null ||
             !activeRuns.TryGetValue(rule.MatchAccountId, out var actualRun) ||
             actualRun != rule.ThunderbirdImportRunFingerprint)).Select(rule => new RuleOriginalPreviewHeldRule(rule.Id,
                rule.Order, rule.MatchAccountId, rule.ThunderbirdImportRunFingerprint,
                "The original imported rule has no matching current retained import-run observation.")).ToArray();
        var rows = new RuleOriginalPreviewSource[groups.Count];
        for (var index = 0; index < rows.Length; index++)
        {
            var group = groups[index]; var source = group.Source;
            if (!ReferenceEquals(source, original.Rows[index])) throw new InvalidDataException("Original source order changed.");
            var matchingFolders = folders.Where(folder => folder.AccountId == source.ObservedSummary.AccountId &&
                folder.Id == source.ObservedSummary.FolderId).Take(2).ToArray();
            var sourceReason = group.HeldSource?.Reason ?? source.HoldReason;
            // A verified no-match is the known NoAction disposition, rather than
            // an unsafe source. Existing v1 group presentation stays unchanged.
            if (group.Preview.Count == 0 && source.HoldReason is null && sourceReason ==
                "No action in the original complete document matched this source.") sourceReason = null;
            if (matchingFolders.Length != 1) sourceReason ??= "The original source folder is not uniquely verified.";
            rows[index] = new(index, source.RawSummary!, source.AccountMatchCount, source.IsLocalArchive,
                source.ProviderName, source.AccountIncarnationId, source.ProviderKind,
                matchingFolders.Length == 1 ? matchingFolders[0] : null,
                Array.AsReadOnly(group.Preview.Select(preview => new RuleOriginalPreviewAction(preview.RuleId,
                    preview.RuleName, preview.RuleOrder, (int)preview.ActionKind, preview.TargetId, preview.TargetName,
                    preview.TargetProviderPath, preview.TargetFolderKind is null ? null : (int)preview.TargetFolderKind.Value,
                    preview.HasConflict, preview.Conflict, preview.MessageId, preview.AccountId,
                    preview.Subject, preview.Summary)).ToArray()), sourceReason);
        }
        var mixed = rows.Select(row => row.Summary.AccountId).Distinct(StringComparer.Ordinal).Take(2).Count() > 1;
        var held = mixed || heldRules.Length != 0 || rows.Any(row => row.HeldReason is not null || row.PreviewActions.Any(action => action.HasConflict));
        var disposition = !held && rows.All(row => row.PreviewActions.Count == 0)
            ? RuleOriginalPreviewCaptureDisposition.NoAction : RuleOriginalPreviewCaptureDisposition.HeldWholePreview;
        var reason = disposition == RuleOriginalPreviewCaptureDisposition.NoAction
            ? "The complete original saved document/preview has no effect actions."
            : "The complete original preview is held as one no-effect original; no eligible prefix is invoked.";
        var encoded = savedRules.Any(rule => rule.FutureListRoutingScope is not null)
            ? RuleOriginalExecutionCodec.EncodePreviewCaptureWithFutureDefinitions(document.Generation, document.Fingerprint,
                disposition, reason, Array.AsReadOnly(savedRules), Array.AsReadOnly(rows), Array.AsReadOnly(heldRules))
            : RuleOriginalExecutionCodec.EncodePreviewCapture(document.Generation, document.Fingerprint,
                disposition, reason, Array.AsReadOnly(savedRules), Array.AsReadOnly(rows), Array.AsReadOnly(heldRules));
        var factSlots = checked(encoded.ActionCount + rows.Length + heldRules.Length + 1);
        var reservation = original.Operation.OriginalPreparation;
        var capacity = reservation is { IsActive: true } && reservation.TryReserveCompleteFactBudget(factSlots);
        return new(original, OriginalRulesPreparationState.HeldDataOnly, document.Generation, document.Fingerprint, null,
            groups, Array.AsReadOnly(Array.Empty<RuleApplyMessagePlan>()),
            Array.AsReadOnly(groups.Select(group => group.HeldSource).OfType<RuleOriginalApplyHeldSource>().ToArray()), null,
            capacity ? "Complete no-effect original prepared for joined history capture; result/terminal cutover remains pending."
                : "Whole original result capacity is held; complete capture remains unconfirmed.",
            new(document.Rules, folders, labels, activeRuns), CapacityPreflight:
                new(rows.Length, encoded.ActionCount, factSlots, reservation is { IsActive: true }, capacity),
            CompletePreviewCapture: encoded);
    }

    private async Task<OriginalRulesPreparedSource> PublishOriginalRulesCapturedHistoryAsync(
        OriginalRulesCallerCapture original, MailRuleDocumentAdmission document, OriginalRulesPreparedSource source,
        MailRulesEditorOriginalAction? unfinished = null)
    {
        var capture = source.CompletePreviewCapture;
        if (capture is null || source.CapacityPreflight?.CompleteBudgetReservedDuringPreparation != true)
            return source;
        MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot? retained;
        lock (mailRulesApplyOperationGate)
        {
            if (!OwnsOriginalRulesApplyLease(original.Operation)) return source;
            retained = original.Operation.OriginalPreparation?.TransferToOriginalCapture(original.ExecutionId, capture);
            if (retained is null) return source with { Reason = "Whole original result retention is held; no writer was invoked." };
            lastOriginalRulesCaptureOutcome = retained;
            unfinished?.RetainOriginalCaptureSlot(retained);
        }
        RetainOriginalRulesPreparedSource(source);
        Task<RuleOriginalPreviewCaptureResult>? actual = null; Exception? first = null;
        try
        {
            // Physical admission occurs on the exact actor callback, after the
            // final original-source test. Publication is not the producer owner.
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsOriginalRulesCaller(original)) return false;
                retained.MarkPhysicalInvocationStarted();
                unfinished?.ObserveOriginalCaptureInvocationEntry();
                actual = commandService.RecordOriginalMailRulePreviewCaptureAsync(document,
                    original.ExecutionId, capture, CancellationToken.None);
                unfinished?.RetainOriginalCaptureTask(actual);
                return true;
            }, CancellationToken.None);
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (actual is not null)
            {
                try { var known = await actual; retained.RetainActualKnown(known); unfinished?.ObserveOriginalCaptureReturn(known); }
                catch (RuleOriginalPreviewCaptureKnownException known)
                { first ??= known.InnerException ?? known;
                    try { retained.RetainActualKnown(known.Result); unfinished?.ObserveOriginalCaptureReturn(known.Result); } catch (Exception error) { first ??= error; } }
                catch (Exception error) { first ??= error; }
            }
            if (actual is null && !retained.PhysicalInvocationStarted)
                try { retained.MarkNotInvokedBeforePhysicalAdmission(); } catch (Exception error) { first ??= error; }
            if (first is not null) try { retained.RecordFirstFailure(first); } catch (Exception error) { first ??= error; }
        }
        var exactKnown = false;
        if (retained.KnownResult is { } knownResult)
        {
            try
            {
                exactKnown = knownResult.ExecutionId == original.ExecutionId && knownResult.CaptureSha256 == capture.Sha256 &&
                    knownResult.Disposition == capture.Disposition && knownResult.Capture.Sha256 == capture.Sha256 &&
                    knownResult.Capture.Bytes.Count == capture.Bytes.Count;
                for (var index = 0; exactKnown && index < capture.Bytes.Count; index++)
                    exactKnown = knownResult.Capture.Bytes[index] == capture.Bytes[index];
                if (!exactKnown) first ??= new InvalidDataException("The original no-effect result does not match its complete capture.");
            }
            catch (Exception error) { first ??= error; }
            if (first is not null) try { retained.RecordFirstFailure(first); } catch (Exception error) { first ??= error; }
        }
        if (exactKnown && retained.KnownResult is { } result)
        {
            // This is only historical Data truth. Source loss/actor refusal does
            // not revoke an actual known result or create ACK/Undo permission.
            try
            {
                source = source with { State = OriginalRulesPreparationState.KnownNoEffectCapture, KnownPreviewCapture = result,
                    Reason = "The complete no-effect original is retained in joined history; visible result/terminal acknowledgment remains pending.",
                    FirstFailure = first };
                RetainOriginalRulesPreparedSource(source);
            }
            catch (Exception error) { first ??= error; }
            if (first is not null) try { retained.RecordFirstFailure(first); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return !exactKnown ? source with
            { Reason = "Physical original history admission was refused; complete capture remains unconfirmed." } : source;
    }
}
