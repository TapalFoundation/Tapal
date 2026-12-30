using System.Text.Json;
using System.Text.Json.Nodes;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Mcp;

public sealed partial class McpToolExecutor
{
    private static readonly CalendarSourceReadLimits CalendarEditReadLimits = new(4096, 16L * 1024 * 1024,
        8L * 1024 * 1024, 65536, 256, 64);

    private async Task<McpToolCallResult> ExecuteCalendarEditToolAsync(AgentClient client, McpToolCall call, CancellationToken token)
    {
        McpToolCallResult result;
        try
        {
            var codec = new McpCalendarMutationCodec(token);
            var captured = codec.Capture(call.Arguments);
            result = call.Name == "calendar_read_for_edit"
                ? await CalendarReadForEditAsync(codec, captured, token)
                : await CalendarConditionalMutationAsync(call.Name, codec, captured, token);
        }
        catch (McpCalendarCodecException error) { result = CalendarEditFailure(error.IsLimit ? "edit_payload_limit" : "invalid_edit_payload"); }
        catch (OperationCanceledException) { result = CalendarEditFailure(call.Name == "calendar_read_for_edit" ? "read_cancelled" : "cancelled_before_dispatch"); }
        catch (Exception) { result = CalendarEditFailure("edit_unavailable"); }
        // This separate boundary cannot retry dispatch or convert a returned
        // acknowledgement/unknown outcome into an ordinary error if audit fails.
        try { await RecordAsync(client, call.Name, result.IsError ? "calendar_attention" : "calendar_result", "Conditional local calendar tool completed", token); }
        catch (Exception)
        {
            if (result.StructuredContent is JsonObject content) content["auditAttention"] = true;
        }
        return result;
    }

    private async Task<McpToolCallResult> CalendarReadForEditAsync(McpCalendarMutationCodec codec, JsonElement arguments, CancellationToken token)
    {
        var p = codec.Object(arguments, "eventId");
        var id = codec.Text(p["eventId"], identity: true)!;
        var read = await RequirePersonalInformationService().ReadLocalCalendarMutationContextAsync(id, CalendarEditReadLimits, token);
        if (read.Status != CalendarMutationContextStatus.Complete)
            return CalendarEditFailure(Enum.IsDefined(read.Status) ? "edit_" + read.Status.ToString().ToLowerInvariant() : "edit_unavailable");
        if (read.Context is not { } context) return CalendarEditFailure("edit_unavailable");
        if (context.SelectedEventId != id || context.DirectChildren is null || context.DirectChildren.Count > 4095 ||
            context.Guard?.DirectChildren is null || context.Guard.DirectChildren.Count != context.DirectChildren.Count || context.RootEvent is null)
            return CalendarEditFailure("edit_unavailable");
        if (context.RootEvent.SourceAccountId is not null || context.RootEvent.RecurrenceParentId is not null ||
            context.Guard.Root?.EventId != context.RootEvent.Id) return CalendarEditFailure("edit_unavailable");
        var observedIds = new HashSet<string>(StringComparer.Ordinal) { context.RootEvent.Id };
        for (var index = 0; index < context.DirectChildren.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var child = context.DirectChildren[index];
            if (child is null || child.SourceAccountId is not null || child.RecurrenceParentId != context.RootEvent.Id ||
                !observedIds.Add(child.Id) || context.Guard.DirectChildren[index]?.EventId != child.Id)
                return CalendarEditFailure("edit_unavailable");
        }
        var selected = context.RootEvent.Id == id ? context.RootEvent : context.DirectChildren.SingleOrDefault(row => row.Id == id);
        if (selected is null || selected.SourceAccountId is not null) return CalendarEditFailure("edit_unavailable");
        BoundCalendarEditCollections(selected);
        var proposed = McpCalendarMutationCodec.EventNode(selected);
        var expected = McpCalendarMutationCodec.GuardNode(context.Guard);
        // Validate the exact round-trip update envelope, including escaping and
        // decoded-text budget, before describing this snapshot as actionable.
        var roundTrip = McpJson.Object(("schemaVersion", 1), ("proposed", proposed), ("expected", expected));
        McpCalendarMutationCodec.BoundOutput(roundTrip);
        var validation = new McpCalendarMutationCodec(token);
        using (var document = JsonDocument.Parse(roundTrip.ToJsonString()))
        {
            var fields = validation.Object(document.RootElement, "schemaVersion", "proposed", "expected");
            _ = validation.Event(fields["proposed"]); _ = validation.Guard(fields["expected"]);
        }
        var output = McpJson.Object(("schemaVersion", 1), ("status", "complete"), ("selectedEventId", id),
            ("rootEventId", context.RootEvent.Id), ("isSelectedRoot", id == context.RootEvent.Id),
            ("selectedEvent", proposed), ("expected", expected), ("original", null), ("occurrenceEditStatus", "not_requested"));
        if (selected.Id != context.RootEvent.Id)
        {
            var facts = await Task.Run(() => CalendarOccurrenceEngine.AnalyzeLocalMutationFamilies(
                new(context.RootEvent, context.DirectChildren), null, null, null, TimeZoneInfo.Utc, CalendarOccurrenceLimits.Default, token), token);
            output["occurrenceEditStatus"] = facts.Status.ToString();
            if (facts.Status == CalendarOccurrenceStatus.Complete && facts.Current is { } family)
            {
                var original = family.ChildOriginals.SingleOrDefault(item => item.EventId == id);
                if (original is not null)
                {
                    var probe = new CalendarSlotProbe(original.NormalizedOriginal,
                        context.RootEvent.Temporal?.TimeZones ?? Array.Empty<CalendarTimeZoneDefinition>(), original.OccurrenceKey);
                    var originalNode = McpCalendarMutationCodec.ProbeNode(probe);
                    try
                    {
                        var occurrenceEnvelope = McpJson.Object(("schemaVersion", 1), ("proposed", proposed), ("expected", expected),
                            ("original", originalNode), ("expectedExistingChildId", id));
                        McpCalendarMutationCodec.BoundOutput(occurrenceEnvelope);
                        using var document = JsonDocument.Parse(occurrenceEnvelope.ToJsonString());
                        var occurrenceCodec = new McpCalendarMutationCodec(token);
                        var fields = occurrenceCodec.Object(document.RootElement, "schemaVersion", "proposed", "expected", "original", "expectedExistingChildId");
                        _ = occurrenceCodec.Event(fields["proposed"]); _ = occurrenceCodec.Guard(fields["expected"]);
                        _ = occurrenceCodec.Probe(fields["original"]); _ = occurrenceCodec.Text(fields["expectedExistingChildId"], true, true);
                        output["original"] = originalNode;
                    }
                    catch (McpCalendarCodecException error)
                    {
                        output["occurrenceEditStatus"] = error.IsLimit ? "edit_payload_limit" : "invalid_edit_payload";
                    }
                }
            }
        }
        McpCalendarMutationCodec.BoundOutput(output);
        return McpToolCallResult.Success("Complete local calendar edit snapshot. Review changes; never refresh the guard automatically.", output);
    }

