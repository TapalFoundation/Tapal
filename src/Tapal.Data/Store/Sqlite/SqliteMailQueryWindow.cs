using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IMailQueryWindowService
{
    private const int MailWindowChunkSize = 500;
    public const int MaximumMailWindowRawDepth = 50_000;
    private const int MaximumMailWindowSearchAccountIds = 1_024;
    private const int MaximumMailWindowIncludedMessageIds = 50_000;
    private const int MaximumMailWindowIdentifierCharacters = 4_000_000;

    public async Task<MailQueryWindowResult> ReadMailWindowAsync(
        MailQueryWindowRequest request, CancellationToken cancellationToken) =>
        (await ReadMailWindowCoreAsync(request, null, cancellationToken)).Window;

    private async Task<(MailQueryWindowResult Window, OriginalMailingListCleaningCohort? Cleaning,
        OriginalMailingListCleaningRoutes? Routes)>
        ReadMailWindowCoreAsync(MailQueryWindowRequest request,
            OriginalMailingListCleaningScope? cleaningScope, CancellationToken cancellationToken,
            OriginalCleaningOutputAdmission? cleaningOutput = null, string? cleaningDestinationFolderId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Scope is SearchMailQueryWindowScope { Query: { } readStateQuery })
        {
            _ = MailSearchQuery.ResolveReadState(readStateQuery.UnreadOnly, readStateQuery.ReadOnly);
            _ = MailSearchImportancePolicy.Resolve(readStateQuery.Importance);
        }
        if (request.TargetRawDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "A mail window needs a positive raw depth.");
        if (request.TargetRawDepth > MaximumMailWindowRawDepth)
            return (HoldMailWindow($"A mailbox refresh can restore at most {MaximumMailWindowRawDepth:N0} raw rows at once. The current loaded depth exceeds that limit; narrow the view or review a bounded continuation."), null, null);
        if (request.Scope is SearchMailQueryWindowScope { Query: { } searchQuery } &&
            ExceedsMailWindowSearchBudget(searchQuery))
            return (HoldMailWindow("The selected search has too many account or reminder IDs, or too much identifier text, for one bounded mailbox refresh."), null, null);

        // Search account/reminder collections can be backed by mutable UI lists.
        // Freeze the entire route before the first await.
        var scope = CaptureMailWindowScope(request.Scope);
        if (scope is SearchMailQueryWindowScope capturedSearch &&
            ExceedsMailWindowSearchBudget(capturedSearch.Query))
            return (HoldMailWindow("The selected search exceeded the bounded mailbox refresh scope while it was captured."), null, null);
        cancellationToken.ThrowIfCancellationRequested();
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
                if (scope is SearchMailQueryWindowScope searchScope)
                    await PrepareIncludedMessageIdsAsync(connection, searchScope.Query.IncludedMessageIds, cancellationToken);

                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    if (cleaningScope is not null && cleaningDestinationFolderId is not null)
                    {
                        var routes = await ReadOriginalCleaningRoutesInSnapshotAsync(connection, transaction,
                            cleaningScope, cleaningDestinationFolderId, cleaningOutput!, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        return (new MailQueryWindowResult([], 0, 0, false,
                            MailQueryWindowStatus.Held, "Use the explicit bounded cleaning routes."), null, routes);
                    }
                    if (cleaningScope is not null)
                    {
                        var cohort = await ReadOriginalCleaningCohortInSnapshotAsync(
                            connection, transaction, cleaningScope, cleaningOutput!, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        return (new MailQueryWindowResult([], 0, 0, false,
                            MailQueryWindowStatus.Held, "Use the explicit complete cleaning cohort."), cohort, null);
                    }
                    var holdReason = await FindMailWindowScopeHoldAsync(connection, transaction, scope, cancellationToken);
                    if (holdReason is not null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return (HoldMailWindow(holdReason), null, null);
                    }

                    var relation = BuildMailWindowRelation(scope);
                    var vipFilter = scope is SearchMailQueryWindowScope vipSearch && vipSearch.Query.VipContactsOnly;
                    VipContactRead? vipRead = null;
                    if (vipFilter || scope.InboxMode == InboxPresentationMode.Focus)
                    {
                        vipRead = await PrepareVipContactReadAsync(connection, transaction,
                            BuildMailWindowRelation(scope, omitVipFilter: true), cancellationToken);
                        if (vipRead.HoldReason is { } vipHold)
                        {
                            await transaction.CommitAsync(cancellationToken);
                            return (HoldMailWindow(vipHold), null, null);
                        }
                    }
                    var sql = BuildMailWindowSql(scope, relation, vipRead);
                    if (vipFilter && vipRead is { IsEmpty: true })
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return (new MailQueryWindowResult([], 0, 0, false,
                            MailQueryWindowStatus.CompletePrefix, HoldReason: null), null, null);
                    }
                    var countCommand = CreateCommand(connection, sql.CountSql, transaction);
                    await using var profilePhysical4 = RetainProfileSqlResource(countCommand);
                    try
                    {
                        BindMailWindowParameters(countCommand, sql.Parameters);
                        object? countResult;
                        try { countResult = await countCommand.ExecuteScalarAsync(cancellationToken); }
                        catch { vipRead?.ThrowIfFailed(); throw; }
                        vipRead?.ThrowIfFailed();
                        var total = Convert.ToInt64(countResult,
                            System.Globalization.CultureInfo.InvariantCulture);
                        if (total < 0)
                            throw new InvalidDataException("The mail window count is invalid.");

                        var expectedCount = (int)Math.Min(total, request.TargetRawDepth);
                        var summaries = new List<MailMessageSummary>();
                        var seenIds = new HashSet<string>(StringComparer.Ordinal);
                        while (summaries.Count < expectedCount)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var chunkSize = Math.Min(MailWindowChunkSize, expectedCount - summaries.Count);
                            var pageCommand = CreateCommand(connection, sql.PageSql, transaction);
                            await using var profilePhysical5 = RetainProfileSqlResource(pageCommand);
                            try
                            {
                                BindMailWindowParameters(pageCommand, sql.PageParameters);
                                AddParameter(pageCommand, "$limit", chunkSize);
                                AddParameter(pageCommand, "$offset", summaries.Count);
                                var chunk = await ReadSummariesAsync(pageCommand, cancellationToken, vipRead, sql.HasFocusProjection);
                                if (chunk.Count != chunkSize || chunk.Any(message => !seenIds.Add(message.Id)))
                                {
                                    await transaction.CommitAsync(cancellationToken);
                                    return (HoldMailWindow("The mailbox prefix could not be read completely from one snapshot."), null, null);
                                }

                                summaries.AddRange(chunk);

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        await transaction.CommitAsync(cancellationToken);
                        return (new MailQueryWindowResult(
                            summaries,
                            summaries.Count,
                            total,
                            summaries.Count < total,
                            MailQueryWindowStatus.CompletePrefix,
                            HoldReason: null), null, null);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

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

    private static MailQueryWindowScope CaptureMailWindowScope(MailQueryWindowScope? scope) => scope switch
    {
        UnifiedInboxMailQueryWindowScope unified => new UnifiedInboxMailQueryWindowScope
        {
            InboxMode = unified.InboxMode,
            GroupedDimension = unified.GroupedDimension
        },
        FolderMailQueryWindowScope folder when
            !string.IsNullOrWhiteSpace(folder.AccountId) && !string.IsNullOrWhiteSpace(folder.FolderId) =>
            new FolderMailQueryWindowScope(folder.AccountId, folder.FolderId)
            {
                InboxMode = folder.InboxMode,
                GroupedDimension = folder.GroupedDimension
            },
        SearchMailQueryWindowScope search when search.Query is not null && search.Query.AccountIds is not null =>
            new SearchMailQueryWindowScope(search.Query with
            {
                AccountIds = search.Query.AccountIds.ToArray(),
                IncludedMessageIds = search.Query.IncludedMessageIds?.ToArray(),
                SpecialFolderAccountPolicies = search.Query.SpecialFolderAccountPolicies?.ToArray()
            })
            {
                InboxMode = search.InboxMode,
                GroupedDimension = search.GroupedDimension
            },
        _ => throw new ArgumentException("The mail window route is missing or invalid.", nameof(scope))
    };

    private static bool ExceedsMailWindowSearchBudget(MailSearchQuery query)
    {
        if (query.AccountIds?.Count > MaximumMailWindowSearchAccountIds ||
            query.IncludedMessageIds?.Count > MaximumMailWindowIncludedMessageIds ||
            query.SpecialFolderAccountPolicies?.Count > MaximumMailWindowSearchAccountIds)
            return true;

        long characters = 0;
        if (query.AccountIds is not null)
        {
            foreach (var id in query.AccountIds)
            {
                characters += id?.Length ?? 0;
                if (characters > MaximumMailWindowIdentifierCharacters)
                    return true;
            }
        }

        if (query.IncludedMessageIds is not null)
        {
            foreach (var id in query.IncludedMessageIds)
            {
                characters += id?.Length ?? 0;
                if (characters > MaximumMailWindowIdentifierCharacters)
                    return true;
            }
        }

        if (query.SpecialFolderAccountPolicies is not null)
        {
            foreach (var policy in query.SpecialFolderAccountPolicies)
            {
                characters += policy?.AccountId?.Length ?? 0;
                characters += policy?.LocalGeneration?.Length ?? 0;
                characters += policy?.AccountIncarnationId?.Length ?? 0;
                if (characters > MaximumMailWindowIdentifierCharacters)
                    return true;
            }
        }

        return false;
    }

    private static async Task<string?> FindMailWindowScopeHoldAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailQueryWindowScope scope,
        CancellationToken cancellationToken)
    {
        if (scope is UnifiedInboxMailQueryWindowScope)
            return null;

        if (scope is FolderMailQueryWindowScope folder)
        {
            var owner = await ReadMailWindowScopeOwnerAsync(connection, transaction,
                "SELECT account_id FROM folders WHERE id = $id;", folder.FolderId, cancellationToken);
            var accountExists = await ScalarAsync<long>(connection,
                "SELECT EXISTS(SELECT 1 FROM accounts WHERE id = $id);",
                cancellationToken, transaction, ("$id", folder.AccountId)) == 1;
            return accountExists && string.Equals(owner, folder.AccountId, StringComparison.Ordinal)
                ? null
                : "The selected account/folder is no longer available together.";
        }

        var query = ((SearchMailQueryWindowScope)scope).Query;
        if (query.SpecialFolderAccountPolicies is { } expectedPolicies)
        {
            if (query.AllMailSpecialFolders is not null ||
                !string.IsNullOrWhiteSpace(query.FolderId) ||
                query.FolderKind is not (null or WellKnownFolder.Sent or WellKnownFolder.Drafts) ||
                query.AccountIds.Count > 1 || expectedPolicies.Count > MaximumMailWindowSearchAccountIds ||
                expectedPolicies.Any(policy => policy is null || policy.Policy is null ||
                    string.IsNullOrWhiteSpace(policy.AccountId)))
                return "The special-folder account policy scope is invalid; review the selected account.";
            var selectedId = query.AccountIds.Count == 1 ? query.AccountIds[0] : null;
            var currentPolicies = await ReadSpecialFolderPoliciesCoreAsync(
                connection, transaction, selectedId, cancellationToken);
            if (currentPolicies.Count != expectedPolicies.Count ||
                !currentPolicies.Zip(expectedPolicies).All(pair =>
                    string.Equals(pair.First.AccountId, pair.Second.AccountId, StringComparison.Ordinal) &&
                    string.Equals(pair.First.LocalGeneration, pair.Second.LocalGeneration, StringComparison.Ordinal) &&
                    pair.First.ProviderKind == pair.Second.ProviderKind &&
                    string.Equals(pair.First.AccountIncarnationId,
                        pair.Second.AccountIncarnationId, StringComparison.Ordinal)))
                return "The selected account roster or local lifetime changed; open this folder again.";
        }
        ValidateExpectedSearchAccountIncarnation(query);
        if (query.ExpectedAccountIncarnationId is { } expected &&
            await ScalarAsync<long>(connection,
                "SELECT EXISTS(SELECT 1 FROM accounts WHERE id = $id AND account_incarnation_id = $incarnation);",
                cancellationToken, transaction, ("$id", query.AccountIds[0]), ("$incarnation", expected)) != 1)
            return "The saved local account was removed or replaced. Review its account scope before searching.";
        var accountIds = new HashSet<string>(query.AccountIds, StringComparer.Ordinal);
        foreach (var accountId in accountIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(accountId) ||
                await ScalarAsync<long>(connection,
                    "SELECT EXISTS(SELECT 1 FROM accounts WHERE id = $id);",
                    cancellationToken, transaction, ("$id", accountId)) != 1)
                return "A selected search account is no longer available.";
        }

        string? folderOwner = null;
        if (!string.IsNullOrWhiteSpace(query.FolderId))
        {
            folderOwner = await ReadMailWindowScopeOwnerAsync(connection, transaction,
                "SELECT account_id FROM folders WHERE id = $id;", query.FolderId, cancellationToken);
            if (folderOwner is null || (accountIds.Count > 0 && !accountIds.Contains(folderOwner)))
                return "The selected search folder is no longer available in the account scope.";
            if (query.FolderKind is { } folderKind &&
                await ScalarAsync<long>(connection,
                    "SELECT EXISTS(SELECT 1 FROM folders WHERE id = $id AND kind = $kind);",
                    cancellationToken, transaction,
                    ("$id", query.FolderId), ("$kind", folderKind.ToString())) != 1)
                return "The selected search folder kind has changed.";
        }

        if (!string.IsNullOrWhiteSpace(query.LabelId))
        {
            var labelOwner = await ReadMailWindowScopeOwnerAsync(connection, transaction,
                "SELECT account_id FROM labels WHERE id = $id;", query.LabelId, cancellationToken);
            if (labelOwner is null ||
                (accountIds.Count > 0 && !accountIds.Contains(labelOwner)) ||
                (folderOwner is not null && !string.Equals(folderOwner, labelOwner, StringComparison.Ordinal)))
                return "The selected search label is no longer available in the account/folder scope.";
        }

        return null;
    }

    private static void ValidateExpectedSearchAccountIncarnation(MailSearchQuery query)
    {
        if (query.ExpectedAccountIncarnationId is not { } expected) return;
        if (query.AccountIds is not { Count: 1 } || string.IsNullOrWhiteSpace(query.AccountIds[0]) ||
            !Guid.TryParseExact(expected, "N", out var incarnation) || incarnation == Guid.Empty ||
            !string.Equals(incarnation.ToString("N"), expected, StringComparison.Ordinal))
            throw new ArgumentException("A local account-bound search needs one exact account incarnation.", nameof(query));
    }

    private static async Task<string?> ReadMailWindowScopeOwnerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string id,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, sql, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", id);
            return await command.ExecuteScalarAsync(cancellationToken) as string;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private MailSqlRelation BuildMailSearchRelation(MailSearchQuery query)
    {
        var (fromClause, whereClause, parameters) = BuildSearchSql(query, options.EnableFullTextSearch);
        return new(fromClause, whereClause, parameters);
    }

    private MailSqlRelation BuildMailWindowRelation(MailQueryWindowScope scope, bool omitVipFilter = false) => scope switch
    {
        UnifiedInboxMailQueryWindowScope => new(
            "FROM messages m JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id",
            "WHERE f.kind = 'Inbox' AND " + ExcludeLegacySampleMessageSql,
            []),
        FolderMailQueryWindowScope folder => new(
            "FROM messages m",
            "WHERE m.account_id = $accountId AND m.folder_id = $folderId " +
            "AND EXISTS(SELECT 1 FROM folders f WHERE f.id = m.folder_id AND f.account_id = m.account_id) AND " + ExcludeLegacySampleMessageSql,
            [new SqlParameter("$accountId", folder.AccountId), new SqlParameter("$folderId", folder.FolderId)]),
        SearchMailQueryWindowScope search => BuildMailSearchRelation(omitVipFilter
            ? search.Query with { VipContactsOnly = false } : search.Query),
        _ => throw new ArgumentException("The mail window relation is unavailable.", nameof(scope))
    };

    private MailWindowSql BuildMailWindowSql(MailQueryWindowScope scope,
        MailSqlRelation relation, VipContactRead? vipRead)
    {
        var focus = scope.InboxMode == InboxPresentationMode.Focus;
        if (focus && vipRead is null)
            throw new InvalidOperationException("Focus requires its complete local contact observation.");
        // One projected rank supplies both ORDER BY and the actual row reason.
        // Empty contact matching is no-boost, never a reason to omit Focus rows.
        var vipMatch = vipRead is { IsEmpty: false } ? VipContactMatchSql : "0";
        var focusRank = $"CASE WHEN m.is_flagged = 1 THEN {(int)FocusQueryRank.Flagged} " +
            $"WHEN {vipMatch} = 1 THEN {(int)FocusQueryRank.VipContact} " +
            $"WHEN m.is_read = 0 THEN {(int)FocusQueryRank.Unread} ELSE {(int)FocusQueryRank.Other} END";
        var orderBy = scope.InboxMode switch
        {
            InboxPresentationMode.Classic => "m.date_utc DESC, m.id",
            InboxPresentationMode.Focus => "focus_rank, m.date_utc DESC, m.id",
            InboxPresentationMode.Grouped when scope.GroupedDimension == InboxGroupingDimension.Category =>
                $"CASE {CurrentGmailCategoryProjectionSql} " +
                "WHEN 'CATEGORY_PERSONAL' THEN 0 " +
                "WHEN 'CATEGORY_SOCIAL' THEN 1 " +
                "WHEN 'CATEGORY_PROMOTIONS' THEN 2 " +
                "WHEN 'CATEGORY_UPDATES' THEN 3 " +
                "WHEN 'CATEGORY_FORUMS' THEN 4 " +
                "ELSE 5 END, m.date_utc DESC, m.id",
            InboxPresentationMode.Grouped when scope.GroupedDimension == InboxGroupingDimension.MailingList =>
                "CASE WHEN (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id) IS NULL THEN 1 ELSE 0 END, " +
                "LOWER(COALESCE((SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id), '')) COLLATE NOCASE, " +
                "m.date_utc DESC, m.id",
            InboxPresentationMode.Grouped => "LOWER(TRIM(m.from_address)) COLLATE NOCASE, m.date_utc DESC, m.id",
            _ => throw new ArgumentOutOfRangeException(nameof(scope), "Unknown inbox presentation mode.")
        };
        var pageParameters = focus && vipRead is { IsEmpty: false }
            ? WithVipSenderLimit(relation.Parameters) : relation.Parameters;
        var rankProjection = focus ? ", " + focusRank + " AS focus_rank" : string.Empty;
        return new MailWindowSql(
            $"SELECT COUNT(*) {relation.FromClause} {relation.WhereClause};",
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id, m.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id = m.id),
                   (SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id = m.id),
                   {CurrentGmailCategoryProjectionSql},
                   {CurrentRecordedMimeImportanceProjectionSql}{rankProjection}
            {relation.FromClause}
            {relation.WhereClause}
            ORDER BY {orderBy}
            LIMIT $limit OFFSET $offset;
            """,
            relation.Parameters, pageParameters, focus);
    }

    private static void BindMailWindowParameters(SqliteCommand command, IReadOnlyList<SqlParameter> parameters)
    {
        foreach (var parameter in parameters)
            AddParameter(command, parameter.Name, parameter.Value);
    }

    private static MailQueryWindowResult HoldMailWindow(string reason) =>
        new([], 0, 0, false, MailQueryWindowStatus.Held, reason);

    private sealed record MailWindowSql(
        string CountSql,
        string PageSql,
        IReadOnlyList<SqlParameter> Parameters,
        IReadOnlyList<SqlParameter> PageParameters,
        bool HasFocusProjection);
}
