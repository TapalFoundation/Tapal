using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

public sealed class ProviderIdentityRecoveryCaseTests
{
    private static readonly CancellationToken Token = CancellationToken.None;

    [Fact]
    public async Task Cancelled_move_marker_remains_visible_after_reopen_without_changing_state()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.AddMessageAsync("a", "cached", withIdentity: true, epoch: 10);
        var operation = new QueuedMailOperation(
            "move",
            MessageOperationKind.Move,
            "a",
            "cached",
            DateTimeOffset.UtcNow,
            ProviderNeutralMailOperationPayloads.Serialize(
                MessageOperationKind.Move,
                new MoveMailOperation(new RemoteMessageLocation("INBOX", "42", 10), "Archive")),
            0);
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(fixture.ConfigStore, fixture.Store, operation, Token);
        var now = DateTimeOffset.UtcNow;
        var claimed = Assert.Single(await fixture.Store.ClaimPendingOperationsAsync("a", 1, "owner", now,
            now.AddMinutes(5), Token));
        Assert.True(await fixture.Store.BeginClaimedProviderMoveAsync(claimed, "owner", new("INBOX", "42", 10),
            "Archive", now, Token));
        Assert.True(await fixture.Store.MarkClaimedOperationRequiresReviewAsync("move", "owner", "Mapping missing", now, Token));
        Assert.True(await fixture.Store.CancelOperationAsync("move", now, Token));
        fixture.Reopen();
        var before = await fixture.ReadStateAsync();

