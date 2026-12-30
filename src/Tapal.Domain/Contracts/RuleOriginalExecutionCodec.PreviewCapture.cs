using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public static partial class RuleOriginalExecutionCodec
{
    public const int MaximumPreviewWholeReasonUtf8Bytes = 8192;
    private static readonly string[] PreviewCaptureFields = ["FormatVersion", "DocumentGeneration",
        "DocumentFingerprint", "Disposition", "WholeReason", "SavedRules", "Sources", "HeldRules"];
    private static readonly string[] PreviewDocumentRuleFields = ["Id", "Name", "Order", "IsEnabled", "MatchField", "Pattern",
        "ActionKind", "TargetId", "TargetName", "TargetProviderPath", "TargetAccountId", "StopProcessing", "MatchAccountId",
        "MatchFolderIds", "ThunderbirdImportRunFingerprint", "ThunderbirdImportCreationToken", "ThunderbirdImportCustody"];
    private static readonly string[] PreviewSourceFields = ["OriginalOrdinal", "Summary", "AccountMatchCount",
        "IsLocalArchive", "ProviderName", "AccountIncarnationId", "ProviderKind",
        "UniquelyObservedSourceFolder", "PreviewActions", "HeldReason"];
    private static readonly string[] PreviewSummaryFields = ["Id", "AccountId", "FolderId", "From", "To", "Cc",
        "Subject", "BodyPreview", "Date", "IsRead", "IsFlagged", "HasAttachments", "ThreadId",
        "ProviderMessageId", "HasKnownDate", "LocalIncarnationToken"];
    private static readonly string[] PreviewActionFields = ["RuleId", "RuleName", "RuleOrder", "ActionKind",
        "TargetId", "TargetName", "TargetProviderPath", "TargetFolderKind", "HasConflict", "ConflictReason",
        "PreviewMessageId", "PreviewAccountId", "PreviewSubject", "PreviewSummary"];
    private static readonly string[] PreviewHeldRuleFields = ["RuleId", "RuleOrder", "MatchAccountId",
        "ThunderbirdRunFingerprint", "Reason"];

    /// <summary>
    /// Copy the entire bounded original, including duplicates/unverified facts.
    /// No effect plan or aggregate invented account is constructed. Oversized or
    /// malformed representation fails as a whole; nothing is truncated/evicted.
    /// </summary>
    public static RuleOriginalEncodedPreviewCapture EncodePreviewCapture(
        string documentGeneration, string documentFingerprint,
        RuleOriginalPreviewCaptureDisposition disposition, string wholeReason,
        IReadOnlyList<RuleOriginalPreviewDocumentRule> savedRules,
        IReadOnlyList<RuleOriginalPreviewSource> sources,
        IReadOnlyList<RuleOriginalPreviewHeldRule> heldRules) =>
        EncodePreviewCaptureCore(RuleOriginalEncodedPreviewCapture.FormatVersion,
            documentGeneration, documentFingerprint, disposition, wholeReason, savedRules, sources, heldRules);

    public static RuleOriginalEncodedPreviewCapture EncodePreviewCaptureWithFutureDefinitions(
        string documentGeneration, string documentFingerprint,
        RuleOriginalPreviewCaptureDisposition disposition, string wholeReason,
        IReadOnlyList<RuleOriginalPreviewDocumentRule> savedRules,
        IReadOnlyList<RuleOriginalPreviewSource> sources,
        IReadOnlyList<RuleOriginalPreviewHeldRule> heldRules) =>
        EncodePreviewCaptureCore(RuleOriginalEncodedPreviewCapture.FutureDefinitionsFormatVersion,
            documentGeneration, documentFingerprint, disposition, wholeReason, savedRules, sources, heldRules);

    public static bool IsPreviewCaptureFormat(int format) => format is
        RuleOriginalEncodedPreviewCapture.FormatVersion or RuleOriginalEncodedPreviewCapture.FutureDefinitionsFormatVersion;

    private static RuleOriginalEncodedPreviewCapture EncodePreviewCaptureCore(int format,
        string documentGeneration, string documentFingerprint,
        RuleOriginalPreviewCaptureDisposition disposition, string wholeReason,
        IReadOnlyList<RuleOriginalPreviewDocumentRule> savedRules,
        IReadOnlyList<RuleOriginalPreviewSource> sources,
        IReadOnlyList<RuleOriginalPreviewHeldRule> heldRules)
    {
        if (!IsPreviewCaptureFormat(format)) throw Invalid();
        ArgumentNullException.ThrowIfNull(savedRules); ArgumentNullException.ThrowIfNull(sources); ArgumentNullException.ThrowIfNull(heldRules);
        if (!AccountIncarnation(documentGeneration) || !LowerHex(documentFingerprint, 64) ||
            !Enum.IsDefined(disposition) || savedRules.Count > MaximumActions || sources.Count > MaximumGroups || heldRules.Count > MaximumActions)
            throw Invalid();
        var text = new TextBudget(); text.Reference(wholeReason);
        if (StrictUtf8.GetByteCount(wholeReason) > MaximumPreviewWholeReasonUtf8Bytes) throw Invalid();
        var rules = new RuleOriginalPreviewDocumentRule[savedRules.Count];
        for (var index = 0; index < rules.Length; index++)
        {
            var rule = savedRules[index] ?? throw Invalid();
            if (format == RuleOriginalEncodedPreviewCapture.FormatVersion && rule.FutureListRoutingScope is not null)
                throw Invalid();
            if (format == RuleOriginalEncodedPreviewCapture.FutureDefinitionsFormatVersion &&
                (rule.MatchField == 5 || rule.FutureListRoutingScope is not null))
                CaptureFuturePreviewDefinition(rule, text);
            text.Reference(rule.Id); text.Value(rule.Name, required: true); text.Value(rule.Pattern, required: true);
            text.Value(rule.TargetId); text.Value(rule.TargetName); text.Value(rule.TargetProviderPath);
            text.Value(rule.TargetAccountId); text.Value(rule.MatchAccountId); text.Value(rule.ThunderbirdImportRunFingerprint);
            text.Value(rule.ThunderbirdImportCreationToken);
            IReadOnlyList<string>? folders = null;
            if (rule.MatchFolderIds is not null)
            {
                if (rule.MatchFolderIds.Count > MaximumActions) throw Invalid();
                var values = new string[rule.MatchFolderIds.Count];
                for (var position = 0; position < values.Length; position++)
                { text.Value(rule.MatchFolderIds[position], required: true); values[position] = rule.MatchFolderIds[position]; }
                folders = Array.AsReadOnly(values);
            }
            rules[index] = rule with { MatchFolderIds = folders };
        }
        var copied = new RuleOriginalPreviewSource[sources.Count]; var totalActions = 0;
        var hasHeld = heldRules.Count != 0 || rules.Any(rule => rule.IsEnabled &&
            (rule.MatchField is < 0 or > 4 && !(format == 5 && rule.MatchField == 5 && rule.FutureListRoutingScope is not null) || rule.ActionKind is < 0 or > 3)); var identities = new HashSet<(string?, string?)>();
        var accounts = new HashSet<string?>(StringComparer.Ordinal);
        for (var index = 0; index < copied.Length; index++)
        {
            var source = sources[index] ?? throw Invalid(); var summary = source.Summary ?? throw Invalid();
            if (source.OriginalOrdinal != index || source.AccountMatchCount is < 0 or > 2 ||
                source.PreviewActions is null || source.PreviewActions.Count > MaximumActions - totalActions)
                throw Invalid();
            var capturedSummary = CapturePreviewSummary(summary, text);
            text.Value(source.ProviderName); text.Value(source.AccountIncarnationId); text.Value(source.HeldReason);
            if (source.ProviderKind is { } provider && !Enum.IsDefined(provider)) throw Invalid();
            var actions = new RuleOriginalPreviewAction[source.PreviewActions.Count];
            for (var actionIndex = 0; actionIndex < actions.Length; actionIndex++)
            {
                var action = source.PreviewActions[actionIndex] ?? throw Invalid();
                text.Value(action.RuleId); text.Value(action.RuleName); text.Value(action.TargetId);
                text.Value(action.TargetName); text.Value(action.TargetProviderPath); text.Value(action.ConflictReason);
                text.Value(action.PreviewMessageId); text.Value(action.PreviewAccountId); text.Value(action.PreviewSubject); text.Value(action.PreviewSummary);
                actions[actionIndex] = action with { };
                hasHeld |= action.HasConflict || !Enum.IsDefined((RuleApplyActionKind)action.ActionKind);
            }
            totalActions += actions.Length;
            var unsafeSource = source.AccountMatchCount != 1 || source.IsLocalArchive || source.ProviderKind is null ||
                !AccountIncarnation(source.AccountIncarnationId) || !AccountIncarnation(summary.LocalIncarnationToken) ||
                string.IsNullOrWhiteSpace(summary.AccountId) || string.IsNullOrWhiteSpace(summary.Id) ||
                summary.From is null || summary.Subject is null || summary.BodyPreview is null ||
                source.UniquelyObservedSourceFolder is null || summary.To is null || summary.Cc is null || summary.To.Any(value => value is null) ||
                summary.Cc.Any(value => value is null);
            hasHeld |= unsafeSource || source.HeldReason is not null ||
                !identities.Add((summary.AccountId, summary.Id));
            accounts.Add(summary.AccountId);
            var folder = source.UniquelyObservedSourceFolder is null ? null :
                CaptureFolder(source.UniquelyObservedSourceFolder, text);
            copied[index] = source with { Summary = capturedSummary,
                PreviewActions = Array.AsReadOnly(actions), UniquelyObservedSourceFolder = folder };
        }
        var holds = new RuleOriginalPreviewHeldRule[heldRules.Count];
        for (var index = 0; index < holds.Length; index++)
        {
            var hold = heldRules[index] ?? throw Invalid(); text.Value(hold.RuleId);
            text.Value(hold.MatchAccountId); text.Value(hold.ThunderbirdRunFingerprint); text.Reference(hold.Reason);
            holds[index] = hold with { };
        }
        // Mixed sources may retain safe actions as historical preview data, but
        // this complete original is held and can never be an eligible prefix.
        hasHeld |= accounts.Count > 1;
        if (disposition == RuleOriginalPreviewCaptureDisposition.NoAction && (hasHeld || totalActions != 0)) throw Invalid();
        var wire = new RuleOriginalPreviewCaptureWire(format,
            documentGeneration, documentFingerprint, disposition, wholeReason,
            Array.AsReadOnly(rules), Array.AsReadOnly(copied), Array.AsReadOnly(holds));
        return new(wire, Serialize(wire, RuleOriginalPreviewCaptureJsonContext.Default.PreviewCaptureV2));
    }

    private static RuleOriginalPreviewSummary CapturePreviewSummary(RuleOriginalPreviewSummary source, TextBudget text)
    {
        foreach (var value in new[] { source.Id, source.AccountId, source.FolderId, source.From, source.Subject,
            source.BodyPreview, source.ThreadId, source.ProviderMessageId, source.LocalIncarnationToken }) text.Value(value);
        IReadOnlyList<string?>? Copy(IReadOnlyList<string?>? values)
        {
            if (values is null) return null;
            if (values.Count > MaximumRecipientsPerList) throw Invalid();
            var captured = new string?[values.Count];
            for (var index = 0; index < captured.Length; index++)
            { text.Value(values[index]); captured[index] = values[index]; }
            return Array.AsReadOnly(captured);
        }
        return source with { To = Copy(source.To), Cc = Copy(source.Cc) };
    }

    /// <summary>Strict v2 data decoding; never return an Apply request/issuer.</summary>
    public static bool TryDecodePreviewCapture(IReadOnlyList<byte>? source,
        string expectedSha256, out RuleOriginalEncodedPreviewCapture? capture)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return TryDecodePreviewCaptureWithPhysicalOwnership(ownership , source, expectedSha256, out capture);
        }

        capture = null; byte[]? bytes = null;
        try
        {
            if (!LowerHex(expectedSha256, 64)) return false;
            bytes = CopyBoundedBytes(source);
            if (Hash(bytes) != expectedSha256) return false;
            ValidatePreviewProtocolBeforeModel(bytes);
            using var document = ParseBoundedDocument(bytes);
            var encoded = DecodePreviewCaptureDocument(document.RootElement);
            var canonical = encoded.CopyBytes();
            try { if (!bytes.AsSpan().SequenceEqual(canonical)) return false; }
            finally { CryptographicOperations.ZeroMemory(canonical); }
            capture = encoded; return true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or OverflowException)
        { return false; }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>
    /// Validate the full capture against exact observation identity and format.
    /// A v2 capture has no effect receipt and never decodes as a v1 ACK/Apply.
    /// The observation remains data until its actual owner reconciles it.
    /// </summary>
    public static bool TryDecodeHistoricalPreviewCapture(
        RuleOriginalExecutionObservationRequest expected,
        string documentGeneration, string documentFingerprint,
        RuleOriginalExecutionObservation observation,
        out RuleOriginalEncodedPreviewCapture? capture)
    {
        capture = null;
        if (expected is null || observation is null || !LowerHex(expected.ExecutionId, 32) ||
            !LowerHex(expected.ProfileFingerprint, 64) || !LowerHex(expected.RequestFingerprint, 64) ||
            !LowerHex(expected.ExpectedRosterSha256, 64) || !LowerHex(expected.ExpectedDatabaseEpoch, 32) ||
            expected.MinimumJournalHeadRevision < 0 || observation.DatabaseEpoch != expected.ExpectedDatabaseEpoch ||
            observation.JournalHeadRevision is not { } head || head < expected.MinimumJournalHeadRevision ||
            observation.RosterFormatVersion is not { } actualFormat || !IsPreviewCaptureFormat(actualFormat) ||
            observation.Disposition is not (RuleOriginalExecutionObservationDisposition.OriginalPending or
                RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect) ||
            observation.ReceiptBytes is not null || observation.ReceiptSha256 is not null ||
            observation.RosterSha256 != expected.ExpectedRosterSha256 ||
            !TryDecodePreviewCapture(observation.RosterBytes, expected.ExpectedRosterSha256, out var decoded) ||
            decoded!.ActualFormatVersion != actualFormat || decoded.DocumentGeneration != documentGeneration || decoded.DocumentFingerprint != documentFingerprint ||
            decoded.GroupCount != observation.GroupCount || decoded.ActionCount != observation.ActionCount ||
            decoded.Disposition != observation.CapturedDisposition) return false;
        capture = decoded; return true;
    }
    private static bool TryDecodePreviewCaptureWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, IReadOnlyList<byte>? source,
        string expectedSha256, out RuleOriginalEncodedPreviewCapture? capture)
    {
        capture = null; byte[]? bytes = null;
        try
        {
            if (!LowerHex(expectedSha256, 64)) return false;
            bytes = CopyBoundedBytes(source);
            if (Hash(bytes) != expectedSha256) return false;
            ValidatePreviewProtocolBeforeModel(bytes);
            using var documentOwner = ownership.Acquire(() => ParseBoundedDocument(bytes), value => value.Dispose());
            var document = documentOwner.Value;
            try
            {
            var encoded = DecodePreviewCaptureDocument(document.RootElement);
            var canonical = ownership.Produce(() => encoded.CopyBytes()).Value;
            try { if (!bytes.AsSpan().SequenceEqual(canonical)) return false; }
            finally { ownership.Clear(canonical); }
            capture = encoded; return true;

            }
            catch (Exception body)
            {
                documentOwner.RecordBodyFailure(body);
                throw;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or OverflowException)
        { return false; }
        finally { if (bytes is not null) ownership.Clear(bytes); }
    }

    private static readonly string[] PreviewDocumentRuleFieldsWithScope = [.. PreviewDocumentRuleFields, "FutureListRoutingScope"];
    private static readonly string[] PreviewFutureScopeFields = ["AccountId", "AccountIncarnationId", "ObservedListId",
        "SourceFolderId", "SourceFolderProviderPath", "DestinationFolderId", "DestinationFolderProviderPath"];

    private static void CaptureFuturePreviewDefinition(RuleOriginalPreviewDocumentRule rule, TextBudget text)
    {
        var scope = rule.FutureListRoutingScope;
        if (rule.MatchField != 5 || rule.ActionKind != (int)RuleApplyActionKind.MoveToFolder ||
            rule.Pattern is not { Length: 0 } || !MailFutureRoutingLedgerStorageFormat.IsSupportedReference(rule.Id, 8192) ||
            !MailFutureRoutingLedgerStorageFormat.IsSupportedScope(scope) || rule.TargetId is not null ||
            rule.TargetName is not null || rule.TargetProviderPath is not null || rule.TargetAccountId is not null ||
            rule.MatchAccountId is not null || rule.MatchFolderIds is not null ||
            rule.ThunderbirdImportRunFingerprint is not null || rule.ThunderbirdImportCreationToken is not null ||
            rule.ThunderbirdImportCustody) throw Invalid();
        text.Value(scope!.AccountId); text.Value(scope.AccountIncarnationId); text.Value(scope.ObservedListId);
        text.Value(scope.SourceFolderId); text.Value(scope.SourceFolderProviderPath);
        text.Value(scope.DestinationFolderId); text.Value(scope.DestinationFolderProviderPath);
    }

    private static MailFutureListRoutingScope DecodeFuturePreviewScope(JsonElement value)
    {
        var fields = Fields(value, PreviewFutureScopeFields);
        return new(Text(fields[0]), Text(fields[1]), Text(fields[2]), Text(fields[3]),
            Text(fields[4]), Text(fields[5]), Text(fields[6]));
    }

    // Fixed document identity32+64, plus at most256 canonical DateTimeOffset
    // values, each <=33ASCII chars. User/scope semantic text stays100000.
    private const int MaximumFuturePreviewWireTextCharacters = MaximumRosterTextCharacters + 32 + 64 + MaximumGroups * 33;
    private static void ValidatePreviewProtocolBeforeModel(ReadOnlySpan<byte> source)
    {
        var reader = new Utf8JsonReader(source, new JsonReaderOptions { MaxDepth = 12 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject || !reader.Read() ||
            reader.TokenType != JsonTokenType.PropertyName || !reader.ValueSpan.SequenceEqual("FormatVersion"u8) ||
            !reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var version) || !IsPreviewCaptureFormat(version)) throw Invalid();
        if (version == RuleOriginalEncodedPreviewCapture.FormatVersion) return;
        // NEW5 admits complete decoded value text before DOM/Scope/string
        // factories. One fixed16KiB stack span is reused for escaped tokens;
        // old2 semantics and its original bound remain unchanged.
        Span<char> scratch = stackalloc char[MaximumTextCharacters];
        var total = 0;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.String) continue;
            if (reader.ValueSpan.Length > MaximumTextCharacters * 6) throw Invalid();
            // Reuse the original token validators before the NEW CopyString
            // call, preserving malformed-content refusal instead of leaking
            // InvalidOperationException for an escaped lone surrogate.
            _ = StrictUtf8.GetCharCount(reader.ValueSpan);
            ValidateEscapedUnicode(reader.ValueSpan);
            int count;
            try { count = reader.ValueIsEscaped ? reader.CopyString(scratch) : StrictUtf8.GetCharCount(reader.ValueSpan); }
            catch (ArgumentException) { throw Invalid(); }
            if (count > MaximumTextCharacters || count > MaximumFuturePreviewWireTextCharacters - total) throw Invalid();
            total += count;
        }
    }

    private static RuleOriginalEncodedPreviewCapture DecodePreviewCaptureDocument(JsonElement root)
    {
            var fields = Fields(root, PreviewCaptureFields);
            var format = Integer(fields[0]); if (!IsPreviewCaptureFormat(format)) throw Invalid();
            var ruleCount = ArrayLength(fields[5], 0, MaximumActions);
            var sourceCount = ArrayLength(fields[6], 0, MaximumGroups);
            var heldCount = ArrayLength(fields[7], 0, MaximumActions);
            var rules = new RuleOriginalPreviewDocumentRule[ruleCount]; var ruleIndex = 0;
            foreach (var item in fields[5].EnumerateArray())
            {
                var hasFuture = format == 5 && item.TryGetProperty("FutureListRoutingScope", out _);
                var rule = Fields(item, hasFuture ? PreviewDocumentRuleFieldsWithScope : PreviewDocumentRuleFields);
                IReadOnlyList<string>? folders = null;
                if (rule[13].ValueKind != JsonValueKind.Null)
                { var count = ArrayLength(rule[13], 0, MaximumActions); var values = new string[count]; var position = 0;
                  foreach (var folder in rule[13].EnumerateArray()) values[position++] = Text(folder);
                  folders = Array.AsReadOnly(values); }
                rules[ruleIndex++] = new(Text(rule[0]), Text(rule[1]), Integer(rule[2]), Boolean(rule[3]), Integer(rule[4]),
                    Text(rule[5]), Integer(rule[6]), OptionalText(rule[7]), OptionalText(rule[8]), OptionalText(rule[9]),
                    OptionalText(rule[10]), Boolean(rule[11]), OptionalText(rule[12]), folders, OptionalText(rule[14]), OptionalText(rule[15]), Boolean(rule[16]))
                { FutureListRoutingScope = hasFuture ? DecodeFuturePreviewScope(rule[17]) : null };
            }
            var rows = new RuleOriginalPreviewSource[sourceCount]; var holds = new RuleOriginalPreviewHeldRule[heldCount];
            var index = 0; var totalActions = 0;
            foreach (var item in fields[6].EnumerateArray())
            {
                var row = Fields(item, PreviewSourceFields); var summary = Fields(row[1], PreviewSummaryFields);
                if (summary[8].ValueKind != JsonValueKind.String || !summary[8].TryGetDateTimeOffset(out var date)) throw Invalid();
                IReadOnlyList<string?>? Recipients(JsonElement value)
                {
                    if (value.ValueKind == JsonValueKind.Null) return null;
                    var count = ArrayLength(value, 0, MaximumRecipientsPerList); var values = new string?[count]; var position = 0;
                    foreach (var recipient in value.EnumerateArray()) values[position++] = OptionalText(recipient);
                    return Array.AsReadOnly(values);
                }
                var raw = new RuleOriginalPreviewSummary(OptionalText(summary[0]), OptionalText(summary[1]),
                    OptionalText(summary[2]), OptionalText(summary[3]), Recipients(summary[4]), Recipients(summary[5]),
                    OptionalText(summary[6]), OptionalText(summary[7]), date, Boolean(summary[9]), Boolean(summary[10]),
                    Boolean(summary[11]), OptionalText(summary[12]), OptionalText(summary[13]), Boolean(summary[14]), OptionalText(summary[15]));
                var actionCount = ArrayLength(row[8], 0, MaximumActions - totalActions); totalActions += actionCount;
                var actions = new RuleOriginalPreviewAction[actionCount]; var actionIndex = 0;
                foreach (var actionValue in row[8].EnumerateArray())
                {
                    var action = Fields(actionValue, PreviewActionFields);
                    actions[actionIndex++] = new(OptionalText(action[0]), OptionalText(action[1]), Integer(action[2]),
                        Integer(action[3]), OptionalText(action[4]), OptionalText(action[5]), OptionalText(action[6]),
                        action[7].ValueKind == JsonValueKind.Null ? null : Integer(action[7]), Boolean(action[8]), OptionalText(action[9]),
                        OptionalText(action[10]), OptionalText(action[11]), OptionalText(action[12]), OptionalText(action[13]));
                }
                rows[index++] = new(Integer(row[0]), raw, Integer(row[2]), Boolean(row[3]), OptionalText(row[4]),
                    OptionalText(row[5]), row[6].ValueKind == JsonValueKind.Null ? null : ProviderKind(row[6]),
                    row[7].ValueKind == JsonValueKind.Null ? null : ReadFolder(row[7]), Array.AsReadOnly(actions), OptionalText(row[9]));
            }
            index = 0;
            foreach (var item in fields[7].EnumerateArray())
            { var hold = Fields(item, PreviewHeldRuleFields); holds[index++] = new(OptionalText(hold[0]), Integer(hold[1]),
                OptionalText(hold[2]), OptionalText(hold[3]), Text(hold[4])); }
            return EncodePreviewCaptureCore(format, Text(fields[1]), Text(fields[2]),
                (RuleOriginalPreviewCaptureDisposition)Integer(fields[3]), Text(fields[4]), rules, rows, holds);
    }

}
