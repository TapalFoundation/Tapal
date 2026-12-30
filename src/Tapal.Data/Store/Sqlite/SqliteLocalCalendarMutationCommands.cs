using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using CapturedCalendarMutation = Tapal.Core.Calendar.CapturedLocalCalendarMutation;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<LocalCalendarMutationResult> ApplyLocalCalendarMutationAsync(
        LocalCalendarMutationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CapturedCalendarMutation captured;
        try { captured = CaptureCalendarMutation(request, cancellationToken); }
        catch (CalendarMutationRefusal refusal)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CalendarMutationRefused(refusal.Status, refusal.Reason));
        }
        return Task.Run(() => ApplyLocalCalendarMutationCoreAsync(captured, cancellationToken), cancellationToken);
    }

    private sealed record CalendarMutationFamilyValues(CalendarEvent Root, IReadOnlyList<CalendarEvent> Children, string SelectedId);
    private sealed record CalendarMutationPlan(CalendarMutationContext? Current, CalendarMutationFamilyValues? ResultFamily,
        CalendarMutationWriteProjection? Write, CalendarRowVersion? ExistingVersion,
        IReadOnlyList<CalendarRowVersion> Deletes, bool IsNoChange);

    private async Task<LocalCalendarMutationResult> ApplyLocalCalendarMutationCoreAsync(CapturedCalendarMutation captured,
        CancellationToken token)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primaryFailure = null;
        LocalCalendarMutationResult? acknowledged = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(token);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(token);
            connection = await OpenConnectionAsync(token);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            var budget = new CalendarSourceReadBudget(CalendarMutationReadLimits);
            CalendarMutationPlan plan;
            Encoding encoding;
            try
            {
                encoding = await ReadCalendarSourceEncodingAsync(connection, transaction, token);
                plan = await PrepareCalendarMutationAsync(connection, transaction, captured, budget, encoding, token);
            }
            catch (CalendarMutationRefusal refusal)
            {
                token.ThrowIfCancellationRequested();
                await transaction.RollbackAsync(token);
                return CalendarMutationRefused(refusal.Status, refusal.Reason);
            }
            catch (CalendarSourceAdmissionFailure failure)
            {
                token.ThrowIfCancellationRequested();
                await transaction.RollbackAsync(token);
                return CalendarMutationRefused(failure.Status == CalendarSourceReadStatus.LimitExceeded
                    ? LocalCalendarMutationStatus.LimitExceeded : LocalCalendarMutationStatus.InvalidSource,
                    failure.Status == CalendarSourceReadStatus.LimitExceeded ? LocalCalendarMutationReason.ResourceLimit : LocalCalendarMutationReason.InvalidStoredValue);
            }
            LocalCalendarMutationResult staged;
            if (plan.IsNoChange)
                staged = new(LocalCalendarMutationStatus.NoChange, null, Array.Empty<string>(), plan.Current! with { SelectedEventId = plan.ResultFamily!.SelectedId });
            else
            {
                var changed = new List<string>();
                foreach (var version in plan.Deletes)
                {
                    token.ThrowIfCancellationRequested();
                    var command = CreateCommand(connection,
                        $"DELETE FROM calendar_events WHERE {CalendarMutationExactVersion};", transaction);
                    await using var profilePhysical1 = RetainProfileSqlResource(command);
                    try
                    {
                        BindCalendarMutationVersion(command, version);
                        await RequireCalendarMutationOneRowAsync(command, token);
                        changed.Add(version.EventId);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                if (plan.Write is { } projection)
                {
                    await WriteCalendarMutationProjectionAsync(connection, transaction, projection, plan.ExistingVersion, token);
                    changed.Add(projection.Event.Id);
                }
                var successor = plan.ResultFamily is null ? null : await ReadCalendarMutationSuccessorAsync(connection,
                    transaction, plan, encoding, token);
                staged = new(LocalCalendarMutationStatus.Applied, null, Array.AsReadOnly(changed.ToArray()), successor);
            }
            await transaction.CommitAsync(token);
            // This assignment precedes all cleanup. Never reclassify a known
            // commit as an unacknowledged write if resource disposal then fails.
            acknowledged = staged;
            return staged;
        }
        catch (Exception exception) { ProfileMutationDomain.RecordCurrentBodyFailure(exception); primaryFailure = exception; throw; }
        finally
        {
            Exception? cleanupFailure = null;
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction); } catch (Exception error) { cleanupFailure ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanupFailure ??= error; }
            if (lease is not null) try { leaseExecution?.Dispose(); leaseExecution = null; await lease.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            if (primaryFailure is null && cleanupFailure is not null)
            {
                if (acknowledged is not null) throw new LocalCalendarMutationAcknowledgedException(acknowledged, cleanupFailure);
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private static async Task<CalendarMutationPlan> PrepareCalendarMutationAsync(SqliteConnection connection,
        SqliteTransaction transaction, CapturedCalendarMutation captured, CalendarSourceReadBudget budget,
        Encoding encoding, CancellationToken token, CalendarOccurrenceLimits? semanticLimits = null)
    {
        CalendarMutationContext? current = null;
        if (captured.Expected is { } expected)
        {
            var read = await ReadLocalCalendarMutationContextInTransactionAsync(connection, transaction, expected.Root.EventId, budget, token);
            if (read.Status != CalendarMutationContextStatus.Complete || read.Context is null)
            {
                if (read.Status == CalendarMutationContextStatus.Missing)
                    RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.ExpectedStateChanged);
                var status = read.Status switch
                {
                    CalendarMutationContextStatus.NotLocal => LocalCalendarMutationStatus.NotLocal,
                    CalendarMutationContextStatus.LimitExceeded => LocalCalendarMutationStatus.LimitExceeded,
                    _ => LocalCalendarMutationStatus.InvalidSource
                };
                var reason = read.Failure switch
                {
                    CalendarMutationContextFailure.ProviderOwned => LocalCalendarMutationReason.ProviderOwned,
                    CalendarMutationContextFailure.InvalidRowVersion => LocalCalendarMutationReason.InvalidRowVersion,
                    CalendarMutationContextFailure.MissingParent => LocalCalendarMutationReason.MissingParent,
                    CalendarMutationContextFailure.NestedParent => LocalCalendarMutationReason.NestedFamily,
                    _ => status == LocalCalendarMutationStatus.LimitExceeded ? LocalCalendarMutationReason.ResourceLimit : LocalCalendarMutationReason.InvalidStoredValue
                };
                throw new CalendarMutationRefusal(status, reason);
            }
            current = read.Context;
            if (current.Guard.Root != expected.Root || current.Guard.DirectChildren.Count != expected.DirectChildren.Count ||
                !current.Guard.DirectChildren.SequenceEqual(expected.DirectChildren))
                RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.ExpectedStateChanged);
        }
        CalendarMutationWriteProjection? write = null;
        CalendarRowVersion? targetVersion = null;
        var deletes = new List<CalendarRowVersion>();
        CalendarMutationFamilyValues? resultFamily = current is null ? null : new(current.RootEvent, current.DirectChildren, current.RootEvent.Id);
        CalendarFamilyInput? semanticCurrent = null;
        CalendarFamilyInput? semanticProspective = null;
        CalendarSlotProbe? currentProbe = null;
        CalendarSlotProbe? prospectiveProbe = null;
        switch (captured.Request)
        {
            case CreateLocalCalendarRoot:
            {
                var proposed = captured.Proposed!;
                if (proposed.RecurrenceParentId is not null || proposed.RecurrenceOriginalStartsAt is not null ||
                    proposed.RecurrenceExceptionKind is not null || proposed.Temporal?.RecurrenceId is not null)
                    RefuseCalendarMutation(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
                await RequireFreshCalendarMutationIdAsync(connection, transaction, proposed.Id, token);
                write = BuildCalendarMutationProjection(proposed, null, allowPromotion: false, token);
                resultFamily = new(write.Event, Array.Empty<CalendarEvent>(), write.Event.Id);
                semanticProspective = Family(resultFamily);
                break;
            }
            case ReplaceLocalCalendarEvent:
            case WriteLocalCalendarOccurrence:
            {
                var proposed = captured.Proposed!;
                var root = current!.RootEvent;
                var existing = proposed.Id == root.Id ? root : current.DirectChildren.FirstOrDefault(row => row.Id == proposed.Id);
                var isOccurrence = captured.Request is WriteLocalCalendarOccurrence;
                if (!isOccurrence && existing is null)
                    RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.ExpectedStateChanged);
                if (captured.Request is WriteLocalCalendarOccurrence occurrence)
                {
                    if (proposed.Id == root.Id || proposed.RecurrenceParentId != root.Id ||
                        proposed.RecurrenceExceptionKind is not ("Edited" or "Cancelled") || proposed.RecurrenceOriginalStartsAt is null)
                        RefuseCalendarMutation(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
                    if (occurrence.ExpectedExistingChildId is null)
                    {
                        if (existing is not null) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.OccurrenceOccupantChanged);
                        if (proposed.ExternalUid != root.ExternalUid) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdentityChange);
                        await RequireFreshCalendarMutationIdAsync(connection, transaction, proposed.Id, token);
                    }
                    else if (occurrence.ExpectedExistingChildId != proposed.Id || existing is null)
                        RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.ExpectedStateChanged);
                    currentProbe = captured.Probe; prospectiveProbe = captured.Probe;
                }
                if (existing is not null)
                {
                    if (proposed.ExternalUid != existing.ExternalUid || proposed.RecurrenceParentId != existing.RecurrenceParentId ||
                        (!isOccurrence && proposed.RecurrenceExceptionKind != existing.RecurrenceExceptionKind))
                        RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdentityChange);
                    if (existing.Id == root.Id && (proposed.RecurrenceOriginalStartsAt is not null ||
                        proposed.RecurrenceExceptionKind is not null || proposed.Temporal?.RecurrenceId is not null))
                        RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdentityChange);
                    targetVersion = existing.Id == root.Id ? current.Guard.Root : current.Guard.DirectChildren.Single(item => item.EventId == existing.Id);
                }
                write = BuildCalendarMutationProjection(proposed, existing, allowPromotion: isOccurrence, token);
                var children = current.DirectChildren.Where(row => row.Id != proposed.Id).ToList();
                var resultRoot = root;
                if (proposed.Id == root.Id) resultRoot = write.Event;
                else children.Add(write.Event);
                if (children.Count >= CalendarMutationMaximumFamilyRows) RefuseCalendarMutation(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
                children.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));
                resultFamily = new(resultRoot, Array.AsReadOnly(children.ToArray()), write.Event.Id);
                if (isOccurrence || current.DirectChildren.Count > 0) semanticCurrent = new(root, current.DirectChildren);
                semanticProspective = Family(resultFamily);
                break;
            }
            case RestoreLocalCalendarOccurrence restore:
            {
                var child = current!.DirectChildren.FirstOrDefault(row => row.Id == restore.CancellationEventId);
                if (child is null || child.RecurrenceExceptionKind != "Cancelled")
                    RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.ExpectedStateChanged);
                deletes.Add(current.Guard.DirectChildren.Single(item => item.EventId == restore.CancellationEventId));
                resultFamily = new(current.RootEvent, Array.AsReadOnly(current.DirectChildren.Where(row => row.Id != restore.CancellationEventId).ToArray()), current.RootEvent.Id);
                semanticCurrent = new(current.RootEvent, current.DirectChildren); semanticProspective = Family(resultFamily);
                currentProbe = captured.Probe; prospectiveProbe = captured.Probe;
                break;
            }
            case DeleteLocalCalendarLeaf delete:
            {
                if (delete.EventId == current!.RootEvent.Id)
                {
                    if (current.DirectChildren.Count != 0 || !string.IsNullOrWhiteSpace(current.RootEvent.RecurrenceRule) ||
                        current.RootEvent.Temporal is { } temporal && (temporal.RecurrenceDates.Count > 0 || temporal.ExclusionDates.Count > 0))
                        RefuseCalendarMutation(LocalCalendarMutationStatus.Unsupported, LocalCalendarMutationReason.SeriesIntentRequired);
                    deletes.Add(current.Guard.Root); resultFamily = null;
                }
                else
                {
                    var child = current.DirectChildren.FirstOrDefault(row => row.Id == delete.EventId);
                    if (child is null) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.ExpectedStateChanged);
                    if (child!.RecurrenceExceptionKind == "Cancelled") RefuseCalendarMutation(LocalCalendarMutationStatus.Unsupported, LocalCalendarMutationReason.RestoreIntentRequired);
                    deletes.Add(current.Guard.DirectChildren.Single(item => item.EventId == delete.EventId));
                    resultFamily = new(current.RootEvent, Array.AsReadOnly(current.DirectChildren.Where(row => row.Id != delete.EventId).ToArray()), current.RootEvent.Id);
                }
                break;
            }
            case DeleteLocalCalendarSeries:
                deletes.AddRange(current!.Guard.DirectChildren); deletes.Add(current.Guard.Root); resultFamily = null; break;
            default: throw new InvalidOperationException("Unknown captured calendar intent.");
        }
        if (semanticCurrent is not null || semanticProspective is not null)
        {
            var facts = CalendarOccurrenceEngine.AnalyzeLocalMutationFamilies(semanticCurrent, semanticProspective,
                currentProbe, prospectiveProbe, TimeZoneInfo.Utc, semanticLimits ?? CalendarMutationSemanticLimits, token);
            RequireCalendarMutationSemantics(facts);
            if (facts.Current is { } priorFacts && facts.Prospective is { } nextFacts)
            {
                var retained = nextFacts.ChildOriginals.ToDictionary(item => item.EventId, StringComparer.Ordinal);
                foreach (var original in priorFacts.ChildOriginals)
                {
                    token.ThrowIfCancellationRequested();
                    if (retained.TryGetValue(original.EventId, out var replacement) && original.OccurrenceKey != replacement.OccurrenceKey)
                        RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdentityChange);
                }
            }
            if (captured.Request is WriteLocalCalendarOccurrence occurrence)
            {
                var before = facts.Current!.Slot;
                var after = facts.Prospective!.Slot;
                RequireCalendarMutationSlot(before, occurrence.Original.ExpectedOccurrenceKey, occurrence.ExpectedExistingChildId);
                RequireCalendarMutationSlot(after, occurrence.Original.ExpectedOccurrenceKey, captured.Proposed!.Id);
            }
            else if (captured.Request is RestoreLocalCalendarOccurrence restore)
            {
                RequireCalendarMutationSlot(facts.Current!.Slot, restore.Original.ExpectedOccurrenceKey, restore.CancellationEventId);
                RequireCalendarMutationSlot(facts.Prospective!.Slot, restore.Original.ExpectedOccurrenceKey, null);
                if (facts.Prospective.Slot!.IsExcluded) RefuseCalendarMutation(LocalCalendarMutationStatus.Unsupported, LocalCalendarMutationReason.OriginalStillExcluded);
            }
        }
        var noChange = false;
        if (write is not null)
        {
            await RequireCalendarMutationProjectionBudgetAsync(connection, transaction, write, targetVersion, budget, encoding, token);
            if (targetVersion is not null)
            {
                var equality = CreateCommand(connection, $"SELECT {CalendarMutationWriteEquality} FROM calendar_events WHERE {CalendarMutationExactVersion};", transaction);
                await using var profilePhysical3 = RetainProfileSqlResource(equality);
                try
                {
                    BindCalendarMutationWrite(equality, write);
                    AddParameter(equality, "$incarnation", targetVersion.Incarnation); AddParameter(equality, "$revision", targetVersion.Revision);
                    var same = await equality.ExecuteScalarAsync(token);
                    if (same is not long flag || flag is not (0 or 1)) throw new InvalidDataException("Calendar equality target changed inside its transaction.");
                    noChange = flag == 1;
                    if (!noChange && targetVersion.Revision == long.MaxValue)
                        RefuseCalendarMutation(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.RevisionExhausted);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
        }
        if (!noChange && resultFamily is not null) ReserveCalendarMutationSuccessorBudget(resultFamily, budget, encoding, token);
        token.ThrowIfCancellationRequested();
        return new(current, resultFamily, write, targetVersion, Array.AsReadOnly(deletes.ToArray()), noChange);

        static CalendarFamilyInput Family(CalendarMutationFamilyValues value) => new(value.Root, value.Children);
    }

    private static void RequireCalendarMutationSemantics(CalendarLocalFamilyAdmissionResult facts)
    {
        try { LocalCalendarMutationCapture.RequireSemantics(facts); }
        catch (LocalCalendarInputException refusal)
        { throw new CalendarMutationRefusal(refusal.Status, refusal.Reason); }
    }
    private static void RequireCalendarMutationSlot(CalendarFamilySlotObservation? slot, string key, string? child)
    {
        if (slot?.IsPositiveMember != true) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.OccurrenceNotFound);
        if (slot!.OccurrenceKey != key) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.OccurrenceKeyChanged);
        if (slot.OccupyingChildId != child) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.OccurrenceOccupantChanged);
    }
    private static async Task RequireFreshCalendarMutationIdAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken token)
    {
        var command = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM calendar_events WHERE id IS $id),
                EXISTS(SELECT 1 FROM calendar_event_versions WHERE event_id IS $id),
                EXISTS(SELECT 1 FROM calendar_events WHERE recurrence_parent_id IS $id);
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", id);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(token)) throw new InvalidDataException("Calendar identity admission is unavailable.");
                if (reader.GetInt64(0) != 0) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdAlreadyExists);
                if (reader.GetInt64(1) != 0 || reader.GetInt64(2) != 0) RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.DanglingIdentity);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
    private static void BindCalendarMutationVersion(SqliteCommand command, CalendarRowVersion version)
    {
        AddParameter(command, "$id", version.EventId); AddParameter(command, "$incarnation", version.Incarnation); AddParameter(command, "$revision", version.Revision);
    }
    private static async Task RequireCalendarMutationOneRowAsync(SqliteCommand command, CancellationToken token)
    {
        try
        {
            if (await command.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("Calendar mutation did not affect exactly its expected row.");
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated)) { throw translated; }
    }

    private static async Task WriteCalendarMutationProjectionAsync(SqliteConnection connection,
        SqliteTransaction transaction, CalendarMutationWriteProjection projection, CalendarRowVersion? expected, CancellationToken token)
    {
        var command = CreateCommand(connection, expected is null ? CalendarMutationInsertSql : CalendarMutationUpdateSql, transaction);
        await using var physical = RetainProfileSqlResource(command);
        try
        {
            BindCalendarMutationWrite(command, projection);
            if (expected is not null)
            { AddParameter(command, "$incarnation", expected.Incarnation); AddParameter(command, "$revision", expected.Revision); }
            await RequireCalendarMutationOneRowAsync(command, token);
        }
        catch (Exception failure)
        { physical.RecordBodyFailure(failure); ProfileMutationDomain.RecordCurrentBodyFailure(failure); throw; }
    }

    private const string CalendarMutationInsertSql = """
        INSERT INTO calendar_events(id,external_uid,summary,starts_at_utc,ends_at_utc,location,organizer_email,
            attendee_json,recurrence_rule,reminder_minutes_before,time_zone_id,availability_status,
            recurrence_parent_id,recurrence_original_starts_at_utc,recurrence_exception_kind,reminder_offsets_json,source_account_id,temporal_json)
        VALUES($id,$uid,$summary,$start,$end,$location,$organizer,$attendees,$rule,$reminder,$zone,$availability,$parent,$original,$kind,$reminders,NULL,$temporal);
        """;
    private static readonly string CalendarMutationUpdateSql = $"""
        UPDATE calendar_events SET summary=$summary,
            starts_at_utc=CASE WHEN $keepStart THEN starts_at_utc ELSE $start END,
            ends_at_utc=CASE WHEN $keepEnd THEN ends_at_utc ELSE $end END,
            location=$location,organizer_email=$organizer,
            attendee_json=CASE WHEN $keepAttendees THEN attendee_json ELSE $attendees END,
            recurrence_rule=$rule,reminder_minutes_before=$reminder,time_zone_id=$zone,availability_status=$availability,
            recurrence_original_starts_at_utc=CASE WHEN $rewriteOriginal THEN $original ELSE recurrence_original_starts_at_utc END,
            recurrence_exception_kind=$kind,
            reminder_offsets_json=CASE WHEN $keepReminders THEN reminder_offsets_json ELSE $reminders END,
            temporal_json=CASE WHEN $keepTemporal THEN temporal_json ELSE $temporal END
        WHERE {CalendarMutationExactVersion};
        """;
}
