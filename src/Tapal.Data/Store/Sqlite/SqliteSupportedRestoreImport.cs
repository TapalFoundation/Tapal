// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

/// <summary>Known original target commit only. This carries no current provider,
/// old-source link equivalence, routing, Prepared or complete restore authority.</summary>
public sealed record SupportedRestorePeerImportObservation(string SourceEpoch, string TargetEpoch,
    string TargetPeerNamespace, long Accounts, long Conversations, long Messages)
{
    public int ValidatedSourceCatalog { get; init; }
    public long ValidatedMigrationRows { get; init; }
    public string? DurableAttemptId { get; init; }
    public int AuthenticatedItemsObserved { get; init; }
    public int ActualQuarantinedItems { get; init; }
    public long ActualLifetimeMappings { get; init; }
    public long JournalEntries { get; init; }
    public long InertHistoricalHeaderSessions { get; init; }
    public long InertHistoricalHeaderRecords { get; init; }
    public long LocalCalendarRoots { get; init; }
    public long LocalContacts { get; init; }
    public long LocalMailAccounts { get; init; }
    public long LocalMailFolders { get; init; }
    public long LocalStructuredMailMessages { get; init; }
    public long SavedMailSubscriptions { get; init; }
    public long InertMailingListGroups { get; init; }
    public long InertMailingListMembers { get; init; }
    public long InertMailingListBatches { get; init; }
    public bool HasDurableQuarantine => DurableAttemptId is not null && ActualQuarantinedItems > 0;
    public bool WholeRestorePrepared => false;
    public bool TargetSelected => false;
}
public sealed class SupportedRestorePeerImportAcknowledgedCleanupException(
    SupportedRestorePeerImportObservation acknowledged, Exception cleanup)
    : IOException("The inert peer history import committed, but its original storage cleanup needs attention. Do not replay this import.", cleanup)
{
    public SupportedRestorePeerImportObservation Acknowledged { get; } = acknowledged;
}
public sealed class SupportedRestorePeerImportCommitUncertainException(Exception failure)
    : IOException("The original target could not confirm this peer history commit. Its one-shot import remains held.", failure)
{ }

