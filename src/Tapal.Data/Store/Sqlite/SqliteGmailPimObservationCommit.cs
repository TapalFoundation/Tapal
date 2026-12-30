using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

/// <summary>One admitted Google Calendar and People observation, including both cursors.</summary>
public sealed partial class SqliteLocalMailStore : IGmailPimObservationCommitStore
{
    private const int GmailPimMaximumCalendarItems = 2_500;
    private const int GmailPimMaximumContactItems = 1_000;
    private const int GmailPimMaximumTombstones = 10_000;
    private const int GmailPimMaximumFieldBytes = 65_536;
    private const long GmailPimMaximumInputBytes = 16L * 1024 * 1024;

    public async Task<GmailPimObservationCommitResult> CommitGmailPimObservationAsync(
        GmailPimObservationCommit observation,
        ProviderAccountWriterLease accountWriter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(accountWriter);
        var scope = observation.Scope ?? throw new InvalidDataException("The Gmail PIM account scope is missing.");
        ValidateGmailPimScope(scope);
        accountWriter.RequireOwner(AccountWriter, scope.AccountId);
        using var writerOperation = accountWriter.RetainOperation(AccountWriter, scope.AccountId);
        return await CommitGmailPimObservationUnderRetainedOwnerAsync(
            observation, accountWriter, cancellationToken);
    }

