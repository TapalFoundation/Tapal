using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public static partial class CalendarOccurrenceEngine
{
    private sealed partial class Operation
    {
        internal CalendarLocalFamilyAdmissionResult AnalyzeFamilies(CalendarFamilyInput? current,
            CalendarFamilyInput? prospective, CalendarSlotProbe? currentProbe, CalendarSlotProbe? prospectiveProbe)
        {
            try
            {
                if (current is null && prospective is null || current is null && currentProbe is not null ||
                    prospective is null && prospectiveProbe is not null) Invalid();
                // Capture every borrowed collection before semantic execution. The two snapshots share budgets.
                var rowCount = 0;
                current = SnapshotFamily(current, ref rowCount);
                prospective = SnapshotFamily(prospective, ref rowCount);
                currentProbe = SnapshotProbe(currentProbe);
                prospectiveProbe = SnapshotProbe(prospectiveProbe);
                var before = AnalyzeFamily(current, currentProbe);
                var after = AnalyzeFamily(prospective, prospectiveProbe);
                token.ThrowIfCancellationRequested();
                return new(CalendarOccurrenceStatus.Complete, before, after,
                    Array.AsReadOnly(observations.ToArray()), observationCount);
            }
            catch (CalendarOccurrenceFailure failure)
            {
                Observe(failure.Code, failure.EventId ?? activeId);
                return new(failure.Status, null, null, Array.AsReadOnly(observations.ToArray()), observationCount);
            }
            catch (ArgumentOutOfRangeException)
            {
                Observe(CalendarOccurrenceObservationCode.RangeOutsideSupportedDomain, activeId);
                return new(CalendarOccurrenceStatus.Unsupported, null, null,
                    Array.AsReadOnly(observations.ToArray()), observationCount);
            }
        }

        private CalendarFamilyInput? SnapshotFamily(CalendarFamilyInput? input, ref int totalRows)
        {
            if (input is null) return null;
            if (input.Root is null || input.DirectChildren is null) Invalid();
            var children = input.DirectChildren;
            var count = children.Count;
            if (count is < 0 or > 4095 || count >= limits.MaximumSourceRows ||
                count + 1 > limits.MaximumSourceRows - totalRows) Limit();
            totalRows += count + 1;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var root = SnapshotFamilyRow(input.Root);
            if (root.RecurrenceParentId is not null) Invalid();
            ids.Add(root.Id);
            var captured = new CalendarEvent[count];
            for (var index = 0; index < count; index++)
            {
                Tick();
                var child = SnapshotFamilyRow(children[index]);
                if (!ids.Add(child.Id) || !string.Equals(child.RecurrenceParentId, root.Id, StringComparison.Ordinal) ||
                    child.ExternalUid is not null && root.ExternalUid is not null &&
                    !string.Equals(child.ExternalUid, root.ExternalUid, StringComparison.Ordinal)) Conflict();
                captured[index] = child;
            }
            if (children.Count != count) Invalid();
            return new(root, Array.AsReadOnly(captured));
        }

        private CalendarEvent SnapshotFamilyRow(CalendarEvent source)
        {
            Tick(); if (source is null) Invalid();
            activeId = null;
            ValidateLocalIdentity(source.Id);
            activeId = source.Id;
            if (source.SourceAccountId is not null) Invalid();
            if (source.RecurrenceParentId is not null) ValidateLocalIdentity(source.RecurrenceParentId);
            // UID is opaque metadata: preserve empty/whitespace/control text and nullness.
            // Strict scalar encoding applies to all captured text without imposing local-ID semantics.
            foreach (var text in new[] { source.ExternalUid, source.Summary, source.Location, source.OrganizerEmail,
                         source.RecurrenceRule, source.TimeZoneId, source.AvailabilityStatus, source.RecurrenceExceptionKind })
                ValidateScalarText(text);
            var attendees = SnapshotList(source.AttendeeEmails, 256);
            foreach (var attendee in attendees) ValidateScalarText(attendee);
            var reminders = source.ReminderOffsetsMinutesBefore is null ? null : SnapshotList(source.ReminderOffsetsMinutesBefore, 64);
            var temporal = source.Temporal;
            if (temporal is not null)
                temporal = temporal with
                {
                    TimeZones = SnapshotList(temporal.TimeZones, CalendarTemporalLimits.MaximumTimeZones),
                    RecurrenceDates = SnapshotList(temporal.RecurrenceDates, CalendarTemporalLimits.MaximumRecurrenceValues),
                    ExclusionDates = SnapshotList(temporal.ExclusionDates, CalendarTemporalLimits.MaximumRecurrenceValues)
                };
            return source with { AttendeeEmails = attendees, ReminderOffsetsMinutesBefore = reminders, Temporal = temporal };
        }

        private IReadOnlyList<T> SnapshotList<T>(IReadOnlyList<T> source, int maximum)
        {
            if (source is null) Invalid();
            var count = source.Count;
            if (count < 0 || count > maximum) Limit();
            var copy = new T[count];
            for (var index = 0; index < count; index++) { Tick(); copy[index] = source[index]; }
            if (source.Count != count) Invalid();
            return Array.AsReadOnly(copy);
        }

        private void ValidateLocalIdentity(string value)
        {
            if (value is null || value.Length is 0 or > 65536) Invalid();
            var hasContent = false;
            for (var index = 0; index < value.Length; index++)
            {
                Tick(); var ch = value[index];
                if (char.IsControl(ch)) Invalid();
                if (char.IsHighSurrogate(ch))
                {
                    if (++index >= value.Length || !char.IsLowSurrogate(value[index])) Invalid();
                    Tick(); hasContent = true;
                }
                else if (char.IsLowSurrogate(ch)) Invalid();
                else if (!char.IsWhiteSpace(ch)) hasContent = true;
            }
            if (!hasContent) Invalid();
        }

        private void ValidateScalarText(string? value)
        {
            if (value is null) return;
            if (value.Length > 65536) Limit();
            for (var index = 0; index < value.Length; index++)
            {
                Tick(); var ch = value[index];
                if (char.IsHighSurrogate(ch))
                {
                    if (++index >= value.Length || !char.IsLowSurrogate(value[index])) Invalid();
                    Tick();
                }
                else if (char.IsLowSurrogate(ch)) Invalid();
            }
        }

        private CalendarSlotProbe? SnapshotProbe(CalendarSlotProbe? probe)
        {
            if (probe is null) return null;
            activeId = null;
            var key = probe.ExpectedOccurrenceKey;
            if (key is null || key.Length != 78 || !key.StartsWith("occurrence-v1:", StringComparison.Ordinal)) Invalid();
            for (var index = 14; index < key.Length; index++)
            {
                Tick(); if (key[index] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) Invalid();
            }
            Text(key);
            var value = probe.OriginalStart;
            if (value is null) Invalid();
            Text(value.TimeZoneId);
            var definitions = SnapshotList(probe.OriginalTimeZones, CalendarTemporalLimits.MaximumTimeZones);
            foreach (var definition in definitions)
            {
                Tick(); if (definition is null) Invalid();
                Text(definition.SourceScope); Text(definition.TimeZoneId);
                Text(definition.ComponentText, CalendarTemporalLimits.MaximumTimeZoneCharacters);
            }
            try
            {
                CalendarTemporalValidation.ValidateValue(value, token);
                var zonesCopy = CalendarTemporalValidation.SnapshotZones(definitions, token);
                return new(value, Array.AsReadOnly(zonesCopy), key);
            }
            catch (ArgumentException) { Invalid(); throw; }
        }

        private CalendarFamilySemanticResult? AnalyzeFamily(CalendarFamilyInput? input, CalendarSlotProbe? probe)
        {
            if (input is null) return null;
            activeId = input.Root.Id;
            var root = Capture(input.Root);
            var children = new Row[input.DirectChildren.Count];
            for (var index = 0; index < children.Length; index++)
            {
                Tick(); activeId = input.DirectChildren[index].Id;
                children[index] = Capture(input.DirectChildren[index]);
            }
            activeId = root.Event.Id;
            var state = BuildFamilyState(root, children, null, probe);
            VisitFamilyTimings(state, project: false);
            var childFacts = new CalendarFamilyChildOriginal[state.Children.Count];
            var childIndex = 0;
            foreach (var entry in state.Children)
            {
                Tick(); activeId = entry.Value.Event.Id;
                var original = state.Positive[entry.Key].Value;
                var key = Key(root, state.Series, original); Text(key);
                childFacts[childIndex++] = new(entry.Value.Event.Id, original, key);
            }
            activeId = root.Event.Id;
            CalendarFamilySlotObservation? slot = null;
            if (state.ProbeKey is { } probeKey)
            {
                var member = state.Positive.TryGetValue(probeKey, out var positive);
                var key = member ? Key(root, state.Series, positive!.Value) : null;
                Text(key);
                if (member && !string.Equals(key, probe!.ExpectedOccurrenceKey, StringComparison.Ordinal)) IdentityFailure();
                state.Children.TryGetValue(probeKey, out var occupant);
                slot = new(member ? positive!.Value : null, key, member, state.Excluded.Contains(probeKey),
                    occupant?.Event.Id, occupant?.Event.RecurrenceExceptionKind);
            }
            return new(state.Series, slot, Array.AsReadOnly(childFacts));
        }

        private sealed record FamilyState(Row Master, bool Series,
            Dictionary<DateTime, Slot> Positive, HashSet<DateTime> Excluded,
            Dictionary<DateTime, Row> Children, DateTime? ProbeKey);

        private FamilyState BuildFamilyState(Row master, IReadOnlyList<Row> children,
            long? presentationHorizon, CalendarSlotProbe? probe)
        {
            if (master.Legacy) Observe(CalendarOccurrenceObservationCode.LegacyCompatibility, master.Event.Id);
            var temporal = master.Temporal;
            if (temporal.RecurrenceId is not null || master.Event.RecurrenceOriginalStartsAt is not null ||
                master.Event.RecurrenceExceptionKind is not null) Conflict();
            var series = !string.IsNullOrWhiteSpace(master.Event.RecurrenceRule) || temporal.RecurrenceDates.Count > 0 ||
                temporal.ExclusionDates.Count > 0;
            if (!series && children.Count > 0) Conflict();
            var first = new Slot(temporal.Start, Value(temporal.Start, temporal.TimeZones).Instant);
            // Explicit legacy cached overlap instants cannot be guessed from a reconstructed civil value.
            if (master.Legacy && first.Instant != master.Event.StartsAt)
                Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.IncompatibleRecurrenceIdentity);
            var originals = new List<(Slot Slot, Row Child)>();
            long horizon = presentationHorizon ?? first.Instant.UtcTicks;
            Slot? requested = probe is null ? null : Normalize(master, probe.OriginalStart, probe.OriginalTimeZones);
            if (requested is not null) horizon = Math.Max(horizon, requested.Instant.UtcTicks);
            foreach (var child in children)
            {
                Tick(); activeId = child.Event.Id;
                if (!string.IsNullOrWhiteSpace(child.Event.RecurrenceRule) || child.Temporal.RecurrenceDates.Count != 0 || child.Temporal.ExclusionDates.Count != 0 ||
                    child.Event.RecurrenceExceptionKind is not ("Edited" or "Cancelled")) Conflict();
                var raw = child.Legacy
                    ? new CalendarTemporalValue(CalendarTemporalKind.Utc, child.Event.RecurrenceOriginalStartsAt!.Value.UtcDateTime)
                    : child.Temporal.RecurrenceId!;
                var original = Normalize(master, raw, child.Temporal.TimeZones);
                originals.Add((original, child));
                horizon = Math.Max(horizon, original.Instant.UtcTicks);
            }
            activeId = master.Event.Id;
            var included = new List<Slot>();
            var exclusions = new List<Slot>();
            foreach (var date in temporal.RecurrenceDates)
            {
                Tick(); var slot = Normalize(master, date, temporal.TimeZones); included.Add(slot);
                horizon = Math.Max(horizon, slot.Instant.UtcTicks);
            }
            foreach (var date in temporal.ExclusionDates)
            {
                Tick(); var slot = Normalize(master, date, temporal.TimeZones); exclusions.Add(slot);
                horizon = Math.Max(horizon, slot.Instant.UtcTicks);
            }
            if (horizon > DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay)
                Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.RangeOutsideSupportedDomain);
            var positive = new Dictionary<DateTime, Slot>();
            Add(first);
            if (!string.IsNullOrWhiteSpace(master.Event.RecurrenceRule)) Generate(master, first, horizon, positive);
            foreach (var slot in included) { Tick(); Add(slot); }
            // Two different UTC/zoned source slots at one instant are held, never guessed or
            // displayed twice. DATE/floating identity is not collapsed by viewing context.
            var instantSlots = new Dictionary<long, Slot>();
            foreach (var candidate in positive.Values)
            {
                Tick();
                if ((temporal.Start.Kind is CalendarTemporalKind.Utc or CalendarTemporalKind.Zoned) &&
                    !instantSlots.TryAdd(candidate.Instant.UtcTicks, candidate)) IdentityFailure();
            }
            DateTime ReferenceKey(Slot reference) => reference.FromInstant && instantSlots.TryGetValue(reference.Instant.UtcTicks, out var found)
                ? found.Value.Value : reference.Value.Value;
            var excluded = new HashSet<DateTime>();
            foreach (var slot in exclusions) { Tick(); excluded.Add(ReferenceKey(slot)); }
            var originalByChild = new Dictionary<DateTime, Row>();
            foreach (var original in originals)
            {
                Tick(); if (!originalByChild.TryAdd(ReferenceKey(original.Slot), original.Child)) Conflict();
            }
            foreach (var entry in originalByChild)
            {
                Tick(); activeId = entry.Value.Event.Id;
                if (!positive.ContainsKey(entry.Key)) Conflict();
                if (excluded.Contains(entry.Key) && entry.Value.Event.RecurrenceExceptionKind != "Cancelled")
                    Fail(CalendarOccurrenceStatus.Conflict, CalendarOccurrenceObservationCode.ExcludedEditedException);
            }
            return new(master, series, positive, excluded, originalByChild,
                requested is null ? null : ReferenceKey(requested));
            void Add(Slot slot)
            {
                if (positive.ContainsKey(slot.Value.Value)) return;
                Candidate(); positive.Add(slot.Value.Value, slot);
            }
        }
    }
}