    private async Task<McpToolCallResult> CalendarConditionalMutationAsync(string tool, McpCalendarMutationCodec codec, JsonElement arguments, CancellationToken token)
    {
        var names = tool switch
        {
            "calendar_create_event" => new[] { "schemaVersion", "proposed" },
            "calendar_update_event" => new[] { "schemaVersion", "proposed", "expected" },
            "calendar_write_occurrence" => new[] { "schemaVersion", "proposed", "expected", "original", "expectedExistingChildId" },
            "calendar_restore_occurrence" => new[] { "schemaVersion", "cancellationEventId", "expected", "original" },
            "calendar_delete_event" => new[] { "schemaVersion", "eventId", "expected", "intent" },
            _ => throw new McpCalendarCodecException()
        };
        var p = codec.Object(arguments, names);
        if (p["schemaVersion"].ValueKind != JsonValueKind.Number || !p["schemaVersion"].TryGetInt32(out var version) || version != 1)
            throw new McpCalendarCodecException();
        LocalCalendarMutationRequest request;
        if (tool == "calendar_create_event") request = new CreateLocalCalendarRoot(codec.Event(p["proposed"]));
        else
        {
            var guard = codec.Guard(p["expected"]);
            request = tool switch
            {
                "calendar_update_event" => new ReplaceLocalCalendarEvent(codec.Event(p["proposed"]), guard),
                "calendar_write_occurrence" => new WriteLocalCalendarOccurrence(codec.Event(p["proposed"]), guard,
                    codec.Probe(p["original"]), codec.Text(p["expectedExistingChildId"], true, true)),
                "calendar_restore_occurrence" => new RestoreLocalCalendarOccurrence(codec.Text(p["cancellationEventId"], identity: true)!, guard, codec.Probe(p["original"])),
                "calendar_delete_event" => Delete(codec.Text(p["eventId"], identity: true)!, codec.Text(p["intent"], maximum: 16)!, guard),
                _ => throw new McpCalendarCodecException()
            };
        }
        var service = RequirePersonalInformationService();
        token.ThrowIfCancellationRequested();
        LocalCalendarMutationResult result;
        var cleanup = false;
        try { result = await service.ApplyLocalCalendarMutationAsync(request, token); }
        catch (LocalCalendarMutationAcknowledgedException acknowledged) { result = acknowledged.Result; cleanup = true; }
        catch (Exception) { return CalendarEditFailure("outcome_unknown", tool, CalendarMutationTargetId(request)); }
        // No cancellation check after acknowledgement: it cannot undo commit.
        return CalendarMutationResult(result, cleanup, request, tool);

        static LocalCalendarMutationRequest Delete(string id, string intent, CalendarMutationGuard guard) => intent switch
        {
            "leaf" => new DeleteLocalCalendarLeaf(id, guard),
            "series" when id == guard.Root.EventId => new DeleteLocalCalendarSeries(guard),
            _ => throw new McpCalendarCodecException()
        };
    }

