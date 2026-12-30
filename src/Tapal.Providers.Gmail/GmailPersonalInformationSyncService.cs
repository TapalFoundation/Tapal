using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Providers.Gmail;

public sealed class GmailPersonalInformationSyncService
{
    private readonly IGmailPersonalInformationClient client;
    private readonly IPersonalInformationService store;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly IGmailSelectedContactWriteIssuer? selectedContactWriteIssuer;
    private readonly IGmailSelectedPimSyncIssuer? selectedPimSyncIssuer;
    private const int MaximumObservedCalendarEvents = 2_500;
    private const int MaximumObservedContacts = 1_000;
    private const int MaximumObservedProviderTombstones = 10_000;

    public GmailPersonalInformationSyncService(
        IGmailPersonalInformationClient client,
        IPersonalInformationService store,
        ISecretStore secretStore,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null,
        IGmailSelectedContactWriteIssuer? selectedContactWriteIssuer = null,
        IGmailSelectedPimSyncIssuer? selectedPimSyncIssuer = null)
    {
        this.client = client;
        this.store = store;
        this.secretStore = secretStore;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
        this.selectedContactWriteIssuer = selectedContactWriteIssuer;
        this.selectedPimSyncIssuer = selectedPimSyncIssuer;
    }

    /// <summary>Compatibility entry point for earlier window-scoped observations; selected production sync uses an issued account admission.</summary>
    public async Task<PersonalInformationSyncSummary> SyncAsync(
        GmailAccountSettings settings,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        if (options.UnfilteredPrimaryCalendar)
            throw new GmailPimSelectionHoldException();
        if (store is not IGmailPimObservationCommitStore commitStore ||
            store is not IProviderAccountWriterStore writerStore)
            throw new NotSupportedException("Gmail PIM sync requires an atomic account-owned observation store.");
        var accountWriter = writerStore.AccountWriter;
        await using var owner = await accountWriter.AcquireAsync(settings.AccountId, cancellationToken);
        return await SyncUnderOwnerAsync(settings, options, commitStore, owner, accountWriter,
            requireSameCurrent: null, cancellationToken);
    }

    /// <summary>One explicit selected-account Calendar and People read under the issuer's retained writer.</summary>
    public async Task<PersonalInformationSyncSummary> SyncSelectedAsync(
        GmailSelectedPimSyncAdmission admission,
        GmailPimSyncOptions options,
        Action<GmailPimSyncPhase>? reportPhase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(options);
        if (selectedPimSyncIssuer is null ||
            !ReferenceEquals(admission.Issuer, selectedPimSyncIssuer) ||
            store is not IGmailPimObservationCommitStore commitStore ||
            store is not IProviderAccountWriterStore writerStore ||
            !ReferenceEquals(admission.Writer, writerStore.AccountWriter) ||
            !admission.Writer.IsBoundTo(store) ||
            !options.UnfilteredPrimaryCalendar ||
            options.StartsAfter != DateTimeOffset.MinValue ||
            options.EndsBefore != DateTimeOffset.MaxValue)
            throw new GmailPimSelectionHoldException();
        // The application bridge retains one operation from encrypted selection
        // through the atomic SQLite commit. Do not enter a nested retain here.
        admission.Owner.RequireRetainedOperation(admission.Writer,
            admission.Settings.AccountId);
        await admission.RequireSameCurrentAsync(cancellationToken);
        reportPhase?.Invoke(GmailPimSyncPhase.SelectionVerified);
        return await SyncUnderOwnerAsync(admission.Settings, options, commitStore,
            admission.Owner, admission.Writer, admission.RequireSameCurrentAsync,
            cancellationToken, reportPhase);
    }

