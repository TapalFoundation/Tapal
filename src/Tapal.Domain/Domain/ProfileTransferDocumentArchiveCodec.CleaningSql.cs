// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

public static partial class ProfileTransferDocumentArchiveCodec
{
    // A SQL cell contains an inert value, not a fictitious captured file. The
    // original parser, models, node encoding and memory owner remain the only
    // implementations. Actual callers admit these destinations before entry.
    private static string CleaningSqlModel(string column,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog,
        int rowActionFormat = MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat)
    {
        if (!(MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalog) && rowActionFormat == 1 ||
            (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog)) && rowActionFormat is 1 or 2)) throw Invalid();
        return (column, rowActionFormat) switch
        {
            ("intent_json", 1) => "CleaningOperationBatchActiveIntentV4",
            ("receipt_json", 1) => "CleaningOperationBatchRecordV5",
            ("intent_json", 2) => "CleaningOperationBatchActiveIntentV5",
            ("receipt_json", 2) => "CleaningOperationBatchRecordV6",
            _ => throw Invalid()
        };
    }

    public static int MaximumCleaningSqlValueBytes(string column) => column switch
    {
        "intent_json" => OriginalCleaningBatchJson.MaximumRetainedIntentBytes,
        "receipt_json" => OriginalCleaningBatchJson.MaximumRetainedReceiptBytes,
        _ => throw Invalid()
    };

    private static void RequireCleaningSqlScope(string table, long row, string column,
        int sourceCatalog, int rowActionFormat)
    {
        if (table != MailCleaningCohortStorageFormat.BatchesTable || row < 0 ||
            row >= ProfileLogicalSqlLimits.MaximumRows) throw Invalid();
        _ = CleaningSqlModel(column, sourceCatalog, rowActionFormat);
    }

    public static void ValidateCleaningSqlActiveDigest(ReadOnlySpan<byte> actualStoredUtf8,
        string? actualStoredSha256)
    {
        if (!MailCleaningCohortStorageFormat.IsHash(actualStoredSha256)) throw Invalid();
        Span<byte> digest = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(actualStoredUtf8, digest);
        if (Convert.ToHexStringLower(digest) != actualStoredSha256) throw Invalid();
    }

    public static DocumentDecodeFootprint InspectCleaningSqlActiveValue(string column,
        ReadOnlySpan<byte> input, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        _ = CleaningSqlModel(column, sourceCatalog, rowActionFormat);
        if (input.IsEmpty || input.Length > MaximumCleaningSqlValueBytes(column)) throw Invalid();
        ValidateFiniteJson(input, token);
        // This no-model pass measures destinations; it creates no writer or
        // principal DTO merely to discard it. Escaped source text overcharges
        // decoded character lengths conservatively.
        var scan = new Utf8JsonReader(input, new JsonReaderOptions { MaxDepth = MaximumDepth });
        long nodes = 0, fields = 0, texts = 0, characters = 0, largest = 0;
        var currentVariantPresent = false; var currentVariantObject = false; var awaitingVariant = false;
        while (scan.Read())
        {
            token.ThrowIfCancellationRequested();
            if (++nodes > OriginalCleaningBatchJson.MaximumLinkedJsonTokens) throw Invalid();
            if (awaitingVariant)
            {
                currentVariantObject = scan.TokenType == JsonTokenType.StartObject;
                awaitingVariant = false;
            }
            if (scan.TokenType == JsonTokenType.PropertyName)
            {
                fields++;
                if (scan.CurrentDepth == 1 && IsCurrentActionProperty(ref scan, column))
                {
                    if (currentVariantPresent) throw Invalid();
                    currentVariantPresent = true; awaitingVariant = true;
                }
            }
            if (scan.TokenType is JsonTokenType.PropertyName or JsonTokenType.String or JsonTokenType.Number)
            {
                var count = Utf8.GetCharCount(scan.ValueSpan);
                texts++; characters = checked(characters + count); largest = Math.Max(largest, count);
            }
        }
        if (rowActionFormat == 2 ? !currentVariantPresent || !currentVariantObject : currentVariantPresent) throw Invalid();
        return CreateDocumentDecodeFootprint(nodes, fields, nodes, texts, characters, largest, 0);
    }

    public static DocumentDecodeFootprint InspectCleaningSqlPortableValue(string column,
        ReadOnlySpan<byte> input, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        _ = CleaningSqlModel(column, sourceCatalog, rowActionFormat);
        if (input.IsEmpty || input.Length > MaximumCleaningSqlValueBytes(column) ||
            input[0] != (byte)ProfileTransferDocumentValueKind.Object) throw Invalid();
        var scan = new DocumentFootprintReader(input, token);
        scan.Node(0); scan.End();
        if (scan.Nodes > OriginalCleaningBatchJson.MaximumLinkedJsonTokens) throw Invalid();
        return CreateDocumentDecodeFootprint(scan.Nodes, scan.Fields, scan.Items, scan.TextValues,
            scan.Utf16, scan.LargestText, 0);
    }

    private static DocumentDecodeFootprint CreateDocumentDecodeFootprint(long nodes,
        long fields, long items, long texts, long characters, long largest, long categories)
    {
        // The original whole-document dimensions, shared without a new budget
        // owner. Input/wire and physical loans are separate caller obligations.
        var references = checked(3L * 4096 + 128 + 10L * nodes +
            12L * fields + 2L * items + 2L * categories);
        var modeled = checked(65536L + references * IntPtr.Size +
            512L * nodes + 256L * fields + 64L * items +
            256L * (categories + texts) + 2L * characters +
            2L * largest + 2L * sizeof(int) * fields);
        return new(nodes, fields, items, texts, characters, largest, references, modeled);
    }

    public static (long ModeledBytes, long OwnedReferenceDestinations)
        CleaningSqlRelationFootprint(long count,
            int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        _ = CleaningSqlModel("receipt_json", sourceCatalog, rowActionFormat);
        // The original ledger calls this for one cell and for the combined
        // intent + receipt row tail. The receipt emits one batch episode plus
        // at most two queue episodes per row; the intent adds another batch
        // episode. Account/message values remain inert text, and excluded
        // operation bindings/witnesses emit no relationship nodes.
        var maximum = rowActionFormat == 2 ? 2L * MailCleaningCohortStorageFormat.MaximumChildRows + 2 :
            MailCleaningCohortStorageFormat.MaximumChildRows + 2L;
        if (count < 0 || count > maximum) throw Invalid();
        return (checked(count * 256 + 8192), checked(count * 16 + 256));
    }

    public static ProfileTransferDocumentValue ProjectCleaningSqlValue(
        ProfileTransferQueuedProjection actualMemory, string actualTableName, long actualRowOrdinal,
        string exactColumn, ReadOnlyMemory<byte> borrowedActiveUtf8, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ArgumentNullException.ThrowIfNull(actualMemory);
        RequireCleaningSqlScope(actualTableName, actualRowOrdinal, exactColumn, sourceCatalog, rowActionFormat);
        _ = InspectCleaningSqlActiveValue(exactColumn, borrowedActiveUtf8.Span, token, sourceCatalog, rowActionFormat);
        return actualMemory.RunCapture(() =>
        {
            var parser = new Parser(actualMemory, borrowedActiveUtf8.Span, actualTableName,
                ProfileTransferDocumentRole.Historical, false, token);
            var parsed = parser.Parse(CleaningSqlModel(exactColumn, sourceCatalog, rowActionFormat));
            var occurrence = new ProfileTransferDocumentSqlOccurrence(actualTableName, actualRowOrdinal, exactColumn);
            var value = MapHistoricalValue(parsed, (node, _) => node.Relationship is { } key
                ? ProfileTransferDocumentValue.HistoricalRelation(key with { SqlOccurrence = occurrence }) : null, token);
            ValidateCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat);
            return value;
        });
    }

    public static void ValidateCleaningSqlValue(string exactColumn,
        ProfileTransferDocumentValue value, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ArgumentNullException.ThrowIfNull(value); token.ThrowIfCancellationRequested();
        if (value.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid();
        var nodes = 0;
        ValidateValue(value, CleaningSqlModel(exactColumn, sourceCatalog, rowActionFormat), null, 0, ref nodes);
        if (nodes > OriginalCleaningBatchJson.MaximumLinkedJsonTokens) throw Invalid();
        if (rowActionFormat == 2) ValidateCurrentActionEnvelope(value, exactColumn == "receipt_json", required: true);
    }

    private static bool IsCurrentActionProperty(ref Utf8JsonReader reader, string column)
    {
        ReadOnlySpan<byte> expected = column == "intent_json" ? "currentActionsPlan"u8 : "currentActionsReceipt"u8;
        if (reader.ValueTextEquals(expected)) return true;
        if (reader.ValueIsEscaped || reader.ValueSpan.Length != expected.Length) return false;
        for (var at = 0; at < expected.Length; at++)
        {
            var actual = reader.ValueSpan[at]; var wanted = expected[at];
            if (actual is >= (byte)'A' and <= (byte)'Z') actual += (byte)('a' - 'A');
            if (wanted is >= (byte)'A' and <= (byte)'Z') wanted += (byte)('a' - 'A');
            if (actual != wanted) return false;
        }
        return true;
    }

    private static ProfileTransferDocumentValue? CurrentActionOptionalField(ProfileTransferDocumentValue value, string name)
    {
        if (value.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid();
        foreach (var field in value.Fields) if (field.Name == name) return field.Value;
        return null;
    }
    private static ProfileTransferDocumentValue CurrentActionField(ProfileTransferDocumentValue value, string name) =>
        CurrentActionOptionalField(value, name) ?? throw Invalid();
    private static long CurrentActionNumber(ProfileTransferDocumentValue value, string name)
    {
        var field = CurrentActionField(value, name);
        return field.Kind == ProfileTransferDocumentValueKind.Number && long.TryParse(field.Text,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number >= 0
            ? number : throw Invalid();
    }
    private static string CurrentActionText(ProfileTransferDocumentValue value, string name)
    {
        var field = CurrentActionField(value, name);
        return field.Kind == ProfileTransferDocumentValueKind.Text && field.Text is { Length: > 0 } text ? text : throw Invalid();
    }
    internal static bool CurrentActionBoolean(ProfileTransferDocumentValue value, string name)
    {
        var field = CurrentActionField(value, name);
        return field.Kind == ProfileTransferDocumentValueKind.Boolean ? field.Boolean : throw Invalid();
    }
    internal static T CurrentActionEnum<T>(ProfileTransferDocumentValue value, string name) where T : struct, Enum
    {
        var field = CurrentActionField(value, name);
        if (field.Kind == ProfileTransferDocumentValueKind.Text && Enum.TryParse<T>(field.Text, out var text) &&
            Enum.IsDefined(text) && text.ToString() == field.Text) return text;
        if (field.Kind == ProfileTransferDocumentValueKind.Number && int.TryParse(field.Text,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            var result = (T)Enum.ToObject(typeof(T), number);
            if (Enum.IsDefined(result)) return result;
        }
        throw Invalid();
    }
    internal static bool CurrentActionQueuePresent(ProfileTransferDocumentValue value)
    {
        if (value.Kind == ProfileTransferDocumentValueKind.Null) return false;
        if (value.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship &&
            value.Relationship?.Kind == ProfileTransferDocumentRelationKind.QueuedOperationEpisode) return true;
        if (value.Kind == ProfileTransferDocumentValueKind.ArchiveHistoricalReference &&
            value.HistoricalKind == ProfileTransferDocumentRelationKind.QueuedOperationEpisode)
        { ValidateAlias(ProfileTransferDocumentRelationKind.QueuedOperationEpisode, value.Text!); return true; }
        throw Invalid();
    }
    private static bool CurrentActionExcludedPresent(ProfileTransferDocumentValue value)
    {
        if (value.Kind != ProfileTransferDocumentValueKind.Excluded || value.Text != "SelectedProviderWitness" ||
            value.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Null or ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
        return value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Present;
    }

    private static void ValidateCurrentActionDocument(ProfileTransferDocumentValue content, bool receipt)
    {
        var values = CurrentActionField(content, receipt ? "batches" : "intents");
        if (values.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
        if (values.Items.Count > (receipt ? OriginalCleaningBatchPolicy.MaximumPersistedBatches : OriginalCleaningBatchPolicy.MaximumActiveIntents)) throw Invalid();
        // The new outer document may contain genuine old entries. Only the
        // actual per-entry variant is selected; old items are never retagged.
        var hasCurrent = false; long scope = 0;
        foreach (var value in values.Items)
        {
            var variant = CurrentActionOptionalField(value, receipt ? "currentActionsReceipt" : "currentActionsPlan");
            var current = variant is not null && variant.Kind != ProfileTransferDocumentValueKind.Null;
            hasCurrent |= current;
            ValidateCurrentActionEnvelope(value, receipt, required: false);
            if (receipt) continue;
            var accounts = CurrentActionOptionalField(value,"approvedAccountIds");
            var accountCount = accounts?.Kind == ProfileTransferDocumentValueKind.List ? accounts.Items.Count : 0;
            if (current) scope = checked(scope + CurrentActionField(variant!,"rows").Items.Count + accountCount);
            else
            {
                var items = CurrentActionField(value,"items"); var senders = CurrentActionField(value,"senderAddresses");
                if (items.Kind != ProfileTransferDocumentValueKind.List || senders.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
                scope = checked(scope + items.Items.Count + senders.Items.Count + accountCount);
            }
        }
        if (!hasCurrent || scope > OriginalCleaningBatchPolicy.MaximumActiveScopeEntries) throw Invalid();
    }

    private static void ValidateCurrentActionEnvelope(ProfileTransferDocumentValue value, bool receipt, bool required)
    {
        var variant = CurrentActionOptionalField(value, receipt ? "currentActionsReceipt" : "currentActionsPlan");
        if (variant is null || variant.Kind == ProfileTransferDocumentValueKind.Null)
        { if (required) throw Invalid(); return; }
        var id = CurrentActionField(value,"id");
        if (id.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship)
        {
            var occurrence = id.Relationship;
            if (occurrence?.Kind != ProfileTransferDocumentRelationKind.CleaningBatchEpisode) throw Invalid();
            if (occurrence.SqlOccurrence?.ImportedCohortId is { } imported)
            {
                if (!MailCleaningCohortStorageFormat.IsCanonicalId(imported)) throw Invalid();
                ValidateAlias(ProfileTransferDocumentRelationKind.CleaningBatchEpisode,occurrence.RawSourceKey);
            }
            else if (!MailCleaningCohortStorageFormat.IsCanonicalId(occurrence.RawSourceKey)) throw Invalid();
        }
        else if (id.Kind == ProfileTransferDocumentValueKind.ArchiveHistoricalReference &&
            id.HistoricalKind == ProfileTransferDocumentRelationKind.CleaningBatchEpisode)
            ValidateAlias(ProfileTransferDocumentRelationKind.CleaningBatchEpisode,id.Text!);
        else throw Invalid();
        foreach (var (name, maximum) in new[] { ("groupId",2048), ("groupTitle",1024), ("actionKey",128), ("actionLabel",256) })
            if (CurrentActionText(value,name).Length > maximum) throw Invalid();
        var enteredText = CurrentActionText(value,receipt ? "startedAtUtc" : "admittedAtUtc");
        if (!DateTimeOffset.TryParse(enteredText,System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,out var entered) || entered.Offset != TimeSpan.Zero) throw Invalid();
        if (receipt && (!DateTimeOffset.TryParse(CurrentActionText(value,"completedAtUtc"),System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,out var finished) || finished.Offset != TimeSpan.Zero || finished < entered)) throw Invalid();
        var legacy = CurrentActionField(value, "items");
        var oldLink = CurrentActionOptionalField(value, "cohortLink");
        if (legacy.Kind != ProfileTransferDocumentValueKind.List || legacy.Items.Count != 0 ||
            oldLink is not null && (oldLink.Kind != ProfileTransferDocumentValueKind.Excluded ||
                oldLink.ExcludedPresence != ProfileTransferDocumentExcludedPresence.Null)) throw Invalid();
        var link = CurrentActionField(variant, "link"); var rows = CurrentActionField(variant, "rows");
        var actions = CurrentActionEnum<MailSubscriptionCurrentActions>(link, "actions");
        if (!MailSubscriptionCurrentActionsFormat.IsActions(actions) ||
            CurrentActionNumber(link, "parentRevision") == 0 || CurrentActionNumber(link, "reviewGeneration") == 0)
            throw Invalid();
        var first = CurrentActionNumber(link, "firstOrdinal"); var members = CurrentActionNumber(link, "memberCount");
        if (members is < 1 or > MailCleaningCohortStorageFormat.MaximumChildRows || first > long.MaxValue - members ||
            rows.Kind != ProfileTransferDocumentValueKind.List || rows.Items.Count < 1 || rows.Items.Count > members) throw Invalid();
        var hasRead = MailSubscriptionCurrentActionsFormat.HasRead(actions);
        var hasMove = MailSubscriptionCurrentActionsFormat.HasMove(actions);
        foreach (var name in new[] { "cohortId", "batchId", "membershipFingerprint", "reviewFingerprint" })
            if (!CurrentActionExcludedPresent(CurrentActionField(link,name))) throw Invalid();
        if (!receipt && (!CurrentActionExcludedPresent(CurrentActionField(variant,"scope")) ||
            !CurrentActionExcludedPresent(CurrentActionField(variant,"sourceDatabaseEpoch")))) throw Invalid();
        foreach (var name in new[] { "destinationFolderId", "destinationProviderPath", "destinationDisplayName" })
        {
            var field = CurrentActionField(link, name);
            if (hasMove ? field.Kind != ProfileTransferDocumentValueKind.Text || field.Text is null : field.Kind != ProfileTransferDocumentValueKind.Null)
                throw Invalid();
        }
        var seen = new HashSet<string>(StringComparer.Ordinal); string? account = null; long previous = -1;
        long completed = 0, unconfirmed = 0, failed = 0, skipped = 0; var cleanupHeld = false;
        foreach (var row in rows.Items)
        {
            var ordinal = CurrentActionNumber(row, "ordinal"); var rowAccount = CurrentActionText(row, "accountId");
            var message = CurrentActionText(row, "messageId");
            if (ordinal < first || ordinal >= first + members || ordinal <= previous || !seen.Add(message) ||
                account is not null && account != rowAccount) throw Invalid();
            previous = ordinal; account = rowAccount;
            var read = CurrentActionField(row, "read"); var move = CurrentActionField(row, "move");
            if (hasRead ? read.Kind != ProfileTransferDocumentValueKind.Object : read.Kind != ProfileTransferDocumentValueKind.Null)
                throw Invalid();
            if (hasMove ? move.Kind != ProfileTransferDocumentValueKind.Object : move.Kind != ProfileTransferDocumentValueKind.Null)
                throw Invalid();
            if (hasRead)
            {
                if (receipt) ValidateCurrentActionReadReceipt(read);
                else
                {
                    var request = CurrentActionField(read,"request");
                    if (CurrentActionEnum<MessageOperationKind>(request,"kind") != MessageOperationKind.MarkRead ||
                        !CurrentActionExcludedPresent(CurrentActionField(read,"operationId")) ||
                        !CurrentActionExcludedPresent(CurrentActionField(read,"sourcePlacementGeneration"))) throw Invalid();
                    _ = CurrentActionExcludedPresent(CurrentActionField(read,"selectedQueueWriterIdentity"));
                    foreach (var name in new[] { "source", "sourceFolderId", "sourceLocation" })
                        if (!CurrentActionExcludedPresent(CurrentActionField(request,name))) throw Invalid();
                }
            }
            if (!receipt)
            {
                if (!CurrentActionExcludedPresent(CurrentActionField(row,"messageLocalIncarnationToken")) ||
                    !CurrentActionExcludedPresent(CurrentActionField(row,"reviewFingerprint")) ||
                    CurrentActionExcludedPresent(CurrentActionField(row,"moveOperationId")) != hasMove) throw Invalid();
            }
            OriginalCleaningBatchPolicy.CurrentActionRowClassification? classification = null;
            if (receipt)
            {
                classification = OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(actions,
                    hasRead ? CurrentActionEnum<MailSubscriptionReadLocalOutcome>(read, "localOutcome") : null,
                    hasMove ? CurrentActionEnum<CleaningOperationItemState>(move, "state") : null,
                    hasRead && CurrentActionBoolean(read, "cleanupHeld"),
                    providerCleanupHeld: hasRead && CurrentActionBoolean(read, "providerCleanupHeld"));
                if (classification.Value.Completed) completed++;
                if (classification.Value.Unconfirmed) unconfirmed++;
                if (classification.Value.Failed) failed++;
                if (classification.Value.Skipped) skipped++;
                cleanupHeld |= classification.Value.CleanupHeld;
            }
            if (hasMove)
            {
                var kind = CurrentActionText(move, "operationKind");
                if (kind is not (nameof(MessageOperationKind.Move) or nameof(MessageOperationKind.Archive) or nameof(MessageOperationKind.Delete)) ||
                    CurrentActionText(move, "accountId") != rowAccount || CurrentActionText(move, "messageId") != message) throw Invalid();
                if (!receipt && (CurrentActionNumber(move, "exactMoveScopeVersion") != 2 ||
                    CurrentActionText(move, "targetFolderId") != CurrentActionText(link, "destinationFolderId") ||
                    CurrentActionText(move, "targetProviderPath") != CurrentActionText(link, "destinationProviderPath"))) throw Invalid();
                if (receipt && hasRead)
                {
                    var local = CurrentActionEnum<MailSubscriptionReadLocalOutcome>(read, "localOutcome");
                    var state = CurrentActionEnum<CleaningOperationItemState>(move, "state");
                    var moved = OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(MailSubscriptionCurrentActions.Move, null, state).Completed;
                    if ((local == MailSubscriptionReadLocalOutcome.Committed || moved) && classification?.Completed != true) throw Invalid();
                }
            }
        }
        var accounts = CurrentActionField(value,receipt ? "sourceAccountIds" : "approvedAccountIds");
        if (accounts.Kind != ProfileTransferDocumentValueKind.List || accounts.Items.Count != 1 ||
            accounts.Items[0].Kind != ProfileTransferDocumentValueKind.Text || accounts.Items[0].Text != account) throw Invalid();
        if (!receipt)
        {
            var senders = CurrentActionField(value,"senderAddresses");
            if (senders.Kind != ProfileTransferDocumentValueKind.List || senders.Items.Count != 0) throw Invalid();
        }
        if (receipt)
        {
            var unconfirmedField = CurrentActionOptionalField(value, "unconfirmedCount");
            var actualUnconfirmed = unconfirmedField is null ? 0 : CurrentActionNumber(value, "unconfirmedCount");
            var cleanupField = CurrentActionOptionalField(value, "cleanupHeld");
            var actualCleanup = cleanupField is not null && CurrentActionBoolean(value, "cleanupHeld");
            if (CurrentActionNumber(value, "requestedCount") != rows.Items.Count ||
                CurrentActionNumber(value, "completedCount") != completed || actualUnconfirmed != unconfirmed ||
                CurrentActionNumber(value, "failedCount") != failed || CurrentActionNumber(value, "skippedCount") != skipped ||
                cleanupHeld && !actualCleanup || CurrentActionEnum<CleaningOperationBatchState>(value, "state") == CleaningOperationBatchState.Completed &&
                    (completed != rows.Items.Count || actualCleanup)) throw Invalid();
        }
    }

    private static void ValidateCurrentActionReadReceipt(ProfileTransferDocumentValue value)
    {
        if (!CurrentActionExcludedPresent(CurrentActionField(value,"operationId"))) throw Invalid();
        var local = CurrentActionEnum<MailSubscriptionReadLocalOutcome>(value, "localOutcome");
        var provider = CurrentActionEnum<MailSubscriptionReadProviderObservation>(value, "providerObservation");
        var before = CurrentActionField(value, "actualBeforeIsRead");
        var queued = CurrentActionQueuePresent(CurrentActionField(value, "queueOperationId"));
        var witness = CurrentActionExcludedPresent(CurrentActionField(value, "originalWitness"));
        var location = CurrentActionExcludedPresent(CurrentActionField(value, "providerSourceLocation"));
        var terminal = CurrentActionBoolean(value, "providerTerminalKnown");
        var retirement = CurrentActionBoolean(value, "providerRetirementKnown");
        if (local is MailSubscriptionReadLocalOutcome.NotRequested or MailSubscriptionReadLocalOutcome.Excluded ||
            local == MailSubscriptionReadLocalOutcome.AlreadyRead && (before.Kind != ProfileTransferDocumentValueKind.Boolean || !before.Boolean) ||
            local == MailSubscriptionReadLocalOutcome.Committed && (before.Kind != ProfileTransferDocumentValueKind.Boolean || before.Boolean) ||
            local == MailSubscriptionReadLocalOutcome.Unconfirmed && CurrentActionBoolean(value, "physicalSettlementKnown") ||
            queued != witness || retirement && !terminal ||
            provider == MailSubscriptionReadProviderObservation.Pending && !queued ||
            provider is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead &&
                (!queued || !terminal || !location) ||
            provider == MailSubscriptionReadProviderObservation.NotQueued && (queued || terminal || retirement || location)) throw Invalid();
    }

    public static void VisitCleaningSqlRelationships(ProfileTransferDocumentValue value,
        Action<ProfileTransferDocumentRelationshipKey> visit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(visit);
        VisitCleaningSqlHistoryNodes(value, (node, _, _) =>
        {
            if (node.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship)
                visit(node.Relationship ?? throw Invalid());
        }, token);
    }

    // The receiver verifies actual archived aliases; it never reobserves them
    // as source keys. Ordinal counts only relationship nodes in the same
    // canonical field/list traversal used by the original source visitor.
    public static void VisitCleaningSqlHistoricalReferences(ProfileTransferDocumentValue value,
        Action<ProfileTransferDocumentRelationKind, string, int, string> visit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(visit);
        VisitCleaningSqlHistoryNodes(value, (node, ordinal, path) =>
        {
            if (node.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference) return;
            var kind = node.HistoricalKind ?? throw Invalid();
            ValidateAlias(kind, node.Text!);
            visit(kind, node.Text!, ordinal, path);
        }, token);
    }

    private static void VisitCleaningSqlHistoryNodes(ProfileTransferDocumentValue value,
        Action<ProfileTransferDocumentValue, int, string> visit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        var nodes = 0; var ordinal = 0;
        Visit(value, 0, "$");
        void Visit(ProfileTransferDocumentValue node, int depth, string path)
        {
            token.ThrowIfCancellationRequested();
            if (++nodes > OriginalCleaningBatchJson.MaximumLinkedJsonTokens || depth > MaximumDepth) throw Invalid();
            if (node.Kind is ProfileTransferDocumentValueKind.HistoricalRelationship or
                ProfileTransferDocumentValueKind.ArchiveHistoricalReference) visit(node, ordinal++, path);
            foreach (var field in node.Fields) Visit(field.Value, depth + 1, path + "/" + Pointer(field.Name));
            for (var index = 0; index < node.Items.Count; index++)
                Visit(node.Items[index], depth + 1, path + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    public static ProfileTransferDocumentValue ResolveCleaningSqlRelationships(
        ProfileTransferQueuedProjection actualMemory, string exactColumn,
        ProfileTransferDocumentValue value, Func<ProfileTransferDocumentRelationshipKey, string> resolver,
        CancellationToken token, int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ArgumentNullException.ThrowIfNull(actualMemory); ArgumentNullException.ThrowIfNull(resolver);
        return actualMemory.RunCapture(() =>
        {
            ValidateCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat);
            var result = ResolveHistoricalValue(value, resolver, resolver, token);
            ValidateCleaningSqlValue(exactColumn, result, token, sourceCatalog, rowActionFormat);
            return result;
        });
    }

    public static ProfileTransferDocumentValue ReobserveCleaningSqlRelationships(
        ProfileTransferQueuedProjection actualMemory, string actualTableName, long actualRowOrdinal,
        string exactColumn, string actualImportedCohortId, ProfileTransferDocumentValue value,
        CancellationToken token, int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ArgumentNullException.ThrowIfNull(actualMemory);
        RequireCleaningSqlScope(actualTableName, actualRowOrdinal, exactColumn, sourceCatalog, rowActionFormat);
        if (!MailCleaningCohortStorageFormat.IsCanonicalId(actualImportedCohortId)) throw Invalid();
        return actualMemory.RunCapture(() =>
        {
            ValidateCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat);
            var occurrence = new ProfileTransferDocumentSqlOccurrence(actualTableName,
                actualRowOrdinal, exactColumn, actualImportedCohortId);
            return MapHistoricalValue(value, (node, path) =>
            {
                if (node.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference) return null;
                var kind = node.HistoricalKind ?? throw Invalid();
                ValidateAlias(kind, node.Text!);
                return ProfileTransferDocumentValue.HistoricalRelation(new(kind, node.Text!,
                    actualTableName, ProfileTransferDocumentRole.Historical, path ?? throw Invalid(), null, null)
                    { SqlOccurrence = occurrence });
            }, token, path: "$");
        });
    }

    public static long MeasureCleaningSqlValue(string exactColumn,
        ProfileTransferDocumentValue value, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ValidateCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat);
        var length = MeasureParts(NodeParts(value, token), token);
        if (length > MaximumCleaningSqlValueBytes(exactColumn)) throw Invalid();
        return length;
    }

    public static byte[] EncodeCleaningSqlValue(ProfileTransferQueuedProjection actualMemory,
        string exactColumn, ProfileTransferDocumentValue value, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ArgumentNullException.ThrowIfNull(actualMemory);
        return actualMemory.RunCapture(() =>
        {
            var expected = checked((int)MeasureCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat));
            var result = actualMemory.AllocateBytes(expected);
            var chunk = actualMemory.AllocateTemporaryBytes(64 * 1024);
            var offset = 0; Exception? first = null;
            try
            {
                var writer = new CopiedWriter(chunk, (bytes, _) =>
                {
                    if (bytes.Length > result.Length - offset) throw Invalid();
                    bytes.CopyTo(result.AsMemory(offset)); offset += bytes.Length;
                    return Task.CompletedTask; // Pure owned memory copy only.
                }, token);
                // This private sink always completes synchronously; the same
                // original writer handles all framing/UTF8 without another codec.
                foreach (var part in NodeParts(value, token)) writer.WriteAsync(part).GetAwaiter().GetResult();
                writer.FlushAsync().GetAwaiter().GetResult();
                if (writer.OfferedBytes != expected || offset != expected) throw Invalid();
            }
            catch (Exception error) { first = error; actualMemory.RecordBodyFailure(error); }
            finally
            {
                try { actualMemory.RetireTemporary(chunk); }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            return result;
        });
    }

    public static ProfileTransferDocumentValue DecodeCleaningSqlValue(
        ProfileTransferQueuedProjection actualMemory, string exactColumn,
        ReadOnlyMemory<byte> borrowedPortableBytes, CancellationToken token,
        int sourceCatalog = MailCleaningCohortStorageFormat.SourceCatalog, int rowActionFormat = 1)
    {
        ArgumentNullException.ThrowIfNull(actualMemory);
        _ = InspectCleaningSqlPortableValue(exactColumn, borrowedPortableBytes.Span, token, sourceCatalog, rowActionFormat);
        return actualMemory.RunCapture(() =>
        {
            var reader = new PortableReader(actualMemory, borrowedPortableBytes.Span, token);
            var value = reader.Node(0); reader.End();
            ValidateCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat);
            if (MeasureCleaningSqlValue(exactColumn, value, token, sourceCatalog, rowActionFormat) != borrowedPortableBytes.Length) throw Invalid();
            return value;
        });
    }

    private static ProfileTransferDocumentValue MapHistoricalValue(ProfileTransferDocumentValue value,
        Func<ProfileTransferDocumentValue, string?, ProfileTransferDocumentValue?> transform,
        CancellationToken token, string? path = null, int depth = 0)
    {
        token.ThrowIfCancellationRequested();
        if (depth > MaximumDepth) throw Invalid();
        if (transform(value, path) is { } result) return result;
        if (value.Kind == ProfileTransferDocumentValueKind.Object)
            return ProfileTransferDocumentValue.Object(value.Fields.Select(field => new ProfileTransferDocumentField(
                field.Name, MapHistoricalValue(field.Value, transform, token,
                    path is null ? null : path + "/" + Pointer(field.Name), depth + 1))).ToArray());
        if (value.Kind == ProfileTransferDocumentValueKind.List)
            return ProfileTransferDocumentValue.List(value.Items.Select((item, index) =>
                MapHistoricalValue(item, transform, token, path is null ? null : path + "/" + index.ToString(
                    System.Globalization.CultureInfo.InvariantCulture), depth + 1)).ToArray());
        return value;
    }
}
