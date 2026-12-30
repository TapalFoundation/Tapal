using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IPop3MaildropScopeStore
{
    public Task<Pop3ScopeStateSnapshot> ReadPop3ScopeStateAsync(string accountId, CancellationToken ct)
    {
        ValidatePop3ScopeAccount(accountId);
        ct.ThrowIfCancellationRequested();
        return ReadPop3ScopeStateCoreAsync(accountId, ct);
    }

    public Task<Pop3ScopeRecord?> ReadPop3ScopeAsync(string accountId, string scopeToken, CancellationToken ct)
    {
        ValidatePop3ScopeAccount(accountId);
        ValidatePop3ScopeToken(scopeToken);
        ct.ThrowIfCancellationRequested();
        return ReadPop3ScopeCoreAsync(accountId, scopeToken, ct);
    }

    public Task<Pop3ScopeEnrollmentResult> EnrollPop3ScopeAsync(Pop3ScopeEnrollmentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePop3ScopeAccount(request.AccountId);
        ValidatePop3ScopeToken(request.NewScopeToken);
        if (request.ExpectedPredecessorScopeToken is { } predecessor) ValidatePop3ScopeToken(predecessor);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.ExpectedAccountLifecycleVersion);
        ValidatePop3Descriptor(request.Descriptor);
        ct.ThrowIfCancellationRequested();
        // All strings/scalars are immutable. Copy both records before any await.
        var captured = request with { Descriptor = request.Descriptor with { } };
        return EnrollPop3ScopeCoreAsync(captured, ct);
    }

    public Task<Pop3ScopeRetirementResult> RetirePop3ScopeAsync(Pop3ScopeRetirementRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePop3ScopeAccount(request.AccountId);
        ValidatePop3ScopeToken(request.ScopeToken);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.ExpectedAccountLifecycleVersion);
        ct.ThrowIfCancellationRequested();
        return RetirePop3ScopeCoreAsync(request with { }, ct);
    }

    private async Task<Pop3ScopeStateSnapshot> ReadPop3ScopeStateCoreAsync(string accountId, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    var result = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, accountId, encoding, ct);
                    await transaction.CommitAsync(ct);
                    return result;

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

    private async Task<Pop3ScopeRecord?> ReadPop3ScopeCoreAsync(string accountId, string scopeToken, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical4 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical6 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    var result = await ReadPop3ScopeRecordAsync(connection, transaction, accountId, scopeToken, encoding, ct);
                    if (result is not null)
                    {
                        var current = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, accountId, encoding, ct);
                        RequirePop3ScopeHistoryConsistency(result, current);
                    }
                    await transaction.CommitAsync(ct);
                    return result;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<Pop3ScopeEnrollmentResult> EnrollPop3ScopeCoreAsync(Pop3ScopeEnrollmentRequest request, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical7 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical7.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical8 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical9 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    var result = await EnrollPop3ScopeInTransactionAsync(connection, transaction, request, encoding, ct);
                    // No success is returned until commit is acknowledged. On an exception,
                    // the caller must observe/retry the same token and exact request.
                    await transaction.CommitAsync(ct);
                    return result;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<Pop3ScopeEnrollmentResult> EnrollPop3ScopeInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, Pop3ScopeEnrollmentRequest request,
        Encoding encoding, CancellationToken ct)
    {
        var exists = await ScalarAsync<long>(connection,
            "SELECT EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE scope_token = $token);",
            ct, transaction, ("$token", request.NewScopeToken)) != 0;
        // Exact account predicate prevents a collision from revealing another
        // account's private endpoint/principal/history.
        var retained = exists ? await ReadPop3ScopeRecordAsync(connection, transaction,
            request.AccountId, request.NewScopeToken, encoding, ct) : null;
        var current = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, request.AccountId, encoding, ct);
        if (exists)
        {
            if (retained is null || !MatchesPop3Enrollment(retained, request))
                return new(Pop3ScopeEnrollmentKind.RequestMismatch, null, current);
            RequirePop3ScopeHistoryConsistency(retained, current);
            return new(retained.State == Pop3ScopeState.Active ? Pop3ScopeEnrollmentKind.RecordedActive
                : Pop3ScopeEnrollmentKind.RecordedRetired, retained, current);
        }
        if (current.AccountState != Pop3ScopeAccountState.Eligible)
            return new(Pop3ScopeEnrollmentKind.AccountUnavailable, null, current);
        if (current.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion)
            return new(Pop3ScopeEnrollmentKind.LifecycleChanged, null, current);
        if (!string.Equals(current.LatestScope?.ScopeToken, request.ExpectedPredecessorScopeToken, StringComparison.Ordinal))
            return new(Pop3ScopeEnrollmentKind.PredecessorChanged, null, current);
        if (current.LatestScope?.State == Pop3ScopeState.Active)
            return new(Pop3ScopeEnrollmentKind.ActiveScopePresent, null, current);

        var enrolledAt = DateTimeOffset.UtcNow;
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO pop3_maildrop_scopes
              (scope_token, account_id, account_lifecycle_version, predecessor_scope_token,
               host, port, security, auth_kind, principal, enrolled_at_utc, state, retired_at_utc, retirement_reason)
            VALUES ($token, $account, $version, $predecessor,
                    $host, $port, $security, $auth, $principal, $enrolled, 'Active', NULL, NULL);
            """, ct, transaction, ("$token", request.NewScopeToken), ("$account", request.AccountId),
            ("$version", request.ExpectedAccountLifecycleVersion), ("$predecessor", request.ExpectedPredecessorScopeToken),
            ("$host", request.Descriptor.Host), ("$port", request.Descriptor.Port),
            ("$security", (int)request.Descriptor.Security), ("$auth", (int)request.Descriptor.AuthenticationKind),
            ("$principal", request.Descriptor.Principal), ("$enrolled", FormatInstant(enrolledAt)));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw InvalidPop3ScopeState();
        // The schema's AFTER INSERT advances the retained head atomically.
        current = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, request.AccountId, encoding, ct);
        if (current.LatestScope is not { State: Pop3ScopeState.Active } created ||
            !MatchesPop3Enrollment(created, request) || !created.EnrolledAtUtc.EqualsExact(enrolledAt))
            throw InvalidPop3ScopeState();
        return new(Pop3ScopeEnrollmentKind.Enrolled, created, current);
    }

    private async Task<Pop3ScopeRetirementResult> RetirePop3ScopeCoreAsync(Pop3ScopeRetirementRequest request, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical10 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical10.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical11 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical12 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    var result = await RetirePop3ScopeInTransactionAsync(connection, transaction, request, encoding, ct);
                    await transaction.CommitAsync(ct);
                    return result;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<Pop3ScopeRetirementResult> RetirePop3ScopeInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, Pop3ScopeRetirementRequest request,
        Encoding encoding, CancellationToken ct)
    {
        var scope = await ReadPop3ScopeRecordAsync(connection, transaction, request.AccountId, request.ScopeToken, encoding, ct);
        if (scope is null) return new(Pop3ScopeRetirementKind.Unknown, null);
        if (scope.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion)
            return new(Pop3ScopeRetirementKind.RequestMismatch, null);
        // Terminal retries remain terminal even after account deletion/recreation
        // or successor enrollment. No current-account eligibility is required.
        if (scope.State == Pop3ScopeState.Retired) return new(Pop3ScopeRetirementKind.AlreadyRetired, scope);
        var current = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, request.AccountId, encoding, ct);
        if (current.AccountState != Pop3ScopeAccountState.Eligible ||
            current.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion ||
            current.LatestScope?.ScopeToken != request.ScopeToken)
            return new(Pop3ScopeRetirementKind.StateConflict, null);
        var retiredAt = DateTimeOffset.UtcNow;
        await ExecuteNonQueryAsync(connection, """
            UPDATE pop3_maildrop_scopes SET state = 'Retired', retired_at_utc = $retired, retirement_reason = 'Explicit'
            WHERE scope_token = $token AND account_id = $account
              AND account_lifecycle_version = $version AND state = 'Active';
            """, ct, transaction, ("$retired", FormatInstant(retiredAt)), ("$token", request.ScopeToken),
            ("$account", request.AccountId), ("$version", request.ExpectedAccountLifecycleVersion));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw InvalidPop3ScopeState();
        var retired = await ReadPop3ScopeRecordAsync(connection, transaction, request.AccountId, request.ScopeToken, encoding, ct);
        if (retired is not { State: Pop3ScopeState.Retired, RetirementReason: Pop3ScopeRetirementReason.Explicit } ||
            retired.RetiredAtUtc is not { } actualRetiredAt || !actualRetiredAt.EqualsExact(retiredAt))
            throw InvalidPop3ScopeState();
        return new(Pop3ScopeRetirementKind.Retired, retired);
    }

    private static async Task<Pop3ScopeStateSnapshot> ReadPop3ScopeStateInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, Encoding encoding, CancellationToken ct)
    {
        var accountState = Pop3ScopeAccountState.Missing;
        {
            var command = CreateCommand(connection,
                $"SELECT {Pop3ScopeText("provider_kind", 256, 64)}, CASE WHEN typeof(is_enabled) = 'integer' THEN is_enabled ELSE NULL END, " +
                "typeof(id) FROM accounts WHERE id = $account;", transaction);
            await using var profilePhysical13 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$account", accountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical14 = RetainProfileSqlResource(reader);
                try
                {
                    if (await reader.ReadAsync(ct))
                    {
                        var providerText = ReadProviderFetchText(reader, 0, encoding);
                        if (reader.GetString(2) != "text" || reader.IsDBNull(1) || reader.GetInt64(1) is not (0 or 1) ||
                            !Enum.TryParse<MailProviderKind>(providerText, out var provider) || !Enum.IsDefined(provider) ||
                            provider.ToString() != providerText)
                            throw InvalidPop3ScopeState();
                        accountState = reader.GetInt64(1) == 0 ? Pop3ScopeAccountState.Disabled
                            : provider == MailProviderKind.Pop3 ? Pop3ScopeAccountState.Eligible : Pop3ScopeAccountState.OtherProvider;
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        long? version = null;
        string? head = null;
        {
            var command = CreateCommand(connection,
                "SELECT CASE WHEN typeof(lifecycle_version) = 'integer' THEN lifecycle_version ELSE NULL END, " +
                "CASE WHEN typeof(is_live) = 'integer' THEN is_live ELSE NULL END, " +
                $"{Pop3ScopeText("latest_scope_token", 128, 32)}, typeof(latest_scope_token), typeof(account_id) " +
                "FROM pop3_account_scope_anchors WHERE account_id = $account;", transaction);
            await using var profilePhysical15 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$account", accountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical16 = RetainProfileSqlResource(reader);
                try
                {
                    if (await reader.ReadAsync(ct))
                    {
                        if (reader.IsDBNull(0) || reader.GetInt64(0) <= 0 || reader.IsDBNull(1) ||
                            reader.GetInt64(1) is not (0 or 1) || reader.GetString(4) != "text") throw InvalidPop3ScopeState();
                        version = reader.GetInt64(0);
                        var live = reader.GetInt64(1) == 1;
                        if (live != (accountState != Pop3ScopeAccountState.Missing)) throw InvalidPop3ScopeState();
                        head = ReadProviderFetchText(reader, 2, encoding);
                        if (reader.GetString(3) != "null" && !IsProviderFetchToken(head)) throw InvalidPop3ScopeState();
                        if (reader.GetString(3) == "null" && head is not null) throw InvalidPop3ScopeState();
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (version is null && accountState != Pop3ScopeAccountState.Missing) throw InvalidPop3ScopeState();
        Pop3ScopeRecord? latest = null;
        if (head is not null)
        {
            latest = await ReadPop3ScopeRecordAsync(connection, transaction, accountId, head, encoding, ct);
            if (latest is null || version is null || latest.AccountLifecycleVersion > version ||
                (latest.State == Pop3ScopeState.Active && (latest.AccountLifecycleVersion != version ||
                    accountState != Pop3ScopeAccountState.Eligible))) throw InvalidPop3ScopeState();
        }
        // Query indexed existence rather than loading history. An absent anchor
        // or head must never cause old history to be silently re-bootstrapped.
        var inconsistentHistory = head is null
            ? await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE account_id = $account);
                """, ct, transaction, ("$account", accountId))
            : await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM pop3_maildrop_scopes INDEXED BY ix_pop3_scope_active_account WHERE account_id = $account
                  AND state = 'Active' AND scope_token IS NOT $head);
                """, ct, transaction, ("$account", accountId), ("$head", head));
        if (inconsistentHistory != 0)
            throw InvalidPop3ScopeState();
        return new(accountId, accountState, version, latest);
    }

    private static async Task<Pop3ScopeRecord?> ReadPop3ScopeRecordAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string scopeToken, Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection,
            $"SELECT {Pop3ScopeText("scope_token", 128, 32)}, {Pop3ScopeText("account_id")}, " +
            "CASE WHEN typeof(account_lifecycle_version) = 'integer' THEN account_lifecycle_version ELSE NULL END, " +
            $"{Pop3ScopeText("predecessor_scope_token", 128, 32)}, typeof(predecessor_scope_token), " +
            $"{Pop3ScopeText("host")}, CASE WHEN typeof(port) = 'integer' THEN port ELSE NULL END, " +
            "CASE WHEN typeof(security) = 'integer' THEN security ELSE NULL END, " +
            "CASE WHEN typeof(auth_kind) = 'integer' THEN auth_kind ELSE NULL END, " +
            $"{Pop3ScopeText("principal")}, {Pop3ScopeText("enrolled_at_utc", 256, 64)}, {Pop3ScopeText("state", 64, 16)}, " +
            $"{Pop3ScopeText("retired_at_utc", 256, 64)}, typeof(retired_at_utc), {Pop3ScopeText("retirement_reason", 128, 32)}, " +
            "typeof(retirement_reason) FROM pop3_maildrop_scopes WHERE scope_token = $token AND account_id = $account;", transaction);
        await using var profilePhysical17 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$token", scopeToken);
            AddParameter(command, "$account", accountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical18 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return null;
                var storedToken = ReadProviderFetchText(reader, 0, encoding);
                var storedAccount = ReadProviderFetchText(reader, 1, encoding);
                var predecessor = ReadProviderFetchText(reader, 3, encoding);
                var host = ReadProviderFetchText(reader, 5, encoding);
                var principal = ReadProviderFetchText(reader, 9, encoding);
                var enrolledText = ReadProviderFetchText(reader, 10, encoding);
                var stateText = ReadProviderFetchText(reader, 11, encoding);
                var retiredText = ReadProviderFetchText(reader, 12, encoding);
                var reasonText = ReadProviderFetchText(reader, 14, encoding);
                if (!IsProviderFetchToken(storedToken) || storedToken != scopeToken || storedAccount != accountId ||
                    !IsProviderFetchIdentity(storedAccount) || !IsProviderFetchIdentity(host) || !IsProviderFetchIdentity(principal) ||
                    reader.IsDBNull(2) || reader.GetInt64(2) <= 0 || reader.IsDBNull(6) || reader.GetInt64(6) is <= 0 or > 65535 ||
                    reader.IsDBNull(7) || reader.GetInt64(7) is < 0 or > 3 ||
                    reader.IsDBNull(8) || reader.GetInt64(8) is < 0 or > 2 ||
                    (reader.GetString(4) != "null" && !IsProviderFetchToken(predecessor)) || predecessor == scopeToken ||
                    !TryReadPop3ScopeInstant(enrolledText, out var enrolled) ||
                    !Enum.TryParse<Pop3ScopeState>(stateText, out var state) || !Enum.IsDefined(state) || state.ToString() != stateText)
                    throw InvalidPop3ScopeState();
                DateTimeOffset? retired = null;
                Pop3ScopeRetirementReason? reason = null;
                if (state == Pop3ScopeState.Active)
                {
                    if (reader.GetString(13) != "null" || reader.GetString(15) != "null") throw InvalidPop3ScopeState();
                }
                else
                {
                    if (!TryReadPop3ScopeInstant(retiredText, out var at) ||
                        !Enum.TryParse<Pop3ScopeRetirementReason>(reasonText, out var why) || !Enum.IsDefined(why) || why.ToString() != reasonText)
                        throw InvalidPop3ScopeState();
                    retired = at;
                    reason = why;
                }
                var descriptor = new Pop3MaildropDescriptor(host!, (int)reader.GetInt64(6),
                    (Pop3ScopeTransportSecurity)reader.GetInt64(7), (MailAuthenticationKind)reader.GetInt64(8), principal!);
                // Retirement may precede enrollment on a regressing wall clock. State,
                // immutable tokens and lifecycle versions, not clock ordering, authorize.
                return new(storedAccount!, reader.GetInt64(2), storedToken!, predecessor, descriptor, enrolled, state, retired, reason);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string Pop3ScopeText(string column, int maximumEncodedBytes = 16384, int maximumCharacters = 4096) =>
        $"CASE WHEN typeof({column}) = 'text' AND length({column}) BETWEEN 1 AND {maximumCharacters} " +
        $"AND length(CAST({column} AS BLOB)) BETWEEN 1 AND {maximumEncodedBytes} " +
        $"THEN CAST({column} AS BLOB) ELSE NULL END";

    private static bool TryReadPop3ScopeInstant(string? text, out DateTimeOffset value)
    {
        value = default;
        if (text is null || text.Length > 64) return false;
        if (DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out value) &&
            value.Offset == TimeSpan.Zero && value.ToString("O", CultureInfo.InvariantCulture) == text) return true;
        const string sqliteUtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        return DateTimeOffset.TryParseExact(text, sqliteUtcFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value) &&
            value.Offset == TimeSpan.Zero && value.ToString(sqliteUtcFormat, CultureInfo.InvariantCulture) == text;
    }

    private static bool MatchesPop3Enrollment(Pop3ScopeRecord scope, Pop3ScopeEnrollmentRequest request) =>
        scope.AccountId == request.AccountId && scope.AccountLifecycleVersion == request.ExpectedAccountLifecycleVersion &&
        scope.ScopeToken == request.NewScopeToken && scope.PredecessorScopeToken == request.ExpectedPredecessorScopeToken &&
        scope.Descriptor == request.Descriptor;

    private static void RequirePop3ScopeHistoryConsistency(Pop3ScopeRecord scope, Pop3ScopeStateSnapshot current)
    {
        if (current.AccountLifecycleVersion is not { } version || scope.AccountLifecycleVersion > version ||
            current.LatestScope is null || (scope.State == Pop3ScopeState.Active &&
                (current.LatestScope.ScopeToken != scope.ScopeToken || scope.AccountLifecycleVersion != version ||
                 current.AccountState != Pop3ScopeAccountState.Eligible))) throw InvalidPop3ScopeState();
    }

    private static void ValidatePop3ScopeAccount(string accountId)
    {
        if (!IsProviderFetchIdentity(accountId)) throw new ArgumentException("A bounded exact POP account ID is required.", nameof(accountId));
    }

    private static void ValidatePop3ScopeToken(string scopeToken)
    {
        if (!IsProviderFetchToken(scopeToken)) throw new ArgumentException("A POP scope token must contain 32 lowercase hexadecimal characters.", nameof(scopeToken));
    }

    private static void ValidatePop3Descriptor(Pop3MaildropDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!IsProviderFetchIdentity(descriptor.Host) || !IsProviderFetchIdentity(descriptor.Principal) ||
            descriptor.Port is <= 0 or > 65535 || !Enum.IsDefined(descriptor.Security) || !Enum.IsDefined(descriptor.AuthenticationKind))
            throw new ArgumentException("A bounded exact POP endpoint and principal are required.", nameof(descriptor));
    }

    private static InvalidDataException InvalidPop3ScopeState() =>
        new("The retained POP scope state is malformed; no source authority was granted or repaired.");
}