    private async Task<PersonalInformationSyncSummary> SyncUnderOwnerAsync(
        GmailAccountSettings settings,
        GmailPimSyncOptions options,
        IGmailPimObservationCommitStore commitStore,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter accountWriter,
        Func<CancellationToken, Task>? requireSameCurrent,
        CancellationToken cancellationToken,
        Action<GmailPimSyncPhase>? reportPhase = null)
    {
        owner.RequireOwner(accountWriter, settings.AccountId);
        RequireNonLegacySamplePimAccount(settings.AccountId);
        if (options.MaxEvents is < 1 or > MaximumObservedCalendarEvents ||
            options.MaxContacts is < 1 or > MaximumObservedContacts)
            throw new InvalidDataException("Gmail PIM sync options exceed the admitted observation scope.");
        // Caller-supplied tokens have no durable account, subject, query-shape or
        // window binding. Only a matching stored checkpoint may supply a cursor.
        if (!string.IsNullOrWhiteSpace(options.CalendarSyncToken) ||
            !string.IsNullOrWhiteSpace(options.ContactsSyncToken))
            throw new InvalidOperationException("Gmail PIM sync tokens must come from this account's stored checkpoints.");
        if (requireSameCurrent is not null)
            await requireSameCurrent(cancellationToken);
        var baseline = await commitStore.ReadGmailPimObservationBaselineAsync(
            settings.AccountId, cancellationToken);
        if (requireSameCurrent is not null)
        {
            // The selected query is version 2: an unfiltered primary calendar.
            // A prior time-window checkpoint cannot be replayed as this query,
            // nor silently replaced by a full read with older local rows.
            var calendarPresent = baseline.Calendar.Checkpoint is not null;
            var contactsPresent = baseline.Contacts.Checkpoint is not null;
            if (calendarPresent != contactsPresent ||
                calendarPresent &&
                (ReusableCursor(baseline.Calendar.Checkpoint, "calendar",
                    "google-calendar-nextSyncToken", settings, options) is null ||
                 ReusableCursor(baseline.Contacts.Checkpoint, "contacts",
                    "google-people-nextSyncToken", settings, options) is null))
                throw new GmailPimSelectionHoldException();
        }
        var effectiveOptions = ApplyStoredCursors(settings, options, baseline);
        if (requireSameCurrent is not null)
            await requireSameCurrent(cancellationToken);
        var token = await ReadTokenAsync(settings, cancellationToken);
        var principal = await RequireGmailPrincipalAsync(settings, token, requireBound: true,
            cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("The Gmail PIM principal is unavailable.");
        if (requireSameCurrent is not null)
            await requireSameCurrent(cancellationToken);
        var eventResult = await ReadCalendarResultAsync(settings, token, effectiveOptions, cancellationToken);
        if (eventResult.IsComplete)
            reportPhase?.Invoke(GmailPimSyncPhase.CalendarReadComplete);
        var contactResult = await ReadContactResultAsync(settings, token, effectiveOptions, cancellationToken);
        if (contactResult.IsComplete)
            reportPhase?.Invoke(GmailPimSyncPhase.PeopleReadComplete);
        if (requireSameCurrent is not null)
            await requireSameCurrent(cancellationToken);
        if (!eventResult.IsComplete || !contactResult.IsComplete)
            throw new InvalidDataException("Gmail returned an incomplete PIM page chain; local rows and checkpoints were preserved.");
        var observedEvents = SnapshotObservedList(
            eventResult.Items, effectiveOptions.MaxEvents, "calendar events", cancellationToken);
        var observedContacts = SnapshotObservedList(
            contactResult.Items, effectiveOptions.MaxContacts, "contacts", cancellationToken);
        var deletedEventIds = SnapshotObservedList(
            eventResult.DeletedProviderIds ?? [], MaximumObservedProviderTombstones,
            "calendar tombstones", cancellationToken);
        var deletedContactIds = SnapshotObservedList(
            contactResult.DeletedProviderIds ?? [], MaximumObservedProviderTombstones,
            "contact tombstones", cancellationToken);
        // Stable-ID projection would hide a candidate source ID. Check the
        // provider observation as well as the projected local identities.
        if (observedEvents.Any(calendarEvent => LegacySamplePimIdentity.IsCalendarCandidate(calendarEvent) ||
                LegacySamplePimIdentity.IsCalendarEventIdCandidate(calendarEvent.RecurrenceParentId)) ||
            observedContacts.Any(LegacySamplePimIdentity.IsContactCandidate))
            throw new InvalidOperationException("A legacy sample PIM identity needs review before Gmail sync changes local rows.");
        // The provider resource is mandatory. Never substitute a random local ID
        // when an injected client omits a Calendar or People resource identity.
        var calendarEntries = observedEvents.Select(calendarEvent =>
        {
            var resourceId = calendarEvent.ExternalUid;
            if (string.IsNullOrWhiteSpace(resourceId) ||
                !string.Equals(calendarEvent.Id, resourceId, StringComparison.Ordinal))
                throw new InvalidDataException("A Google calendar event has no exact provider resource identity.");
            return new GmailPimCalendarObservationEntry(
                resourceId,
                calendarEvent with
                {
                    Id = StableId(settings.AccountId, "gmail-calendar", resourceId),
                    SourceAccountId = settings.AccountId
                });
        }).ToArray();
        var contactEntries = observedContacts.Select(contact =>
        {
            var resourceId = contact.ExternalUid;
            if (!ContactProviderPrincipalWitness.IsGooglePeopleResourceName(resourceId) ||
                !string.Equals(contact.Id, resourceId, StringComparison.Ordinal))
                throw new InvalidDataException("A Google contact has no exact People resource identity.");
            var projected = contact with
            {
                Id = StableId(settings.AccountId, "gmail-contact", resourceId!),
                SourceAccountId = settings.AccountId,
                ProviderPrincipalWitness = new ContactProviderPrincipalWitness(
                    "gmail", settings.AccountId, settings.AccountIncarnationId!,
                    principal.Issuer, principal.Subject, resourceId!)
            };
            if (projected.ProviderPrincipalWitness?.IsValidFor(projected) != true)
                throw new InvalidDataException("A Google contact has an invalid principal-bound resource identity.");
            return new GmailPimContactObservationEntry(resourceId!, projected);
        }).ToArray();
        var events = calendarEntries.Select(entry => entry.Event).ToArray();
        var contacts = contactEntries.Select(entry => entry.Contact).ToArray();
        // Reject known candidates across both inventories and tombstone sets
        // before entering the store's single account-bound commit transaction.
        if (events.Any(calendarEvent => LegacySamplePimIdentity.IsCalendarCandidate(calendarEvent) ||
                LegacySamplePimIdentity.IsCalendarEventIdCandidate(calendarEvent.RecurrenceParentId)) ||
            contacts.Any(LegacySamplePimIdentity.IsContactCandidate) ||
            deletedEventIds.Any(providerId =>
                LegacySamplePimIdentity.IsCalendarIdentityCandidate(providerId, providerId, null)) ||
            deletedContactIds.Any(LegacySamplePimIdentity.IsContactIdCandidate))
            throw new InvalidOperationException("A legacy sample PIM identity needs review before Gmail sync changes local rows.");

        var completedAt = DateTimeOffset.UtcNow;
        var calendarCheckpoint = CreateNextCheckpointState(
            GmailPimObservationResource.Calendar, settings, effectiveOptions,
            calendarEntries.Length, deletedEventIds, eventResult.ProviderSyncCursor,
            eventResult.ProviderSyncCursorKind, completedAt);
        var contactsCheckpoint = CreateNextCheckpointState(
            GmailPimObservationResource.Contacts, settings, effectiveOptions,
            contactEntries.Length, deletedContactIds, contactResult.ProviderSyncCursor,
            contactResult.ProviderSyncCursorKind, completedAt);
        if (requireSameCurrent is not null)
            await requireSameCurrent(cancellationToken);
        reportPhase?.Invoke(GmailPimSyncPhase.Committing);
        var observation = new GmailPimObservationCommit(
            new GmailPimObservationScope(settings.AccountId, settings.EmailAddress,
                settings.AccountIncarnationId!, principal.Issuer, principal.Subject),
            baseline.Calendar.Generation, baseline.Contacts.Generation,
            eventResult.IsComplete, contactResult.IsComplete,
            calendarEntries, contactEntries, deletedEventIds, deletedContactIds,
            calendarCheckpoint, contactsCheckpoint);
        if (requireSameCurrent is null)
            await commitStore.CommitGmailPimObservationAsync(observation, owner, cancellationToken);
        else
            await commitStore.CommitGmailPimObservationUnderRetainedOwnerAsync(
                observation, owner, cancellationToken);

        return new PersonalInformationSyncSummary(settings.AccountId, events.Length, contacts.Length, completedAt);
    }

    public Task UpsertCalendarEventAsync(
        GmailAccountSettings settings,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Google calendar changes are paused until this account can safely confirm them. The event was not sent to Google."));

    public Task DeleteCalendarEventAsync(
        GmailAccountSettings settings,
        string eventId,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Google calendar changes are paused until this account can safely confirm them. The deletion was not sent to Google."));

    /// <summary>Legacy callers cannot write without a retained account writer and exact local acknowledgement.</summary>
    public Task UpsertContactAsync(
        GmailAccountSettings settings,
        Contact contact,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Gmail contact writeback requires the principal-bound account writer and exact local acknowledgement path."));

    /// <summary>Imports only missing cards after one complete People observation; existing cards retain local edits.</summary>
    public Task<GmailContactImportResult> ImportMissingContactsAsync(
        GmailAccountSettings settings,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter writer,
        CancellationToken cancellationToken) =>
        ImportMissingContactsAsync(settings, owner, writer, null, cancellationToken);

    public async Task<GmailContactImportResult> ImportMissingContactsAsync(
        GmailAccountSettings settings,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter writer,
        IProgress<GmailContactImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(settings.AccountId))
            throw new LegacySamplePimContactHoldException();
        using var operation = owner.RetainOperation(writer, settings.AccountId);
        if (client is not IGmailCompleteContactImportClient completeClient ||
            store is not IProviderContactImportStore importStore)
            throw new NotSupportedException("Complete principal-bound Gmail contact import is unavailable.");
        var token = await ReadTokenAsync(settings, cancellationToken);
        var principal = await RequireGmailPrincipalAsync(settings, token, requireBound: true,
            cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("The Gmail contact principal is unavailable.");
        var observed = completeClient is IGmailCompleteContactImportProgressClient progressClient
            ? await progressClient.ListCompleteContactsForImportAsync(settings, token, progress, cancellationToken)
            : await completeClient.ListCompleteContactsForImportAsync(settings, token, cancellationToken);
        if (observed.Count > 10_000)
            throw new InvalidOperationException("Google contacts exceed the complete import limit; no contacts were published.");
        var contacts = observed.Select(contact =>
        {
            if (!ContactProviderPrincipalWitness.IsGooglePeopleResourceName(contact.ExternalUid) ||
                contact.Id != contact.ExternalUid)
                throw new InvalidOperationException("A Google contact resource is not suitable for principal-bound import.");
            return contact with
            {
                Id = StableId(settings.AccountId, "gmail-contact", contact.ExternalUid),
                SourceAccountId = settings.AccountId,
                ProviderPrincipalWitness = new ContactProviderPrincipalWitness(
                    "gmail", settings.AccountId, settings.AccountIncarnationId!,
                    principal.Issuer, principal.Subject, contact.ExternalUid!)
            };
        }).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new GmailContactImportProgress(
            GmailContactImportPhase.Committing, 0, contacts.Length));
        return await importStore.ImportMissingGmailContactsAsync(
            new GmailContactImportScope(settings.AccountId, settings.EmailAddress,
                settings.AccountIncarnationId!, principal.Issuer, principal.Subject),
            contacts, cancellationToken);
    }

    /// <summary>Caller-supplied settings and a lease do not prove the selected encrypted connection.</summary>
    public Task UpsertContactAsync(
        GmailAccountSettings settings,
        Contact contact,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter writer,
        CancellationToken cancellationToken) =>
        Task.FromException(new GmailContactPreDispatchHoldException());

    public async Task UpsertContactAsync(
        GmailSelectedContactWriteAdmission admission,
        Contact contact,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(contact);
        if (selectedContactWriteIssuer is null ||
            !ReferenceEquals(admission.Issuer, selectedContactWriteIssuer) ||
            store is not IProviderAccountWriterStore writerStore ||
            !ReferenceEquals(admission.Writer, writerStore.AccountWriter) ||
            !admission.Writer.IsBoundTo(store))
            throw new GmailContactPreDispatchHoldException();
        var settings = admission.Settings;
        var owner = admission.Owner;
        var writer = admission.Writer;
        var providerContactDispatchStarted = false;
        try
        {
            if (LegacySampleMailboxIdentity.IsReservedAccountId(settings.AccountId) ||
                LegacySamplePimIdentity.IsContactCandidate(contact))
                throw new LegacySamplePimContactHoldException();
            using var operation = owner.RetainOperation(writer, settings.AccountId);
            await admission.RequireSameCurrentAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(settings.AccountId) ||
                contact.SourceAccountId is { } sourceAccountId &&
                !string.Equals(sourceAccountId, settings.AccountId, StringComparison.Ordinal))
                throw new GmailContactPreDispatchHoldException();

            if (store is not ILocalMailStore localStore ||
                store is not IProviderContactAcknowledgementStore acknowledgements ||
                store is not IContactProviderWritebackAdmissionStore custody)
                throw new GmailContactPreDispatchHoldException();
            var current = await localStore.ReadContactAsync(contact.Id, cancellationToken);
            if (current is not null && LegacySamplePimIdentity.IsContactCandidate(current))
                throw new LegacySamplePimContactHoldException();
            if (current is null || !SameContactSnapshot(current, contact))
                throw new InvalidOperationException("The reviewed local contact changed before provider dispatch.");
            var token = await ReadTokenAsync(settings, cancellationToken);
            var principal = await RequireGmailPrincipalAsync(settings, token, requireBound: true,
                cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("The Gmail contact principal is unavailable.");
            if (!string.IsNullOrWhiteSpace(contact.ExternalUid) &&
                (contact.ProviderPrincipalWitness is not { } witness || !witness.IsValidFor(contact) ||
                 witness.AccountIncarnationId != settings.AccountIncarnationId ||
                 witness.Issuer != principal.Issuer || witness.Subject != principal.Subject))
                throw new InvalidOperationException("The linked contact has no matching Google subject provenance.");
            if (client is not IGmailAdmittedContactWriteClient admittedClient)
                throw new GmailContactPreDispatchHoldException();
            async Task RequireCurrentCustodyAsync(CancellationToken checkCancellationToken)
            {
                await admission.RequireSameCurrentAsync(checkCancellationToken);
                // The retained account writer remains held for the entire HTTP
                // call. Repeat the exact row and Graph-claim checks immediately
                // before either People create or update request is sent.
                var beforeDispatch = await localStore.ReadContactAsync(
                    current.Id, checkCancellationToken);
                if (beforeDispatch is null || LegacySamplePimIdentity.IsContactCandidate(beforeDispatch) ||
                    !SameContactSnapshot(beforeDispatch, current) ||
                    beforeDispatch.SourceAccountId is { } currentSource &&
                    !string.Equals(currentSource, settings.AccountId, StringComparison.Ordinal))
                    throw new GmailContactPreDispatchHoldException();
                try
                {
                    if (await custody.HasGraphContactClaimAsync(current.Id, checkCancellationToken))
                        throw new GmailContactPreDispatchHoldException();
                }
                catch (OperationCanceledException) when (checkCancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw new GmailContactPreDispatchHoldException();
                }
            }
            await RequireCurrentCustodyAsync(cancellationToken);
            var httpAdmission = GmailAdmittedContactWrite.IssueFromRetainedStore(
                settings, current, owner, writer, RequireCurrentCustodyAsync,
                () => providerContactDispatchStarted = true);
            var providerContactId = await admittedClient.UpsertAdmittedContactAsync(
                settings, token, httpAdmission, cancellationToken);
            if (providerContactId is null ||
                !ContactProviderPrincipalWitness.IsGooglePeopleResourceName(providerContactId) ||
                !string.IsNullOrWhiteSpace(contact.ExternalUid) &&
                !string.Equals(providerContactId, contact.ExternalUid, StringComparison.Ordinal))
                throw new GmailContactAcknowledgementHoldException();
            var contactToStore = contact with
            {
                ExternalUid = providerContactId,
                SourceAccountId = settings.AccountId,
                ProviderPrincipalWitness = new ContactProviderPrincipalWitness(
                    "gmail", settings.AccountId, settings.AccountIncarnationId!,
                    principal.Issuer, principal.Subject, providerContactId)
            };
            if (!await acknowledgements.TryAcknowledgeProviderContactAsync(current, contactToStore, cancellationToken))
                throw new GmailContactAcknowledgementHoldException();
        }
        catch (LegacySamplePimContactHoldException)
        {
            throw;
        }
        catch (GmailContactPreDispatchHoldException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MobileOAuthProviderUnavailableException) when (HostOAuthInteractiveCapability.IsMobileUnavailable &&
            !providerContactDispatchStarted)
        {
            // A post-dispatch failure is not proof that Google declined the write.
            throw;
        }
        catch (Exception) when (!providerContactDispatchStarted)
        {
            throw new GmailContactPreDispatchHoldException();
        }
    }

    public Task DeleteContactAsync(
        GmailAccountSettings settings,
        string contactId,
        CancellationToken cancellationToken)
        => Task.FromException(new NotSupportedException(
            "Gmail contact deletion is held until its principal-bound provider and local acknowledgement path is available."));

    private async Task<GoogleOAuthPrincipal?> RequireGmailPrincipalAsync(
        GmailAccountSettings settings, string token, bool requireBound,
        CancellationToken cancellationToken)
    {
        if (!requireBound && settings.GooglePrincipal is null && settings.AccountIncarnationId is null)
            return null;
        if (settings.GooglePrincipal?.IsValid != true || settings.AccountIncarnationId is null ||
            !Guid.TryParseExact(settings.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty || settings.AccountIncarnationId != incarnation.ToString("N") ||
            !Guid.TryParseExact(settings.WriterGeneration, "N", out _) ||
            client is not IGmailMailboxIdentityObservationClient mailbox ||
            client is not IGmailGoogleSubjectObservationClient subject)
            throw new InvalidOperationException("The Gmail account has no admitted stable Google principal for contact work.");
        var mailboxIdentity = await mailbox.ObserveCurrentMailboxIdentityAsync(token, cancellationToken);
        var googleIdentity = await subject.ObserveGoogleSubjectAsync(token, cancellationToken);
        if (mailboxIdentity.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            mailboxIdentity.Issue != GmailMailboxIdentityObservationIssue.None ||
            googleIdentity.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            googleIdentity.Issue != GmailMailboxIdentityObservationIssue.None ||
            !string.Equals(mailboxIdentity.EmailAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(googleIdentity.Subject, settings.GooglePrincipal.Subject, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected token does not match this Gmail account's Google subject and mailbox.");
        return settings.GooglePrincipal;
    }

    private static bool SameContactSnapshot(Contact first, Contact second) =>
        first.Id == second.Id && first.DisplayName == second.DisplayName &&
        first.EmailAddresses.SequenceEqual(second.EmailAddresses, StringComparer.Ordinal) &&
        first.Organization == second.Organization && first.Notes == second.Notes &&
        first.IsFavorite == second.IsFavorite && first.ExternalUid == second.ExternalUid &&
        first.PhotoUri == second.PhotoUri && first.SourceAccountId == second.SourceAccountId &&
        first.ProviderPrincipalWitness == second.ProviderPrincipalWitness;

    private static void RequireNonLegacySamplePimAccount(string accountId)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException("The legacy sample account ID needs review before Gmail PIM work.");
    }

    private static void RequireNonLegacySampleCalendarDispatch(string accountId,
        string? eventId, string? providerEventId, string? recurrenceParentId)
    {
        RequireNonLegacySamplePimAccount(accountId);
        if (LegacySamplePimIdentity.IsCalendarIdentityCandidate(eventId, providerEventId, null) ||
            LegacySamplePimIdentity.IsCalendarEventIdCandidate(recurrenceParentId))
            throw new InvalidOperationException("A legacy sample calendar identity needs review before provider dispatch.");
    }

    private async Task<ProviderCalendarEventIdentity> ResolveProviderEventIdentityAsync(
        string eventId,
        string accountId,
        CancellationToken cancellationToken)
    {
        var identity = await store.GetProviderCalendarEventIdentityAsync(eventId, accountId, cancellationToken);
        if (identity is null || !string.Equals(identity.EventId, eventId, StringComparison.Ordinal) ||
            !string.Equals(identity.AccountId, accountId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(identity.ProviderEventId))
            throw new InvalidOperationException("The selected calendar event has no verified mapping for this provider account.");
        return identity;
    }

    private async Task<string> ResolveProviderContactIdAsync(
        string contactId,
        CancellationToken cancellationToken)
    {
        var page = await store.ListContactsAsync(
            new ContactQuery(contactId, 25),
            new PageRequest(0, 25),
            cancellationToken);
        var match = page.Items.FirstOrDefault(contact =>
            string.Equals(contact.Id, contactId, StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(match?.ExternalUid)
            ? contactId
            : match.ExternalUid!;
    }

    private async Task<string> ReadTokenAsync(
        GmailAccountSettings settings,
        CancellationToken cancellationToken)
    {
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        if (oauthAccessTokenProvider is not null)
        {
            return await oauthAccessTokenProvider.GetAccessTokenAsync(
                "gmail",
                settings.CredentialSecretName,
                cancellationToken);
        }

        var token = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"Missing OAuth token '{settings.CredentialSecretName}' for Gmail PIM sync.");
        }

        return token;
    }

    private static GmailPimNextCheckpointState CreateNextCheckpointState(
        GmailPimObservationResource resource,
        GmailAccountSettings settings,
        GmailPimSyncOptions options,
        int importedCount,
        IReadOnlyList<string> providerTombstones,
        string? providerSyncCursor,
        string? providerSyncCursorKind,
        DateTimeOffset completedAt)
    {
        var expectedKind = resource == GmailPimObservationResource.Calendar
            ? "google-calendar-nextSyncToken" : "google-people-nextSyncToken";
        if (providerTombstones.Any(string.IsNullOrWhiteSpace) ||
            providerTombstones.Distinct(StringComparer.Ordinal).Count() != providerTombstones.Count)
            throw new InvalidDataException("Google returned an invalid or repeated PIM tombstone identity.");
        if (providerSyncCursor is not null && string.IsNullOrWhiteSpace(providerSyncCursor) ||
            (providerSyncCursor is null
                ? !string.IsNullOrWhiteSpace(providerSyncCursorKind)
                : !string.Equals(providerSyncCursorKind, expectedKind, StringComparison.Ordinal) ||
                  providerSyncCursor.Length > 4096))
            throw new InvalidDataException("Google returned an unrecognized PIM continuation cursor.");
        var maxItems = resource == GmailPimObservationResource.Calendar
            ? options.MaxEvents : options.MaxContacts;
        var oldCursor = resource == GmailPimObservationResource.Calendar
            ? options.CalendarSyncToken : options.ContactsSyncToken;
        var cursorKind = string.IsNullOrWhiteSpace(providerSyncCursor)
            ? GmailPimSyncCursorKind.None
            : resource == GmailPimObservationResource.Calendar
                ? GmailPimSyncCursorKind.GoogleCalendarNextSyncToken
                : GmailPimSyncCursorKind.GooglePeopleNextSyncToken;
        return new GmailPimNextCheckpointState(
            resource,
            string.IsNullOrWhiteSpace(oldCursor)
                ? GmailPimObservationMode.FullReadback
                : GmailPimObservationMode.IncrementalReplay,
            options.StartsAfter.ToUniversalTime(), options.EndsBefore.ToUniversalTime(),
            maxItems, Math.Min(maxItems, 100), providerSyncCursor, cursorKind,
            true, completedAt, importedCount, providerTombstones.Count,
            settings.AccountIncarnationId!, settings.GooglePrincipal!.Subject,
            options.UnfilteredPrimaryCalendar ? 2 : 1);
    }

    private static GmailPimSyncOptions ApplyStoredCursors(
        GmailAccountSettings settings,
        GmailPimSyncOptions options,
        GmailPimObservationBaseline baseline)
    {
        if (baseline is null || baseline.Calendar?.Generation is null ||
            baseline.Contacts?.Generation is null ||
            baseline.Calendar.Generation.IsPresent != (baseline.Calendar.Checkpoint is not null) ||
            baseline.Contacts.Generation.IsPresent != (baseline.Contacts.Checkpoint is not null) ||
            !string.Equals(baseline.AccountId, settings.AccountId, StringComparison.Ordinal) ||
            (baseline.Calendar.Checkpoint is { } calendarCheckpoint &&
             (calendarCheckpoint.AccountId != settings.AccountId ||
              calendarCheckpoint.FolderId != "pim:gmail:calendar")) ||
            (baseline.Contacts.Checkpoint is { } contactsCheckpoint &&
             (contactsCheckpoint.AccountId != settings.AccountId ||
              contactsCheckpoint.FolderId != "pim:gmail:contacts")))
            throw new InvalidDataException("The Gmail PIM checkpoint baseline does not match this account.");

        var calendarSyncToken = ReusableCursor(
            baseline.Calendar.Checkpoint, "calendar", "google-calendar-nextSyncToken", settings, options);
        var contactsSyncToken = ReusableCursor(
            baseline.Contacts.Checkpoint, "contacts", "google-people-nextSyncToken", settings, options);
        return options with
        {
            CalendarSyncToken = calendarSyncToken,
            ContactsSyncToken = contactsSyncToken
        };
    }

    private static T[] SnapshotObservedList<T>(
        IReadOnlyList<T> items,
        int maximumItems,
        string description,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var snapshot = new List<T>(Math.Min(maximumItems, 256));
        // A custom IReadOnlyList may lie about Count. Enumerate until the cap
        // before projection or the first local mutation.
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Count >= maximumItems || item is null)
                throw new InvalidDataException($"Gmail returned invalid or excessive {description}.");
            snapshot.Add(item);
        }
        return snapshot.ToArray();
    }

    private async Task<GmailPimReadResult<CalendarEvent>> ReadCalendarResultAsync(
        GmailAccountSettings settings,
        string token,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is not IGmailPersonalInformationStateClient stateClient)
            throw new NotSupportedException("Gmail calendar sync requires a complete provider page-chain observation.");
        return await stateClient.ListCalendarEventSyncResultAsync(settings, token, options, cancellationToken);
    }

    private async Task<GmailPimReadResult<Contact>> ReadContactResultAsync(
        GmailAccountSettings settings,
        string token,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is not IGmailPersonalInformationStateClient stateClient)
            throw new NotSupportedException("Google People sync requires a complete provider page-chain observation.");
        return await stateClient.ListContactSyncResultAsync(settings, token, options, cancellationToken);
    }

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? ReusableCursor(
        SyncCheckpoint? checkpoint,
        string resource,
        string cursorKind,
        GmailAccountSettings settings,
        GmailPimSyncOptions options)
    {
        if (checkpoint is null || string.IsNullOrWhiteSpace(settings.AccountIncarnationId) ||
            settings.GooglePrincipal?.IsValid != true)
            return null;

        try
        {
            var state = GmailJsonSerializer.Deserialize<GmailPimSyncCheckpointState>(checkpoint.ProviderState);
            var maxItems = string.Equals(resource, "calendar", StringComparison.Ordinal)
                ? options.MaxEvents : options.MaxContacts;
            if (state is null || !state.IsComplete ||
                state.QueryShapeVersion != (options.UnfilteredPrimaryCalendar ? 2 : 1) ||
                !string.Equals(state.Provider, "gmail", StringComparison.Ordinal) ||
                !string.Equals(state.Resource, resource, StringComparison.Ordinal) ||
                !string.Equals(state.ProviderSyncCursorKind, cursorKind, StringComparison.Ordinal) ||
                !string.Equals(state.AccountIncarnationId, settings.AccountIncarnationId, StringComparison.Ordinal) ||
                !string.Equals(state.GoogleSubject, settings.GooglePrincipal.Subject, StringComparison.Ordinal) ||
                state.MaxItems != maxItems || state.PageSize != Math.Min(maxItems, 100) ||
                string.IsNullOrWhiteSpace(state.ProviderSyncCursor) ||
                state.ProviderSyncCursor.Length > 4096 ||
                (state.StartsAfterUtc != options.StartsAfter.ToUniversalTime() ||
                 state.EndsBeforeUtc != options.EndsBefore.ToUniversalTime()))
                return null;

            return state.ProviderSyncCursor;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A legacy sample PIM identity candidate was held before provider contact dispatch.</summary>
public sealed class LegacySamplePimContactHoldException : InvalidOperationException
{
    public LegacySamplePimContactHoldException()
        : base("This contact or account ID needs legacy sample review before provider writeback.") { }
}