    public async Task<GmailPimObservationCommitResult> CommitGmailPimObservationUnderRetainedOwnerAsync(
        GmailPimObservationCommit observation,
        ProviderAccountWriterLease accountWriter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(accountWriter);
        var scope = observation.Scope ?? throw new InvalidDataException("The Gmail PIM account scope is missing.");
        ValidateGmailPimScope(scope);
        accountWriter.RequireRetainedOperation(AccountWriter, scope.AccountId);
        if (!observation.CalendarObservationComplete || !observation.ContactsObservationComplete)
            throw new InvalidOperationException("Both Google PIM page chains must be complete before commit.");
        if (observation.CalendarGeneration is null || observation.ContactsGeneration is null)
            throw new InvalidDataException("Both captured Gmail checkpoint generations are required.");

        // One aggregate budget covers both inventories and both tombstone sets.
        // A caller-supplied list can hide large strings behind a small Count.
        long observationBytes = 0;
        var calendar = CaptureGmailCalendarEntries(observation.CalendarEntries, scope,
            ref observationBytes, cancellationToken);
        var contacts = CaptureGmailContactEntries(observation.ContactEntries, scope,
            ref observationBytes, cancellationToken);
        var calendarTombstones = CaptureGmailTombstones(observation.CalendarProviderTombstoneIds,
            scope.AccountId, "gmail-calendar", GmailPimMaximumTombstones, ref observationBytes,
            cancellationToken);
        var contactTombstones = CaptureGmailTombstones(observation.ContactProviderTombstoneIds,
            scope.AccountId, "gmail-contact", GmailPimMaximumTombstones, ref observationBytes,
            cancellationToken);
        var calendarIds = calendar.Select(item => item.Event.Id).ToHashSet(StringComparer.Ordinal);
        var contactIds = contacts.Select(item => item.Contact.Id).ToHashSet(StringComparer.Ordinal);
        if (calendarTombstones.Any(item => calendarIds.Contains(item.LocalId)) ||
            contactTombstones.Any(item => contactIds.Contains(item.LocalId)))
            throw new InvalidDataException("A Google PIM resource is both present and deleted in one observation.");
        var attendeeJson = new string[calendar.Length];
        var reminderJson = new string?[calendar.Length];
        var emailJson = new string[contacts.Length];
        long serializedBytes = 0;
        for (var index = 0; index < calendar.Length; index++)
        {
            attendeeJson[index] = DataJsonSerializer.SerializeStrings(calendar[index].Event.AttendeeEmails);
            reminderJson[index] = SerializeReminderOffsets(calendar[index].Event);
            AddGmailPimSerializedBytes(attendeeJson[index], ref serializedBytes);
            AddGmailPimSerializedBytes(reminderJson[index], ref serializedBytes);
        }
        for (var index = 0; index < contacts.Length; index++)
        {
            emailJson[index] = DataJsonSerializer.SerializeStrings(contacts[index].Contact.EmailAddresses);
            AddGmailPimSerializedBytes(emailJson[index], ref serializedBytes);
        }
        var calendarState = SerializeGmailPimCheckpoint(observation.CalendarNextCheckpoint,
            GmailPimObservationResource.Calendar, scope, calendar.Length, calendarTombstones.Length);
        var contactState = SerializeGmailPimCheckpoint(observation.ContactsNextCheckpoint,
            GmailPimObservationResource.Contacts, scope, contacts.Length, contactTombstones.Length);

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireCurrentGmailPimAccountAsync(connection, transaction, scope, cancellationToken);
                    var currentBaseline = await ReadGmailPimBaselineInTransactionAsync(connection, transaction,
                        scope.AccountId, cancellationToken);
                    RequireSameGmailPimGeneration(observation.CalendarGeneration, currentBaseline.Calendar.Generation);
                    RequireSameGmailPimGeneration(observation.ContactsGeneration, currentBaseline.Contacts.Generation);
                    RequirePriorGmailPimPrincipal(currentBaseline.Calendar.Checkpoint, "calendar", scope,
                        observation.CalendarNextCheckpoint);
                    RequirePriorGmailPimPrincipal(currentBaseline.Contacts.Checkpoint, "contacts", scope,
                        observation.ContactsNextCheckpoint);

                    // Every stored identity, provider link and recurrence family is admitted
                    // before the first INSERT, UPDATE, DELETE or checkpoint UPSERT.
                    await RequireSafeGmailCalendarModeAsync(connection, transaction, scope,
                        observation.CalendarNextCheckpoint, currentBaseline.Calendar.Checkpoint, cancellationToken);
                    await RequireSafeGmailContactModeAsync(connection, transaction, scope,
                        observation.ContactsNextCheckpoint, currentBaseline.Contacts.Checkpoint, cancellationToken);
                    var calendarExists = new bool[calendar.Length];
                    var contactExists = new bool[contacts.Length];
                    for (var index = 0; index < calendar.Length; index++)
                        calendarExists[index] = await PreflightGmailCalendarEntryAsync(
                            connection, transaction, scope, calendar[index], cancellationToken);
                    for (var index = 0; index < contacts.Length; index++)
                        contactExists[index] = await PreflightGmailContactTargetAsync(connection, transaction,
                            scope, contacts[index].ProviderResourceId, contacts[index].Contact.Id, cancellationToken);
                    var calendarDeleteCounts = new int[calendarTombstones.Length];
                    for (var index = 0; index < calendarTombstones.Length; index++)
                        calendarDeleteCounts[index] = await PreflightGmailCalendarTombstoneAsync(
                            connection, transaction, scope, calendarTombstones[index], cancellationToken);
                    var contactDeleteExists = new bool[contactTombstones.Length];
                    for (var index = 0; index < contactTombstones.Length; index++)
                        contactDeleteExists[index] = await PreflightGmailContactTargetAsync(connection, transaction,
                            scope, contactTombstones[index].ProviderId, contactTombstones[index].LocalId,
                            cancellationToken);

                    var sourceZoneSession = new CalendarSourceZoneSession();
                    long temporalBytes = 0;
                    var temporalWrites = new string?[calendar.Length];
                    for (var index = 0; index < calendar.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var item = calendar[index].Event;
                        var temporalJson = await ResolveCalendarTemporalWriteAsync(connection, transaction,
                            item, sourceZoneSession, cancellationToken);
                        temporalBytes += temporalJson is null ? 0 : GmailPimStrictUtf8.GetByteCount(temporalJson);
                        if (temporalBytes > CalendarQueryMaximumMetadataBytes)
                            throw new InvalidDataException("The Google calendar observation exceeds its temporal byte limit.");
                        temporalWrites[index] = temporalJson;
                    }
                    for (var index = 0; index < calendar.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await WriteGmailCalendarEventAsync(connection, transaction,
                            calendar[index].Event, temporalWrites[index],
                            attendeeJson[index], reminderJson[index], cancellationToken);
                    }
                    for (var index = 0; index < contacts.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await WriteGmailContactAsync(connection, transaction,
                            contacts[index].Contact, emailJson[index], cancellationToken);
                    }
                    var calendarDeleted = 0;
                    for (var index = 0; index < calendarTombstones.Length; index++)
                    {
                        if (calendarDeleteCounts[index] == 0) continue;
                        var target = calendarTombstones[index];
            var delete = CreateCommand(connection, """
                DELETE FROM calendar_events
                WHERE id = $id COLLATE BINARY
                  AND source_account_id = $account COLLATE BINARY
                  AND external_uid = $resource COLLATE BINARY
                  AND recurrence_parent_id IS NULL;
                """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(delete);
                        try
                        {
                            AddParameter(delete, "$account", scope.AccountId);
                            AddParameter(delete, "$id", target.LocalId);
                            AddParameter(delete, "$resource", target.ProviderId);
                            var rows = await delete.ExecuteNonQueryAsync(cancellationToken);
                            if (rows != calendarDeleteCounts[index])
                                throw new InvalidOperationException("The admitted Google calendar family changed before deletion.");
                            calendarDeleted += rows;

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    var contactsDeleted = 0;
                    for (var index = 0; index < contactTombstones.Length; index++)
                    {
                        if (!contactDeleteExists[index]) continue;
                        var target = contactTombstones[index];
            var delete = CreateCommand(connection, """
                DELETE FROM contacts WHERE id = $id COLLATE BINARY
                  AND source_account_id = $account COLLATE BINARY
                  AND external_uid = $resource COLLATE BINARY
                  AND provider_witness_id = 'gmail' COLLATE BINARY
                  AND provider_witness_account_id = $account COLLATE BINARY
                  AND provider_witness_incarnation_id = $incarnation COLLATE BINARY
                  AND provider_witness_issuer = $issuer COLLATE BINARY
                  AND provider_witness_subject = $subject COLLATE BINARY
                  AND provider_witness_resource_id = $resource COLLATE BINARY;
                """, transaction);
                        await using var profilePhysical5 = RetainProfileSqlResource(delete);
                        try
                        {
                            AddParameter(delete, "$id", target.LocalId);
                            AddParameter(delete, "$account", scope.AccountId);
                            AddParameter(delete, "$resource", target.ProviderId);
                            AddParameter(delete, "$incarnation", scope.AccountIncarnationId);
                            AddParameter(delete, "$issuer", scope.GoogleIssuer);
                            AddParameter(delete, "$subject", scope.GoogleSubject);
                            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidOperationException("The admitted Google contact changed before deletion.");
                            contactsDeleted++;

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    await WriteGmailPimCheckpointAsync(connection, transaction, scope.AccountId,
                        GmailPimCalendarFolderId, calendarState, observation.CalendarNextCheckpoint.CompletedAtUtc,
                        cancellationToken);
                    await WriteGmailPimCheckpointAsync(connection, transaction, scope.AccountId,
                        GmailPimContactsFolderId, contactState, observation.ContactsNextCheckpoint.CompletedAtUtc,
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new GmailPimObservationCommitResult(
                        calendarExists.Count(value => !value), calendarExists.Count(value => value), calendarDeleted,
                        contactExists.Count(value => !value), contactExists.Count(value => value), contactsDeleted);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void ValidateGmailPimScope(GmailPimObservationScope scope)
    {
        ValidateGmailPimBaselineAccountId(scope.AccountId);
        if (string.IsNullOrWhiteSpace(scope.PrimaryAddress) ||
            GmailPimStrictUtf8.GetByteCount(scope.PrimaryAddress) > 4096 ||
            scope.PrimaryAddress.Any(char.IsControl) ||
            !Guid.TryParseExact(scope.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty || scope.AccountIncarnationId != incarnation.ToString("N") ||
            scope.GoogleIssuer != "https://accounts.google.com" ||
            string.IsNullOrEmpty(scope.GoogleSubject) || scope.GoogleSubject.Length > 255 ||
            scope.GoogleSubject.Any(character => character is < '!' or > '~'))
            throw new InvalidDataException("The verified Google account scope is incomplete or invalid.");
    }

    private static GmailPimCalendarObservationEntry[] CaptureGmailCalendarEntries(
        IReadOnlyList<GmailPimCalendarObservationEntry> entries,
        GmailPimObservationScope scope, ref long observationBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var snapshot = new List<GmailPimCalendarObservationEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var resources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count == GmailPimMaximumCalendarItems || entry is null || entry.Event is null)
                throw new InvalidDataException("The Google calendar inventory exceeds its limit or is incomplete.");
            var item = entry.Event;
            RequireGmailPimResourceId(entry.ProviderResourceId);
            if (item.Summary is null || item.EndsAt <= item.StartsAt ||
                item.Id != StableId(scope.AccountId, "gmail-calendar", entry.ProviderResourceId) ||
                item.ExternalUid != entry.ProviderResourceId || item.SourceAccountId != scope.AccountId ||
                item.RecurrenceParentId is not null || LegacySamplePimIdentity.IsCalendarCandidate(item) ||
                !ids.Add(item.Id) || !resources.Add(entry.ProviderResourceId))
                throw new InvalidDataException("A Google calendar item has an ambiguous local or provider identity.");
            var attendees = SnapshotGmailPimStrings(item.AttendeeEmails, 4096, ref observationBytes, cancellationToken);
            var reminders = item.ReminderOffsetsMinutesBefore is null ? null
                : SnapshotGmailPimIntegers(item.ReminderOffsetsMinutesBefore, 4096,
                    ref observationBytes, cancellationToken);
            var temporal = item.Temporal?.ValidateAndSnapshot(cancellationToken);
            if (temporal is not null)
                AddGmailPimSerializedBytes(CalendarTemporalJsonCodec.Serialize(temporal, cancellationToken), ref observationBytes);
            var copy = item with { AttendeeEmails = attendees, ReminderOffsetsMinutesBefore = reminders, Temporal = temporal };
            if (temporal is not null)
                CalendarTemporalResolver.ValidateCompatibilityProjection(copy, new CalendarSourceZoneSession(), cancellationToken);
            foreach (var value in new[] { item.Id, item.ExternalUid, item.Summary, item.Location,
                         item.OrganizerEmail, item.RecurrenceRule, item.TimeZoneId, item.AvailabilityStatus,
                         item.RecurrenceExceptionKind, item.SourceAccountId })
                AddGmailPimFieldBytes(value, ref observationBytes);
            snapshot.Add(new GmailPimCalendarObservationEntry(entry.ProviderResourceId, copy));
        }
        return snapshot.ToArray();
    }

    private static GmailPimContactObservationEntry[] CaptureGmailContactEntries(
        IReadOnlyList<GmailPimContactObservationEntry> entries,
        GmailPimObservationScope scope, ref long observationBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var snapshot = new List<GmailPimContactObservationEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var resources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count == GmailPimMaximumContactItems || entry is null || entry.Contact is null)
                throw new InvalidDataException("The Google contacts inventory exceeds its limit or is incomplete.");
            var item = entry.Contact;
            var witness = item.ProviderPrincipalWitness;
            RequireGmailPimResourceId(entry.ProviderResourceId);
            if (item.DisplayName is null ||
                !ContactProviderPrincipalWitness.IsGooglePeopleResourceName(entry.ProviderResourceId) ||
                item.Id != StableId(scope.AccountId, "gmail-contact", entry.ProviderResourceId) ||
                item.ExternalUid != entry.ProviderResourceId || item.SourceAccountId != scope.AccountId ||
                witness is null || !witness.IsValidFor(item) ||
                witness.AccountId != scope.AccountId || witness.AccountIncarnationId != scope.AccountIncarnationId ||
                witness.Issuer != scope.GoogleIssuer || witness.Subject != scope.GoogleSubject ||
                witness.ResourceId != entry.ProviderResourceId || LegacySamplePimIdentity.IsContactCandidate(item) ||
                !ids.Add(item.Id) || !resources.Add(entry.ProviderResourceId))
                throw new InvalidDataException("A Google contact lacks an exact principal-bound provider identity.");
            var emails = SnapshotGmailPimStrings(item.EmailAddresses, 4096, ref observationBytes, cancellationToken);
            foreach (var value in new[] { item.Id, item.DisplayName, item.Organization, item.Notes,
                         item.ExternalUid, item.PhotoUri, item.SourceAccountId })
                AddGmailPimFieldBytes(value, ref observationBytes);
            snapshot.Add(new GmailPimContactObservationEntry(entry.ProviderResourceId,
                item with { EmailAddresses = emails }));
        }
        return snapshot.ToArray();
    }

    private static (string ProviderId, string LocalId)[] CaptureGmailTombstones(
        IReadOnlyList<string> providerIds, string accountId, string resourceKind, int maximum,
        ref long observationBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providerIds);
        var snapshot = new List<(string ProviderId, string LocalId)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var providerId in providerIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count == maximum) throw new InvalidDataException("The Google PIM tombstone set exceeds its limit.");
            RequireGmailPimResourceId(providerId);
            if (resourceKind == "gmail-contact" &&
                !ContactProviderPrincipalWitness.IsGooglePeopleResourceName(providerId))
                throw new InvalidDataException("A Google People tombstone has no stable resource name.");
            var localId = StableId(accountId, resourceKind, providerId);
            if (LegacySamplePimIdentity.IsContactIdCandidate(localId) ||
                LegacySamplePimIdentity.IsCalendarIdentityCandidate(localId, providerId, accountId) ||
                !seen.Add(providerId))
                throw new InvalidDataException("A Google PIM tombstone has a repeated or reserved identity.");
            AddGmailPimFieldBytes(providerId, ref observationBytes);
            AddGmailPimFieldBytes(localId, ref observationBytes);
            snapshot.Add((providerId, localId));
        }
        return snapshot.ToArray();
    }

    private static void RequireGmailPimResourceId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId) ||
            GmailPimStrictUtf8.GetByteCount(providerId) > 4096 ||
            providerId.Any(char.IsControl))
            throw new InvalidDataException("A Google PIM item lacks a bounded provider resource ID.");
    }

    private static IReadOnlyList<string> SnapshotGmailPimStrings(IReadOnlyList<string> values,
        int maximum, ref long observationBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var snapshot = new List<string>();
        foreach (var value in values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count == maximum || value is null)
                throw new InvalidDataException("A Google PIM string collection exceeds its limit or contains null.");
            AddGmailPimFieldBytes(value, ref observationBytes);
            snapshot.Add(value);
        }
        return Array.AsReadOnly(snapshot.ToArray());
    }

    private static IReadOnlyList<int> SnapshotGmailPimIntegers(IReadOnlyList<int> values,
        int maximum, ref long observationBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var snapshot = new List<int>();
        foreach (var value in values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count == maximum ||
                observationBytes > GmailPimMaximumInputBytes - sizeof(int))
                throw new InvalidDataException("A Google calendar reminder collection exceeds its byte or item limit.");
            observationBytes += sizeof(int);
            snapshot.Add(value);
        }
        return Array.AsReadOnly(snapshot.ToArray());
    }

    private static void AddGmailPimFieldBytes(string? value, ref long total)
    {
        if (value is null) return;
        var bytes = GmailPimStrictUtf8.GetByteCount(value);
        if (bytes > GmailPimMaximumFieldBytes || bytes > GmailPimMaximumInputBytes - total)
            throw new InvalidDataException("A Google PIM value exceeds its byte limit.");
        total += bytes;
    }

    private static void AddGmailPimSerializedBytes(string? value, ref long total)
    {
        if (value is null) return;
        var bytes = GmailPimStrictUtf8.GetByteCount(value);
        if (bytes > GmailPimMaximumInputBytes - total)
            throw new InvalidDataException("The serialized Google PIM observation exceeds its byte limit.");
        total += bytes;
    }

    private static string SerializeGmailPimCheckpoint(GmailPimNextCheckpointState state,
        GmailPimObservationResource resource, GmailPimObservationScope scope,
        int importedCount, int tombstoneCount)
    {
        if (state is null || state.Resource != resource || !state.IsComplete ||
            state.QueryShapeVersion is not (1 or 2) || state.MaxItems is < 1 or > GmailPimMaximumTombstones ||
            state.MaxItems > (resource == GmailPimObservationResource.Calendar
                ? GmailPimMaximumCalendarItems : GmailPimMaximumContactItems) ||
            state.PageSize != Math.Min(state.MaxItems, 100) ||
            importedCount > state.MaxItems || state.ImportedCount != importedCount ||
            state.DistinctProviderTombstoneCount != tombstoneCount ||
            state.AccountIncarnationId != scope.AccountIncarnationId || state.GoogleSubject != scope.GoogleSubject ||
            state.StartsAfterUtc.Offset != TimeSpan.Zero || state.EndsBeforeUtc.Offset != TimeSpan.Zero ||
            state.CompletedAtUtc.Offset != TimeSpan.Zero ||
            state.StartsAfterUtc >= state.EndsBeforeUtc ||
            state.ProviderSyncCursor is { } cursor &&
                (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 4096 || cursor.Any(char.IsControl)) ||
            state.Mode is not (GmailPimObservationMode.FullReadback or GmailPimObservationMode.IncrementalReplay))
            throw new InvalidDataException("A Google PIM checkpoint does not match its complete observation.");
        var expectedKind = resource == GmailPimObservationResource.Calendar
            ? GmailPimSyncCursorKind.GoogleCalendarNextSyncToken
            : GmailPimSyncCursorKind.GooglePeopleNextSyncToken;
        if (state.ProviderSyncCursor is null && state.ProviderSyncCursorKind != GmailPimSyncCursorKind.None ||
            state.ProviderSyncCursor is not null && state.ProviderSyncCursorKind != expectedKind)
            throw new InvalidDataException("A Google PIM checkpoint has an invalid provider cursor kind.");
        var payload = new GmailPimStoredCheckpointState(
            "gmail", resource == GmailPimObservationResource.Calendar ? "calendar" : "contacts",
            state.Mode == GmailPimObservationMode.FullReadback ? "full-readback" : "incremental-replay",
            state.StartsAfterUtc, state.EndsBeforeUtc, state.MaxItems, state.ImportedCount,
            state.DistinctProviderTombstoneCount, state.ProviderSyncCursor,
            state.ProviderSyncCursorKind switch
            {
                GmailPimSyncCursorKind.None => null,
                GmailPimSyncCursorKind.GoogleCalendarNextSyncToken => "google-calendar-nextSyncToken",
                GmailPimSyncCursorKind.GooglePeopleNextSyncToken => "google-people-nextSyncToken",
                _ => throw new InvalidDataException("A Google PIM cursor kind is unsupported.")
            },
            true, state.CompletedAtUtc, scope.AccountIncarnationId, scope.GoogleSubject,
            state.PageSize, state.QueryShapeVersion);
        var json = JsonSerializer.Serialize(payload, GmailPimStoredCheckpointJsonContext.Default.GmailPimStoredCheckpointState);
        if (GmailPimStrictUtf8.GetByteCount(json) > MaximumGmailPimCheckpointStateBytes)
            throw new InvalidDataException("A Google PIM checkpoint exceeds its byte limit.");
        return json;
    }

    private static async Task RequireCurrentGmailPimAccountAsync(SqliteConnection connection,
        SqliteTransaction transaction, GmailPimObservationScope scope, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT provider_kind = 'Gmail' COLLATE BINARY,
                   primary_address = $address COLLATE BINARY,
                   account_incarnation_id = $incarnation COLLATE BINARY,
                   is_enabled = 1,
                   NOT EXISTS(SELECT 1 FROM account_removal_intents WHERE account_id = accounts.id)
            FROM accounts WHERE id = $account COLLATE BINARY LIMIT 1;
            """, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", scope.AccountId);
            AddParameter(command, "$address", scope.PrimaryAddress);
            AddParameter(command, "$incarnation", scope.AccountIncarnationId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken) ||
                    Enumerable.Range(0, 5).Any(index => reader.IsDBNull(index) || reader.GetInt64(index) != 1))
                    throw new InvalidOperationException("The local Gmail account changed before the PIM observation commit.");

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<GmailPimObservationBaseline> ReadGmailPimBaselineInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, CancellationToken token)
    {
        var command = CreateCommand(connection, """
            WITH resources(resource_order, folder_id) AS (
                VALUES (0, 'pim:gmail:calendar'), (1, 'pim:gmail:contacts')
            )
            SELECT resources.resource_order, checkpoint.folder_id IS NOT NULL,
                   CASE WHEN typeof(checkpoint.provider_state) = 'text'
                             AND length(CAST(checkpoint.provider_state AS BLOB)) BETWEEN 1 AND $maxState
                        THEN CAST(checkpoint.provider_state AS BLOB) ELSE NULL END,
                   CASE WHEN typeof(checkpoint.updated_at_utc) = 'text'
                             AND length(CAST(checkpoint.updated_at_utc AS BLOB)) BETWEEN 1 AND $maxTime
                        THEN CAST(checkpoint.updated_at_utc AS BLOB) ELSE NULL END
            FROM resources LEFT JOIN sync_checkpoints checkpoint
              ON checkpoint.account_id = $account COLLATE BINARY
             AND checkpoint.folder_id = resources.folder_id COLLATE BINARY
            ORDER BY resources.resource_order;
            """, transaction);
        await using var profilePhysical8 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$maxState", MaximumGmailPimCheckpointStateBytes);
            AddParameter(command, "$maxTime", MaximumGmailPimCheckpointTimestampBytes);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical9 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(token) || reader.GetInt64(0) != 0)
                    throw new InvalidDataException("The Google calendar checkpoint is unavailable.");
                var calendar = ReadGmailPimCheckpointBaseline(reader, accountId, GmailPimCalendarFolderId);
                if (!await reader.ReadAsync(token) || reader.GetInt64(0) != 1)
                    throw new InvalidDataException("The Google contacts checkpoint is unavailable.");
                var contacts = ReadGmailPimCheckpointBaseline(reader, accountId, GmailPimContactsFolderId);
                if (await reader.ReadAsync(token)) throw new InvalidDataException("The Google PIM checkpoint pair is ambiguous.");
                return new GmailPimObservationBaseline(accountId, calendar, contacts);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void RequireSameGmailPimGeneration(GmailPimCheckpointGeneration expected,
        GmailPimCheckpointGeneration actual)
    {
        if (expected.IsPresent != actual.IsPresent || expected.Digest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(expected.Digest, actual.Digest))
            throw new InvalidOperationException("A Google PIM checkpoint changed after the provider observation began.");
    }

    private static void RequirePriorGmailPimPrincipal(SyncCheckpoint? checkpoint,
        string resource, GmailPimObservationScope scope, GmailPimNextCheckpointState next)
    {
        if (checkpoint is null) return;
        try
        {
            using var document = JsonDocument.Parse(checkpoint.ProviderState,
                new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("A prior Google PIM checkpoint is not a JSON object.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!names.Add(property.Name))
                    throw new InvalidDataException("A prior Google PIM checkpoint repeats a property.");
            var expectedCursorKind = resource == "calendar"
                ? "google-calendar-nextSyncToken" : "google-people-nextSyncToken";
            var priorCursor = root.GetProperty("ProviderSyncCursor").GetString();
            var priorMode = root.GetProperty("Mode").GetString();
            if (root.GetProperty("Provider").GetString() != "gmail" ||
                root.GetProperty("Resource").GetString() != resource ||
                root.GetProperty("AccountIncarnationId").GetString() != scope.AccountIncarnationId ||
                root.GetProperty("GoogleSubject").GetString() != scope.GoogleSubject ||
                !root.GetProperty("IsComplete").GetBoolean() ||
                root.GetProperty("QueryShapeVersion").GetInt32() != next.QueryShapeVersion ||
                root.GetProperty("ProviderSyncCursorKind").GetString() != expectedCursorKind ||
                string.IsNullOrWhiteSpace(priorCursor) || priorCursor.Length > 4096 ||
                priorCursor.Any(char.IsControl) ||
                priorMode is not ("full-readback" or "incremental-replay") ||
                root.GetProperty("MaxItems").GetInt32() != next.MaxItems ||
                root.GetProperty("PageSize").GetInt32() != next.PageSize ||
                root.GetProperty("StartsAfterUtc").GetDateTimeOffset().ToUniversalTime() != next.StartsAfterUtc ||
                root.GetProperty("EndsBeforeUtc").GetDateTimeOffset().ToUniversalTime() != next.EndsBeforeUtc)
                throw new InvalidDataException("A prior Google PIM checkpoint lacks a reusable principal-bound query cursor.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("A prior Google PIM checkpoint has no usable principal binding.", error);
        }
    }

    private static async Task RequireSafeGmailCalendarModeAsync(SqliteConnection connection,
        SqliteTransaction transaction, GmailPimObservationScope scope,
        GmailPimNextCheckpointState next, SyncCheckpoint? prior, CancellationToken token)
    {
        if (next.Mode == GmailPimObservationMode.IncrementalReplay)
        {
            if (prior is null || next.ProviderSyncCursor is null)
                throw new InvalidOperationException("Incremental Google calendar replay has no captured checkpoint.");
            return;
        }
        if (next.Mode != GmailPimObservationMode.FullReadback ||
            next.ProviderSyncCursor is null || prior is not null)
            throw new InvalidOperationException("A Google calendar full read cannot safely reconcile earlier local events.");
        // An initial full read can establish a baseline only when no older rows
        // from the same account need absence reconciliation.
        var command = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM calendar_events
                WHERE source_account_id = $account COLLATE BINARY);
            """, transaction);
        await using var profilePhysical10 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", scope.AccountId);
            if (await command.ExecuteScalarAsync(token) is not long count || count != 0)
                throw new InvalidOperationException("Stored Google calendar rows require reviewed full-read reconciliation.");

        }
        catch (Exception profileBodyFailure)
        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireSafeGmailContactModeAsync(SqliteConnection connection,
        SqliteTransaction transaction, GmailPimObservationScope scope,
        GmailPimNextCheckpointState next, SyncCheckpoint? prior, CancellationToken token)
    {
        if (next.Mode == GmailPimObservationMode.IncrementalReplay)
        {
            if (prior is null || next.ProviderSyncCursor is null)
                throw new InvalidOperationException("Incremental Google People replay has no retained checkpoint and cursor.");
            return;
        }
        if (next.Mode != GmailPimObservationMode.FullReadback ||
            next.ProviderSyncCursor is null || prior is not null)
            throw new InvalidOperationException("A Google People full read cannot safely reconcile earlier local contacts.");
        var command = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM contacts
                WHERE source_account_id = $account COLLATE BINARY);
            """, transaction);
        await using var profilePhysical11 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", scope.AccountId);
            if (await command.ExecuteScalarAsync(token) is not long count || count != 0)
                throw new InvalidOperationException("Stored Google contacts require reviewed full-read reconciliation.");

        }
        catch (Exception profileBodyFailure)
        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> PreflightGmailCalendarEntryAsync(
        SqliteConnection connection, SqliteTransaction transaction, GmailPimObservationScope scope,
        GmailPimCalendarObservationEntry entry, CancellationToken token)
    {
        var item = entry.Event;
        await RequireWritableLegacySampleCalendarTargetAsync(connection, transaction, item, token);
        var found = false;
        {
            var command = CreateCommand(connection, """
            SELECT id = $id COLLATE BINARY,
                   source_account_id = $account COLLATE BINARY,
                   external_uid = $resource COLLATE BINARY,
                   recurrence_parent_id IS NULL,
                   external_uid = 'tapal-sample-board-review' COLLATE BINARY,
                   source_account_id = 'sample-executive-mail' COLLATE BINARY
            FROM calendar_events
            WHERE id = $id COLLATE BINARY OR
                  (source_account_id = $account COLLATE BINARY AND external_uid = $resource COLLATE BINARY)
            LIMIT 2;
            """, transaction);
            await using var profilePhysical12 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$id", item.Id);
                AddParameter(command, "$account", scope.AccountId);
                AddParameter(command, "$resource", entry.ProviderResourceId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                await using var profilePhysical13 = RetainProfileSqlResource(reader);
                try
                {
                    while (await reader.ReadAsync(token))
                    {
                        if (found || Enumerable.Range(0, 4).Any(index => reader.IsDBNull(index) || reader.GetInt64(index) != 1) ||
                            reader.GetInt64(4) == 1 || reader.GetInt64(5) == 1)
                            throw new InvalidOperationException("A stored Google calendar ID or provider link is ambiguous.");
                        found = true;
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        // The calendar schema has no Google family witness on a child. Even a
        // same-account child must not be silently attached to a Google root.
        var children = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM calendar_events
                WHERE recurrence_parent_id = $id COLLATE BINARY);
            """, transaction);
        await using var profilePhysical14 = RetainProfileSqlResource(children);
        try
        {
            AddParameter(children, "$id", item.Id);
            if (await children.ExecuteScalarAsync(token) is not long childCount || childCount != 0)
                throw new InvalidOperationException("A Google calendar root has an unverified local recurrence child.");
            return found;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> PreflightGmailContactTargetAsync(SqliteConnection connection,
        SqliteTransaction transaction, GmailPimObservationScope scope,
        string resource, string localId, CancellationToken token)
    {
        if (LegacySamplePimIdentity.IsContactIdCandidate(localId))
            throw new InvalidOperationException(LegacySamplePimWriteHold);
        var found = false;
        var command = CreateCommand(connection, """
            SELECT id = $id COLLATE BINARY,
                   source_account_id = $account COLLATE BINARY,
                   external_uid = $resource COLLATE BINARY,
                   provider_witness_id = 'gmail' COLLATE BINARY,
                   provider_witness_account_id = $account COLLATE BINARY,
                   provider_witness_incarnation_id = $incarnation COLLATE BINARY,
                   provider_witness_issuer = $issuer COLLATE BINARY,
                   provider_witness_subject = $subject COLLATE BINARY,
                   provider_witness_resource_id = $resource COLLATE BINARY
            FROM contacts
            WHERE id = $id COLLATE BINARY OR
                  (source_account_id = $account COLLATE BINARY AND external_uid = $resource COLLATE BINARY)
            LIMIT 2;
            """, transaction);
        await using var profilePhysical15 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", localId);
            AddParameter(command, "$account", scope.AccountId);
            AddParameter(command, "$resource", resource);
            AddParameter(command, "$incarnation", scope.AccountIncarnationId);
            AddParameter(command, "$issuer", scope.GoogleIssuer);
            AddParameter(command, "$subject", scope.GoogleSubject);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical16 = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(token))
                {
                    if (found || Enumerable.Range(0, 9).Any(index => reader.IsDBNull(index) || reader.GetInt64(index) != 1))
                        throw new InvalidOperationException("A stored Google contact ID, provider link, or principal witness is ambiguous.");
                    found = true;
                }
                return found;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<int> PreflightGmailCalendarTombstoneAsync(
        SqliteConnection connection, SqliteTransaction transaction, GmailPimObservationScope scope,
        (string ProviderId, string LocalId) target, CancellationToken token)
    {
        if (LegacySamplePimIdentity.IsCalendarIdentityCandidate(target.LocalId, target.ProviderId, scope.AccountId))
            throw new InvalidOperationException(LegacySamplePimWriteHold);
        {
            var link = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM calendar_events
                WHERE source_account_id = $account COLLATE BINARY
                  AND external_uid = $resource COLLATE BINARY
                  AND id != $id COLLATE BINARY);
            """, transaction);
            await using var profilePhysical17 = RetainProfileSqlResource(link);
            try
            {
                AddParameter(link, "$account", scope.AccountId);
                AddParameter(link, "$resource", target.ProviderId);
                AddParameter(link, "$id", target.LocalId);
                if (await link.ExecuteScalarAsync(token) is not long conflict || conflict != 0)
                    throw new InvalidOperationException("A Google calendar provider link is stored under another local ID.");
            }
            catch (Exception profileBodyFailure)
            {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) BETWEEN 1 AND $maxBytes
                        THEN id ELSE NULL END,
                   CASE WHEN typeof(external_uid) = 'text' AND length(CAST(external_uid AS BLOB)) <= $maxBytes
                        THEN external_uid ELSE NULL END,
                   CASE WHEN typeof(source_account_id) = 'text' AND length(CAST(source_account_id AS BLOB)) <= $maxBytes
                        THEN source_account_id ELSE NULL END,
                   id = $id COLLATE BINARY,
                   source_account_id = $account COLLATE BINARY,
                   external_uid = $resource COLLATE BINARY,
                   recurrence_parent_id IS NULL,
                   CASE WHEN typeof(id) != 'text' OR length(CAST(id AS BLOB)) NOT BETWEEN 1 AND $maxBytes
                             OR (external_uid IS NOT NULL AND
                                 (typeof(external_uid) != 'text' OR length(CAST(external_uid AS BLOB)) > $maxBytes))
                             OR (source_account_id IS NOT NULL AND
                                 (typeof(source_account_id) != 'text' OR length(CAST(source_account_id AS BLOB)) > $maxBytes))
                        THEN 1 ELSE 0 END
            FROM calendar_events
            WHERE id = $id COLLATE BINARY OR recurrence_parent_id = $id COLLATE BINARY
            LIMIT $maxRowsPlusOne;
            """, transaction);
        await using var profilePhysical18 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", target.LocalId);
            AddParameter(command, "$account", scope.AccountId);
            AddParameter(command, "$resource", target.ProviderId);
            AddParameter(command, "$maxBytes", MaximumCalendarFamilyIdentityBytes);
            AddParameter(command, "$maxRowsPlusOne", 2);
            var count = 0;
            var rootSeen = false;
            long totalBytes = 0;
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical19 = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > 1 || reader.GetInt64(7) != 0)
                        throw new InvalidDataException("A stored Google calendar family exceeds its identity limits.");
                    var id = reader.GetString(0);
                    var uid = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var owner = reader.IsDBNull(2) ? null : reader.GetString(2);
                    totalBytes += GmailPimStrictUtf8.GetByteCount(id) +
                        (uid is null ? 0 : GmailPimStrictUtf8.GetByteCount(uid)) +
                        (owner is null ? 0 : GmailPimStrictUtf8.GetByteCount(owner));
                    if (totalBytes > MaximumCalendarFamilyAdmissionBytes ||
                        LegacySamplePimIdentity.IsCalendarIdentityCandidate(id, uid, owner) ||
                        reader.IsDBNull(4) || reader.GetInt64(4) != 1)
                        throw new InvalidOperationException("A stored Google calendar family has ambiguous custody.");
                    if (reader.GetInt64(3) == 1)
                    {
                        if (rootSeen || reader.IsDBNull(5) || reader.GetInt64(5) != 1 || reader.GetInt64(6) != 1)
                            throw new InvalidOperationException("A Google calendar tombstone no longer matches its root provider link.");
                        rootSeen = true;
                    }
                    else
                        throw new InvalidOperationException(
                            "A Google calendar child has no provider family witness; its root tombstone is held.");
                }
                if (count > 0 && !rootSeen)
                    throw new InvalidOperationException("An orphaned Google calendar family cannot be deleted by a provider tombstone.");
                return count;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical19.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task WriteGmailCalendarEventAsync(SqliteConnection connection,
        SqliteTransaction transaction, CalendarEvent item, string? temporalJson,
        string attendeeJson, string? reminderJson, CancellationToken token)
    {
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO calendar_events (
                id, external_uid, summary, starts_at_utc, ends_at_utc,
                location, organizer_email, attendee_json, recurrence_rule,
                reminder_minutes_before, time_zone_id, availability_status,
                recurrence_parent_id, recurrence_original_starts_at_utc,
                recurrence_exception_kind, reminder_offsets_json,
                source_account_id, temporal_json)
            VALUES (
                $id, $externalUid, $summary, $startsAt, $endsAt,
                $location, $organizerEmail, $attendeeJson, $recurrenceRule,
                $reminderMinutesBefore, $timeZoneId, $availabilityStatus,
                $recurrenceParentId, $recurrenceOriginalStartsAt,
                $recurrenceExceptionKind, $reminderOffsetsJson,
                $sourceAccountId, $temporalJson)
            ON CONFLICT(id) DO UPDATE SET
                external_uid = excluded.external_uid,
                summary = excluded.summary,
                starts_at_utc = excluded.starts_at_utc,
                ends_at_utc = excluded.ends_at_utc,
                location = excluded.location,
                organizer_email = excluded.organizer_email,
                attendee_json = excluded.attendee_json,
                recurrence_rule = excluded.recurrence_rule,
                reminder_minutes_before = excluded.reminder_minutes_before,
                time_zone_id = excluded.time_zone_id,
                availability_status = excluded.availability_status,
                recurrence_parent_id = excluded.recurrence_parent_id,
                recurrence_original_starts_at_utc = excluded.recurrence_original_starts_at_utc,
                recurrence_exception_kind = excluded.recurrence_exception_kind,
                reminder_offsets_json = excluded.reminder_offsets_json,
                source_account_id = excluded.source_account_id,
                temporal_json = excluded.temporal_json;
            """, token, transaction,
            ("$id", item.Id), ("$externalUid", item.ExternalUid), ("$summary", item.Summary),
            ("$startsAt", FormatInstant(item.StartsAt)), ("$endsAt", FormatInstant(item.EndsAt)),
            ("$location", item.Location), ("$organizerEmail", item.OrganizerEmail),
            ("$attendeeJson", attendeeJson),
            ("$recurrenceRule", item.RecurrenceRule),
            ("$reminderMinutesBefore", item.ReminderMinutesBefore),
            ("$timeZoneId", item.TimeZoneId), ("$availabilityStatus", item.AvailabilityStatus),
            ("$recurrenceParentId", item.RecurrenceParentId),
            ("$recurrenceOriginalStartsAt", item.RecurrenceOriginalStartsAt is null ? null : FormatInstant(item.RecurrenceOriginalStartsAt.Value)),
            ("$recurrenceExceptionKind", item.RecurrenceExceptionKind),
            ("$reminderOffsetsJson", reminderJson),
            ("$sourceAccountId", item.SourceAccountId), ("$temporalJson", temporalJson));
    }

    private static async Task WriteGmailContactAsync(SqliteConnection connection,
        SqliteTransaction transaction, Contact item, string emailJson, CancellationToken token)
    {
        var witness = item.ProviderPrincipalWitness!;
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO contacts (
                id, display_name, email_json, organization, notes, is_favorite,
                external_uid, photo_uri, source_account_id,
                provider_witness_id, provider_witness_account_id, provider_witness_incarnation_id,
                provider_witness_issuer, provider_witness_subject, provider_witness_resource_id)
            VALUES (
                $id, $displayName, $emailJson, $organization, $notes, $isFavorite,
                $externalUid, $photoUri, $sourceAccountId,
                $witnessId, $witnessAccountId, $witnessIncarnationId,
                $witnessIssuer, $witnessSubject, $witnessResourceId)
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                email_json = excluded.email_json,
                organization = excluded.organization,
                notes = excluded.notes,
                is_favorite = excluded.is_favorite,
                external_uid = excluded.external_uid,
                photo_uri = excluded.photo_uri,
                source_account_id = excluded.source_account_id,
                provider_witness_id = excluded.provider_witness_id,
                provider_witness_account_id = excluded.provider_witness_account_id,
                provider_witness_incarnation_id = excluded.provider_witness_incarnation_id,
                provider_witness_issuer = excluded.provider_witness_issuer,
                provider_witness_subject = excluded.provider_witness_subject,
                provider_witness_resource_id = excluded.provider_witness_resource_id;
            """, token, transaction,
            ("$id", item.Id), ("$displayName", item.DisplayName),
            ("$emailJson", emailJson),
            ("$organization", item.Organization), ("$notes", item.Notes),
            ("$isFavorite", item.IsFavorite ? 1 : 0), ("$externalUid", item.ExternalUid),
            ("$photoUri", item.PhotoUri), ("$sourceAccountId", item.SourceAccountId),
            ("$witnessId", witness.ProviderId), ("$witnessAccountId", witness.AccountId),
            ("$witnessIncarnationId", witness.AccountIncarnationId),
            ("$witnessIssuer", witness.Issuer), ("$witnessSubject", witness.Subject),
            ("$witnessResourceId", witness.ResourceId));
    }

    private static async Task WriteGmailPimCheckpointAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string folderId, string state,
        DateTimeOffset completedAt, CancellationToken token)
    {
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO sync_checkpoints (account_id, folder_id, provider_state, updated_at_utc)
            VALUES ($account, $folder, $state, $updated)
            ON CONFLICT(account_id, folder_id) DO UPDATE SET
                provider_state = excluded.provider_state,
                updated_at_utc = excluded.updated_at_utc;
            """, token, transaction,
            ("$account", accountId), ("$folder", folderId), ("$state", state),
            ("$updated", FormatInstant(completedAt)));
    }
}

internal sealed record GmailPimStoredCheckpointState(
    string Provider,
    string Resource,
    string Mode,
    DateTimeOffset StartsAfterUtc,
    DateTimeOffset EndsBeforeUtc,
    int MaxItems,
    int ImportedCount,
    int DeletedCount,
    string? ProviderSyncCursor,
    string? ProviderSyncCursorKind,
    bool IsComplete,
    DateTimeOffset CompletedAtUtc,
    string AccountIncarnationId,
    string GoogleSubject,
    int PageSize,
    int QueryShapeVersion);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(GmailPimStoredCheckpointState))]
internal sealed partial class GmailPimStoredCheckpointJsonContext : JsonSerializerContext;
