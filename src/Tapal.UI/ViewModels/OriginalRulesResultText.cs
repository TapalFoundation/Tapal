using System.Globalization;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

internal static partial class OriginalRulesResultText
{
    internal static OriginalRulesResultCard FromCapture(OriginalCaptureResultSnapshot slot,
        RuleContinuityProfileBinding? configuredProfile)
    {
        var known = slot.KnownResult;
        var exact = known is not null && known.ExecutionId == slot.ExecutionId && known.CaptureSha256 == slot.Capture.Sha256 &&
            known.Capture.Sha256 == slot.Capture.Sha256 && known.Capture.Bytes.SequenceEqual(slot.Capture.Bytes) &&
            known.Disposition == slot.Capture.Disposition && known.JournalHeadRevision >= 0;
        var identity = exact && configuredProfile is not null && known!.DatabaseEpoch == configuredProfile.DatabaseEpoch
            ? new OriginalRulesCaptureCardIdentity(slot.ExecutionId, configuredProfile.ProfileFingerprint,
                known.DatabaseEpoch, known.RequestFingerprint, known.CaptureSha256, 2, slot.Capture) : null;
        var status = exact ? slot.Capture.Disposition == RuleOriginalPreviewCaptureDisposition.NoAction
            ? "known no-action original" : "known whole preview held, no effects" : slot.NotInvokedKnown
            ? "history writer not invoked" : "original history unconfirmed";
        var text = new Text(); text.Field("Original ID", slot.ExecutionId); text.Field("Outcome", status);
        text.Field("Actual writer entered", slot.PhysicalInvocationStarted); text.Field("Caller producer complete", slot.ActualCallerProducerComplete);
        text.Field("Owners joined / retirement attempted", slot.OwnersSettled);
        text.Field("Later producer or retirement failure retained", slot.FirstFailure is not null);
        text.Field("Continuity", "Session-local outcome; independent historical readback is separate.");
        if (exact)
        {
            text.Field("Original profile fingerprint", identity?.ProfileFingerprint);
            text.Field("Original database epoch", known!.DatabaseEpoch);
            text.Field("Original request fingerprint", known.RequestFingerprint);
            text.Field("Original capture SHA256", known.CaptureSha256);
        }
        Preview(text, slot.Capture);
        return new(slot.ExecutionId, slot.ExecutionId + " · " + status, text.ToString(), slot.OperationId, slot.Revision, false, exact, false, null)
        {
            SourceKey = identity is null ? "session|" + slot.OperationId + "|" + slot.ExecutionId : CaptureKey(identity),
            CaptureIdentity = identity, CaptureSnapshot = slot
        };
    }

