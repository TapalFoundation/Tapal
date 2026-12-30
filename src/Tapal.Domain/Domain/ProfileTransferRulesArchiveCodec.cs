using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed inert Rules history, never an active request or continuity receipt.</summary>
public static class ProfileTransferRulesArchiveCodec
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const long MaximumStageBytes = ProfileTransferEnvelopeLimits.MaximumPayloadBytes;
    private enum Disposition { Value, Excluded, Digest, RulesEpisode, RulesUndoEpisode,
      QueuedOperationEpisode, ImportRun, Account, Message, Folder, Thread }
    private sealed record Field(string Name, string Type, Disposition Action);
    private static readonly Field[] RuleOriginalPreviewCaptureWireFields =
    [
            new("FormatVersion", "int", Disposition.Value),
            new("DocumentGeneration", "string", Disposition.Excluded),
            new("DocumentFingerprint", "string", Disposition.Excluded),
            new("Disposition", "RuleOriginalPreviewCaptureDisposition", Disposition.Value),
            new("WholeReason", "string", Disposition.Value),
            new("SavedRules", "IReadOnlyList<RuleOriginalPreviewDocumentRule>", Disposition.Value),
            new("Sources", "IReadOnlyList<RuleOriginalPreviewSource>", Disposition.Value),
            new("HeldRules", "IReadOnlyList<RuleOriginalPreviewHeldRule>", Disposition.Value),

    ];
    private static readonly Field[] RuleOriginalPreviewDocumentRuleFields =
    [
            new("Id", "string", Disposition.Value),
            new("Name", "string", Disposition.Value),
            new("Order", "int", Disposition.Value),
            new("IsEnabled", "bool", Disposition.Value),
            new("MatchField", "int", Disposition.Value),
            new("Pattern", "string", Disposition.Value),
            new("ActionKind", "int", Disposition.Value),
            new("TargetId", "string?", Disposition.Value),
            new("TargetName", "string?", Disposition.Value),
            new("TargetProviderPath", "string?", Disposition.Value),
            new("TargetAccountId", "string?", Disposition.Value),
            new("StopProcessing", "bool", Disposition.Value),
            new("MatchAccountId", "string?", Disposition.Value),
            new("MatchFolderIds", "IReadOnlyList<string>?", Disposition.Value),
            new("ThunderbirdImportRunFingerprint", "string?", Disposition.ImportRun),
            new("ThunderbirdImportCreationToken", "string?", Disposition.Excluded),
            new("ThunderbirdImportCustody", "bool", Disposition.Excluded),

    ];
    private static readonly Field[] PreviewFutureWireFields = RuleOriginalPreviewCaptureWireFields
        .Select(field => field.Name == "SavedRules" ? field with { Type = "IReadOnlyList<RuleOriginalPreviewDocumentRuleV5>" } : field).ToArray();
    private static readonly Field[] PreviewFutureRuleFields = [.. RuleOriginalPreviewDocumentRuleFields,
        new("FutureListRoutingScope", "MailFutureListRoutingScope?", Disposition.Value)];
    private static readonly Field[] OriginalRosterFields =
    [
            new("FormatVersion", "int", Disposition.Value),
            new("DocumentGeneration", "string", Disposition.Excluded),
            new("DocumentFingerprint", "string", Disposition.Excluded),
            new("AccountId", "string", Disposition.Account),
            new("AccountIncarnationId", "string", Disposition.Excluded),
            new("EligibleGroups", "IReadOnlyList<RuleOriginalRosterGroupWire>", Disposition.Value),
            new("HeldSources", "IReadOnlyList<RuleOriginalApplyHeldSource>", Disposition.Value),
    ];
    private static readonly Field[] OriginalReceiptFields =
    [
            new("AccountId", "string", Disposition.Account),
            new("MessageId", "string", Disposition.Message),
            new("Actions", "IReadOnlyList<RuleApplyActionReceipt>", Disposition.Value),
            new("MessageLocalIncarnationToken", "string?", Disposition.Excluded),
            new("AccountIncarnationId", "string?", Disposition.Excluded),
    ];
    private static readonly IReadOnlyDictionary<string, Field[]> Models = new Dictionary<string, Field[]>(StringComparer.Ordinal)
    {
        ["RuleOriginalSourceSqlRow"] =
        [
            new("RosterFormatVersion", "int", Disposition.Value),
            new("ExecutionId", "string", Disposition.RulesEpisode),
            new("DatabaseEpoch", "string", Disposition.Excluded),
            new("ProfileFingerprint", "string", Disposition.Excluded),
            new("StoredRequestFingerprint", "string?", Disposition.Excluded),
            new("RosterSha256", "string", Disposition.Excluded),
            new("RosterBytes", "IReadOnlyList<byte>", Disposition.Excluded),
            new("GroupCount", "int", Disposition.Value),
            new("StoredActionCount", "int?", Disposition.Value),
            new("State", "string", Disposition.Value),
            new("ReceiptSha256", "string?", Disposition.Excluded),
            new("ReceiptBytes", "IReadOnlyList<byte>?", Disposition.Excluded),
            new("CreatedAtUtcText", "string", Disposition.Value),
            new("TerminalAtUtcText", "string?", Disposition.Value),
            new("CapturedDisposition", "RuleOriginalPreviewCaptureDisposition?", Disposition.Value),
            new("SourceExecutionId", "string?", Disposition.RulesEpisode),
            new("PriorHeldUndoId", "string?", Disposition.RulesUndoEpisode),
            new("ReservationRevision", "long?", Disposition.Value),
            new("TerminalRevision", "long?", Disposition.Value),
            new("StoredHeldReason", "string?", Disposition.Value),
        ],
        ["RuleOriginalRosterWire"] = OriginalRosterFields,
        ["RuleOriginalRosterWireV4"] = [..OriginalRosterFields,new("FutureOrigin","RuleOriginalFutureOrigin",Disposition.Value)],
        ["RuleOriginalApplyGroupReceiptV4"] = [..OriginalReceiptFields,new("FuturePostQueueContentWitness","string",Disposition.Excluded)],
        ["RuleOriginalFutureOrigin"] =
        [
            new("ActivationId","string",Disposition.Excluded),
            new("ActivationRevision","long",Disposition.Excluded),
            new("ObservedUid","long",Disposition.Excluded),
            new("WorkRevision","long",Disposition.Excluded),
            new("OriginalPageId","string",Disposition.Excluded),
            new("OriginalPageRevision","long",Disposition.Excluded),
            new("SourceUidValidity","long",Disposition.Excluded),
            new("ActivationUidnextFloor","long",Disposition.Excluded),
            new("Scope","MailFutureListRoutingScope",Disposition.Value),
            new("OperationalFingerprint","string",Disposition.Excluded),
            new("StopProcessing","bool",Disposition.Value),
            new("ContentWitness","string",Disposition.Excluded),
            new("RawPointerWitness","string",Disposition.Excluded),
            new("RawMimeSha256","string",Disposition.Excluded),
            new("ObservedListId","string",Disposition.Value),
        ],
        ["RuleOriginalRosterGroupWire"] =
        [
            new("ExpectedMessage", "MailMessageSummary", Disposition.Value),
            new("MessageLocalIncarnationToken", "string", Disposition.Excluded),
            new("ExpectedSourceFolder", "MailFolder", Disposition.Value),
            new("ExpectedProviderKind", "MailProviderKind", Disposition.Value),
            new("Actions", "IReadOnlyList<RuleApplyActionProposal>", Disposition.Value),
            new("CreationIdentity", "QueueCreationIdentity?", Disposition.Value),
        ],
        ["RuleOriginalRosterIdentity"] =
        [
            new("DocumentGeneration", "string", Disposition.Excluded),
            new("DocumentFingerprint", "string", Disposition.Excluded),
            new("AccountId", "string", Disposition.Account),
            new("AccountIncarnationId", "string", Disposition.Excluded),
        ],
        ["RuleApplyActionProposal"] =
        [
            new("RuleId", "string", Disposition.Value),
            new("RuleName", "string", Disposition.Value),
            new("RuleOrder", "int", Disposition.Value),
            new("Kind", "RuleApplyActionKind", Disposition.Value),
            new("TargetId", "string?", Disposition.Value),
            new("TargetName", "string?", Disposition.Value),
            new("TargetProviderPath", "string?", Disposition.Value),
            new("TargetFolderKind", "WellKnownFolder?", Disposition.Value),
        ],
        ["RuleOriginalApplyHeldSource"] =
        [
            new("AccountId", "string", Disposition.Account),
            new("MessageId", "string", Disposition.Message),
            new("Reason", "string", Disposition.Value),
        ],
        ["RuleOriginalApplyGroupReceipt"] = OriginalReceiptFields,
        ["RuleApplyActionReceipt"] =
        [
            new("RuleId", "string", Disposition.Value),
            new("Kind", "RuleApplyActionKind", Disposition.Value),
            new("OperationId", "string?", Disposition.QueuedOperationEpisode),
            new("OperationKind", "MessageOperationKind?", Disposition.Value),
            new("PreviousFolderId", "string?", Disposition.Folder),
            new("PreviousPlacementGeneration", "string?", Disposition.Excluded),
            new("CommittedPlacementGeneration", "string?", Disposition.Excluded),
        ],
        ["RuleOriginalExecutionObservationRequest"] =
        [
            new("ExecutionId", "string", Disposition.RulesEpisode),
            new("ProfileFingerprint", "string", Disposition.Excluded),
            new("RequestFingerprint", "string", Disposition.Excluded),
            new("ExpectedRosterSha256", "string", Disposition.Excluded),
            new("ExpectedDatabaseEpoch", "string", Disposition.Excluded),
            new("MinimumJournalHeadRevision", "long", Disposition.Excluded),
        ],
        ["RuleOriginalUndoRequest"] =
        [
            new("UndoId", "string", Disposition.RulesUndoEpisode),
            new("SourceOriginal", "RuleOriginalExecutionObservationRequest", Disposition.Value),
            new("SourceRosterIdentity", "RuleOriginalRosterIdentity", Disposition.Value),
            new("SourceReceiptSha256", "string", Disposition.Excluded),
            new("Moves", "IReadOnlyList<RuleOriginalUndoMovePlan>", Disposition.Value),
            new("ReviewedPreviousHeldUndoId", "string?", Disposition.RulesUndoEpisode),
        ],
        ["RuleOriginalUndoMovePlan"] =
        [
            new("OriginalGroupOrdinal", "int", Disposition.Value),
            new("AccountId", "string", Disposition.Account),
            new("MessageId", "string", Disposition.Message),
            new("MessageLocalIncarnationToken", "string", Disposition.Excluded),
            new("ExpectedCommittedPlacementGeneration", "string", Disposition.Excluded),
            new("CurrentFolder", "MailFolder", Disposition.Value),
            new("RestoreFolder", "MailFolder", Disposition.Value),
            new("ProviderKind", "MailProviderKind", Disposition.Value),
            new("ConfirmedProviderLocation", "RemoteMessageLocation?", Disposition.Value),
            new("CreationIdentity", "QueueCreationIdentity?", Disposition.Value),
        ],
        ["RuleOriginalUndoMoveReceipt"] =
        [
            new("OriginalGroupOrdinal", "int", Disposition.Value),
            new("AccountId", "string", Disposition.Account),
            new("MessageId", "string", Disposition.Message),
            new("MessageLocalIncarnationToken", "string", Disposition.Excluded),
            new("AccountIncarnationId", "string", Disposition.Excluded),
            new("PreviousFolderId", "string", Disposition.Folder),
            new("RestoredFolderId", "string", Disposition.Folder),
            new("PreviousPlacementGeneration", "string", Disposition.Excluded),
            new("RestoredPlacementGeneration", "string", Disposition.Excluded),
            new("RestoreOperationId", "string?", Disposition.QueuedOperationEpisode),
            new("RestoreOperationKind", "MessageOperationKind?", Disposition.Value),
        ],
        ["RuleOriginalPreviewCaptureWire"] = RuleOriginalPreviewCaptureWireFields,
        ["RuleOriginalPreviewCaptureWireV5"] = PreviewFutureWireFields,
        ["RuleOriginalPreviewDocumentRuleV5"] = PreviewFutureRuleFields,
        ["MailFutureListRoutingScope"] =
        [
            new("AccountId", "string", Disposition.Value),
            new("AccountIncarnationId", "string", Disposition.Value),
            new("ObservedListId", "string", Disposition.Value),
            new("SourceFolderId", "string", Disposition.Value),
            new("SourceFolderProviderPath", "string", Disposition.Value),
            new("DestinationFolderId", "string", Disposition.Value),
            new("DestinationFolderProviderPath", "string", Disposition.Value),
        ],
        ["RuleOriginalPreviewDocumentRule"] = RuleOriginalPreviewDocumentRuleFields,
        ["RuleOriginalPreviewSource"] =
        [
            new("OriginalOrdinal", "int", Disposition.Value),
            new("Summary", "RuleOriginalPreviewSummary", Disposition.Value),
            new("AccountMatchCount", "int", Disposition.Value),
            new("IsLocalArchive", "bool", Disposition.Value),
            new("ProviderName", "string?", Disposition.Value),
            new("AccountIncarnationId", "string?", Disposition.Excluded),
            new("ProviderKind", "MailProviderKind?", Disposition.Value),
            new("UniquelyObservedSourceFolder", "MailFolder?", Disposition.Value),
            new("PreviewActions", "IReadOnlyList<RuleOriginalPreviewAction>", Disposition.Value),
            new("HeldReason", "string?", Disposition.Value),
        ],
        ["RuleOriginalPreviewSummary"] =
        [
            new("Id", "string?", Disposition.Message),
            new("AccountId", "string?", Disposition.Account),
            new("FolderId", "string?", Disposition.Folder),
            new("From", "string?", Disposition.Value),
            new("To", "IReadOnlyList<string?>?", Disposition.Value),
            new("Cc", "IReadOnlyList<string?>?", Disposition.Value),
            new("Subject", "string?", Disposition.Value),
            new("BodyPreview", "string?", Disposition.Value),
            new("Date", "DateTimeOffset", Disposition.Value),
            new("IsRead", "bool", Disposition.Value),
            new("IsFlagged", "bool", Disposition.Value),
            new("HasAttachments", "bool", Disposition.Value),
            new("ThreadId", "string?", Disposition.Thread),
            new("ProviderMessageId", "string?", Disposition.Digest),
            new("HasKnownDate", "bool", Disposition.Value),
            new("LocalIncarnationToken", "string?", Disposition.Excluded),
        ],
        ["RuleOriginalPreviewAction"] =
        [
            new("RuleId", "string?", Disposition.Value),
            new("RuleName", "string?", Disposition.Value),
            new("RuleOrder", "int", Disposition.Value),
            new("ActionKind", "int", Disposition.Value),
            new("TargetId", "string?", Disposition.Value),
            new("TargetName", "string?", Disposition.Value),
            new("TargetProviderPath", "string?", Disposition.Value),
            new("TargetFolderKind", "int?", Disposition.Value),
            new("HasConflict", "bool", Disposition.Value),
            new("ConflictReason", "string?", Disposition.Value),
            new("PreviewMessageId", "string?", Disposition.Message),
            new("PreviewAccountId", "string?", Disposition.Account),
            new("PreviewSubject", "string?", Disposition.Value),
            new("PreviewSummary", "string?", Disposition.Value),
        ],
        ["RuleOriginalPreviewHeldRule"] =
        [
            new("RuleId", "string?", Disposition.Value),
            new("RuleOrder", "int", Disposition.Value),
            new("MatchAccountId", "string?", Disposition.Value),
            new("ThunderbirdRunFingerprint", "string?", Disposition.ImportRun),
            new("Reason", "string", Disposition.Value),
        ],
        ["MailMessageSummary"] =
        [
            new("Id", "string", Disposition.Message),
            new("AccountId", "string", Disposition.Account),
            new("FolderId", "string", Disposition.Folder),
            new("From", "string", Disposition.Value),
            new("To", "IReadOnlyList<string>", Disposition.Value),
            new("Cc", "IReadOnlyList<string>", Disposition.Value),
            new("Subject", "string", Disposition.Value),
            new("BodyPreview", "string", Disposition.Value),
            new("Date", "DateTimeOffset", Disposition.Value),
            new("IsRead", "bool", Disposition.Value),
            new("IsFlagged", "bool", Disposition.Value),
            new("HasAttachments", "bool", Disposition.Value),
            new("ThreadId", "string?", Disposition.Thread),
            new("ProviderMessageId", "string?", Disposition.Digest),
            new("HasKnownDate", "bool", Disposition.Value),
            new("LocalIncarnationToken", "string?", Disposition.Excluded),
        ],
        ["MailFolder"] =
        [
            new("Id", "string", Disposition.Folder),
            new("AccountId", "string", Disposition.Account),
            new("Name", "string", Disposition.Value),
            new("Kind", "WellKnownFolder", Disposition.Value),
            new("ProviderPath", "string?", Disposition.Value),
            new("TotalCount", "long", Disposition.Value),
            new("UnreadCount", "long", Disposition.Value),
        ],
        ["QueueCreationIdentity"] =
        [
            new("AccountId", "string", Disposition.Account),
            new("AccountIncarnationId", "string", Disposition.Excluded),
            new("ProviderKind", "MailProviderKind", Disposition.Value),
            new("PrimaryAddress", "string", Disposition.Value),
            new("PrincipalIssuer", "string?", Disposition.Excluded),
            new("PrincipalSubject", "string?", Disposition.Excluded),
            new("PrincipalTenantId", "string?", Disposition.Excluded),
            new("ImapWriterGeneration", "string?", Disposition.Excluded),
            new("ImapAuthorityDigest", "string?", Disposition.Excluded),
        ],
        ["RemoteMessageLocation"] =
        [
            new("FolderProviderPath", "string", Disposition.Value),
            new("ProviderMessageId", "string", Disposition.Digest),
            new("UidValidity", "uint?", Disposition.Excluded),
        ],
        ["Episode"] =
        [
            new("Row", "RuleOriginalSourceSqlRow", Disposition.Value),
            new("DocumentGeneration", "string", Disposition.Excluded),
            new("DocumentFingerprint", "string", Disposition.Excluded),
            new("AccountId", "string?", Disposition.Account),
            new("AccountIncarnationId", "string?", Disposition.Excluded),
            new("OriginalMinimumJournalHeadRevision", "long?", Disposition.Excluded),
            new("OriginalMinimumHeadKnowledge", "int", Disposition.Value),
            new("Disposition", "int", Disposition.Value),
            new("CanonicalWholeReason", "string?", Disposition.Value),
            new("CanonicalIdentityFingerprint", "string", Disposition.Excluded),
            new("Roster", "RuleOriginalRosterWire?", Disposition.Value),
            new("AcknowledgedGroups", "IReadOnlyList<RuleOriginalApplyGroupReceipt>", Disposition.Value),
            new("Undo", "RuleOriginalUndoRequest?", Disposition.Value),
            new("Preview", "RuleOriginalPreviewCaptureWire?", Disposition.Value),
            new("UndoOutcomes", "IReadOnlyList<RuleOriginalUndoMoveReceipt>", Disposition.Value),
        ],
    };

    internal static ProfileTransferRulesArchiveData Project(RuleOriginalSourceSqlSnapshot source,
        Func<ProfileTransferRulesRelationshipKey, string?> resolveHistoricalRelationship,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(resolveHistoricalRelationship);
        token.ThrowIfCancellationRequested();
        var ownership = RuleOriginalSourceSqlCodecOwnership.Current ?? throw Invalid();
        if (source.Originals.Count > RuleOriginalExecutionCodec.MaximumSourceSqlRows) throw Invalid();
        // Actual retained catalog122 chooses the successor before any episode
        // graph factories. Rules roster5 remains its unchanged maximum.
        if ((MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SourceCatalogVersion) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SourceCatalogVersion)) &&
            source.MaximumObservedRosterFormat != 5) throw Invalid();
        // Missing typed decodes borrow the SAME frozen validated bytes. Their
        // canonical output buffers are temporary to this genuine invocation.
        using var temporaryOutputs = ownership.TemporaryOutputs();
        try
        {
            var episodes = new ProfileTransferRulesArchiveEpisode[source.Originals.Count];
            for (var ordinal = 0; ordinal < episodes.Length; ordinal++)
            {
                token.ThrowIfCancellationRequested(); var original = source.Originals[ordinal];
                RuleOriginalEncodedPreviewCapture? preview = null;
                IReadOnlyList<RuleOriginalUndoMoveReceipt> undoOutcomes = Array.Empty<RuleOriginalUndoMoveReceipt>();
                if (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(original.Row.RosterFormatVersion) &&
                    (!RuleOriginalExecutionCodec.TryDecodePreviewCapture(original.Row.RosterBytes,
                        original.Row.RosterSha256, out preview) || preview is null)) throw Invalid();
                if (original.Undo is { } undo && original.Row.State == "acknowledged")
                {
                    if (!RuleOriginalUndoCodec.TryDecodeReceipt(undo, original.Row.ReceiptBytes!,
                        original.Row.ReceiptSha256!, out var decodedOutcomes) || decodedOutcomes is null) throw Invalid();
                    undoOutcomes = decodedOutcomes;
                }
                var values = new object?[]
                {
                    original.Row, original.DocumentGeneration, original.DocumentFingerprint, original.AccountId,
                    original.AccountIncarnationId, original.OriginalMinimumJournalHeadRevision,
                    (int)original.OriginalMinimumHeadKnowledge, (int)original.Disposition, original.CanonicalWholeReason,
                    original.CanonicalIdentityFingerprint, original.Roster?.Wire, original.AcknowledgedGroups,
                    original.Undo?.Request, preview?.Wire, undoOutcomes
                };
                episodes[ordinal] = new(ordinal, Model("Episode", values, ordinal, "Episode", resolveHistoricalRelationship, token));
            }
            var data = new ProfileTransferRulesArchiveData(source.ReadState, source.MaximumObservedRosterFormat,
                source.ObservedCatalogSha256, source.ObservedJournalHeadRevision, source.CompleteObservedRowCount,
                source.Fault, Presence(source.ObservedDatabaseEpoch), episodes){SourceCatalogVersion=source.SourceCatalogVersion};
            Require(data, token);
            ownership.StoreActualProduced(data); // Known same invocation before cached temporary cleanup B.
            return data;
        }
        catch (Exception error) { ownership.RecordBodyFailure(error); throw; }
    }

    private static ProfileTransferDocumentValue Model(string name, object?[] values, int ordinal, string path,
        Func<ProfileTransferRulesRelationshipKey, string?> resolver, CancellationToken token)
    {
        if (name == "RuleOriginalPreviewCaptureWire" && values[0] is 5) name = "RuleOriginalPreviewCaptureWireV5";
        var schema = Models[name]; if (values.Length != schema.Length) throw Invalid();
        var rowFormat = name == "RuleOriginalSourceSqlRow" && values[0] is int format ? format : (int?)null;
        var fields = new ProfileTransferDocumentField[schema.Length];
        for (var index = 0; index < fields.Length; index++)
        {
            token.ThrowIfCancellationRequested(); var field = schema[index]; var fieldPath = path + "." + field.Name;
            fields[index] = new(field.Name, ProjectValue(values[index], field.Type, EffectiveAction(name, field, rowFormat),
                ordinal, fieldPath, resolver, token));
        }
        return ProfileTransferDocumentValue.Object(fields);
    }
    private static ProfileTransferDocumentValue ProjectValue(object? value, string type, Disposition action,
        int ordinal, string path, Func<ProfileTransferRulesRelationshipKey, string?> resolver, CancellationToken token)
    {
        if (action == Disposition.Excluded) return ProfileTransferDocumentValue.Excluded(path, Presence(value));
        if (action == Disposition.Digest) return Digest(value as string, path);
        if (action != Disposition.Value)
        {
            var kind = Relation(action); var raw = value as string;
            var reference = string.IsNullOrEmpty(raw) ? null : resolver(new(kind, raw, ordinal, path));
            if (reference is not null && (reference == raw || !Reference(reference))) throw Invalid();
            return ProfileTransferDocumentValue.Object([
                new("Kind", Number((int)kind)), new("Presence", Number((int)Presence(value))),
                new("Reference", reference is null ? ProfileTransferDocumentValue.Null() : ProfileTransferDocumentValue.String(reference))]);
        }
        if (value is null) return ProfileTransferDocumentValue.Null();
        if (type.EndsWith('?')) type = type[..^1];
        if (type.StartsWith("IReadOnlyList<", StringComparison.Ordinal))
        {
            var items = value as IReadOnlyList<object?> ?? throw Invalid(); var element = type[14..^1];
            var projected = new ProfileTransferDocumentValue[items.Count];
            for (var index = 0; index < projected.Length; index++)
                projected[index] = ProjectValue(items[index], element, Disposition.Value, ordinal,
                    path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", resolver, token);
            return ProfileTransferDocumentValue.List(projected);
        }
        if (value is string text) return ProfileTransferDocumentValue.String(text);
        if (value is bool boolean) return ProfileTransferDocumentValue.BooleanValue(boolean);
        if (value is DateTimeOffset date) return ProfileTransferDocumentValue.String(date.ToString("O", CultureInfo.InvariantCulture));
        if (value is int integer) return Number(integer); if (value is long large) return Number(large);
        if (value is RuleApplyActionKind actionKind) return Number((int)actionKind);
        if (value is MailProviderKind provider) return Number((int)provider);
        if (value is WellKnownFolder folder) return Number((int)folder);
        if (value is MessageOperationKind operation) return Number((int)operation);
        if (value is RuleOriginalPreviewCaptureDisposition disposition) return Number((int)disposition);
        if (type == "RuleOriginalPreviewDocumentRuleV5" && value is RuleOriginalPreviewDocumentRule futureRule)
            return Model("RuleOriginalPreviewDocumentRuleV5", [futureRule.Id, futureRule.Name, futureRule.Order,
                futureRule.IsEnabled, futureRule.MatchField, futureRule.Pattern, futureRule.ActionKind,
                futureRule.TargetId, futureRule.TargetName, futureRule.TargetProviderPath, futureRule.TargetAccountId,
                futureRule.StopProcessing, futureRule.MatchAccountId, futureRule.MatchFolderIds,
                futureRule.ThunderbirdImportRunFingerprint, futureRule.ThunderbirdImportCreationToken,
                futureRule.ThunderbirdImportCustody, futureRule.FutureListRoutingScope], ordinal, path, resolver, token);
        return value switch
        {
            RuleOriginalSourceSqlRow actual => Model("RuleOriginalSourceSqlRow", [actual.RosterFormatVersion, actual.ExecutionId, actual.DatabaseEpoch, actual.ProfileFingerprint, actual.StoredRequestFingerprint, actual.RosterSha256, actual.RosterBytes, actual.GroupCount, actual.StoredActionCount, actual.State, actual.ReceiptSha256, actual.ReceiptBytes, actual.CreatedAtUtcText, actual.TerminalAtUtcText, actual.CapturedDisposition, actual.SourceExecutionId, actual.PriorHeldUndoId, actual.ReservationRevision, actual.TerminalRevision, actual.StoredHeldReason], ordinal, path, resolver, token),
            RuleOriginalRosterWire actual when actual.FormatVersion==4 => Model("RuleOriginalRosterWireV4",
                [actual.FormatVersion,actual.DocumentGeneration,actual.DocumentFingerprint,actual.AccountId,actual.AccountIncarnationId,
                    actual.EligibleGroups,actual.HeldSources,actual.FutureOrigin],ordinal,path,resolver,token),
            RuleOriginalFutureOrigin actual => Model("RuleOriginalFutureOrigin",[actual.ActivationId,actual.ActivationRevision,(long)actual.ObservedUid,
                actual.WorkRevision,actual.OriginalPageId,actual.OriginalPageRevision,(long)actual.SourceUidValidity,(long)actual.ActivationUidnextFloor,
                actual.Scope,actual.OperationalFingerprint,actual.StopProcessing,actual.ContentWitness,actual.RawPointerWitness,actual.RawMimeSha256,
                actual.ObservedListId],ordinal,path,resolver,token),
            RuleOriginalRosterWire actual => Model("RuleOriginalRosterWire", [actual.FormatVersion, actual.DocumentGeneration, actual.DocumentFingerprint, actual.AccountId, actual.AccountIncarnationId, actual.EligibleGroups, actual.HeldSources], ordinal, path, resolver, token),
            RuleOriginalRosterGroupWire actual => Model("RuleOriginalRosterGroupWire", [actual.ExpectedMessage, actual.MessageLocalIncarnationToken, actual.ExpectedSourceFolder, actual.ExpectedProviderKind, actual.Actions, actual.CreationIdentity], ordinal, path, resolver, token),
            RuleOriginalRosterIdentity actual => Model("RuleOriginalRosterIdentity", [actual.DocumentGeneration, actual.DocumentFingerprint, actual.AccountId, actual.AccountIncarnationId], ordinal, path, resolver, token),
            RuleApplyActionProposal actual => Model("RuleApplyActionProposal", [actual.RuleId, actual.RuleName, actual.RuleOrder, actual.Kind, actual.TargetId, actual.TargetName, actual.TargetProviderPath, actual.TargetFolderKind], ordinal, path, resolver, token),
            RuleOriginalApplyHeldSource actual => Model("RuleOriginalApplyHeldSource", [actual.AccountId, actual.MessageId, actual.Reason], ordinal, path, resolver, token),
            RuleOriginalApplyGroupReceipt actual when actual.FuturePostQueueContentWitness is not null => Model("RuleOriginalApplyGroupReceiptV4",
                [actual.AccountId,actual.MessageId,actual.Actions,actual.MessageLocalIncarnationToken,actual.AccountIncarnationId,
                    actual.FuturePostQueueContentWitness],ordinal,path,resolver,token),
            RuleOriginalApplyGroupReceipt actual => Model("RuleOriginalApplyGroupReceipt", [actual.AccountId, actual.MessageId, actual.Actions, actual.MessageLocalIncarnationToken, actual.AccountIncarnationId], ordinal, path, resolver, token),
            RuleApplyActionReceipt actual => Model("RuleApplyActionReceipt", [actual.RuleId, actual.Kind, actual.OperationId, actual.OperationKind, actual.PreviousFolderId, actual.PreviousPlacementGeneration, actual.CommittedPlacementGeneration], ordinal, path, resolver, token),
            RuleOriginalExecutionObservationRequest actual => Model("RuleOriginalExecutionObservationRequest", [actual.ExecutionId, actual.ProfileFingerprint, actual.RequestFingerprint, actual.ExpectedRosterSha256, actual.ExpectedDatabaseEpoch, actual.MinimumJournalHeadRevision], ordinal, path, resolver, token),
            RuleOriginalUndoRequest actual => Model("RuleOriginalUndoRequest", [actual.UndoId, actual.SourceOriginal, actual.SourceRosterIdentity, actual.SourceReceiptSha256, actual.Moves, actual.ReviewedPreviousHeldUndoId], ordinal, path, resolver, token),
            RuleOriginalUndoMovePlan actual => Model("RuleOriginalUndoMovePlan", [actual.OriginalGroupOrdinal, actual.AccountId, actual.MessageId, actual.MessageLocalIncarnationToken, actual.ExpectedCommittedPlacementGeneration, actual.CurrentFolder, actual.RestoreFolder, actual.ProviderKind, actual.ConfirmedProviderLocation, actual.CreationIdentity], ordinal, path, resolver, token),
            RuleOriginalUndoMoveReceipt actual => Model("RuleOriginalUndoMoveReceipt", [actual.OriginalGroupOrdinal, actual.AccountId, actual.MessageId, actual.MessageLocalIncarnationToken, actual.AccountIncarnationId, actual.PreviousFolderId, actual.RestoredFolderId, actual.PreviousPlacementGeneration, actual.RestoredPlacementGeneration, actual.RestoreOperationId, actual.RestoreOperationKind], ordinal, path, resolver, token),
            MailFutureListRoutingScope actual => Model("MailFutureListRoutingScope", [actual.AccountId,
                actual.AccountIncarnationId, actual.ObservedListId, actual.SourceFolderId, actual.SourceFolderProviderPath,
                actual.DestinationFolderId, actual.DestinationFolderProviderPath], ordinal, path, resolver, token),
            RuleOriginalPreviewCaptureWire actual => Model("RuleOriginalPreviewCaptureWire", [actual.FormatVersion, actual.DocumentGeneration, actual.DocumentFingerprint, actual.Disposition, actual.WholeReason, actual.SavedRules, actual.Sources, actual.HeldRules], ordinal, path, resolver, token),
            RuleOriginalPreviewDocumentRule actual => Model("RuleOriginalPreviewDocumentRule", [actual.Id, actual.Name, actual.Order, actual.IsEnabled, actual.MatchField, actual.Pattern, actual.ActionKind, actual.TargetId, actual.TargetName, actual.TargetProviderPath, actual.TargetAccountId, actual.StopProcessing, actual.MatchAccountId, actual.MatchFolderIds, actual.ThunderbirdImportRunFingerprint, actual.ThunderbirdImportCreationToken, actual.ThunderbirdImportCustody], ordinal, path, resolver, token),
            RuleOriginalPreviewSource actual => Model("RuleOriginalPreviewSource", [actual.OriginalOrdinal, actual.Summary, actual.AccountMatchCount, actual.IsLocalArchive, actual.ProviderName, actual.AccountIncarnationId, actual.ProviderKind, actual.UniquelyObservedSourceFolder, actual.PreviewActions, actual.HeldReason], ordinal, path, resolver, token),
            RuleOriginalPreviewSummary actual => Model("RuleOriginalPreviewSummary", [actual.Id, actual.AccountId, actual.FolderId, actual.From, actual.To, actual.Cc, actual.Subject, actual.BodyPreview, actual.Date, actual.IsRead, actual.IsFlagged, actual.HasAttachments, actual.ThreadId, actual.ProviderMessageId, actual.HasKnownDate, actual.LocalIncarnationToken], ordinal, path, resolver, token),
            RuleOriginalPreviewAction actual => Model("RuleOriginalPreviewAction", [actual.RuleId, actual.RuleName, actual.RuleOrder, actual.ActionKind, actual.TargetId, actual.TargetName, actual.TargetProviderPath, actual.TargetFolderKind, actual.HasConflict, actual.ConflictReason, actual.PreviewMessageId, actual.PreviewAccountId, actual.PreviewSubject, actual.PreviewSummary], ordinal, path, resolver, token),
            RuleOriginalPreviewHeldRule actual => Model("RuleOriginalPreviewHeldRule", [actual.RuleId, actual.RuleOrder, actual.MatchAccountId, actual.ThunderbirdRunFingerprint, actual.Reason], ordinal, path, resolver, token),
            MailMessageSummary actual => Model("MailMessageSummary", [actual.Id, actual.AccountId, actual.FolderId, actual.From, actual.To, actual.Cc, actual.Subject, actual.BodyPreview, actual.Date, actual.IsRead, actual.IsFlagged, actual.HasAttachments, actual.ThreadId, actual.ProviderMessageId, actual.HasKnownDate, actual.LocalIncarnationToken], ordinal, path, resolver, token),
            MailFolder actual => Model("MailFolder", [actual.Id, actual.AccountId, actual.Name, actual.Kind, actual.ProviderPath, actual.TotalCount, actual.UnreadCount], ordinal, path, resolver, token),
            QueueCreationIdentity actual => Model("QueueCreationIdentity", [actual.AccountId, actual.AccountIncarnationId, actual.ProviderKind, actual.PrimaryAddress, actual.PrincipalIssuer, actual.PrincipalSubject, actual.PrincipalTenantId, actual.ImapWriterGeneration, actual.ImapAuthorityDigest], ordinal, path, resolver, token),
            RemoteMessageLocation actual => Model("RemoteMessageLocation", [actual.FolderProviderPath, actual.ProviderMessageId, actual.UidValidity], ordinal, path, resolver, token),
            _ => throw Invalid()
        };
    }
    private static ProfileTransferDocumentValue Digest(string? value, string category)
    {
        string? digest = null;
        if (value is not null)
        {
            var actual = RuleOriginalSourceSqlCodecOwnership.Current ?? throw Invalid();
            using var bytes = actual.Produce(() => Utf8.GetBytes(value));
            try { digest = RuleOriginalExecutionCodec.Hash(bytes.Value); }
            catch (Exception error) { bytes.RecordBodyFailure(error); actual.RecordBodyFailure(error); throw; }
        }
        return ProfileTransferDocumentValue.Object([
            new("Category", ProfileTransferDocumentValue.String(category)),
            new("Presence", Number((int)Presence(value))),
            new("Sha256", digest is null ? ProfileTransferDocumentValue.Null() : ProfileTransferDocumentValue.String(digest))]);
    }
    private static Disposition EffectiveAction(string model, Field field, long? rowFormat) =>
        model == "RuleOriginalSourceSqlRow" && field.Name == "ExecutionId" && rowFormat == 3
            ? Disposition.RulesUndoEpisode : field.Action;
    private static ProfileTransferRulesRelationKind Relation(Disposition action) => action switch
    {
        Disposition.RulesEpisode => ProfileTransferRulesRelationKind.RulesEpisode,
        Disposition.RulesUndoEpisode => ProfileTransferRulesRelationKind.RulesUndoEpisode,
        Disposition.QueuedOperationEpisode => ProfileTransferRulesRelationKind.QueuedOperationEpisode,
        Disposition.ImportRun => ProfileTransferRulesRelationKind.ImportRun,
        Disposition.Account => ProfileTransferRulesRelationKind.Account,
        Disposition.Message => ProfileTransferRulesRelationKind.Message,
        Disposition.Folder => ProfileTransferRulesRelationKind.Folder,
        Disposition.Thread => ProfileTransferRulesRelationKind.Thread,
        _ => throw Invalid()
    };
    private static ProfileTransferDocumentExcludedPresence Presence(object? value) => value switch
    {
        null => ProfileTransferDocumentExcludedPresence.Null,
        string text when text.Length == 0 => ProfileTransferDocumentExcludedPresence.Empty,
        IReadOnlyCollection<byte> bytes when bytes.Count == 0 => ProfileTransferDocumentExcludedPresence.Empty,
        _ => ProfileTransferDocumentExcludedPresence.Present
    };
    private static ProfileTransferDocumentValue Number(long value) =>
        ProfileTransferDocumentValue.Number(value.ToString(CultureInfo.InvariantCulture));
    private static bool Reference(string value) => value.Length is > 0 and <= 256 &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');
    private static bool Hex(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static InvalidDataException Invalid() => new("The inert Rules archive is malformed or held.");

    // No source lengths or parsed values authorize a stage. This measurement is
    // used only after the caller has retained its actual output registry slot.
    public static long Measure(ProfileTransferRulesArchiveData data, CancellationToken token)
    {
        Require(data, token);
        long length = 8 + (data.SourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog?4:0) + 1 + 1 + (data.MaximumObservedRosterFormat.HasValue ? 4 : 0) +
            OptionalTextSize(data.SourceCatalogSha256) + 1 + (data.HistoricalJournalHead.HasValue ? 8 : 0) +
            1 + (data.ObservedRowCount.HasValue ? 4 : 0) + 1 + (data.SourceFault.HasValue ? 1 : 0) + 1 + 4;
        foreach (var episode in data.Episodes) length = checked(length + 4 + NodeSize(episode.Content, token));
        if (length > MaximumStageBytes) throw Invalid(); return length;
    }
    private static long OptionalTextSize(string? value) => 1 + (value is null ? 0 : 4L + Utf8.GetByteCount(value));
    private static long NodeSize(ProfileTransferDocumentValue node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); long length = 1;
        switch (node.Kind)
        {
            case ProfileTransferDocumentValueKind.Null: break;
            case ProfileTransferDocumentValueKind.Boolean: length++; break;
            case ProfileTransferDocumentValueKind.Text: case ProfileTransferDocumentValueKind.Number:
                length = checked(length + 4 + Utf8.GetByteCount(node.Text!)); break;
            case ProfileTransferDocumentValueKind.Excluded:
                length = checked(length + 4 + Utf8.GetByteCount(node.Text!) + 1); break;
            case ProfileTransferDocumentValueKind.List:
                length += 4; foreach (var item in node.Items) length = checked(length + NodeSize(item, token)); break;
            case ProfileTransferDocumentValueKind.Object:
                length += 4; foreach (var field in node.Fields)
                    length = checked(length + 4 + Utf8.GetByteCount(field.Name) + NodeSize(field.Value, token)); break;
            default: throw Invalid();
        }
        return length;
    }

    /// <summary>The sink must independently copy each borrowed <=64KiB chunk
    /// before native-facing IO, and retain its own task and cached physical B.
    /// Source and global/output retirement remain the real caller's ownership.</summary>
    public static async Task<long> WriteStreamingAsync(ProfileTransferQueuedProjection actualProjection,
        ProfileTransferRulesArchiveData data,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> actualCopiedStageSink, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection); ArgumentNullException.ThrowIfNull(actualCopiedStageSink);
        long offered = 0;
        await actualProjection.ConsumeAsync(async () =>
        {
            var expected = Measure(data, token); // Whole closed grammar before the first sink.
            var writer = actualProjection.Run(() => new StreamingWriter(
                actualProjection.AllocateBytes(ProfileTransferEnvelopeLimits.PlaintextChunkBytes),
                actualCopiedStageSink, expected, token));
            await writer.HeaderAsync(StopRetentionAndVcardOriginFormat.IsSourceCatalog(data.SourceCatalogVersion)?StopRetentionAndVcardOriginFormat.RulesArchive:MailSubscriptionCurrentActionsFormat.IsSourceCatalog(data.SourceCatalogVersion)?MailSubscriptionCurrentActionsFormat.RulesArchive:MailCleaningCohortStorageFormat.IsSourceCatalog(data.SourceCatalogVersion)?MailCleaningCohortStorageFormat.RulesArchive:MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(data.SourceCatalogVersion)?MimeCleaningProtectionEvidenceFormat.RulesArchive:data.SourceCatalogVersion==119?3:data.MaximumObservedRosterFormat==5?2:1).ConfigureAwait(false);
            if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(data.SourceCatalogVersion))await writer.I32Async(StopRetentionAndVcardOriginFormat.SourceCatalog).ConfigureAwait(false);
            else if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(data.SourceCatalogVersion))await writer.I32Async(MailSubscriptionCurrentActionsFormat.SourceCatalog).ConfigureAwait(false);
            else if(MailCleaningCohortStorageFormat.IsSourceCatalog(data.SourceCatalogVersion))await writer.I32Async(MailCleaningCohortStorageFormat.SourceCatalog).ConfigureAwait(false);
            else if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(data.SourceCatalogVersion))await writer.I32Async(MimeCleaningProtectionEvidenceFormat.SourceCatalog).ConfigureAwait(false);
            else if(data.SourceCatalogVersion==119)await writer.I32Async(119).ConfigureAwait(false);
            await writer.ByteAsync((byte)data.ReadState).ConfigureAwait(false);
            await writer.NullableI32Async(data.MaximumObservedRosterFormat).ConfigureAwait(false);
            await writer.OptionalTextAsync(data.SourceCatalogSha256).ConfigureAwait(false);
            await writer.NullableI64Async(data.HistoricalJournalHead).ConfigureAwait(false);
            await writer.NullableI32Async(data.ObservedRowCount).ConfigureAwait(false);
            await writer.ByteAsync(data.SourceFault.HasValue ? (byte)1 : (byte)0).ConfigureAwait(false);
            if (data.SourceFault is { } fault) await writer.ByteAsync((byte)fault).ConfigureAwait(false);
            await writer.ByteAsync((byte)data.SourceEpochExcludedPresence).ConfigureAwait(false);
            await writer.I32Async(data.Episodes.Count).ConfigureAwait(false);
            foreach (var episode in data.Episodes)
            {
                await writer.I32Async(episode.SourceOrdinal).ConfigureAwait(false);
                await writer.NodeAsync(episode.Content).ConfigureAwait(false);
            }
            await writer.FinishAsync().ConfigureAwait(false); offered = writer.Offered;
        }).ConfigureAwait(false);
        return offered;
    }
    private sealed class StreamingWriter(byte[] actualChunk,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink, long expected, CancellationToken token)
    {
        private int used; private Task? actualSinkTask;
        internal long Offered { get; private set; }
        private async Task FlushAsync()
        {
            token.ThrowIfCancellationRequested(); if (used == 0) return;
            actualSinkTask = sink(actualChunk.AsMemory(0, used), token) ?? throw Invalid();
            await actualSinkTask.ConfigureAwait(false); Offered = checked(Offered + used); used = 0;
            if (Offered > expected) throw Invalid();
        }
        internal async Task HeaderAsync(int family)
        { foreach (var value in family==StopRetentionAndVcardOriginFormat.RulesArchive?"TPRA0007":family==MailSubscriptionCurrentActionsFormat.RulesArchive?"TPRA0006":family==MailCleaningCohortStorageFormat.RulesArchive?"TPRA0005":family==MimeCleaningProtectionEvidenceFormat.RulesArchive?"TPRA0004":family==3?"TPRA0003":family==2?"TPRA0002":"TPRA0001") await ByteAsync((byte)value).ConfigureAwait(false); }
        internal async Task ByteAsync(byte value)
        { if (used == actualChunk.Length) await FlushAsync().ConfigureAwait(false); actualChunk[used++] = value; }
        internal async Task I32Async(int value)
        {
            for (var shift = 0; shift < 32; shift += 8) await ByteAsync((byte)((uint)value >> shift)).ConfigureAwait(false);
        }
        private async Task I64Async(long value)
        {
            for (var shift = 0; shift < 64; shift += 8) await ByteAsync((byte)((ulong)value >> shift)).ConfigureAwait(false);
        }
        internal async Task NullableI32Async(int? value)
        { await ByteAsync(value.HasValue ? (byte)1 : (byte)0).ConfigureAwait(false); if (value is { } actual) await I32Async(actual).ConfigureAwait(false); }
        internal async Task NullableI64Async(long? value)
        { await ByteAsync(value.HasValue ? (byte)1 : (byte)0).ConfigureAwait(false); if (value is { } actual) await I64Async(actual).ConfigureAwait(false); }
        internal async Task OptionalTextAsync(string? value)
        { await ByteAsync(value is null ? (byte)0 : (byte)1).ConfigureAwait(false); if (value is not null) await TextAsync(value).ConfigureAwait(false); }
        private async Task TextAsync(string value)
        {
            await I32Async(Utf8.GetByteCount(value)).ConfigureAwait(false); var offset = 0;
            // UTF8 is written directly into the preowned chunk. A pair is never
            // split into two independently encoded malformed surrogates.
            while (offset < value.Length)
            {
                if (actualChunk.Length - used < 4) await FlushAsync().ConfigureAwait(false);
                var characters = Math.Min((actualChunk.Length - used) / 3, value.Length - offset);
                if (characters > 0 && offset + characters < value.Length && char.IsHighSurrogate(value[offset + characters - 1])) characters--;
                if (characters == 0) characters = char.IsHighSurrogate(value[offset]) ? 2 : 1;
                used += Utf8.GetBytes(value.AsSpan(offset, characters), actualChunk.AsSpan(used)); offset += characters;
            }
        }
        internal async Task NodeAsync(ProfileTransferDocumentValue node)
        {
            token.ThrowIfCancellationRequested(); await ByteAsync((byte)node.Kind).ConfigureAwait(false);
            switch (node.Kind)
            {
                case ProfileTransferDocumentValueKind.Null: break;
                case ProfileTransferDocumentValueKind.Boolean: await ByteAsync(node.Boolean ? (byte)1 : (byte)0).ConfigureAwait(false); break;
                case ProfileTransferDocumentValueKind.Text: case ProfileTransferDocumentValueKind.Number:
                    await TextAsync(node.Text!).ConfigureAwait(false); break;
                case ProfileTransferDocumentValueKind.Excluded:
                    await TextAsync(node.Text!).ConfigureAwait(false); await ByteAsync((byte)node.ExcludedPresence).ConfigureAwait(false); break;
                case ProfileTransferDocumentValueKind.List:
                    await I32Async(node.Items.Count).ConfigureAwait(false);
                    foreach (var item in node.Items) await NodeAsync(item).ConfigureAwait(false); break;
                case ProfileTransferDocumentValueKind.Object:
                    await I32Async(node.Fields.Count).ConfigureAwait(false);
                    foreach (var field in node.Fields)
                    { await TextAsync(field.Name).ConfigureAwait(false); await NodeAsync(field.Value).ConfigureAwait(false); } break;
                default: throw Invalid();
            }
        }
        internal async Task FinishAsync()
        { await FlushAsync().ConfigureAwait(false); if (Offered != expected) throw Invalid(); }
    }

    // This pass reads the same closed wire without allocating models, strings,
    // queues or provisional arrays. It is an owned-capacity estimate, not an
    // original SQL proof or a managed/native runtime heap guarantee.
    public readonly record struct DecodeFootprint(long ModeledBytes, long ReferenceDestinations,
        int EpisodeCount, int MaximumTextCharacters);
    public static DecodeFootprint InspectDecodeFootprint(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        if ((long)bytes.Length > MaximumStageBytes) throw Invalid();
        var scan = new FootprintReader(bytes, token); scan.Header(); scan.End();
        return scan.Footprint;
    }
    public static byte CopyEpisodeRosterFormat(ProfileTransferRulesArchiveEpisode episode)
    {
        ArgumentNullException.ThrowIfNull(episode);
        var value = Integer(Get(Get(episode.Content, "Row"), "RosterFormatVersion"));
        if (value is not (1 or 2 or 3 or 4 or 5)) throw Invalid(); return (byte)value;
    }
    private ref struct FootprintReader(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        private readonly ReadOnlySpan<byte> sourceBytes = bytes;
        private int position, episodes, largestText;
        private long nodes, fields, elements, characters;
        internal DecodeFootprint Footprint
        {
            get
            {
                // Eager 4096 invocation backing and true close snapshots are
                // distinct from all provisional/immutable list/object arrays,
                // OrderBy key/index/backing overlap, field/episode wrappers and
                // serial UTF16 scratch. The model/path validation slack follows
                // each actual wire node; byte input is charged by its caller.
                var references = checked(3L * 4096 + 128 + 4L * episodes +
                    4L * nodes + 6L * elements + 8L * fields);
                var modeled = checked(65536L + 512L * nodes + 128L * fields +
                    128L * episodes + 4L * characters + references * IntPtr.Size);
                return new(modeled, references, episodes, largestText);
            }
        }
        private ReadOnlySpan<byte> Take(int length)
        { if (length < 0 || length > sourceBytes.Length - position) throw Invalid(); var part = sourceBytes.Slice(position, length); position += length; return part; }
        private byte Byte() => Take(1)[0];
        private int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private bool Boolean() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        private int Count(int maximum)
        { var value = I32(); if (value < 0 || value > maximum || value > sourceBytes.Length - position) throw Invalid(); return value; }
        private void Text()
        {
            var part = Take(Count(RuleOriginalExecutionCodec.MaximumTextCharacters * 3));
            var length = Utf8.GetCharCount(part);
            characters = checked(characters + length); largestText = Math.Max(largestText, length);
        }
        internal void Header()
        {
            var framing = Take(8); var futurePreview = framing.SequenceEqual("TPRA0002"u8);
            var futureExecution=framing.SequenceEqual("TPRA0003"u8);
            var cleaningEvidence=framing.SequenceEqual("TPRA0004"u8);
            var frozenCleaning=framing.SequenceEqual("TPRA0005"u8);
            var stopRetention=framing.SequenceEqual("TPRA0007"u8);
            var currentActions=framing.SequenceEqual("TPRA0006"u8);
            if (!stopRetention && !currentActions && !frozenCleaning && !cleaningEvidence && !futureExecution && !futurePreview && !framing.SequenceEqual("TPRA0001"u8)) throw Invalid();
            if(stopRetention && I32()!=StopRetentionAndVcardOriginFormat.SourceCatalog || currentActions && I32()!=MailSubscriptionCurrentActionsFormat.SourceCatalog || frozenCleaning && I32()!=MailCleaningCohortStorageFormat.SourceCatalog || futureExecution && I32()!=119 || cleaningEvidence && I32()!=MimeCleaningProtectionEvidenceFormat.SourceCatalog)throw Invalid();
            _ = Byte(); var maximum = Boolean() ? I32() : (int?)null;
            if ((futurePreview||futureExecution||cleaningEvidence||frozenCleaning||currentActions||stopRetention) != (maximum == 5)) throw Invalid();
            if (Boolean()) Text();
            if (Boolean()) _ = Take(8); if (Boolean()) _ = I32();
            if (Boolean()) _ = Byte(); _ = Byte();
            episodes = Count(RuleOriginalExecutionCodec.MaximumSourceSqlRows);
            for (var index = 0; index < episodes; index++) { _ = I32(); Node(0); }
        }
        private void Node(int depth)
        {
            token.ThrowIfCancellationRequested(); if (depth > 32) throw Invalid();
            nodes = checked(nodes + 1);
            switch ((ProfileTransferDocumentValueKind)Byte())
            {
                case ProfileTransferDocumentValueKind.Null: break;
                case ProfileTransferDocumentValueKind.Boolean: _ = Boolean(); break;
                case ProfileTransferDocumentValueKind.Text:
                case ProfileTransferDocumentValueKind.Number: Text(); break;
                case ProfileTransferDocumentValueKind.Excluded: Text(); _ = Byte(); break;
                case ProfileTransferDocumentValueKind.List:
                    var count = Count(RuleOriginalExecutionCodec.MaximumActions); elements = checked(elements + count);
                    for (var index = 0; index < count; index++) Node(depth + 1); break;
                case ProfileTransferDocumentValueKind.Object:
                    var countFields = Count(32); fields = checked(fields + countFields);
                    for (var index = 0; index < countFields; index++) { Text(); Node(depth + 1); } break;
                default: throw Invalid();
            }
        }
        internal void End() { if (position != sourceBytes.Length) throw Invalid(); }
    }

    /// <summary>Input is borrowed for this real retained projection invocation.
    /// Decode does not adopt a stage, issue a source/result, or restore a Rules row.</summary>
    public static ProfileTransferRulesArchiveData Decode(ProfileTransferQueuedProjection actualProjection,
        ReadOnlyMemory<byte> borrowedCanonicalBytes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection);
        return actualProjection.Run(() =>
        {
        token.ThrowIfCancellationRequested(); var reader = new Reader(actualProjection, borrowedCanonicalBytes.Span, token);
        var framing = reader.Take(8); var futurePreview = framing.SequenceEqual("TPRA0002"u8);
        var futureExecution=framing.SequenceEqual("TPRA0003"u8);
            var cleaningEvidence=framing.SequenceEqual("TPRA0004"u8);
            var frozenCleaning=framing.SequenceEqual("TPRA0005"u8);
            var stopRetention=framing.SequenceEqual("TPRA0007"u8);
            var currentActions=framing.SequenceEqual("TPRA0006"u8);
        if (!stopRetention && !currentActions && !frozenCleaning && !cleaningEvidence && !futureExecution && !futurePreview && !framing.SequenceEqual("TPRA0001"u8)) throw Invalid();
        int? sourceCatalogVersion=(stopRetention || currentActions || frozenCleaning || cleaningEvidence || futureExecution)?reader.I32():null;
        if(stopRetention && !StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalogVersion) || currentActions && !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalogVersion) || frozenCleaning && !MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalogVersion) || futureExecution && sourceCatalogVersion!=119 || cleaningEvidence && !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(sourceCatalogVersion))throw Invalid();
        var state = (RuleOriginalSourceSqlReadState)reader.Byte(); var format = reader.NullableI32();
        if ((futurePreview||futureExecution||cleaningEvidence||frozenCleaning||currentActions||stopRetention) != (format == 5)) throw Invalid();
        var catalog = reader.OptionalText(); var head = reader.NullableI64(); var count = reader.NullableI32();
        RuleOriginalSourceSqlFault? fault = reader.Boolean() ? (RuleOriginalSourceSqlFault)reader.Byte() : null;
        var epochPresence = (ProfileTransferDocumentExcludedPresence)reader.Byte();
        var episodeCount = reader.Count(RuleOriginalExecutionCodec.MaximumSourceSqlRows);
        var episodes = new ProfileTransferRulesArchiveEpisode[episodeCount];
        for (var ordinal = 0; ordinal < episodes.Length; ordinal++) episodes[ordinal] = new(reader.I32(), reader.Node(0));
        reader.End(); var data = new ProfileTransferRulesArchiveData(state, format, catalog, head, count, fault, epochPresence, episodes){SourceCatalogVersion=sourceCatalogVersion};
        Require(data, token); return data;
        });
    }
    private ref struct Reader(ProfileTransferQueuedProjection actualOwner, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        private readonly ReadOnlySpan<byte> sourceBytes = bytes;
        private int position;
        internal ReadOnlySpan<byte> Take(int length)
        { if (length < 0 || length > sourceBytes.Length - position) throw Invalid(); var result = sourceBytes.Slice(position, length); position += length; return result; }
        internal byte Byte() => Take(1)[0];
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal bool Boolean() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal int? NullableI32() => Boolean() ? I32() : null;
        internal long? NullableI64() => Boolean() ? I64() : null;
        internal int Count(int maximum)
        { var count = I32(); if (count < 0 || count > maximum || count > sourceBytes.Length - position) throw Invalid(); return count; }
        internal string? OptionalText() => Boolean() ? Text() : null;
        private string Text()
        {
            var source = Take(Count(RuleOriginalExecutionCodec.MaximumTextCharacters * 3));
            var scratch = actualOwner.AllocateCharacters(Utf8.GetCharCount(source)); Exception? first = null; string? known = null;
            try { var written = Utf8.GetChars(source, scratch); known = new string(scratch, 0, written); }
            catch (Exception error) { first = error; actualOwner.RecordBodyFailure(error); }
            finally { try { actualOwner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known!;
        }
        internal ProfileTransferDocumentValue Node(int depth)
        {
            token.ThrowIfCancellationRequested(); if (depth > 32) throw Invalid();
            var kind = (ProfileTransferDocumentValueKind)Byte();
            switch (kind)
            {
                case ProfileTransferDocumentValueKind.Null: return ProfileTransferDocumentValue.Null();
                case ProfileTransferDocumentValueKind.Boolean: return ProfileTransferDocumentValue.BooleanValue(Boolean());
                case ProfileTransferDocumentValueKind.Text: return ProfileTransferDocumentValue.String(Text());
                case ProfileTransferDocumentValueKind.Number: return ProfileTransferDocumentValue.Number(Text());
                case ProfileTransferDocumentValueKind.Excluded:
                    var category = Text(); return ProfileTransferDocumentValue.Excluded(category, (ProfileTransferDocumentExcludedPresence)Byte());
                case ProfileTransferDocumentValueKind.List:
                    var count = Count(RuleOriginalExecutionCodec.MaximumActions);
                    var items = new ProfileTransferDocumentValue[count];
                    for (var index = 0; index < items.Length; index++) items[index] = Node(depth + 1);
                    return ProfileTransferDocumentValue.List(items);
                case ProfileTransferDocumentValueKind.Object:
                    var fieldCount = Count(32); var fields = new ProfileTransferDocumentField[fieldCount]; string? previous = null;
                    for (var index = 0; index < fields.Length; index++)
                    {
                        var name = Text(); if (previous is not null && string.CompareOrdinal(previous, name) >= 0) throw Invalid();
                        previous = name; fields[index] = new(name, Node(depth + 1));
                    }
                    return ProfileTransferDocumentValue.Object(fields);
                default: throw Invalid();
            }
        }
        internal void End() { if (position != sourceBytes.Length) throw Invalid(); }
    }

    private static void Require(ProfileTransferRulesArchiveData data, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(data); token.ThrowIfCancellationRequested();
        if(data.SourceCatalogVersion is not (null or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) || data.SourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog && data.MaximumObservedRosterFormat!=5 ||
            data.SourceCatalogVersion is null && data.Episodes.Any(episode=>CopyEpisodeRosterFormat(episode)==4))throw Invalid();
        if (!Enum.IsDefined(data.ReadState) || data.MaximumObservedRosterFormat is not (null or 1 or 2 or 3 or 5) ||
            data.SourceCatalogSha256 is { } catalog && !Hex(catalog) || data.HistoricalJournalHead < 0 ||
            data.ObservedRowCount is < 0 or > RuleOriginalExecutionCodec.MaximumSourceSqlRows ||
            data.SourceFault is { } fault && !Enum.IsDefined(fault) ||
            data.Episodes.Count > RuleOriginalExecutionCodec.MaximumSourceSqlRows ||
            data.SourceEpochExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Null or ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
        var observed = data.ReadState is RuleOriginalSourceSqlReadState.Complete or RuleOriginalSourceSqlReadState.Incomplete;
        if (observed)
        {
            if (data.MaximumObservedRosterFormat is null || data.SourceCatalogSha256 is null ||
                data.HistoricalJournalHead is null || data.ObservedRowCount is null ||
                data.SourceEpochExcludedPresence != ProfileTransferDocumentExcludedPresence.Present ||
                data.Episodes.Count > data.ObservedRowCount ||
                data.ReadState == RuleOriginalSourceSqlReadState.Complete &&
                    (data.SourceFault is not null || data.Episodes.Count != data.ObservedRowCount) ||
                data.ReadState == RuleOriginalSourceSqlReadState.Incomplete && data.SourceFault is null) throw Invalid();
        }
        else if (data.Episodes.Count != 0 || data.HistoricalJournalHead is not null || data.ObservedRowCount is not null ||
            data.SourceEpochExcludedPresence != ProfileTransferDocumentExcludedPresence.Null ||
            data.ReadState == RuleOriginalSourceSqlReadState.Unobserved &&
                (data.SourceFault is not null || data.MaximumObservedRosterFormat is not null || data.SourceCatalogSha256 is not null) ||
            data.ReadState == RuleOriginalSourceSqlReadState.Unavailable && data.SourceFault is null) throw Invalid();
        for (var ordinal = 0; ordinal < data.Episodes.Count; ordinal++)
        {
            var episode = data.Episodes[ordinal]; if (episode.SourceOrdinal != ordinal) throw Invalid();
            RequireModel(episode.Content, "Episode", "Episode", token);
            RequireEpisode(episode.Content, data.MaximumObservedRosterFormat!.Value, data.HistoricalJournalHead!.Value);
        }
    }
    private static ProfileTransferDocumentValue Get(ProfileTransferDocumentValue node, string name)
    {
        foreach (var field in node.Fields) if (field.Name == name) return field.Value;
        throw Invalid();
    }
    private static long Integer(ProfileTransferDocumentValue value)
    {
        if (value.Kind != ProfileTransferDocumentValueKind.Number ||
            !long.TryParse(value.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ||
            value.Text != number.ToString(CultureInfo.InvariantCulture)) throw Invalid(); return number;
    }
    private static void RequireEpisode(ProfileTransferDocumentValue episode, int maximumFormat, long historicalHead)
    {
        var row = Get(episode, "Row"); var format = Integer(Get(row, "RosterFormatVersion"));
        var groups = Integer(Get(row, "GroupCount")); var actionCount = Get(row, "StoredActionCount");
        var state = Get(row, "State").Text; if (format is not (1 or 2 or 3 or 4 or 5) || format > maximumFormat ||
            groups is < 0 or > RuleOriginalExecutionCodec.MaximumGroups || state is not ("pending" or "held" or "acknowledged")) throw Invalid();
        var roster = Get(episode, "Roster"); var preview = Get(episode, "Preview"); var undo = Get(episode, "Undo");
        var outcomes = Get(episode, "AcknowledgedGroups"); var undoOutcomes = Get(episode, "UndoOutcomes");
        var disposition = Integer(Get(episode, "Disposition"));
        var expected = format switch
        {
            1 or 4 => state switch { "pending" => RuleOriginalExecutionObservationDisposition.OriginalPending,
                "held" => RuleOriginalExecutionObservationDisposition.OriginalHeld, _ => RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal },
            2 or 5 => state == "pending" ? RuleOriginalExecutionObservationDisposition.OriginalPending : RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect,
            _ => state switch { "pending" => RuleOriginalExecutionObservationDisposition.OriginalPending,
                "held" => RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld, _ => RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal }
        };
        if (disposition != (int)expected || Get(row, "RosterBytes").ExcludedPresence != ProfileTransferDocumentExcludedPresence.Present ||
            Get(row, "ReceiptBytes").ExcludedPresence != (state == "acknowledged" ? ProfileTransferDocumentExcludedPresence.Present : ProfileTransferDocumentExcludedPresence.Null) ||
            Get(row, "ReceiptSha256").ExcludedPresence != (state == "acknowledged" ? ProfileTransferDocumentExcludedPresence.Present : ProfileTransferDocumentExcludedPresence.Null) ||
            state == "pending" && Get(row, "TerminalAtUtcText").Kind != ProfileTransferDocumentValueKind.Null ||
            state != "pending" && Get(row, "TerminalAtUtcText").Kind == ProfileTransferDocumentValueKind.Null) throw Invalid();
        var minimumKnowledge = Integer(Get(episode, "OriginalMinimumHeadKnowledge"));
        if (minimumKnowledge != (format == 3 ? 1 : 0) ||
            Get(episode, "OriginalMinimumJournalHeadRevision").ExcludedPresence !=
                (format == 3 ? ProfileTransferDocumentExcludedPresence.Present : ProfileTransferDocumentExcludedPresence.Null) ||
            Utf8.GetByteCount(Get(row, "CreatedAtUtcText").Text!) > 64 ||
            Get(row, "TerminalAtUtcText").Text is { } terminalText && Utf8.GetByteCount(terminalText) > 64 ||
            RequirePresence(Get(Get(episode, "AccountId"), "Presence")) !=
                (format is 2 or 5 ? ProfileTransferDocumentExcludedPresence.Null : ProfileTransferDocumentExcludedPresence.Present) ||
            Get(episode, "AccountIncarnationId").ExcludedPresence !=
                (format is 2 or 5 ? ProfileTransferDocumentExcludedPresence.Null : ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
        if (format is 1 or 2 or 4 or 5)
        {
            if (Get(row, "StoredRequestFingerprint").ExcludedPresence != ProfileTransferDocumentExcludedPresence.Present ||
                RequirePresence(Get(Get(row, "SourceExecutionId"), "Presence")) != ProfileTransferDocumentExcludedPresence.Null ||
                RequirePresence(Get(Get(row, "PriorHeldUndoId"), "Presence")) != ProfileTransferDocumentExcludedPresence.Null ||
                Get(row, "ReservationRevision").Kind != ProfileTransferDocumentValueKind.Null ||
                Get(row, "TerminalRevision").Kind != ProfileTransferDocumentValueKind.Null ||
                Get(row, "StoredHeldReason").Kind != ProfileTransferDocumentValueKind.Null) throw Invalid();
        }
        else
        {
            var reserved = Integer(Get(row, "ReservationRevision")); var terminal = Get(row, "TerminalRevision");
            var heldReason = Get(row, "StoredHeldReason");
            if (Get(row, "StoredRequestFingerprint").ExcludedPresence != ProfileTransferDocumentExcludedPresence.Null ||
                RequirePresence(Get(Get(row, "SourceExecutionId"), "Presence")) != ProfileTransferDocumentExcludedPresence.Present ||
                reserved <= 0 || reserved > historicalHead ||
                (state == "pending" ? terminal.Kind != ProfileTransferDocumentValueKind.Null :
                    terminal.Kind == ProfileTransferDocumentValueKind.Null || Integer(terminal) <= reserved || Integer(terminal) > historicalHead) ||
                (state == "held" ? heldReason.Kind != ProfileTransferDocumentValueKind.Text || string.IsNullOrWhiteSpace(heldReason.Text) :
                    heldReason.Kind != ProfileTransferDocumentValueKind.Null)) throw Invalid();
        }
        if (format is 1 or 4)
        {
            if (roster.Kind != ProfileTransferDocumentValueKind.Object || preview.Kind != ProfileTransferDocumentValueKind.Null ||
                undo.Kind != ProfileTransferDocumentValueKind.Null || undoOutcomes.Items.Count != 0 || actionCount.Kind == ProfileTransferDocumentValueKind.Null ||
                Get(row, "CapturedDisposition").Kind != ProfileTransferDocumentValueKind.Null ||
                Get(episode, "CanonicalWholeReason").Kind != ProfileTransferDocumentValueKind.Null ||
                Integer(Get(roster, "FormatVersion")) != format) throw Invalid();
            var eligible = Get(roster, "EligibleGroups"); var held = Get(roster, "HeldSources");
            var total = 0L; foreach (var group in eligible.Items) total = checked(total + Get(group, "Actions").Items.Count);
            if (eligible.Items.Count < 1 || eligible.Items.Count + held.Items.Count != groups || total != Integer(actionCount) ||
                total > RuleOriginalExecutionCodec.MaximumActions ||
                outcomes.Items.Count != (state == "acknowledged" ? eligible.Items.Count : 0)) throw Invalid();
            for (var index = 0; index < outcomes.Items.Count; index++)
            {
                var receipt=outcomes.Items[index];
                if(Get(receipt,"Actions").Items.Count!=Get(eligible.Items[index],"Actions").Items.Count ||
                    receipt.Fields.Any(field=>field.Name=="FuturePostQueueContentWitness")!=(format==4))throw Invalid();
                if(format==4 && Get(receipt,"FuturePostQueueContentWitness").ExcludedPresence!=ProfileTransferDocumentExcludedPresence.Present)throw Invalid();
            }
            if(format==4 && (eligible.Items.Count!=1 || held.Items.Count!=0 || total!=1))throw Invalid();
        }
        else if (format is 2 or 5)
        {
            if (roster.Kind != ProfileTransferDocumentValueKind.Null || preview.Kind != ProfileTransferDocumentValueKind.Object ||
                undo.Kind != ProfileTransferDocumentValueKind.Null || outcomes.Items.Count != 0 || undoOutcomes.Items.Count != 0 ||
                state == "acknowledged" || actionCount.Kind == ProfileTransferDocumentValueKind.Null) throw Invalid();
            var sources = Get(preview, "Sources"); var total = 0L;
            for (var index = 0; index < sources.Items.Count; index++)
            {
                var source = sources.Items[index]; if (Integer(Get(source, "OriginalOrdinal")) != index) throw Invalid();
                total = checked(total + Get(source, "PreviewActions").Items.Count);
            }
            var captured = Integer(Get(preview, "Disposition"));
            if (sources.Items.Count != groups || total != Integer(actionCount) || total > RuleOriginalExecutionCodec.MaximumActions ||
                captured is < 0 or > 1 || Integer(Get(row, "CapturedDisposition")) != captured ||
                Integer(Get(preview, "FormatVersion")) != format) throw Invalid();
        }
        else
        {
            if (roster.Kind != ProfileTransferDocumentValueKind.Null || preview.Kind != ProfileTransferDocumentValueKind.Null ||
                undo.Kind != ProfileTransferDocumentValueKind.Object || outcomes.Items.Count != 0 ||
                actionCount.Kind != ProfileTransferDocumentValueKind.Null ||
                Get(row, "CapturedDisposition").Kind != ProfileTransferDocumentValueKind.Null) throw Invalid();
            var moves = Get(undo, "Moves"); if (moves.Items.Count < 1 || moves.Items.Count != groups ||
                undoOutcomes.Items.Count != (state == "acknowledged" ? moves.Items.Count : 0)) throw Invalid();
            var prior = -1L;
            for (var index = 0; index < moves.Items.Count; index++)
            {
                var ordinal = Integer(Get(moves.Items[index], "OriginalGroupOrdinal"));
                if (ordinal <= prior || ordinal is < 0 or >= RuleOriginalExecutionCodec.MaximumGroups ||
                    index < undoOutcomes.Items.Count && Integer(Get(undoOutcomes.Items[index], "OriginalGroupOrdinal")) != ordinal) throw Invalid();
                prior = ordinal;
            }
        }
    }
    private static void RequireModel(ProfileTransferDocumentValue value, string model, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid();
        if (model == "RuleOriginalPreviewCaptureWire" && Integer(Get(value, "FormatVersion")) == 5)
            model = "RuleOriginalPreviewCaptureWireV5";
        if(model=="RuleOriginalRosterWire" && Integer(Get(value,"FormatVersion"))==4)model="RuleOriginalRosterWireV4";
        if(model=="RuleOriginalApplyGroupReceipt" && value.Fields.Any(field=>field.Name=="FuturePostQueueContentWitness"))model="RuleOriginalApplyGroupReceiptV4";
        var schema = Models[model];
        if (value.Kind != ProfileTransferDocumentValueKind.Object || value.Fields.Count != schema.Length) throw Invalid();
        var rowFormat = model == "RuleOriginalSourceSqlRow" ? Integer(Get(value, "RosterFormatVersion")) : (long?)null;
        foreach (var field in schema)
        {
            var matches = 0; ProfileTransferDocumentValue? child = null;
            foreach (var actual in value.Fields) if (actual.Name == field.Name) { matches++; child = actual.Value; }
            if (matches != 1 || child is null) throw Invalid();
            RequireValue(child, field.Type, EffectiveAction(model, field, rowFormat), path + "." + field.Name, field.Name, token);
        }
        if (model == "RuleOriginalPreviewDocumentRuleV5")
        {
            var scope = Get(value, "FutureListRoutingScope"); var future = Integer(Get(value, "MatchField")) == 5;
            if (future != (scope.Kind == ProfileTransferDocumentValueKind.Object)) throw Invalid();
            if (future && (Get(value, "Pattern").Text != string.Empty || Integer(Get(value, "ActionKind")) != (int)RuleApplyActionKind.MoveToFolder)) throw Invalid();
        }
        if (model == "MailFutureListRoutingScope")
        {
            var scope = new MailFutureListRoutingScope(Get(value, "AccountId").Text!, Get(value, "AccountIncarnationId").Text!,
                Get(value, "ObservedListId").Text!, Get(value, "SourceFolderId").Text!, Get(value, "SourceFolderProviderPath").Text!,
                Get(value, "DestinationFolderId").Text!, Get(value, "DestinationFolderProviderPath").Text!);
            if (!MailFutureRoutingLedgerStorageFormat.IsSupportedScope(scope)) throw Invalid();
        }
    }
    private static void RequireValue(ProfileTransferDocumentValue value, string type, Disposition action,
        string path, string fieldName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var optional = type.EndsWith('?');
        if (action == Disposition.Excluded)
        {
            if (value.Kind != ProfileTransferDocumentValueKind.Excluded || value.Text != path ||
                value.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Null or ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present) ||
                !optional && value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Null) throw Invalid(); return;
        }
        if (action == Disposition.Digest)
        {
            RequireNamed(value, ["Category", "Presence", "Sha256"]);
            var presence = RequirePresence(Get(value, "Presence")); var digest = Get(value, "Sha256");
            if (Get(value, "Category").Kind != ProfileTransferDocumentValueKind.Text || Get(value, "Category").Text != path ||
                presence == ProfileTransferDocumentExcludedPresence.Null && digest.Kind != ProfileTransferDocumentValueKind.Null ||
                presence != ProfileTransferDocumentExcludedPresence.Null && (digest.Kind != ProfileTransferDocumentValueKind.Text || !Hex(digest.Text!))) throw Invalid(); return;
        }
        if (action != Disposition.Value)
        {
            RequireNamed(value, ["Kind", "Presence", "Reference"]);
            if (Integer(Get(value, "Kind")) != (int)Relation(action)) throw Invalid();
            var presence = RequirePresence(Get(value, "Presence")); var reference = Get(value, "Reference");
            if (!optional && presence == ProfileTransferDocumentExcludedPresence.Null ||
                reference.Kind is not (ProfileTransferDocumentValueKind.Null or ProfileTransferDocumentValueKind.Text) ||
                reference.Kind == ProfileTransferDocumentValueKind.Text && (!Reference(reference.Text!) || presence != ProfileTransferDocumentExcludedPresence.Present)) throw Invalid(); return;
        }
        if (value.Kind == ProfileTransferDocumentValueKind.Null) { if (!optional) throw Invalid(); return; }
        if (optional) type = type[..^1];
        if (type.StartsWith("IReadOnlyList<", StringComparison.Ordinal))
        {
            var maximum = fieldName is "To" or "Cc" ? RuleOriginalExecutionCodec.MaximumRecipientsPerList :
                fieldName is "EligibleGroups" or "HeldSources" or "Sources" or "Moves" or "AcknowledgedGroups" or "UndoOutcomes"
                    ? RuleOriginalExecutionCodec.MaximumGroups : RuleOriginalExecutionCodec.MaximumActions;
            if (value.Kind != ProfileTransferDocumentValueKind.List || value.Items.Count > maximum) throw Invalid();
            var element = type[14..^1];
            for (var index = 0; index < value.Items.Count; index++) RequireValue(value.Items[index], element, Disposition.Value,
                path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", fieldName, token);
            return;
        }
        if (Models.ContainsKey(type)) { RequireModel(value, type, path, token); return; }
        if (type is "string" or "DateTimeOffset")
        {
            if (value.Kind != ProfileTransferDocumentValueKind.Text || value.Text is null ||
                value.Text.Length > RuleOriginalExecutionCodec.MaximumTextCharacters) throw Invalid();
            _ = Utf8.GetByteCount(value.Text);
            if (type == "DateTimeOffset" && (!DateTimeOffset.TryParseExact(value.Text, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date.ToString("O", CultureInfo.InvariantCulture) != value.Text)) throw Invalid();
            return;
        }
        if (type == "bool") { if (value.Kind != ProfileTransferDocumentValueKind.Boolean) throw Invalid(); return; }
        var integer = Integer(value); if (type != "long" && (integer is < int.MinValue or > int.MaxValue)) throw Invalid();
        if (type == "MailProviderKind" && !Enum.IsDefined((MailProviderKind)(int)integer) ||
            type == "WellKnownFolder" && !Enum.IsDefined((WellKnownFolder)(int)integer) ||
            type == "RuleApplyActionKind" && !Enum.IsDefined((RuleApplyActionKind)(int)integer) ||
            type == "MessageOperationKind" && !Enum.IsDefined((MessageOperationKind)(int)integer) ||
            type == "RuleOriginalPreviewCaptureDisposition" && !Enum.IsDefined((RuleOriginalPreviewCaptureDisposition)(int)integer)) throw Invalid();
        // Historical preview ActionKind/MatchField/TargetFolderKind are raw int
        // fields by design. Unsupported values remain inert recorded history.
    }
    private static void RequireNamed(ProfileTransferDocumentValue value, string[] names)
    {
        if (value.Kind != ProfileTransferDocumentValueKind.Object || value.Fields.Count != names.Length) throw Invalid();
        foreach (var name in names) if (value.Fields.Count(field => field.Name == name) != 1) throw Invalid();
    }
    private static ProfileTransferDocumentExcludedPresence RequirePresence(ProfileTransferDocumentValue value)
    {
        var presence = Integer(value); if (presence is not (2 or 3 or 4)) throw Invalid();
        return (ProfileTransferDocumentExcludedPresence)presence;
    }
}