    private static McpToolCallResult CalendarMutationResult(LocalCalendarMutationResult result, bool cleanup, LocalCalendarMutationRequest request, string tool)
    {
        if (result is null || !Enum.IsDefined(result.Status)) return CalendarEditFailure("outcome_unknown", tool, CalendarMutationTargetId(request));
        var acknowledged = result.Status is LocalCalendarMutationStatus.Applied or LocalCalendarMutationStatus.NoChange;
        var output = McpJson.Object(("schemaVersion", 1), ("status", result.Status.ToString()), ("acknowledged", acknowledged),
            ("reason", result.Reason is { } reason && Enum.IsDefined(reason) ? reason.ToString() : null),
            ("cleanupAttention", cleanup), ("retryAutomatically", false), ("tool", tool), ("targetEventId", CalendarMutationTargetId(request)));
        try
        {
            var ids = result.AffectedEventIds;
            if (ids is null || ids.Count > 4096 || !acknowledged && (ids.Count != 0 || result.Context is not null) ||
                result.Status == LocalCalendarMutationStatus.NoChange && ids.Count != 0 || acknowledged && result.Reason is not null)
                throw new McpCalendarCodecException();
            if (!acknowledged && (result.Reason is null || !Enum.IsDefined(result.Reason.Value))) throw new McpCalendarCodecException();
            if (result.Status == LocalCalendarMutationStatus.NoChange && request is not ReplaceLocalCalendarEvent &&
                request is not WriteLocalCalendarOccurrence { ExpectedExistingChildId: not null }) throw new McpCalendarCodecException();
            var expectedIds = request is DeleteLocalCalendarSeries series
                ? series.Expected.DirectChildren.Select(item => item.EventId).Append(series.Expected.Root.EventId).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal) { CalendarMutationTargetId(request) };
            var actualIds = new HashSet<string>(StringComparer.Ordinal);
            long length = 0;
            foreach (var id in ids)
            {
                if (id is null || id.Length > 65536 || (length += id.Length) > 512 * 1024) throw new McpCalendarCodecException(true);
                if (!actualIds.Add(id)) throw new McpCalendarCodecException();
            }
            if (result.Status == LocalCalendarMutationStatus.Applied && !actualIds.SetEquals(expectedIds)) throw new McpCalendarCodecException();
            output["affectedEventIds"] = McpJson.Array(ids);
            McpCalendarMutationCodec.BoundOutput(output);
        }
        catch (Exception)
        {
            if (!acknowledged) return CalendarEditFailure("outcome_unknown", tool, CalendarMutationTargetId(request));
            output.Remove("affectedEventIds"); output["resultDetailsUnavailable"] = true; output["resultAttention"] = true;
        }
        return new(!acknowledged, acknowledged ? "Calendar mutation acknowledged. Do not repeat it automatically." : "Calendar mutation was not applied; review the reported condition.", output);
    }
    private static string CalendarMutationTargetId(LocalCalendarMutationRequest request) => request switch
    {
        CreateLocalCalendarRoot create => create.Proposed.Id,
        ReplaceLocalCalendarEvent replace => replace.Proposed.Id,
        WriteLocalCalendarOccurrence write => write.Proposed.Id,
        RestoreLocalCalendarOccurrence restore => restore.CancellationEventId,
        DeleteLocalCalendarLeaf delete => delete.EventId,
        DeleteLocalCalendarSeries delete => delete.Expected.Root.EventId,
        _ => throw new InvalidOperationException("Unknown captured calendar intent.")
    };
    private static McpToolCallResult CalendarEditFailure(string status, string? tool = null, string? targetId = null) => McpToolCallResult.Error(
        status == "outcome_unknown" ? "The calendar mutation outcome is unknown. Review stored state before any further write; do not retry automatically."
            : "The calendar edit request is unavailable or needs review. No new guard was substituted.",
        McpJson.Object(("schemaVersion", 1), ("status", status), ("tool", tool), ("targetEventId", targetId), ("retryAutomatically", false)));
    private static void BoundCalendarEditCollections(CalendarEvent row)
    {
        if (row.AttendeeEmails is null || row.AttendeeEmails.Count > 256 || row.ReminderOffsetsMinutesBefore?.Count > 64)
            throw new McpCalendarCodecException(true);
        if (row.Temporal is { } temporal && (temporal.TimeZones is null || temporal.TimeZones.Count > 32 ||
            temporal.RecurrenceDates is null || temporal.RecurrenceDates.Count > 4096 || temporal.ExclusionDates is null || temporal.ExclusionDates.Count > 4096))
            throw new McpCalendarCodecException(true);
    }
}