    internal static OriginalRulesResultCard FromEffect(OriginalEffectResultSnapshot slot)
    {
        var request = slot.Request; var actual = slot.KnownResult; RuleOriginalHistoricalFacts? facts = null;
        var expected = new RuleOriginalExecutionObservationRequest(request.ExecutionId, request.ProfileFingerprint,
            request.RequestFingerprint, request.ExpectedRosterSha256, request.ExpectedDatabaseEpoch, request.MinimumJournalHeadRevision);
        var exact = actual is not null && actual.ExecutionId == request.ExecutionId && actual.DatabaseEpoch == request.ExpectedDatabaseEpoch &&
            actual.JournalHeadRevision >= request.MinimumJournalHeadRevision && actual.RosterSha256 == request.ExpectedRosterSha256 &&
            actual.RosterSha256 == slot.Roster.Sha256 && actual.HeldSources.SequenceEqual(request.HeldSources);
        try
        {
        if (exact)
        {
            RuleOriginalEncodedReceipt? receipt = null;
            if (actual!.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal)
                receipt = RuleOriginalExecutionCodec.EncodeAcknowledgedReceipt(request.ExecutionId, slot.Roster, actual.Groups);
            else if (actual.Disposition != RuleOriginalApplyDisposition.HeldAfterReservation || actual.Groups.Count != 0 || string.IsNullOrEmpty(actual.HeldReason))
                exact = false;
            if (exact)
            {
                var observed = new RuleOriginalExecutionObservation(actual.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal
                    ? RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal : RuleOriginalExecutionObservationDisposition.OriginalHeld,
                    actual.DatabaseEpoch, actual.JournalHeadRevision, actual.RosterSha256, receipt?.Sha256,
                    slot.Roster.GroupCount, slot.Roster.ActionCount, slot.Roster.Bytes, receipt?.Bytes) { RosterFormatVersion = 1 };
                exact = RuleOriginalExecutionCodec.TryDecodeHistorical(expected, observed, out facts);
            }
        }
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { exact = false; facts = null; }
        // Full captured source remains reviewable even if actual result matching
        // fails. A fabricated observation is used only to decode captured data;
        // its disposition is never reported as SQL truth.
        if (facts is null) _ = RuleOriginalExecutionCodec.TryDecodeHistorical(expected,
            new(RuleOriginalExecutionObservationDisposition.OriginalPending, request.ExpectedDatabaseEpoch,
                request.MinimumJournalHeadRevision, slot.Roster.Sha256, null, slot.Roster.GroupCount, slot.Roster.ActionCount, slot.Roster.Bytes, null), out facts);
        var status = exact ? actual!.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal
            ? "complete original locally acknowledged" : "complete original held after reservation"
            : slot.NotInvokedKnown ? "effect writer not invoked" : "matching original outcome unconfirmed";
        var text = new Text(); text.Field("Original ID", request.ExecutionId); text.Field("Outcome", status);
        text.Field("Provider delivery", "Not established by the local result.");
        text.Field("Actual writer entered", slot.PhysicalInvocationStarted); text.Field("Caller producer complete", slot.ActualCallerProducerComplete);
        text.Field("Owner joins / retirement attempts settled", slot.OwnersSettled);
        text.Field("Actual M1 End producer joined", slot.ActualEndProducerJoined); text.Field("M1 End acknowledged", slot.EndAcknowledged);
        text.Field("All owner retirements attempted", slot.AllOwnerRetirementsAttempted); text.Field("Owner retirement failed", slot.OwnerRetirementFailed);
        text.Field("Later producer or retirement failure retained", slot.FirstFailure is not null);
        text.Field("Undo", "Exact original Undo facts remain separate; no legacy ID-only Undo is armed by this card.");
        if (actual?.HeldReason is { } reason) text.Field("Held reason", reason);
        if (facts is not null) Effect(text, facts);
        return new(request.ExecutionId, request.ExecutionId + " · " + status, text.ToString(), slot.OperationId, slot.Revision, true, exact, false, null) { SourceKey = request.ProfileFingerprint + "|" + request.ExpectedDatabaseEpoch + "|" + request.ExecutionId };
    }

    internal static OriginalRulesResultCard FromHistory(RuleOriginalHistoryEntry row, RuleOriginalHistoryListing history)
    {
        var text = new Text(); text.Field("Original ID", row.ExecutionId); text.Field("Outcome", row.Disposition);
        text.Field("Continuity", history.ContinuityVerified ? "Complete existing-profile history verified at this read; closed historical facts."
            : "Local historical facts are unverified against existing-profile continuity.");
        text.Field("Continuity review reason", history.ContinuityHeldReason); text.Field("Database epoch", row.DatabaseEpoch);
        text.Field("Observed journal head", history.ObservedJournalHeadRevision); text.Field("Request fingerprint", row.RequestFingerprint);
        text.Field("Held reason", row.HeldReason);
        text.Field("Original minimum journal head", row.MinimumOriginalJournalHeadRevision);
        text.Field("Original outcome journal head", row.OriginalOutcomeJournalHeadRevision);
        text.Field("Original history record time (Unix milliseconds)", row.RecordedAtUnixMilliseconds);
        text.Field("Original continuity stage at read", row.ContinuityStageAtRead);
        if (row.PreviewCapture is not null) Preview(text, row.PreviewCapture);
        if (row.EffectFacts is not null) Effect(text, row.EffectFacts);
        if(row.OriginalUndo is not null)Undo(text,row.OriginalUndo,row.OriginalUndoMoves,row.HeldReason);
        text.Field("Permissions", "Reading this original never repeats Apply, grants current Undo, establishes provider delivery or acknowledges terminal publication.");
        var known = row.Disposition is RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect or
            RuleOriginalExecutionObservationDisposition.OriginalHeld or RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal or
            RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld or RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal;
        return new(row.ExecutionId, row.ExecutionId + " · " + row.Disposition + (history.ContinuityVerified ? " · verified at read" : " · unverified"),
            text.ToString(), null, history.ObservedJournalHeadRevision, row.RosterFormatVersion == 1, known, history.ContinuityVerified, row) { SourceKey = HistoryKey(row), IsOriginalUndo = row.RosterFormatVersion==3 };
    }

    internal static string HistoryKey(RuleOriginalHistoryEntry row)
    {
        var key = row.ProfileFingerprint + "|" + row.DatabaseEpoch + "|" + row.ExecutionId;
        // Capture history uses the whole exact closed tuple. Existing effect
        // keys and effect/session behavior remain unchanged.
        return RuleOriginalExecutionCodec.IsPreviewCaptureFormat(row.RosterFormatVersion) ? key + (row.RosterFormatVersion == 2 ? "|capture-v2|" : "|capture-v5|") + row.RequestFingerprint + "|" + row.RosterSha256 + (row.RosterFormatVersion == 2 ? "|2" : "|5") +
            (row.PreviewCapture is null ? "|unconfirmed-payload" : string.Empty) : key;
    }
    private static string CaptureKey(OriginalRulesCaptureCardIdentity identity) =>
        identity.ProfileFingerprint + "|" + identity.DatabaseEpoch + "|" + identity.ExecutionId +
        (identity.RosterFormatVersion == 2 ? "|capture-v2|" : "|capture-v5|") + identity.RequestFingerprint + "|" + identity.CaptureSha256 + "|" + identity.RosterFormatVersion;
    internal static bool IsExactCaptureSuccessor(OriginalRulesResultCard prior, OriginalRulesResultCard current) =>
        prior.CaptureSnapshot is { } oldSlot && current.CaptureSnapshot is { } newSlot &&
        current.CaptureIdentity is { } identity && oldSlot.OperationId == newSlot.OperationId &&
        oldSlot.ExecutionId == newSlot.ExecutionId && oldSlot.Capture.Sha256 == newSlot.Capture.Sha256 &&
        oldSlot.Capture.Bytes.SequenceEqual(newSlot.Capture.Bytes) &&
        (oldSlot.KnownResult is null || prior.CaptureIdentity is { } earlier && MatchesCaptureIdentity(earlier, identity));
    internal static bool MatchesCaptureIdentity(OriginalRulesCaptureCardIdentity left, OriginalRulesCaptureCardIdentity right) =>
        left.ExecutionId == right.ExecutionId && left.ProfileFingerprint == right.ProfileFingerprint &&
        left.DatabaseEpoch == right.DatabaseEpoch && left.RequestFingerprint == right.RequestFingerprint &&
        left.CaptureSha256 == right.CaptureSha256 && left.RosterFormatVersion == right.RosterFormatVersion &&
        left.Capture.Disposition == right.Capture.Disposition && left.Capture.Bytes.SequenceEqual(right.Capture.Bytes);
    internal static bool MatchesCaptureHistory(OriginalRulesCaptureCardIdentity identity, RuleOriginalHistoryEntry row) =>
        row.ExecutionId == identity.ExecutionId && row.ProfileFingerprint == identity.ProfileFingerprint &&
        row.DatabaseEpoch == identity.DatabaseEpoch && row.RequestFingerprint == identity.RequestFingerprint &&
        row.RosterSha256 == identity.CaptureSha256 && row.RosterFormatVersion == identity.RosterFormatVersion &&
        row.PreviewCapture is { } capture && capture.Sha256 == identity.CaptureSha256 &&
        capture.Disposition == identity.Capture.Disposition && capture.Bytes.SequenceEqual(identity.Capture.Bytes);

    private static void Preview(Text text, RuleOriginalEncodedPreviewCapture capture)
    {
        text.Field("Saved document generation", capture.DocumentGeneration); text.Field("Saved document fingerprint", capture.DocumentFingerprint);
        text.Field("Whole preview disposition", capture.Disposition); text.Field("Whole preview reason", capture.WholeReason);
        foreach (var rule in capture.SavedRules)
        {
            text.Section("Saved rule"); text.Field("ID", rule.Id); text.Field("Name", rule.Name); text.Field("Order", rule.Order);
            text.Field("Enabled", rule.IsEnabled); text.Field("Match field", rule.MatchField); text.Field("Pattern", rule.Pattern);
            text.Field("Action kind", rule.ActionKind); text.Field("Target ID", rule.TargetId); text.Field("Target name", rule.TargetName);
            text.Field("Target provider path", rule.TargetProviderPath); text.Field("Target account", rule.TargetAccountId);
            text.Field("Stop processing", rule.StopProcessing); text.Field("Match account", rule.MatchAccountId); text.List("Match folders", rule.MatchFolderIds);
            text.Field("Import run fingerprint", rule.ThunderbirdImportRunFingerprint); text.Field("Import creation token", rule.ThunderbirdImportCreationToken);
            text.Field("Import custody", rule.ThunderbirdImportCustody);
        }
        foreach (var row in capture.Sources)
        {
            text.Section("Original source " + row.OriginalOrdinal); var message = row.Summary;
            Summary(text, message.Id, message.AccountId, message.FolderId, message.From, message.To, message.Cc,
                message.Subject, message.BodyPreview, message.Date, message.IsRead, message.IsFlagged, message.HasAttachments,
                message.ThreadId, message.ProviderMessageId, message.HasKnownDate, message.LocalIncarnationToken);
            text.Field("Account matches observed", row.AccountMatchCount); text.Field("Local archive", row.IsLocalArchive);
            text.Field("Provider name", row.ProviderName); text.Field("Account incarnation", row.AccountIncarnationId); text.Field("Provider kind", row.ProviderKind);
            text.Field("Source held reason", row.HeldReason); if (row.UniquelyObservedSourceFolder is { } folder) Folder(text, folder);
            foreach (var action in row.PreviewActions)
            {
                text.Section("Preview action"); text.Field("Rule ID", action.RuleId); text.Field("Rule name", action.RuleName); text.Field("Rule order", action.RuleOrder);
                text.Field("Action kind", action.ActionKind); text.Field("Target ID", action.TargetId); text.Field("Target name", action.TargetName);
                text.Field("Target provider path", action.TargetProviderPath); text.Field("Target folder kind", action.TargetFolderKind);
                text.Field("Conflict", action.HasConflict); text.Field("Conflict reason", action.ConflictReason);
                text.Field("Preview message ID", action.PreviewMessageId); text.Field("Preview account ID", action.PreviewAccountId);
                text.Field("Preview subject", action.PreviewSubject); text.Field("Preview summary", action.PreviewSummary);
            }
        }
        foreach (var held in capture.HeldRules)
        {
            text.Section("Held imported rule"); text.Field("ID", held.RuleId); text.Field("Order", held.RuleOrder);
            text.Field("Match account", held.MatchAccountId); text.Field("Import fingerprint", held.ThunderbirdRunFingerprint); text.Field("Reason", held.Reason);
        }
    }
    private static void Effect(Text text, RuleOriginalHistoricalFacts facts)
    {
        text.Field("Original document generation", facts.RosterIdentity.DocumentGeneration); text.Field("Original document fingerprint", facts.RosterIdentity.DocumentFingerprint);
        text.Field("Original account", facts.RosterIdentity.AccountId); text.Field("Original account incarnation", facts.RosterIdentity.AccountIncarnationId);
        foreach (var group in facts.Groups)
        {
            text.Section("Original source"); var message = group.Message;
            Summary(text, message.Id, message.AccountId, message.FolderId, message.From, message.To, message.Cc, message.Subject,
                message.BodyPreview, message.Date, message.IsRead, message.IsFlagged, message.HasAttachments, message.ThreadId,
                message.ProviderMessageId, message.HasKnownDate, group.MessageLocalIncarnationToken);
            text.Field("Original provider kind", group.ProviderKind); Folder(text, group.SourceFolder);
            if (group.CreationIdentity is { } identity)
            {
                text.Section("Original writer identity data"); text.Field("Account ID", identity.AccountId); text.Field("Account incarnation", identity.AccountIncarnationId);
                text.Field("Provider kind", identity.ProviderKind); text.Field("Primary address", identity.PrimaryAddress);
                text.Field("Principal issuer", identity.PrincipalIssuer); text.Field("Principal subject", identity.PrincipalSubject);
                text.Field("Principal tenant", identity.PrincipalTenantId); text.Field("IMAP writer generation", identity.ImapWriterGeneration);
                text.Field("IMAP authority digest", identity.ImapAuthorityDigest);
            }
            foreach (var action in group.Actions)
            {
                text.Section("Original action"); text.Field("Rule ID", action.RuleId); text.Field("Rule name", action.RuleName); text.Field("Rule order", action.RuleOrder);
                text.Field("Kind", action.Kind); text.Field("Target ID", action.TargetId); text.Field("Target name", action.TargetName);
                text.Field("Target provider path", action.TargetProviderPath); text.Field("Target folder kind", action.TargetFolderKind);
            }
        }
        foreach (var held in facts.HeldSources)
        { text.Section("Held original source"); text.Field("Account", held.AccountId); text.Field("Message", held.MessageId); text.Field("Reason", held.Reason); }
        foreach (var receipt in facts.Receipts)
        {
            text.Section("Actual local group receipt"); text.Field("Account", receipt.AccountId); text.Field("Account incarnation", receipt.AccountIncarnationId);
            text.Field("Message", receipt.MessageId); text.Field("Message incarnation", receipt.MessageLocalIncarnationToken);
            foreach (var action in receipt.Actions)
            {
                text.Section("Actual local action receipt"); text.Field("Rule ID", action.RuleId); text.Field("Kind", action.Kind);
                text.Field("Operation ID", action.OperationId); text.Field("Operation kind", action.OperationKind);
                text.Field("Previous folder", action.PreviousFolderId); text.Field("Previous placement generation", action.PreviousPlacementGeneration);
                text.Field("Committed placement generation", action.CommittedPlacementGeneration);
            }
        }
    }
    private static void Summary(Text text, string? id, string? account, string? folder, string? from,
        IReadOnlyList<string?>? to, IReadOnlyList<string?>? cc, string? subject, string? body, DateTimeOffset date,
        bool read, bool flagged, bool attachments, string? thread, string? provider, bool knownDate, string? incarnation)
    {
        text.Field("Message ID", id); text.Field("Account ID", account); text.Field("Folder ID", folder); text.Field("From", from);
        text.List("To", to); text.List("Cc", cc); text.Field("Subject", subject); text.Field("Body preview", body);
        text.Field("Date", date.ToString("O", CultureInfo.InvariantCulture)); text.Field("Known date", knownDate); text.Field("Read", read);
        text.Field("Flagged", flagged); text.Field("Has attachments", attachments); text.Field("Thread ID", thread);
        text.Field("Provider message ID", provider); text.Field("Message local incarnation", incarnation);
    }
    private static void Folder(Text text, MailFolder folder)
    { text.Field("Folder ID", folder.Id); text.Field("Folder account", folder.AccountId); text.Field("Folder name", folder.Name);
      text.Field("Folder kind", folder.Kind); text.Field("Folder provider path", folder.ProviderPath); text.Field("Folder total", folder.TotalCount); text.Field("Folder unread", folder.UnreadCount); }
    private sealed class Text
    {
        private readonly StringBuilder value = new();
        internal void Section(string label) { value.AppendLine().Append(label).AppendLine(":"); Check(); }
        internal void Field(string label, object? item)
        {
            value.Append(label).Append(": ");
            if (item is null) value.Append("[not present]");
            else if (item is string text) value.Append('"').Append(text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\u0000").Replace("\t", "\\t")).Append('"');
            else value.Append(Convert.ToString(item, CultureInfo.InvariantCulture));
            value.AppendLine(); Check();
        }
        internal void List(string label, IReadOnlyList<string?>? items)
        {
            if (items is null) { Field(label, null); return; }
            Field(label + " count", items.Count);
            for (var index = 0; index < items.Count; index++) Field(label + " [" + index + "]", items[index]);
        }
        private void Check() { if (value.Length > 4194304) throw new InvalidDataException("Complete original detail exceeds its finite display budget."); }
        public override string ToString() => value.ToString();
    }
}