public sealed partial class SqliteLocalMailStore
{
    private sealed record RestoredPeerParent(ProfileTransferCapturePeerMembershipWitness Original,
        string Id, string Incarnation)
    {
        internal bool Written;
    }
    internal async Task<SupportedRestorePeerImportObservation> ImportSupportedRestorePeerHistoryAsync(
        SqliteConnection ownedConnection, ProfileOwnedDatabaseLease ownedLifecycle, string expectedTargetEpoch,
        ProfileTransferRestoreEnvelopeOwner.RetainedTypedInput input,
        ProfileTransferRestoreInputSession.PeerImportPlan plan, Action requireCurrentTarget,
        Action<SupportedRestorePeerImportObservation> retainKnownCommit, CancellationToken token, RestoreAttemptWrite? durable = null)
    {
        // The source plan was issued by this same original retained input and
        // precharged the fixed parent map and one row model before this factory.
        // Complete account/conversation bindings precede all writes; messages
        // remain streamed and are never accumulated as a restored transcript.
        requireCurrentTarget();
        plan.RequireMailAssetFileMainOutcome();
        if (plan.HasMailCleaningCohorts && MailRestoreWorkingCharge(plan) > plan.MaximumTargetReceiverBytes)
            throw InvalidPeerRestore();
        Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot, RestoredMailRoot>? mailRoots = null;
        OriginalMailAssetRestoreTransaction? mailOutcome = null;
        HistoricalHeaderImportRows? historicalHeaders = null;
        var parents = new Dictionary<(ProfileTransferCapturePeerKind Kind, string Id), RestoredPeerParent>(
            plan.ParentWitnesses.Count);
        try
        {
            if (plan.HasHistoricalHeaders)
            {
                if (MailRestoreWorkingCharge(plan) > plan.MaximumTargetReceiverBytes) throw InvalidPeerRestore();
                historicalHeaders = new(plan);
            }
            if (plan.MailRoots.Count != 0) mailRoots = CreateRestoredMailRoots(plan, token);
            foreach (var witness in plan.ParentWitnesses)
            {
                token.ThrowIfCancellationRequested();
                if (!parents.TryAdd((witness.Kind, witness.OriginalId), new(witness, NewPeerIdentity(), NewPeerIdentity())))
                    throw InvalidPeerRestore();
            }
            if (plan.HasMailAssets)
                mailOutcome = IssueOriginalMailAssetRestoreTransaction(ownedConnection, durable ?? throw InvalidPeerRestore(),
                    mailRoots ?? throw InvalidPeerRestore(), requireCurrentTarget);
            return await RunLocalProfileTransactionAsync(true, async (connection, transaction, epoch, cancellation) =>
            {
                requireCurrentTarget();
                if (!ReferenceEquals(connection, ownedConnection) || epoch != expectedTargetEpoch || epoch == plan.SourceEpoch)
                    throw InvalidPeerRestore();
                var currentCatalog = await ReadExactSelectedCatalogAsync(connection, transaction, cancellation).ConfigureAwait(false);
                if (currentCatalog != SqliteSchema.Migrations.Count || (plan.IsLegacyLocalMainSql ? durable is null || plan.SourceCatalog is < 94 or > 99 :
                        plan.Store is null || plan.SourceCatalog is not (100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog)) ||
                    plan.SourceCatalog > currentCatalog) throw InvalidPeerRestore();
                await RequireExactSelectedOriginalSchemaAsync(connection, transaction, currentCatalog, cancellation).ConfigureAwait(false);
                var target = await ReadPeerStoreAsync(connection, transaction, epoch, cancellation).ConfigureAwait(false);
                requireCurrentTarget();
                if (plan.Store is { } actualSourceStore && target.StoreNamespace == actualSourceStore.Incarnation || target.Revision != 0 ||
                    await ScalarAsync<long>(connection, "SELECT count(*) FROM peer_chat_accounts;", cancellation, transaction).ConfigureAwait(false) != 0 ||
                    await ScalarAsync<long>(connection, "SELECT count(*) FROM peer_chat_conversations;", cancellation, transaction).ConfigureAwait(false) != 0 ||
                    await ScalarAsync<long>(connection, "SELECT count(*) FROM peer_chat_messages;", cancellation, transaction).ConfigureAwait(false) != 0)
                    throw InvalidPeerRestore();
                if (durable is not null)
                { if (!ReferenceEquals(durable.Plan,plan) || currentCatalog != MailCleaningCohortStorageFormat.SourceCatalog) throw InvalidPeerRestore();
                    await RequireSupportedRestoreAttemptAsync(connection,transaction,durable,cancellation).ConfigureAwait(false); }
                if (plan.JournalRows != 0)
                {
                    if (durable is null || await ScalarAsync<long>(connection,
                        "SELECT (SELECT count(*) FROM journal_entries)+(SELECT count(*) FROM journal_links)+" +
                        "(SELECT count(*) FROM journal_task_links)+(SELECT count(*) FROM journal_peer_links);",
                        cancellation, transaction).ConfigureAwait(false) != 0) throw InvalidPeerRestore();
                }
                if (plan.CalendarRows != 0 && (durable is null || await ScalarAsync<long>(connection,
                    "SELECT (SELECT count(*) FROM calendar_events)+(SELECT count(*) FROM calendar_event_versions);",
                    cancellation, transaction).ConfigureAwait(false) != 0)) throw InvalidPeerRestore();
                if (plan.ContactRows != 0 && (durable is null || await ScalarAsync<long>(connection,
                    "SELECT (SELECT count(*) FROM contacts)+(SELECT count(*) FROM local_import_contact_creations)+" +
                    "(SELECT count(*) FROM local_import_owned_items WHERE item_kind='Contact');",
                    cancellation, transaction).ConfigureAwait(false) != 0)) throw InvalidPeerRestore();
                if ((plan.MailAccountRows != 0 || plan.MailFolderRows != 0 || plan.MailMessageRows != 0) &&
                    (durable is null || await ScalarAsync<long>(connection,
                        "SELECT (SELECT count(*) FROM accounts)+(SELECT count(*) FROM folders)+(SELECT count(*) FROM messages);",
                        cancellation,transaction).ConfigureAwait(false) != 0)) throw InvalidPeerRestore();
                if (plan.MailSubscriptionRows != 0 && (durable is null ||
                    await ScalarAsync<long>(connection, "SELECT count(*) FROM mail_subscription_entries;",
                        cancellation, transaction).ConfigureAwait(false) != 0)) throw InvalidPeerRestore();
                if(plan.FutureRoutingActivationRows!=0 || plan.FutureRoutingWorkRows!=0)
                {
                    if(durable is null || plan.SourceCatalog is not (118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog) || plan.FutureRoutingActivationRows>MailFutureRoutingLedgerLimits.MaximumActivations ||
                        plan.FutureRoutingWorkRows>MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows) throw InvalidPeerRestore();
                    var capacity=await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false);
                    // Supported restore targets are empty for this whole family;
                    // it never merges a source cursor into a current activation.
                    if(capacity.Activations!=0 || capacity.PositiveWorkRows!=0) throw InvalidPeerRestore();
                }
                InertCleaningRestoreRows? cleaningRows = null;
                if(plan.HasMailCleaningCohorts)
                {
                    if(durable is null) throw InvalidPeerRestore();
                    cleaningRows=await BeginInertMailCleaningRestoreAsync(connection,transaction,plan,cancellation).ConfigureAwait(false);
                }
                // Same borrowed original target/transaction; no nested public
                // Calendar import, account lookup, source factory or lease.
                var calendarBudget = plan.CalendarRows == 0 ? null : new CalendarSourceReadBudget(CalendarMutationReadLimits);
                var calendarEncoding = plan.CalendarRows == 0 ? null : await ReadCalendarSourceEncodingAsync(connection, transaction, cancellation);
                long stores = 0, accounts = 0, conversations = 0, messages = 0, journals = 0, calendars = 0, contacts = 0, localMailAccounts = 0, localMailFolders = 0, localStructuredMessages = 0, localMailChildren = 0, activeAccounts = 0, migrationRows = 0, subscriptions = 0, futureActivations=0, futureWork=0;
                var consumedOrdinal = 0;
                var migrations = new bool[plan.SourceCatalog]; var structuralComplete = false;
                await input.ConsumePeerImportOnceAsync(plan, async (borrowed, itemToken) =>
                {
                    requireCurrentTarget();
                    var ordinal = plan.ItemAt(consumedOrdinal++);
                    if (borrowed.Item.ItemId != plan.ManifestItem(ordinal).ItemId) throw InvalidPeerRestore();
                    var entry = borrowed.PeerImportDisposition(plan);
                    if (entry.Quarantine)
                    {
                        if (durable is null) throw InvalidPeerRestore();
                        // Per authentic manifest item: a Task carrier receives
                        // this actual Main transaction binding only while its
                        // original callback is active. Other families keep order.
                        using var taskTransaction = entry.TaskCarrier is null ? null :
                            IssueOriginalTaskRestoreTransaction(connection, transaction, epoch, durable,
                                borrowed, ordinal, requireCurrentTarget);
                        await durable.Target.ImportOriginalTaskBeforeQuarantineAsync(borrowed, taskTransaction, itemToken).ConfigureAwait(false);
                        requireCurrentTarget();
                        await durable.Target.ImportOriginalAppearanceBeforeQuarantineAsync(borrowed, itemToken).ConfigureAwait(false);
                        requireCurrentTarget();
                        await durable.Target.CaptureAsync(ordinal,borrowed,itemToken).ConfigureAwait(false);
                        requireCurrentTarget();
                        await RecordSupportedRestoreItemAsync(connection,transaction,durable,ordinal,"Quarantined",itemToken).ConfigureAwait(false);
                        return;
                    }
                    if (entry.Table is null)
                    {
                        if (entry.MailAssetPack)
                        {
                            if (durable is null) throw InvalidPeerRestore();
                            var originalMailOutcome = mailOutcome ?? throw InvalidPeerRestore();
                            await durable.Target.CaptureMailAssetsAsync(borrowed, itemToken, originalMailOutcome).ConfigureAwait(false);
                            // Every real file ACK and the complete pack terminal
                            // have settled. Whole-item Main accounting remains
                            // separate from those per-record durable outcomes.
                            requireCurrentTarget();
                            originalMailOutcome.RequireOriginal();
                            await RecordSupportedRestoreItemAsync(connection,transaction,durable,ordinal,
                                "Imported",itemToken).ConfigureAwait(false);
                            return;
                        }
                        // Only the same already validated TPCA control item or
                        // an explicitly admitted empty carrier reaches here.
                        // The actual source still extracts/authenticates and
                        // independently closes every complete manifest item.
                        if (durable is not null)
                            await RecordSupportedRestoreItemAsync(connection,transaction,durable,ordinal,
                                plan.ManifestItem(ordinal).PlaintextLength == 0 ? "ValidatedEmpty" : "ValidatedControl",itemToken).ConfigureAwait(false);
                        return;
                    }
                    await borrowed.ReadPeerTableAsync(plan, async (row, witness, rowToken) =>
                    {
                        requireCurrentTarget();
                        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(entry.Table.KnownTableId, row.SourceCatalog).Policy;
                        if (entry.StructuralMigration)
                        {
                            if (witness is not null || structuralComplete || accounts != 0 || conversations != 0 || messages != 0 || stores != 0)
                                throw InvalidPeerRestore();
                            RequireMigrationRestoreRow(row, entry.Table, plan.SourceCatalog, migrations); migrationRows++; return;
                        }
                        if (!structuralComplete) throw InvalidPeerRestore();
                        if (entry.HistoricalSessions || entry.HistoricalIntervals)
                        {
                            if (witness is not null || durable is null || historicalHeaders is null) throw InvalidPeerRestore();
                            historicalHeaders.Add(borrowed,plan,row); return;
                        }
                        if (entry.JournalEntries)
                        {
                            if (witness is not null || durable is null) throw InvalidPeerRestore();
                            await ImportSupportedJournalRowAsync(connection, transaction, durable, borrowed, row,
                                requireCurrentTarget, rowToken).ConfigureAwait(false);
                            journals++; return;
                        }
                        if (entry.CalendarRoots)
                        {
                            if (witness is not null || durable is null || calendarBudget is null || calendarEncoding is null)
                                throw InvalidPeerRestore();
                            await ImportSupportedCalendarRootAsync(connection, transaction, durable, borrowed, row,
                                calendarEncoding, calendarBudget, requireCurrentTarget, rowToken).ConfigureAwait(false);
                            calendars++; return;
                        }
                        if (entry.LocalContacts)
                        {
                            if (witness is not null || durable is null) throw InvalidPeerRestore();
                            await ImportSupportedLocalContactAsync(connection, transaction, durable, borrowed, row,
                                requireCurrentTarget, rowToken).ConfigureAwait(false);
                            contacts++; return;
                        }
                        if(entry.CleaningCohortParents || entry.CleaningCohortMembers || entry.CleaningCohortBatches)
                        {
                            if(witness is not null || durable is null || cleaningRows is null) throw InvalidPeerRestore();
                            await ImportSupportedMailCleaningCohortRowAsync(connection,transaction,durable,borrowed,row,
                                mailRoots??throw InvalidPeerRestore(),cleaningRows,requireCurrentTarget,rowToken).ConfigureAwait(false);
                            return;
                        }
                        if(entry.FutureRoutingActivation || entry.FutureRoutingWork)
                        {
                            if(witness is not null || durable is null) throw InvalidPeerRestore();
                            await ImportSupportedFutureRoutingAsync(connection,transaction,durable,borrowed,row,
                                mailRoots??throw InvalidPeerRestore(),requireCurrentTarget,rowToken).ConfigureAwait(false);
                            if(entry.FutureRoutingActivation) futureActivations++;else futureWork++;return;
                        }
                        if (entry.MailSubscriptions)
                        {
                            if (witness is not null || durable is null) throw InvalidPeerRestore();
                            await ImportSupportedMailSubscriptionAsync(connection, transaction, durable, borrowed, row,
                                mailRoots ?? throw InvalidPeerRestore(), requireCurrentTarget, rowToken).ConfigureAwait(false);
                            subscriptions++; return;
                        }
                        if (entry.MailChildren)
                        {
                            if (witness is not null || durable is null) throw InvalidPeerRestore();
                            RequireSupportedMailAssetChild(borrowed, plan, row, rowToken);
                            localMailChildren++; return;
                        }
                        if (entry.MailMessages)
                        {
                            if (witness is not null || durable is null) throw InvalidPeerRestore();
                            await ImportSupportedStructuredMessageAsync(connection,transaction,durable,borrowed,row,
                                mailRoots ?? throw InvalidPeerRestore(),requireCurrentTarget,rowToken,mailOutcome).ConfigureAwait(false);
                            localStructuredMessages++; return;
                        }
                        if (entry.MailAccounts || entry.MailFolders)
                        {
                            if (witness is not null || durable is null) throw InvalidPeerRestore();
                            await ImportSupportedLocalMailRootAsync(connection,transaction,durable,borrowed,row,
                                mailRoots ?? throw InvalidPeerRestore(),requireCurrentTarget,rowToken).ConfigureAwait(false);
                            if (entry.MailAccounts) localMailAccounts++; else localMailFolders++;
                            return;
                        }
                        if (witness is null) throw InvalidPeerRestore();
                        RequirePeerRestoreRow(row, witness, policy);
                        if (witness.Kind == ProfileTransferCapturePeerKind.Store)
                        {
                            if (++stores != 1 || PeerRestoreInteger(row, "id", 1, 1) != 1 ||
                                witness.OriginalId != plan.SourceEpoch || witness != plan.Store) throw InvalidPeerRestore();
                            if (durable is not null)
                                await RecordSupportedRestoreMapAsync(connection,transaction,durable,borrowed,row,witness,
                                    target.StoreNamespace,epoch,target.StoreNamespace,rowToken).ConfigureAwait(false);
                            return; // Preserve the genuine new target namespace.
                        }
                        var mapped = witness.Kind == ProfileTransferCapturePeerKind.Message
                            ? new RestoredPeerParent(witness, NewPeerIdentity(), NewPeerIdentity())
                            : parents.GetValueOrDefault((witness.Kind, witness.OriginalId)) ?? throw InvalidPeerRestore();
                        if (mapped.Original != witness || mapped.Written) throw InvalidPeerRestore();
                        RestoredPeerParent? parent = null;
                        if (witness.Kind is ProfileTransferCapturePeerKind.Conversation or ProfileTransferCapturePeerKind.Message)
                        {
                            var kind = witness.Kind == ProfileTransferCapturePeerKind.Conversation
                                ? ProfileTransferCapturePeerKind.Account : ProfileTransferCapturePeerKind.Conversation;
                            parent = parents.GetValueOrDefault((kind, witness.ParentId ?? throw InvalidPeerRestore())) ?? throw InvalidPeerRestore();
                            if (!parent.Written) throw InvalidPeerRestore();
                        }
                        // Closed column shapes come from the original carrier
                        // policy; values remain parameterized through the one
                        // original profile writer/command retirement helper.
                        var values = new (string Name, object? Value)[policy.Columns.Count];
                        var placeholders = new string[values.Length];
                        var device = witness.Kind == ProfileTransferCapturePeerKind.Account
                            ? "restored-local-" + NewPeerIdentity() : string.Empty;
                        for (var field = 0; field < values.Length; field++)
                        {
                            var name = policy.Columns[field].Name; var parameter = "$v" + field.ToString(CultureInfo.InvariantCulture);
                            object? value = name switch
                            {
                                "id" => mapped.Id,
                                "incarnation" => mapped.Incarnation,
                                "revision" => 0L,
                                "account_id" or "conversation_id" => parent?.Id ?? throw InvalidPeerRestore(),
                                "device_id" => device, // Inert local metadata, never a verified provider device.
                                "sync_cursor" or "last_batch_operation_id" or "last_batch_fingerprint" => null,
                                "creation_operation_id" => NewPeerIdentity(),
                                "creation_fingerprint" => PeerFingerprint(new { Target = epoch, mapped.Id, mapped.Incarnation }),
                                "encryption_state" => PeerRestoreInteger(row, name, 0, 2) == 2 ? 2L : 0L,
                                _ => PeerRestoreScalar(row, field, name)
                            };
                            values[field] = (parameter, value); placeholders[field] = parameter;
                        }
                        if (witness.Kind == ProfileTransferCapturePeerKind.Account)
                        {
                            _ = LocalPeerChatInput.Capture(new PeerChatAccountDraft(PeerRestoreText(row, "protocol_id"),
                                PeerRestoreText(row, "endpoint"), PeerRestoreText(row, "user_id"), device, PeerRestoreText(row, "display_name")));
                            if (!witness.Removed && ++activeAccounts > LocalPeerChatInput.MaximumAccounts) throw InvalidPeerRestore();
                            accounts++;
                        }
                        else if (witness.Kind == ProfileTransferCapturePeerKind.Conversation)
                        {
                            LocalPeerChatInput.Identity(PeerRestoreText(row, "provider_conversation_id"));
                            LocalPeerChatInput.Text(PeerRestoreText(row, "title"), LocalPeerChatInput.MaximumTitleCharacters);
                            _ = PeerRestoreInteger(row, "history_coverage", 0, 1); conversations++;
                        }
                        else
                        {
                            LocalPeerChatInput.Identity(PeerRestoreText(row, "provider_event_id"));
                            LocalPeerChatInput.Identity(PeerRestoreText(row, "sender_id"));
                            var contentKind = PeerRestoreInteger(row, "content_kind", 0, 3);
                            var content = PeerRestoreText(row, "content"); LocalPeerChatInput.Text(content, LocalPeerChatInput.MaximumContentCharacters, true);
                            if (content.Length != 0 && (contentKind != 0 || !plan.OriginalPlaintextAllowed(witness.ParentId!))) throw InvalidPeerRestore();
                            messages++;
                        }
                        await WriteLocalProfileRowAsync(connection, transaction,
                            "INSERT INTO " + policy.Name + "(" + string.Join(",", policy.Columns.Select(column => column.Name)) +
                            ") VALUES(" + string.Join(",", placeholders) + ");",
                            "The inert history import did not affect its one fresh target row.", rowToken, values).ConfigureAwait(false);
                        requireCurrentTarget(); mapped.Written = true;
                        if (durable is not null)
                            await RecordSupportedRestoreMapAsync(connection,transaction,durable,borrowed,row,witness,
                                target.StoreNamespace,mapped.Id,mapped.Incarnation,rowToken).ConfigureAwait(false);
                    }, itemToken).ConfigureAwait(false);
                    if (entry.StructuralMigration)
                    {
                        if (migrationRows != plan.SourceCatalog || migrations.Any(seen => !seen)) throw InvalidPeerRestore();
                        // The full original table/callback/native projection has
                        // retired. The encompassing original item/payload finally
                        // settles before it invokes any next peer writer callback.
                        structuralComplete = true;
                    }
                    if (entry.HistoricalSessions || entry.HistoricalIntervals)
                    {
                        (historicalHeaders ?? throw InvalidPeerRestore()).RetainItem(ordinal,entry.HistoricalSessions);
                        return; // Item ACK waits for actual inert row writes/readback below.
                    }
                    if (durable is not null)
                        await RecordSupportedRestoreItemAsync(connection,transaction,durable,ordinal,
                            entry.StructuralMigration ? "ValidatedControl" : entry.JournalEntries || entry.CalendarRoots || entry.LocalContacts || entry.MailAccounts || entry.MailFolders || entry.MailMessages || entry.MailSubscriptions || entry.FutureRoutingActivation || entry.FutureRoutingWork || entry.CleaningCohortParents || entry.CleaningCohortMembers || entry.CleaningCohortBatches || entry.Kind is not null ? "Imported" : "ValidatedEmpty",itemToken).ConfigureAwait(false);
                }, cancellation).ConfigureAwait(false);
                requireCurrentTarget();
                if (!structuralComplete || migrationRows != plan.SourceCatalog || stores != (plan.IsLegacyLocalMainSql ? 0 : 1) ||
                    parents.Values.Any(parent => !parent.Written) || journals != plan.JournalRows || calendars != plan.CalendarRows || contacts != plan.ContactRows || localMailAccounts != plan.MailAccountRows || localMailFolders != plan.MailFolderRows || localStructuredMessages != plan.MailMessageRows || localMailChildren != plan.MailChildRows || subscriptions != plan.MailSubscriptionRows || futureActivations!=plan.FutureRoutingActivationRows || futureWork!=plan.FutureRoutingWorkRows ||
                    mailRoots is not null && mailRoots.Values.Any(root => !root.Written)) throw InvalidPeerRestore();
                if(cleaningRows is not null)
                    await CompleteInertMailCleaningRestoreAsync(connection,transaction,plan,cleaningRows,requireCurrentTarget,cancellation).ConfigureAwait(false);
                if(futureActivations!=0 || futureWork!=0)
                { _=await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false); }
                if (historicalHeaders is not null)
                {
                    if (durable is null || historicalHeaders.SessionItem < 0 || historicalHeaders.IntervalItem < 0) throw InvalidPeerRestore();
                    await ImportSupportedHistoricalHeadersAsync(connection,transaction,plan,historicalHeaders,requireCurrentTarget,cancellation).ConfigureAwait(false);
                    await RecordSupportedRestoreItemAsync(connection,transaction,durable,historicalHeaders.SessionItem,
                        plan.HistoricalSessionRows == 0 ? "ValidatedEmpty" : "Imported",cancellation).ConfigureAwait(false);
                    await RecordSupportedRestoreItemAsync(connection,transaction,durable,historicalHeaders.IntervalItem,
                        plan.HistoricalIntervalRows == 0 ? "ValidatedEmpty" : "Imported",cancellation).ConfigureAwait(false);
                }
                // Imported history advances only this fresh namespace; old
                // Journal references and provider replay keys are never remapped.
                if (!plan.IsLegacyLocalMainSql)
                    await AdvancePeerStoreAsync(connection, transaction, target, cancellation).ConfigureAwait(false);
                if (durable is not null)
                    await CommitSupportedRestoreAttemptAsync(connection,transaction,durable,requireCurrentTarget,cancellation).ConfigureAwait(false);
                return new SupportedRestorePeerImportObservation(plan.SourceEpoch, epoch, target.StoreNamespace,
                    accounts, conversations, messages) { ValidatedSourceCatalog = plan.SourceCatalog, ValidatedMigrationRows = migrationRows,
                        InertHistoricalHeaderSessions = historicalHeaders?.Sessions.Count ?? 0, InertHistoricalHeaderRecords = historicalHeaders?.Records.Count ?? 0,
                        JournalEntries = journals, LocalCalendarRoots = calendars, LocalContacts = contacts, LocalMailAccounts = localMailAccounts, LocalMailFolders = localMailFolders, LocalStructuredMailMessages = localStructuredMessages, SavedMailSubscriptions = subscriptions, InertMailingListGroups = cleaningRows?.ParentRows??0,
                        InertMailingListMembers = cleaningRows?.MemberRows??0, InertMailingListBatches = cleaningRows?.BatchRows??0, DurableAttemptId = durable?.AttemptId, AuthenticatedItemsObserved = durable?.ItemsRecorded ?? 0,
                        ActualQuarantinedItems = durable?.QuarantinesPublished ?? 0, ActualLifetimeMappings = durable?.MappingsRecorded ?? 0 };
            }, token, connection =>
                { if (plan.MailAccountRows != 0 || plan.MailFolderRows != 0 || plan.MailMessageRows != 0)
                    ConfigureMailRestoreForeignKeys(connection, ownedConnection, requireCurrentTarget, token); },
                static (result, failures) => new SupportedRestorePeerImportAcknowledgedCleanupException(result, new AggregateException(failures)),
                static failure => new SupportedRestorePeerImportCommitUncertainException(failure),
                "The genuine fresh restore target identity is unavailable.", ownedConnection, ownedLifecycle, retainKnownCommit, mailOutcome).ConfigureAwait(false);
        }
        finally { mailOutcome?.Dispose(); parents.Clear(); mailRoots?.Clear(); historicalHeaders?.Clear(); }
    }
    private static void RequireMigrationRestoreRow(ProfileTransferSqlArchiveRow row,
        ProfileTransferCaptureTableObservation table, int sourceCatalog, bool[] seen)
    {
        var policy = ProfileTransferSqlCarrierPolicy.Specification("schema_migrations", sourceCatalog);
        if (row.TableName != policy.Name || row.SourceCatalog != sourceCatalog || row.SourceSchemaSha256 != table.SchemaSha256 ||
            row.SourceSchemaSha256 != policy.SchemaSha256 || row.SourceRowId.HasValue != table.HasRowId ||
            row.Fields.Count != 2 || seen.Length != sourceCatalog) throw InvalidPeerRestore();
        for (var field = 0; field < row.Fields.Count; field++)
            if (row.Fields[field].Name != policy.Columns[field].Name ||
                row.Fields[field].Value.Disposition != ProfileTransferSqlDisposition.TextObservation) throw InvalidPeerRestore();
        var id = MigrationRestoreText(row, "id", table.Encoding);
        _ = MigrationRestoreText(row, "applied_at_utc", table.Encoding);
        var index = -1;
        for (var ordinal = 0; ordinal < sourceCatalog; ordinal++)
            if (SqliteSchema.Migrations[ordinal].Id == id) { index = ordinal; break; }
        if (index < 0 || seen[index]) throw InvalidPeerRestore();
        seen[index] = true; // Historical source evidence; target receipts stay intact.
    }
    private static string MigrationRestoreText(ProfileTransferSqlArchiveRow row, string name,
        ProfileLogicalSqlTextEncoding encoding)
    {
        var text = PeerRestoreText(row, name);
        if (encoding is not (ProfileLogicalSqlTextEncoding.Utf8 or ProfileLogicalSqlTextEncoding.Utf16LittleEndian or
            ProfileLogicalSqlTextEncoding.Utf16BigEndian)) throw InvalidPeerRestore();
        var unit = encoding == ProfileLogicalSqlTextEncoding.Utf8 ? 1 : 2;
        var bytes = unit == 1 ? Encoding.UTF8.GetByteCount(text) : checked(text.Length * 2);
        if (text.Length == 0 || bytes > 128 * unit || text.IndexOf('\0') >= 0) throw InvalidPeerRestore();
        return text;
    }
    private static InvalidDataException InvalidPeerRestore() => new("The original peer history cannot be imported by this retained fresh target.");
    private static void RequirePeerRestoreRow(ProfileTransferSqlArchiveRow row,
        ProfileTransferCapturePeerMembershipWitness witness, ProfileTransferSqlTablePolicy policy)
    {
        if (row.TableName != policy.Name || row.SourceSchemaSha256 != policy.SchemaSha256 || row.SourceCatalog != witness.SourceCatalog ||
            row.SourcePageOrdinal != witness.PageOrdinal || row.SourceRowOrdinal != witness.RowOrdinal || row.SourceRowId != witness.SourceRowId ||
            row.Fields.Count != policy.Columns.Count) throw InvalidPeerRestore();
        for (var index = 0; index < row.Fields.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name || row.Fields[index].Value.Disposition != policy.Columns[index].Disposition)
                throw InvalidPeerRestore();
        if (witness.Kind != ProfileTransferCapturePeerKind.Store)
        {
            if (PeerRestoreText(row, "id") != witness.OriginalId ||
                (PeerRestoreField(row, "removed_at_utc").Kind != ProfileTransferSqlValueKind.Null) != witness.Removed)
                throw InvalidPeerRestore();
            if (witness.Kind is ProfileTransferCapturePeerKind.Conversation or ProfileTransferCapturePeerKind.Message)
                if (PeerRestoreText(row, witness.Kind == ProfileTransferCapturePeerKind.Conversation ? "account_id" : "conversation_id") != witness.ParentId)
                    throw InvalidPeerRestore();
        }
        _ = PeerRestoreInteger(row, "revision", 0, long.MaxValue - 1);
    }
    private static ProfileTransferSqlValue PeerRestoreField(ProfileTransferSqlArchiveRow row, string name) =>
        row.Fields.Single(field => field.Name == name).Value;
    private static string PeerRestoreText(ProfileTransferSqlArchiveRow row, string name)
    {
        var value = PeerRestoreField(row, name);
        return value.Kind == ProfileTransferSqlValueKind.Text && value.Text is { } text ? text : throw InvalidPeerRestore();
    }
    private static long PeerRestoreInteger(ProfileTransferSqlArchiveRow row, string name, long minimum, long maximum)
    {
        var value = PeerRestoreField(row, name);
        return value.Kind == ProfileTransferSqlValueKind.Integer && value.NumberBits >= minimum && value.NumberBits <= maximum
            ? value.NumberBits : throw InvalidPeerRestore();
    }
    private static object? PeerRestoreScalar(ProfileTransferSqlArchiveRow row, int index, string name)
    {
        var value = row.Fields[index].Value;
        if (value.Kind == ProfileTransferSqlValueKind.Null)
        {
            if (name != "removed_at_utc") throw InvalidPeerRestore();
            return null;
        }
        if (value.Kind == ProfileTransferSqlValueKind.Integer) return value.NumberBits;
        if (value.Kind != ProfileTransferSqlValueKind.Text || value.Text is not { } text) throw InvalidPeerRestore();
        if (name.EndsWith("_at_utc", StringComparison.Ordinal) && (text.Length != 33 || FormatInstant(ParseInstant(text)) != text))
            throw InvalidPeerRestore();
        return text;
    }
}