        var item = Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync("a", 20, Token));

        Assert.Equal("a", item.AccountId);
        Assert.Equal("Account a", item.AccountDisplayName);
        Assert.Equal("cached", item.MessageId);
        Assert.Equal("Subject cached", item.Subject);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10), item.Source);
        Assert.Equal("move", item.PendingOperationId);
        Assert.Equal("Archive", item.PendingDestinationPath);
        Assert.Equal("cancelled", item.PendingOperationStatus);
        Assert.Equal(0, item.OutstandingOperationCount);
        Assert.False(item.HasProcessingOperation);
        Assert.Equal(before, await fixture.ReadStateAsync());
    }

    [Fact]
    public async Task Marker_survives_missing_queue_and_missing_cached_message()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync("""
            INSERT INTO provider_message_locations VALUES('a','missing-cache','INBOX','42',10,'missing-operation','Archive');
            """);
        fixture.Reopen();
        var before = await fixture.ReadStateAsync();

        var item = Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, 20, Token));

        Assert.Equal("missing-cache", item.MessageId);
        Assert.Equal(string.Empty, item.Subject);
        Assert.Equal("missing-operation", item.PendingOperationId);
        Assert.Null(item.PendingOperationStatus);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10), item.Source);
        Assert.Equal(before, await fixture.ReadStateAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Cached_unknown_epoch_identity_is_listed_without_assigning_an_epoch(int? epoch)
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.AddMessageAsync("a", "unknown", withIdentity: true, epoch: epoch is null ? null : (uint)epoch);
        var before = await fixture.ReadStateAsync();

        var item = Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, 20, Token));

        Assert.Null(item.PendingOperationId);
        Assert.Equal(epoch is null ? null : (uint?)epoch, item.Source!.UidValidity);
        Assert.Equal(before, await fixture.ReadStateAsync());
    }

    [Fact]
    public async Task Legacy_cache_without_identity_is_visible_but_local_messages_and_resolved_identities_are_not()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.AddMessageAsync("a", "legacy");
        await fixture.AddMessageAsync("a", "resolved", withIdentity: true, epoch: 10);
        await fixture.AddMessageAsync("a", "local-only", providerId: null);
        var before = await fixture.ReadStateAsync();

        var item = Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, 20, Token));

        Assert.Equal("legacy", item.MessageId);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42"), item.Source);
        Assert.Null(item.PendingOperationId);
        Assert.Equal(before, await fixture.ReadStateAsync());
    }

    [Fact]
    public async Task Account_filter_and_queue_details_cannot_cross_account_or_provider_boundaries()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.AddMessageAsync("a", "one");
        await fixture.AddMessageAsync("b", "two");
        await fixture.AddMessageAsync("graph", "three");
        await fixture.ExecuteAsync("""
            INSERT INTO provider_message_locations VALUES('a','one','INBOX','42',10,'foreign-op','Archive');
            INSERT INTO provider_message_locations VALUES('graph','three','INBOX','42',NULL,'graph-op','Archive');
            INSERT INTO provider_message_locations VALUES('missing-account','orphan','INBOX','42',10,'orphan-op','Archive');
            INSERT INTO operation_queue(id,kind,account_id,message_id,created_at_utc,payload,attempt_count,status)
            VALUES('foreign-op','Move','b','one','2026-09-15T00:00:00.0000000+00:00','{}',0,'processing');
            """);

        var all = await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, 100, Token);
        Assert.Equal(new[] { "a", "b" }, all.Select(item => item.AccountId));
        var one = Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync("a", 20, Token));
        Assert.Null(one.PendingOperationStatus);
        Assert.Equal(0, one.OutstandingOperationCount);
        Assert.False(one.HasProcessingOperation);
        Assert.Equal("two", Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync("b", 20, Token)).MessageId);
        Assert.Empty(await fixture.Store.ListProviderIdentityRecoveryCasesAsync("graph", 20, Token));
        Assert.Empty(await fixture.Store.ListProviderIdentityRecoveryCasesAsync("missing-account", 20, Token));
    }

    [Fact]
    public async Task Counts_include_held_work_and_expired_processing_without_recovering_any_lease()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.AddMessageAsync("a", "legacy");
        foreach (var status in new[] { "pending", "paused", "processing", "review_required", "conflict", "completed", "cancelled" })
        {
            await fixture.ExecuteAsync("""
                INSERT INTO operation_queue(id,kind,account_id,message_id,created_at_utc,payload,attempt_count,status,lease_owner,lease_expires_at_utc)
                VALUES($status,'Flag','a','legacy','2026-09-15T00:00:00.0000000+00:00','{}',0,$status,'owner','2000-01-01T00:00:00.0000000+00:00');
                """, ("$status", status));
        }
        var before = await fixture.ReadStateAsync();

        var item = Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync("a", 20, Token));

        Assert.Equal(5, item.OutstandingOperationCount);
        Assert.True(item.HasProcessingOperation);
        Assert.Equal(before, await fixture.ReadStateAsync());
    }

    [Fact]
    public async Task Limit_is_bounded_and_result_order_is_stable()
    {
        using var fixture = await Fixture.CreateAsync();
        for (var i = 0; i < 102; i++) await fixture.AddMessageAsync("a", $"legacy-{i:000}");
        Assert.Single(await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, 0, Token));
        var items = await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, int.MaxValue, Token);
        Assert.Equal(100, items.Count);
        Assert.Equal("legacy-000", items[0].MessageId);
        Assert.Equal("legacy-099", items[^1].MessageId);
        Assert.Equal(items, await fixture.Store.ListProviderIdentityRecoveryCasesAsync(null, int.MaxValue, Token));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("tapal-identity-recovery-query-").FullName;
        private readonly LocalDevelopmentPlatformServices platform;
        private readonly InMemorySecretStore secrets = new();
        public SqliteLocalMailStore Store { get; private set; } = null!;
        public AccountConfigurationStore ConfigStore { get; private set; } = null!;

        private Fixture()
        {
            platform = new LocalDevelopmentPlatformServices(root);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            fixture.Reopen();
            await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                fixture.platform,
                fixture.Store,
                new ImapSmtpAccountSettings(
                    AccountId: "a",
                    DisplayName: "Account a",
                    EmailAddress: "sample@example.com",
                    Imap: new MailServerEndpoint("imap.example.com", 993, MailTransportSecurity.SslTls),
                    Smtp: new MailServerEndpoint("smtp.example.com", 465, MailTransportSecurity.SslTls),
                    Pop3: null,
                    Credential: new MailCredentialReference(
                        MailAuthenticationKind.AppPassword,
                        "sample@example.com",
                        "secret-a"),
                    MaxMessagesPerFolder: 250),
                secretValue: "secret-value-a",
                existingConfigStore: fixture.ConfigStore,
                cancellationToken: Token);
            await fixture.Store.UpsertFoldersAsync(
                [new("a-inbox", "a", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)], Token);
            foreach (var account in new[] { "b", "graph" })
            {
                await fixture.Store.UpsertAccountAsync(new(account, "Account " + account, "sample@example.com",
                    account == "graph" ? MailProviderKind.MicrosoftGraph : MailProviderKind.ImapSmtp, true), Token);
                await fixture.Store.UpsertFoldersAsync([new(account + "-inbox", account, "Inbox", WellKnownFolder.Inbox,
                    "INBOX", 0, 0)], Token);
            }
            return fixture;
        }
        public void Reopen()
        {
            Store = new(new TapalStoreOptions(Path.Combine(root, "mail.db"),
                Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true), secrets);
            ConfigStore = new AccountConfigurationStore(platform, Store);
        }
        public async Task AddMessageAsync(string account, string id, bool withIdentity = false, uint? epoch = null,
            string? providerId = "42")
        {
            var summary = new MailMessageSummary(id, account, account + "-inbox", "sender@example.com", [], [],
                "Subject " + id, "Cached body", DateTimeOffset.Parse("2026-09-15T00:00:00Z"), false, false, false, null, providerId);
            await Store.UpsertMessageAsync(new(summary, "Preserved cached body", null, [], [], false), $"raw/{id}.eml", Token);
            if (withIdentity)
                await ExecuteAsync("""
                    INSERT INTO provider_message_locations(account_id,message_id,folder_provider_path,provider_message_id,uid_validity)
                    VALUES($account,$id,'INBOX','42',$epoch);
                    """, ("$account", account), ("$id", id), ("$epoch", epoch));
        }
        public async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "mail.db")}");
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(Token);
        }
        public async Task<string> ReadStateAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "mail.db")}");
            await connection.OpenAsync(Token);
            var result = new List<object[]>();
            foreach (var table in new[] { "accounts", "folders", "messages", "operation_queue", "provider_message_locations", "provider_message_aliases" })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM {table} ORDER BY rowid;";
                await using var reader = await command.ExecuteReaderAsync(Token);
                while (await reader.ReadAsync(Token))
                {
                    var values = new object[reader.FieldCount + 1];
                    values[0] = table;
                    for (var i = 0; i < reader.FieldCount; i++) values[i + 1] = reader.IsDBNull(i) ? "<null>" : reader.GetValue(i);
                    result.Add(values);
                }
            }
            return JsonSerializer.Serialize(result);
        }
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
