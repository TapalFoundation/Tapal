// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System.Text.Json;

namespace Tapal.App.Services;

// Product wire admission before typed watch allocation. Legacy reminder shapes
// still take their original typed reader; only the new watch portion is closed.
internal static class MailReplyWatchDocumentInput
{
    private static readonly string[] WatchNames = ["id", "version", "mode", "state", "deadlineAtUtc",
        "createdAtUtc", "updatedAtUtc", "accountName", "subject", "source", "reply"];
    private static readonly string[] SourceNames = ["claim", "rawPointerWitness", "rawSha256", "internetMessageId",
        "senderAddress", "to", "cc", "bcc", "hasBccHeader", "headerDate", "capturedAtUtc"];
    private static readonly string[] ClaimNames = ["accountId", "accountIncarnationId", "messageId", "messageLocalIncarnationToken"];
    private static readonly string[] ReplyNames = ["claim", "rawPointerWitness", "rawSha256", "internetMessageId", "kind", "observedAtUtc"];
    private static readonly string[] ProgressNames = ["watchId", "watchVersion", "revision", "lastCommitOrder",
        "hasHistoricalGap", "firstUnknownCommitOrder", "orderUnavailable", "pendingReply"];
    private static readonly string[] ProgressNamesV8 = [.. ProgressNames, "positiveAlertIntent"];
    private static readonly string[] AlertIntentNames = ["eventKey"];
    private static readonly string[] PendingNames = ["expectedVersion", "proposedVersion", "proposedUpdatedAtUtc",
        "reply", "commitOrder", "applied"];
    private static readonly string[] PendingSentNames = ["operationId", "version", "watchId",
        "creationIdentity", "requestedAtUtc", "state", "gmailResponseMessageId"];
    private static readonly string[] TrackedNames = ["operationId", "correlationId", "markerVersion",
        "criticalRevision", "watchRevision", "watchId", "creationIdentity", "requestedAtUtc",
        "requestUtf8Length", "requestSha256", "watchState", "gmailResponseMessageId", "graph", "sentCheckOrder"];
    private static readonly string[] GraphPhaseNames = ["state", "createGeneration", "sendGeneration", "immutableId",
        "draftObservedAtUtc", "sendAcceptedAtUtc", "claimAttemptCount", "claimLastAttemptAtUtc", "claimLeaseOwner", "holdReason"];
    private static readonly string[] QueueIdentityNames = ["accountId", "accountIncarnationId", "providerKind",
        "primaryAddress", "principalIssuer", "principalSubject", "principalTenantId",
        "imapWriterGeneration", "imapAuthorityDigest"];
    internal static void Validate(ReadOnlyMemory<byte> plaintext)
    {
        try
        {
            var discriminator = new Utf8JsonReader(plaintext.Span, new JsonReaderOptions { MaxDepth = 64 });
            if (!discriminator.Read() || discriminator.TokenType != JsonTokenType.StartObject) throw Invalid();
            int? oldSchema = null; var envelopeMarker = false; var newSchema = false; var oldWatchMember = false; var sawSchemaMember = false;
            while (discriminator.Read() && discriminator.TokenType != JsonTokenType.EndObject)
            {
                if (discriminator.TokenType != JsonTokenType.PropertyName) throw Invalid();
                var property = discriminator.ValueSpan.Length <= 256 ? discriminator.GetString() : null;
                var schemaName = string.Equals(property, "schemaVersion", StringComparison.OrdinalIgnoreCase);
                sawSchemaMember |= schemaName;
                oldWatchMember |= string.Equals(property, "replyWatches", StringComparison.OrdinalIgnoreCase);
                envelopeMarker |= string.Equals(property, "envelopeVersion", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(property, "algorithm", StringComparison.OrdinalIgnoreCase);
                if (!discriminator.Read()) throw Invalid();
                if (schemaName)
                {
                    int? found = discriminator.TokenType == JsonTokenType.Number && discriminator.TryGetInt32(out var number)
                        ? number : discriminator.TokenType == JsonTokenType.String && discriminator.ValueSpan.Length <= 32 &&
                            int.TryParse(discriminator.GetString(), System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out var quoted) ? quoted : null;
                    if (found is { } version) { oldSchema = version; newSchema |= version >= 4; }
                }
                discriminator.Skip();
            }
            // Ordinary Load invokes this callback first on encrypted wire and
            // again on authenticated plaintext. Envelope authentication/shape
            // stays with the original storage decoder; it is not schema4 data.
            if (!sawSchemaMember && envelopeMarker) return;
            // Preserve the original permissive typed legacy reader and its key/migration semantics.
            if (!newSchema && oldSchema is 1 or 2 or 3)
            {
                if (oldWatchMember) throw Invalid();
                ValidateLegacyMembersBeforeMigration(plaintext.Span);
                return; // Original typed decoder remains decisive for old values/defaults.
            }
            var reader = new Utf8JsonReader(plaintext.Span, new JsonReaderOptions { MaxDepth = 32 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            int? schema = null; var sawWatches = false; var ended = false; var sawReminders = false;
            var sawProgress = false; var sawVisited = false; var sawPendingSent = false; var sawPendingCursor = false;
            var sawSchema7StoppedState = false; var sawTracked = false; var pendingCount = 0; var trackedCount = 0;
            long watchWireBytes = 0;
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { ended = true; break; }
                if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid();
                if (reader.ValueSpan.Length > 256) throw Invalid();
                var name = reader.GetString()!;
                if (!names.Add(name) || !reader.Read()) throw Invalid();
                switch (name)
                {
                    case "schemaVersion":
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var version)) throw Invalid(); schema = version; break;
                    case "reminders": sawReminders = true; ValidateReminderMembers(ref reader); break;
                    case "replyWatches":
                        sawWatches = true;
                        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
                        var count = 0; var start = reader.BytesConsumed;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (++count > MailReplyWatchInput.MaximumWatches) throw Invalid();
                            Object(ref reader, WatchNames);
                            if (reader.BytesConsumed - start > MailReminderService.MaximumReplyWatchWireBytes) throw Invalid();
                        }
                        if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
                        watchWireBytes = checked(watchWireBytes + reader.BytesConsumed - start);
                        break;
                    case "replyWatchProgress":
                        sawProgress = true;
                        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
                        var progressCount = 0; var progressStart = reader.BytesConsumed;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (++progressCount > MailReplyWatchInput.MaximumWatches) throw Invalid();
                            Object(ref reader, oldSchema >= 8 ? ProgressNamesV8 : ProgressNames);
                            if (watchWireBytes + reader.BytesConsumed - progressStart > MailReminderService.MaximumReplyWatchWireBytes) throw Invalid();
                        }
                        if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
                        watchWireBytes = checked(watchWireBytes + (progressCount == 0 ? 0 : reader.BytesConsumed - progressStart));
                        break;
                    case "replyWatchLastVisitedId": sawVisited = true; Text(ref reader,32); break;
                    case "pendingSentLastVisitedOperationId":
                        sawPendingCursor = true;
                        if (reader.TokenType != JsonTokenType.Null) Text(ref reader, 64);
                        break;
                    case "pendingSentWatches":
                        sawPendingSent = true;
                        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
                        var pendingStart = reader.BytesConsumed;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (++pendingCount > MailReplyWatchInput.MaximumWatches) throw Invalid();
                            sawSchema7StoppedState |= Object(ref reader, PendingSentNames);
                            if (watchWireBytes + reader.BytesConsumed - pendingStart > MailReminderService.MaximumReplyWatchWireBytes)
                                throw Invalid();
                        }
                        if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
                        watchWireBytes = checked(watchWireBytes +
                            (pendingCount == 0 ? 0 : reader.BytesConsumed - pendingStart));
                        break;
                    case "trackedSendIntents":
                        sawTracked = true;
                        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
                        var trackedStart = reader.BytesConsumed;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (++trackedCount > TrackedSendIntentInput.MaximumRecords) throw Invalid();
                            Object(ref reader, TrackedNames);
                            if (watchWireBytes + reader.BytesConsumed - trackedStart > MailReminderService.MaximumReplyWatchWireBytes)
                                throw Invalid();
                        }
                        if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
                        watchWireBytes = checked(watchWireBytes +
                            (trackedCount == 0 ? 0 : reader.BytesConsumed - trackedStart));
                        break;
                    default: reader.Skip(); break; // A closed root member count is checked below.
                }
            }
            if (!ended || reader.Read() || !sawReminders || !sawWatches ||
                (schema is 5 or 6 or 7 or 8 or 9) && watchWireBytes > MailReminderService.MaximumReplyWatchWireBytes ||
                (long)pendingCount + trackedCount > TrackedSendIntentInput.MaximumRecords ||
                schema == 6 && sawSchema7StoppedState ||
                !(schema == 4 && !sawProgress && !sawVisited && !sawPendingSent && !sawPendingCursor && names.Count == 3 ||
                  schema == 5 && sawProgress && sawVisited && !sawPendingSent && !sawPendingCursor && names.Count == 5 ||
                  (schema is 6 or 7 or 8) && sawProgress && sawVisited && sawPendingSent && sawPendingCursor && !sawTracked && names.Count == 7 ||
                  schema == 9 && sawProgress && sawVisited && sawPendingSent && sawPendingCursor && sawTracked && names.Count == 8)) throw Invalid();
        }
        catch (JsonException) { throw Invalid(); }
    }
    private static readonly HashSet<string> ReminderMembers = new(
        AppJsonSerializer.TypeInfo<MailReminder>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Properties.Select(property => property.Name), StringComparer.OrdinalIgnoreCase);
    private static void ValidateLegacyMembersBeforeMigration(ReadOnlySpan<byte> plaintext)
    {
        var reader = new Utf8JsonReader(plaintext, new JsonReaderOptions { MaxDepth = 64 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueSpan.Length > 256) throw Invalid();
            var name = reader.GetString()!;
            if (!seen.Add(name) || !reader.Read()) throw Invalid();
            if (name.Equals("reminders", StringComparison.OrdinalIgnoreCase)) ValidateReminderMembers(ref reader);
            else if (name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)) reader.Skip();
            else throw Invalid(); // Never drop an unsupported member while migrating old plaintext.
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw Invalid();
    }
    private static void ValidateReminderMembers(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.Null) continue; // Preserve old item/null representation.
            if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueSpan.Length > 512) throw Invalid();
                var name = reader.GetString()!;
                if (!ReminderMembers.Contains(name) || !seen.Add(name) || !reader.Read()) throw Invalid();
                reader.Skip(); // The original typed metadata validates values/defaults.
            }
            if (reader.TokenType != JsonTokenType.EndObject) throw Invalid();
        }
        if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
    }
    private static bool Object(ref Utf8JsonReader reader, string[] allowed)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal); var ended = false;
        var stopped = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) { ended = true; break; }
            if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid();
            if (reader.ValueSpan.Length > 256) throw Invalid();
            var name = reader.GetString()!;
            if (!allowed.Contains(name, StringComparer.Ordinal) || !seen.Add(name) || !reader.Read()) throw Invalid();
            if (name == "claim") Object(ref reader, ClaimNames);
            else if (name == "source") Object(ref reader, SourceNames);
            else if (name == "creationIdentity") Object(ref reader, QueueIdentityNames);
            else if (name == "graph")
            { if (reader.TokenType != JsonTokenType.Null) Object(ref reader, GraphPhaseNames); }
            else if (name == "pendingReply")
            { if (reader.TokenType != JsonTokenType.Null) Object(ref reader, PendingNames); }
            else if (name == "positiveAlertIntent")
            { if (reader.TokenType != JsonTokenType.Null) Object(ref reader, AlertIntentNames); }
            else if (ReferenceEquals(allowed, TrackedNames) && name is "markerVersion" or "requestUtf8Length" ||
                ReferenceEquals(allowed, GraphPhaseNames) && name == "claimAttemptCount")
            {
                if (name == "claimAttemptCount" && reader.TokenType == JsonTokenType.Null) continue;
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var number) || number <= 0 ||
                    name == "markerVersion" && number != 1 ||
                    name == "requestUtf8Length" && number > TrackedSendIntentInput.MaximumPayloadBytes) throw Invalid();
            }
            else if (name is "lastCommitOrder" or "firstUnknownCommitOrder" or "commitOrder" or "sentCheckOrder")
            {
                if (name == "firstUnknownCommitOrder" && reader.TokenType == JsonTokenType.Null) continue;
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var order) ||
                    order is < 0 or > MailReplyWatchProgressInput.MaximumOrder) throw Invalid();
            }
            else if (name == "reply")
            { if (reader.TokenType != JsonTokenType.Null) Object(ref reader, ReplyNames); }
            else if (name is "to" or "cc" or "bcc")
            {
                if (reader.TokenType != JsonTokenType.StartArray) throw Invalid(); var count = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                { if (++count > 256) throw Invalid(); Text(ref reader, 1024); }
                if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
            }
            else if (reader.TokenType == JsonTokenType.String)
            {
                Text(ref reader, ReferenceEquals(allowed, QueueIdentityNames) &&
                    (name is "accountId" or "primaryAddress" or "principalIssuer" or "principalSubject")
                    ? 16_384 : name is "subject" or "rawPointerWitness" or
                        "gmailResponseMessageId" or "claimLeaseOwner" ? 4096 : name == "immutableId" ?
                            TrackedSendIntentInput.MaximumImmutableIdCharacters * 4 : 1024);
                if (ReferenceEquals(allowed, PendingSentNames) && name == "state")
                    stopped = Enum.TryParse<MailReplyWatchPendingSentState>(reader.GetString(),
                        ignoreCase: true, out var state) && state == MailReplyWatchPendingSentState.Stopped;
            }
            else if (reader.TokenType is not (JsonTokenType.Null or JsonTokenType.True or JsonTokenType.False)) throw Invalid();
        }
        if (!ended || seen.Count != allowed.Length) throw Invalid();
        return stopped;
    }
    private static void Text(ref Utf8JsonReader reader, int maximumBytes)
    {
        if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > maximumBytes * 6)
            throw Invalid(); // Bound escaped input before making its small decoded string.
        if (!MailReplyWatchInput.Text(reader.GetString(), maximumBytes, allowEmpty: true)) throw Invalid();
    }
    private static InvalidDataException Invalid() => new("The private reply-watch document is unsupported or exceeds its bounds. It was retained.");
}
