// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

/// <summary>Inert ordinary-local-root content projection. It never issues a lifetime, provider or write permission.</summary>
public static class CalendarRestoreProjection
{
    // Conservative retained receiver destination, charged BEFORE JSON/model factories.
    // It cumulatively includes first validation AND later current-row content
    // projections: bounded JSON inspections, immutable list/metadata copies,
    // ordinary semantic analysis, serialized target projection and native readback.
    // The original owners retain this charge through their physical retirement.
    public static long RequiredReceiverBytes(ProfileTransferSqlArchiveRow row)
    {
        long characters = 0, temporal = 0;
        foreach (var field in row.Fields)
        {
            characters = checked(characters + (field.Value.Text?.Length ?? 0));
            if (field.Name == "temporal_json") temporal = field.Value.Text?.Length ?? 0;
        }
        return checked(256L * 1024 + 64L * characters + 128L * temporal);
    }

    public static bool TryCapture(ProfileTransferSqlArchiveRow row, CancellationToken token,
        Action<long> admitSourceZoneMemory, out CapturedLocalCalendarMutation? captured)
    {
        ArgumentNullException.ThrowIfNull(admitSourceZoneMemory);
        var admittingSourceZoneMemory = false;
        captured = null;
        token.ThrowIfCancellationRequested();
        if (row.TableName != "calendar_events" || (row.SourceCatalog < 100 || !Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(row.SourceCatalog)) ||
            row.SourceRowId is null || row.Fields.Count != 18) return false;
        var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(
            ProfileTransferSqlCarrierPolicy.CaptureKnownTableId("calendar_events"), row.SourceCatalog);
        if (row.SourceSchemaSha256 != selected.Policy.SchemaSha256) return false;
        for (var index = 0; index < selected.Policy.Columns.Count; index++)
            if (row.Fields[index].Name != selected.Policy.Columns[index].Name ||
                row.Fields[index].Value.Disposition != selected.Policy.Columns[index].Disposition) return false;
        // One unsupported row keeps the WHOLE original carrier quarantined.
        // Omitted authority is not a NULL source observation and cannot pass.
        if (!Absent(8) || !Absent(12) || !Absent(13) || !Absent(14) || !Absent(16)) return false;
        try
        {
            var start = Instant(3); var end = Instant(4);
            var attendees = StringList(7);
            var reminders = IntegerList(15);
            var temporalJson = Text(17, nullable: true, ProfileTransferSqlValueKind.ClosedCalendarTemporalJson);
            var temporal = temporalJson is null ? null : CalendarTemporalJsonCodec.Deserialize(temporalJson, token);
            if (temporal is not null && (temporal.RecurrenceId is not null ||
                temporal.RecurrenceDates.Count != 0 || temporal.ExclusionDates.Count != 0)) return false;
            var reminderValue = row.Fields[9].Value;
            int? reminder = reminderValue.Kind == ProfileTransferSqlValueKind.Null ? null :
                reminderValue.Kind == ProfileTransferSqlValueKind.Integer && reminderValue.NumberBits is >= 0 and <= 10080
                    ? checked((int)reminderValue.NumberBits) : throw new InvalidDataException("Unsupported Calendar reminder projection.");
            var proposed = new CalendarEvent(Text(0, nullable: false)!, Text(1, nullable: true), Text(2, nullable: false)!,
                start, end, Text(5, nullable: true), Text(6, nullable: true), attendees,
                ReminderMinutesBefore: reminder, TimeZoneId: Text(10, nullable: true),
                AvailabilityStatus: Text(11, nullable: true), ReminderOffsetsMinutesBefore: reminders)
                { Temporal = temporal };
            captured = LocalCalendarMutationCapture.Capture(new CreateLocalCalendarRoot(proposed), token);
            var facts = CalendarOccurrenceEngine.AnalyzeLocalMutationFamilies(null,
                new CalendarFamilyInput(captured.Proposed!, Array.Empty<CalendarEvent>()), null, null,
                TimeZoneInfo.Utc, LocalCalendarMutationCapture.SemanticLimits with
                { SourceZoneMemoryAdmission = AdmitSourceZoneMemory }, token);
            LocalCalendarMutationCapture.RequireSemantics(facts);
            return true;
        }
        catch (Exception error) when (!admittingSourceZoneMemory &&
            error is (LocalCalendarInputException or InvalidDataException or JsonException or
                ArgumentException or InvalidOperationException or FormatException or OverflowException))
        { token.ThrowIfCancellationRequested(); captured = null; return false; }

        void AdmitSourceZoneMemory(long bytes)
        {
            admittingSourceZoneMemory = true;
            admitSourceZoneMemory(bytes);
            admittingSourceZoneMemory = false;
        }
        bool Absent(int index) => row.Fields[index].Value.Kind == ProfileTransferSqlValueKind.Null &&
            row.Fields[index].Value.Presence == ProfileTransferSqlPresence.Null;
        string? Text(int index, bool nullable, ProfileTransferSqlValueKind kind = ProfileTransferSqlValueKind.Text)
        {
            token.ThrowIfCancellationRequested(); var value = row.Fields[index].Value;
            if (nullable && value.Kind == ProfileTransferSqlValueKind.Null && value.Presence == ProfileTransferSqlPresence.Null) return null;
            if (value.Kind != kind || value.Text is null || value.Presence == ProfileTransferSqlPresence.Null)
                throw new InvalidDataException("Unsupported Calendar field projection.");
            return value.Text;
        }
        DateTimeOffset Instant(int index)
        {
            var text = Text(index, nullable: false)!;
            if (!DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ||
                value.Offset != TimeSpan.Zero) throw new InvalidDataException("Unsupported Calendar instant projection.");
            return value;
        }
        IReadOnlyList<string> StringList(int index)
        {
            var text = Text(index, nullable: false, ProfileTransferSqlValueKind.ClosedStringListJson)!;
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 2 });
            var array = document.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 256)
                throw new InvalidDataException("Unsupported Calendar attendees.");
            var values = new string[array.GetArrayLength()]; var ordinal = 0;
            foreach (var value in array.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException("Unsupported Calendar attendee.");
                values[ordinal++] = value.GetString()!;
            }
            return Array.AsReadOnly(values);
        }
        IReadOnlyList<int>? IntegerList(int index)
        {
            var text = Text(index, nullable: true, ProfileTransferSqlValueKind.ClosedInt32ListJson);
            if (text is null) return null;
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 2 });
            var array = document.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 64)
                throw new InvalidDataException("Unsupported Calendar reminders.");
            var values = new int[array.GetArrayLength()]; var ordinal = 0;
            foreach (var value in array.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (!value.TryGetInt32(out var number)) throw new InvalidDataException("Unsupported Calendar reminder.");
                values[ordinal++] = number;
            }
            return Array.AsReadOnly(values);
        }
    }
}
