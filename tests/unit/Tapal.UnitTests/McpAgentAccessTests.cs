using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tapal.Ai;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class McpAgentAccessTests
{
    [Fact]
    public async Task Registry_authenticates_and_revokes_per_client_tokens()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registration = await registry.RegisterAsync(
            "Codex",
            McpClientPolicyPreset.ReadOnly,
            CancellationToken.None);

        var authenticated = await registry.AuthenticateAsync(registration.Token, CancellationToken.None);
        Assert.NotNull(authenticated);
        Assert.Equal("Codex", authenticated.DisplayName);
        Assert.DoesNotContain(registration.Token, authenticated.TokenHash, StringComparison.Ordinal);

        await registry.RevokeAsync(registration.Client.Id, CancellationToken.None);
        Assert.Null(await registry.AuthenticateAsync(registration.Token, CancellationToken.None));
    }

    [Fact]
    public async Task Read_only_client_can_read_but_cannot_compose_or_mutate_mail()
    {
        var services = new FakeMailServices();
        var (client, executor, audit) = BuildExecutor(services, McpClientPolicyPreset.ReadOnly);

        var accounts = await executor.ExecuteAsync(client, Call("mail_accounts"), CancellationToken.None);
        var compose = await executor.ExecuteAsync(
            client,
            Call("mail_compose", new { to = "friend@example.com", subject = "Nope", body = "Blocked" }),
            CancellationToken.None);
        var markRead = await executor.ExecuteAsync(
            client,
            Call("mail_mark_read", new { messageId = "msg-1" }),
            CancellationToken.None);

        Assert.False(accounts.IsError);
        var accountMetadata = JsonSerializer.Serialize(accounts.StructuredContent);
        Assert.Contains("providerCapabilities", accountMetadata, StringComparison.Ordinal);
        Assert.Contains("microsoft-graph", accountMetadata, StringComparison.Ordinal);
        Assert.True(compose.IsError);
        Assert.True(markRead.IsError);
        Assert.Empty(services.QueuedOperations);
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == "mail_accounts" && entry.Outcome == "allowed");
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == "mail_compose" && entry.Outcome == "denied");
    }

    [Fact]
    public async Task Draft_only_client_queues_drafts_but_send_requires_confirmation()
    {
        var services = new FakeMailServices();
        var (client, executor, _) = BuildExecutor(services, McpClientPolicyPreset.DraftOnly);

        var draft = await executor.ExecuteAsync(
            client,
            Call("mail_compose", new { to = "friend@example.com", subject = "Draft", body = "Queued draft" }),
            CancellationToken.None);
        var send = await executor.ExecuteAsync(
            client,
            Call("mail_compose", new { to = "friend@example.com", subject = "Send", body = "Needs approval", send = true }),
            CancellationToken.None);

        Assert.True(draft.IsError);
        var draftContent = JsonSerializer.SerializeToElement(draft.StructuredContent);
        Assert.Equal("draft_prepared_held", draftContent.GetProperty("status").GetString());
        Assert.False(draftContent.GetProperty("draftSaved").GetBoolean());
        var saveIntent = draftContent.GetProperty("saveIntent");
        Assert.Equal("account-1", saveIntent.GetProperty("accountId").GetString());
        var draftPayload = JsonSerializer.Deserialize<SaveDraftOperation>(saveIntent.GetProperty("serializedPayload").GetString()!);
        Assert.NotNull(draftPayload);
        Assert.Equal("Draft", draftPayload.Draft.Subject);
        Assert.Equal("Drafts", draftPayload.DraftsFolderProviderPath);
        Assert.Empty(services.QueuedOperations);
        Assert.True(send.IsError);
        Assert.Contains("cannot send", send.Message, StringComparison.OrdinalIgnoreCase);

        var (confirmClient, confirmExecutor, _) = BuildExecutor(services, McpClientPolicyPreset.SendWithConfirmation);
        var confirmSend = await confirmExecutor.ExecuteAsync(
            confirmClient,
            Call("mail_compose", new { to = "friend@example.com", subject = "Send", body = "Needs approval", send = true }),
            CancellationToken.None);
        Assert.False(confirmSend.IsError);
        Assert.Contains("confirmation", confirmSend.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(services.QueuedOperations);
    }

    [Fact]
    public async Task Send_allowed_client_queues_provider_replay_payload()
    {
        var services = new FakeMailServices();
        var (client, executor, _) = BuildExecutor(services, McpClientPolicyPreset.SendAllowed);

        var send = await executor.ExecuteAsync(
            client,
            Call("mail_compose", new { to = "friend@example.com", subject = "Send", body = "Queued send", send = true }),
            CancellationToken.None);

        Assert.False(send.IsError);
        Assert.Contains("Send queued", send.Message, StringComparison.Ordinal);
        Assert.Single(services.QueuedOperations);
        Assert.Equal(MessageOperationKind.Send, services.QueuedOperations[0].Kind);
        var sendPayload = JsonSerializer.Deserialize<SendMailRequest>(services.QueuedOperations[0].SerializedPayload);
        Assert.NotNull(sendPayload);
        Assert.Equal("Send", sendPayload.Subject);
        Assert.Equal("reader@example.com", sendPayload.From);
        Assert.Equal(["friend@example.com"], sendPayload.To);
        Assert.Empty(sendPayload.Attachments);
    }

    [Fact]
    public async Task Mail_state_tools_queue_provider_neutral_payloads_with_provider_ids()
    {
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var client = new AgentClient(
            "agent-mutating",
            "Mutating",
            "sha256:test",
            new AgentAccessPolicy(
                "agent-mutating",
                "Mutating",
                new HashSet<AgentPermission>
                {
                    AgentPermission.ReadMail,
                    AgentPermission.ModifyMail,
                    AgentPermission.DeleteMail
                },
                SendActionMode.Allow,
                DestructiveActionMode.Allow,
                RequestsPerMinute: 60),
            DateTimeOffset.UtcNow,
            null);
        var executor = new McpToolExecutor(services, services, audit, new InMemoryMcpRateLimiter(), new AllowedAdmission(), services, BuildAiService(services), services);

        await executor.ExecuteAsync(client, Call("mail_mark_read", new { messageId = "msg-1", isRead = true }), CancellationToken.None);
        await executor.ExecuteAsync(client, Call("mail_flag", new { messageId = "msg-1", isFlagged = true }), CancellationToken.None);
        await executor.ExecuteAsync(client, Call("mail_move", new { messageId = "msg-1", folderId = "archive" }), CancellationToken.None);
        await executor.ExecuteAsync(client, Call("mail_trash", new { messageId = "msg-2" }), CancellationToken.None);

        Assert.Equal(
            [MessageOperationKind.MarkRead, MessageOperationKind.Flag, MessageOperationKind.Move, MessageOperationKind.Delete],
            services.QueuedOperations.Select(operation => operation.Kind).ToArray());
        var read = ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(services.QueuedOperations[0]);
        var flag = ProviderNeutralMailOperationPayloads.Deserialize<FlagMailOperation>(services.QueuedOperations[1]);
        var move = ProviderNeutralMailOperationPayloads.Deserialize<MoveMailOperation>(services.QueuedOperations[2]);
        var delete = ProviderNeutralMailOperationPayloads.Deserialize<DeleteMailOperation>(services.QueuedOperations[3]);
        Assert.Equal("provider-msg-1", read.Message.ProviderMessageId);
        Assert.Equal("INBOX", read.Message.FolderProviderPath);
        Assert.Equal("provider-msg-1", flag.Message.ProviderMessageId);
        Assert.Equal("Archive", move.DestinationFolderProviderPath);
        Assert.Equal("provider-msg-2", delete.Message.ProviderMessageId);
        Assert.False(delete.Permanent);
    }

    [Theory]
    [MemberData(nameof(MutatingToolNames))]
    public async Task Read_only_policy_denies_every_mutating_catalog_tool_before_side_effects(string toolName)
    {
        var services = new FakeMailServices();
        var (client, executor, audit) = BuildExecutor(services, McpClientPolicyPreset.ReadOnly);

        var result = await executor.ExecuteAsync(client, Call(toolName, MutatingToolArguments(toolName)), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("denied", JsonSerializer.Serialize(result.StructuredContent), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(services.QueuedOperations);
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == toolName && entry.Outcome == "denied");
    }

    [Fact]
    public async Task Calendar_mutations_use_personal_information_service_after_policy_gate()
    {
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var client = new AgentClient(
            "agent-calendar",
            "Calendar",
            "sha256:test",
            new AgentAccessPolicy(
                "agent-calendar",
                "Calendar",
                new HashSet<AgentPermission>
                {
                    AgentPermission.ReadCalendar,
                    AgentPermission.ModifyCalendar
                },
                SendActionMode.Deny,
                DestructiveActionMode.Allow,
                RequestsPerMinute: 60),
            DateTimeOffset.UtcNow,
            null);
        var executor = new McpToolExecutor(services, services, audit, new InMemoryMcpRateLimiter(), new AllowedAdmission(), services, BuildAiService(services), services);
        var startsAt = DateTimeOffset.UtcNow.AddDays(1);

        var create = await executor.ExecuteAsync(
            client,
            Call(
                "calendar_create_event",
                new
                {
                    schemaVersion = 1,
                    proposed = new
                    {
                        id = "event-mcp-created",
                        externalUid = (string?)null,
                        summary = "MCP created event",
                        startsAt = startsAt.ToString("O", CultureInfo.InvariantCulture),
                        endsAt = startsAt.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                        location = (string?)null,
                        organizerEmail = (string?)null,
                        attendeeEmails = new[] { "reader@example.com" },
                        recurrenceRule = "FREQ=DAILY;COUNT=2",
                        reminderMinutesBefore = 10,
                        timeZoneId = "America/New_York",
                        availabilityStatus = "Free",
                        recurrenceParentId = (string?)null,
                        recurrenceOriginalStartsAt = (string?)null,
                        recurrenceExceptionKind = (string?)null,
                        reminderOffsetsMinutesBefore = new[] { 10, 30 },
                        sourceAccountId = (string?)null,
                        temporal = (object?)null
                    }
                }),
            CancellationToken.None);
        var afterCreate = await services.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "MCP created"),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.False(create.IsError, create.Message);
        var created = Assert.Single(afterCreate.Items, item => item.Id == "event-mcp-created");
        Assert.Equal("FREQ=DAILY;COUNT=2", created.RecurrenceRule);
        Assert.Equal(10, created.ReminderMinutesBefore);
        Assert.Equal([10, 30], created.ReminderOffsetsMinutesBefore);
        Assert.Equal("America/New_York", created.TimeZoneId);
        Assert.Equal("Free", created.AvailabilityStatus);

        var readForEdit = await executor.ExecuteAsync(
            client,
            Call("calendar_read_for_edit", new { eventId = "event-mcp-created" }),
            CancellationToken.None);
        Assert.False(readForEdit.IsError, readForEdit.Message);
        var expectedGuard = JsonSerializer.SerializeToElement(readForEdit.StructuredContent!).GetProperty("expected");

        var delete = await executor.ExecuteAsync(
            client,
            Call("calendar_delete_event", new
            {
                schemaVersion = 1,
                eventId = "event-mcp-created",
                expected = expectedGuard,
                intent = "leaf"
            }),
            CancellationToken.None);
        var afterDelete = await services.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "MCP created"),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.False(delete.IsError, delete.Message);
        Assert.DoesNotContain(afterDelete.Items, item => item.Id == "event-mcp-created");
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == "calendar_create_event" && entry.Outcome == "calendar_result");
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == "calendar_delete_event" && entry.Outcome == "calendar_result");
    }

    [Fact]
    public async Task Json_rpc_endpoint_lists_tools_and_executes_authenticated_calls()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registration = await registry.RegisterAsync(
            "Claude Code",
            McpClientPolicyPreset.ReadOnly,
            CancellationToken.None);
        var audit = new InMemoryMcpAuditSink();
        var services = new FakeMailServices();
        var executor = new McpToolExecutor(services, services, audit, new InMemoryMcpRateLimiter(), new AllowedAdmission(), services, BuildAiService(services));
        var endpoint = new McpJsonRpcEndpoint(registry, executor, audit, new AllowedAdmission());

        var initializeResponse = await endpoint.HandleAsync(
            JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 0, method = "initialize" }),
            registration.Token,
            CancellationToken.None);
        var listResponse = await endpoint.HandleAsync(
            JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method = "tools/list" }),
            registration.Token,
            CancellationToken.None);
        var readResponse = await endpoint.HandleAsync(
            JsonSerializer.SerializeToElement(
                new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/call",
                    @params = new
                    {
                        name = "mail_read",
                        arguments = new { messageId = "msg-1" }
                    }
                }),
            registration.Token,
            CancellationToken.None);

        Assert.Contains("0.5.8-alpha", endpoint.Serialize(initializeResponse!));
        Assert.Contains("mail_accounts", endpoint.Serialize(listResponse!));
        Assert.Contains("Phase 5", endpoint.Serialize(readResponse!));
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == "tools/list");
        Assert.Contains(audit.Snapshot(), entry => entry.ToolName == "mail_read");
    }

    [Fact]
    public async Task Loopback_http_smoke_covers_auth_read_denied_confirmation_and_audit()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var readOnly = await registry.RegisterAsync(
            "Read-only",
            McpClientPolicyPreset.ReadOnly,
            CancellationToken.None);
        var sendWithConfirmation = await registry.RegisterAsync(
            "Confirm send",
            McpClientPolicyPreset.SendWithConfirmation,
            CancellationToken.None);
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var executor = new McpToolExecutor(
            services,
            services,
            audit,
            new InMemoryMcpRateLimiter(), new AllowedAdmission(),
            services,
            BuildAiService(services));
        var server = new McpLoopbackHttpServer(new McpJsonRpcEndpoint(registry, executor, audit, new AllowedAdmission()));
        var status = await server.StartAsync("127.0.0.1", FreeLoopbackPort(), CancellationToken.None);

        try
        {
            using var httpClient = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = status.Endpoint };

            using var noToken = await PostLoopbackRpcAsync(httpClient, null, "tools/list");
            Assert.Equal(-32001, noToken.RootElement.GetProperty("error").GetProperty("code").GetInt32());

            var readOnlySessionId = await InitializeLoopbackSessionAsync(httpClient, readOnly.Token);
            using var accounts = await PostLoopbackRpcAsync(
                httpClient,
                readOnly.Token,
                "tools/call",
                new
                {
                    name = "mail_accounts",
                    arguments = new { }
                },
                sessionId: readOnlySessionId,
                id: 2);
            var accountsResult = accounts.RootElement.GetProperty("result");
            Assert.False(accountsResult.GetProperty("isError").GetBoolean());
            Assert.Contains("providerCapabilities", accountsResult.GetProperty("structuredContent").GetRawText(), StringComparison.Ordinal);

            using var deniedMutation = await PostLoopbackRpcAsync(
                httpClient,
                readOnly.Token,
                "tools/call",
                new
                {
                    name = "mail_mark_read",
                    arguments = new { messageId = "msg-1", isRead = true }
                },
                sessionId: readOnlySessionId,
                id: 3);
            var deniedResult = deniedMutation.RootElement.GetProperty("result");
            Assert.True(deniedResult.GetProperty("isError").GetBoolean());
            Assert.Contains("denied", deniedResult.GetProperty("structuredContent").GetRawText(), StringComparison.Ordinal);

            var confirmationSessionId = await InitializeLoopbackSessionAsync(httpClient, sendWithConfirmation.Token);
            using var confirmation = await PostLoopbackRpcAsync(
                httpClient,
                sendWithConfirmation.Token,
                "tools/call",
                new
                {
                    name = "mail_compose",
                    arguments = new
                    {
                        to = "friend@example.com",
                        subject = "Confirm me",
                        body = "Loopback smoke",
                        send = true
                    }
                },
                sessionId: confirmationSessionId,
                id: 2);
            var confirmationResult = confirmation.RootElement.GetProperty("result");
            Assert.False(confirmationResult.GetProperty("isError").GetBoolean());
            Assert.Contains("requires_confirmation", confirmationResult.GetProperty("structuredContent").GetRawText(), StringComparison.Ordinal);
            Assert.Empty(services.QueuedOperations);

            var auditEntries = audit.Snapshot();
            Assert.Contains(auditEntries, entry => entry.ToolName == "mail_accounts" && entry.Outcome == "allowed");
            Assert.Contains(auditEntries, entry => entry.ToolName == "mail_mark_read" && entry.Outcome == "denied");
            Assert.Contains(auditEntries, entry => entry.ToolName == "mail_compose" && entry.Outcome == "requires_confirmation");
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Loopback_http_rejects_invalid_and_oversized_request_bodies()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var executor = new McpToolExecutor(
            services,
            services,
            audit,
            new InMemoryMcpRateLimiter(), new AllowedAdmission(),
            services,
            BuildAiService(services));
        var server = new McpLoopbackHttpServer(new McpJsonRpcEndpoint(registry, executor, audit, new AllowedAdmission()));
        var status = await server.StartAsync("127.0.0.1", FreeLoopbackPort(), CancellationToken.None);

        try
        {
            using var httpClient = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = status.Endpoint };
            using var malformedContent = new StringContent("{not-json", Encoding.UTF8, "application/json");
            using var malformed = await httpClient.PostAsync(string.Empty, malformedContent, CancellationToken.None);
            var malformedBody = await malformed.Content.ReadAsStringAsync(CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Contains("valid JSON", malformedBody, StringComparison.Ordinal);
            Assert.DoesNotContain("JsonReaderException", malformedBody, StringComparison.Ordinal);
            Assert.Equal("no-store", malformed.Headers.CacheControl?.ToString());
            Assert.Contains("nosniff", malformed.Headers.GetValues("X-Content-Type-Options"));

            using var oversizedContent = new StringContent(
                new string('x', McpLoopbackHttpServer.MaximumRequestBodyBytes + 1),
                Encoding.UTF8,
                "application/json");
            using var oversizedRequest = new HttpRequestMessage(HttpMethod.Post, string.Empty)
            {
                Content = oversizedContent
            };
            oversizedRequest.Headers.ExpectContinue = true;
            using var oversized = await httpClient.SendAsync(oversizedRequest, CancellationToken.None);
            var oversizedBody = await oversized.Content.ReadAsStringAsync(CancellationToken.None);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
            Assert.Contains("too large", oversizedBody, StringComparison.Ordinal);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Loopback_http_does_not_return_internal_exception_details()
    {
        const string sensitiveMarker = "private-local-secret";
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var executor = new McpToolExecutor(
            services,
            services,
            audit,
            new InMemoryMcpRateLimiter(), new AllowedAdmission(),
            services,
            BuildAiService(services));
        var server = new McpLoopbackHttpServer(
            new McpJsonRpcEndpoint(new ThrowingMcpClientRegistry(sensitiveMarker), executor, audit, new AllowedAdmission()));
        var status = await server.StartAsync("127.0.0.1", FreeLoopbackPort(), CancellationToken.None);

        try
        {
            using var httpClient = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = status.Endpoint };
            using var content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "ping" });
            using var request = new HttpRequestMessage(HttpMethod.Post, string.Empty) { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tapal_test");
            using var response = await httpClient.SendAsync(request, CancellationToken.None);
            var body = await response.Content.ReadAsStringAsync(CancellationToken.None);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Contains("could not process", body, StringComparison.Ordinal);
            Assert.DoesNotContain(sensitiveMarker, body, StringComparison.Ordinal);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Rate_limiter_blocks_clients_after_their_policy_limit()
    {
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var client = new AgentClient(
            "agent-limited",
            "Limited",
            "sha256:test",
            new AgentAccessPolicy(
                "agent-limited",
                "Limited",
                new HashSet<AgentPermission> { AgentPermission.ReadMail },
                SendActionMode.Deny,
                DestructiveActionMode.Deny,
                RequestsPerMinute: 1),
            DateTimeOffset.UtcNow,
            null);
        var executor = new McpToolExecutor(services, services, audit, new InMemoryMcpRateLimiter(), new AllowedAdmission(), services, BuildAiService(services));

        var first = await executor.ExecuteAsync(client, Call("mail_accounts"), CancellationToken.None);
        var second = await executor.ExecuteAsync(client, Call("mail_accounts"), CancellationToken.None);

        Assert.False(first.IsError);
        Assert.True(second.IsError);
        Assert.Contains("Rate limit", second.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Config_generator_outputs_codex_and_json_snippets_with_tokens()
    {
        var generator = new McpConfigGenerator(
            new McpConfigGeneratorOptions(
                "/Applications/Tapal.app/Contents/MacOS/Tapal",
                ["--mcp-stdio"],
                new Uri("http://127.0.0.1:17873/mcp/")));

        var codex = generator.Generate(McpConfigTarget.CodexTerminal, "tapal_secret");
        var lmStudio = generator.Generate(McpConfigTarget.LmStudio, "tapal_secret");
        var http = generator.GenerateLoopbackHttp("tapal_secret");

        Assert.Contains("[mcp_servers.tapal]", codex, StringComparison.Ordinal);
        Assert.Contains("TAPAL_MCP_TOKEN", lmStudio, StringComparison.Ordinal);
        Assert.Contains("Bearer tapal_secret", http, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HelperAccessPermission.Paused)]
    [InlineData(HelperAccessPermission.Unavailable)]
    public async Task Direct_executor_blocks_reads_and_writes_before_mail_access_then_preserves_policy_on_allow(HelperAccessPermission deniedPermission)
    {
        var services = new FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var admission = new MutableAdmission { Permission = deniedPermission };
        var client = BuildExecutor(services, McpClientPolicyPreset.ReadOnly).Client;
        var executor = new McpToolExecutor(services, services, audit, new InMemoryMcpRateLimiter(), admission, services, BuildAiService(services), services);
        var read = await executor.ExecuteAsync(client, Call("mail_accounts"), default);
        var write = await executor.ExecuteAsync(client, Call("mail_mark_read", new { messageId = "msg-1", isRead = true }), default);
        Assert.True(read.IsError);
        Assert.True(write.IsError);
        Assert.Equal(HelperAccessAdmission.DenialMessage(deniedPermission), read.Message);
        Assert.Equal(0, services.AccountQueries);
        Assert.Empty(services.QueuedOperations);
        admission.Permission = HelperAccessPermission.Allowed;
        Assert.False((await executor.ExecuteAsync(client, Call("mail_accounts"), default)).IsError);
        Assert.Equal(1, services.AccountQueries);
        Assert.True((await executor.ExecuteAsync(client, Call("mail_mark_read", new { messageId = "msg-1", isRead = true }), default)).IsError);
        Assert.Empty(services.QueuedOperations);
    }

    private sealed class MutableAdmission : IMcpRequestAdmission
    {
        public HelperAccessPermission Permission { get; set; }
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Permission);
    }

    private static (AgentClient Client, IMcpToolExecutor Executor, InMemoryMcpAuditSink Audit) BuildExecutor(
        FakeMailServices services,
        McpClientPolicyPreset preset)
    {
        var audit = new InMemoryMcpAuditSink();
        var clientId = $"agent-{preset}";
        var client = new AgentClient(
            clientId,
            preset.ToString(),
            "sha256:test",
            McpClientPolicies.Create(preset, clientId, preset.ToString()),
            DateTimeOffset.UtcNow,
            null);
        var executor = new McpToolExecutor(services, services, audit, new InMemoryMcpRateLimiter(), new AllowedAdmission(), services, BuildAiService(services), services);
        return (client, executor, audit);
    }

    private static object? MutatingToolArguments(string toolName) => toolName switch
    {
        "mail_reply" => new { messageId = "msg-1", body = "Reply text" },
        "mail_forward" => new { messageId = "msg-1", to = "friend@example.com", body = "Forward text" },
        "mail_calendar_respond" => new { messageId = "msg-1", attendeeEmail = "reader@example.com", response = "accepted" },
        "mail_draft_publish" => new
        {
            schemaVersion = 1,
            accountId = "account-1",
            operationId = "draft-op-1",
            messageId = "draft-msg-1",
            folderId = "drafts",
            createdAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            availableAt = (string?)null,
            serializedPayload = JsonSerializer.Serialize(new
            {
                Draft = new
                {
                    From = "reader@example.com",
                    To = new[] { "friend@example.com" },
                    Cc = Array.Empty<string>(),
                    Bcc = Array.Empty<string>(),
                    Subject = "Draft",
                    PlainTextBody = "Body",
                    HtmlBody = (string?)null,
                    Attachments = Array.Empty<object>(),
                    ClientOperationId = (string?)null
                },
                DraftsFolderProviderPath = "Drafts"
            })
        },
        _ => null
    };

    public static IEnumerable<object[]> MutatingToolNames() =>
        McpToolCatalog.Tools
            .Where(tool => !tool.ReadOnly)
            .Select(tool => new object[] { tool.Name });

    internal static IAiMailboxIntelligenceService BuildAiService(FakeMailServices services) =>
        new AiMailboxIntelligenceService(
            services,
            new LocalHeuristicTextConnector(),
            new HashingEmbeddingGenerator(),
            services);

    private static McpToolCall Call(string name, object? arguments = null) =>
        new(name, arguments is null ? new Dictionary<string, JsonElement>() : Args(arguments));

    private static IReadOnlyDictionary<string, JsonElement> Args(object arguments)
    {
        var element = JsonSerializer.SerializeToElement(arguments);
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            dictionary[property.Name] = property.Value.Clone();
        }

        return dictionary;
    }

    private static async Task<string> InitializeLoopbackSessionAsync(
        HttpClient httpClient,
        string token)
    {
        using var initRequest = new HttpRequestMessage(HttpMethod.Post, string.Empty);
        initRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        initRequest.Content = JsonContent.Create(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "tapal-test-client", version = "1.0.0" }
            }
        });

        using var initResponse = await httpClient.SendAsync(initRequest, CancellationToken.None);
        initResponse.EnsureSuccessStatusCode();
        var sessionId = Assert.Single(initResponse.Headers.GetValues("Mcp-Session-Id"));
        var initBody = await initResponse.Content.ReadAsStringAsync(CancellationToken.None);
        using var initDoc = JsonDocument.Parse(initBody);
        Assert.True(initDoc.RootElement.TryGetProperty("result", out _));

        using var initializedRequest = new HttpRequestMessage(HttpMethod.Post, string.Empty);
        initializedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        initializedRequest.Headers.Add("Mcp-Session-Id", sessionId);
        initializedRequest.Content = JsonContent.Create(new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized",
            @params = new { }
        });

        using var initializedResponse = await httpClient.SendAsync(initializedRequest, CancellationToken.None);
        Assert.Equal(HttpStatusCode.Accepted, initializedResponse.StatusCode);
        return sessionId;
    }

    private static async Task<JsonDocument> PostLoopbackRpcAsync(
        HttpClient httpClient,
        string? token,
        string method,
        object? parameters = null,
        string? sessionId = null,
        object? id = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, string.Empty);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
        }

        request.Content = JsonContent.Create(new
        {
            jsonrpc = "2.0",
            id = id ?? 1,
            method,
            @params = parameters
        });

        using var response = await httpClient.SendAsync(request, CancellationToken.None);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(CancellationToken.None);
        return JsonDocument.Parse(body);
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class ThrowingMcpClientRegistry(string message) : IMcpClientRegistry
    {
        public Task<McpClientRegistrationResult> RegisterAsync(
            string displayName,
            McpClientPolicyPreset preset,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AgentClient>> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentClient?> AuthenticateAsync(
            string? token,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(message);

        public Task<AgentClient?> RevalidateAsync(string? token, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(message);

        public Task RevokeAsync(string clientId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Read_only_client_can_read_calendar_and_contacts_from_pim_store()
    {
        var services = new FakeMailServices();
        var (client, executor, _) = BuildExecutor(services, McpClientPolicyPreset.ReadOnly);

        var calendar = await executor.ExecuteAsync(
            client,
            Call("calendar_search", new { query = "Phase 8" }),
            CancellationToken.None);
        var contacts = await executor.ExecuteAsync(
            client,
            Call("contact_search", new { query = "Maya" }),
            CancellationToken.None);

        Assert.False(calendar.IsError);
        Assert.False(contacts.IsError);
        Assert.Contains("Phase 8", JsonSerializer.Serialize(calendar.StructuredContent), StringComparison.Ordinal);
        Assert.Contains("Maya", JsonSerializer.Serialize(contacts.StructuredContent), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_client_can_run_ai_suggestion_tools_without_mail_mutation()
    {
        var services = new FakeMailServices();
        var (client, executor, _) = BuildExecutor(services, McpClientPolicyPreset.ReadOnly);

        var overview = await executor.ExecuteAsync(
            client,
            Call("ai_overview", new { useLocalEmbeddings = true }),
            CancellationToken.None);
        var workflow = await executor.ExecuteAsync(
            client,
            Call("ai_workflow", new { workflow = "clean_newsletters" }),
            CancellationToken.None);

        Assert.False(overview.IsError);
        Assert.False(workflow.IsError);
        Assert.Empty(services.QueuedOperations);
        var serialized = JsonSerializer.Serialize(workflow.StructuredContent);
        Assert.Contains("Newsletter cleanup", serialized, StringComparison.Ordinal);
        Assert.Contains("Suggestions require", serialized, StringComparison.Ordinal);
    }

    internal sealed class FakeMailServices : IMailQueryService, IMailCommandService, IPersonalInformationService, IRetainedQueueCreationIdentityIssuer
    {
        private static readonly string FakeIncarnationId = "11111111111111111111111111111111";
        private static readonly string FakeWriterGeneration = "22222222222222222222222222222222";
        private static readonly string FakeAuthorityDigest = new('a', 64);

        private readonly MailAccount account = new(
            "account-1",
            "Personal",
            "reader@example.com",
            MailProviderKind.ImapSmtp,
            true)
        {
            AccountIncarnationId = FakeIncarnationId
        };

        private readonly List<MailFolder> folders =
        [
            new("inbox", "account-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
            new("drafts", "account-1", "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
            new("archive", "account-1", "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
            new("trash", "account-1", "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
        ];

        private readonly Dictionary<string, MailMessage> messages = new(StringComparer.Ordinal)
        {
            ["msg-1"] = new(
                new MailMessageSummary(
                    "msg-1",
                    "account-1",
                    "inbox",
                    "sender@example.com",
                    ["reader@example.com"],
                    [],
                    "Phase 5 checkpoint",
                    "MCP read path",
                    DateTimeOffset.UtcNow,
                    false,
                    false,
                    false,
                    "thread-1",
                    "provider-msg-1"),
                "Phase 5 body",
                null,
                [],
                [],
                false),
            ["msg-2"] = new(
                new MailMessageSummary(
                    "msg-2",
                    "account-1",
                    "inbox",
                    "newsletter@example.com",
                    ["reader@example.com"],
                    [],
                    "Weekly product digest",
                    "Newsletter roundup with unsubscribe details.",
                    DateTimeOffset.UtcNow.AddHours(-2),
                    true,
                    false,
                    false,
                    "thread-2",
                    "provider-msg-2"),
                "Newsletter roundup. Unsubscribe link is present.",
                null,
                [],
                [],
                false)
        };

        public List<QueuedMailOperation> QueuedOperations { get; } = [];

        private readonly List<Contact> contacts =
        [
            new("contact-maya", "Maya Chen", ["maya@example.com"])
        ];

        private readonly List<CalendarEvent> calendarEvents =
        [
            new(
                "event-phase-8",
                "phase-8",
                "Phase 8 planning",
                DateTimeOffset.UtcNow.AddHours(1),
                DateTimeOffset.UtcNow.AddHours(2),
                "Video",
                "maya@example.com",
                ["reader@example.com"])
        ];

        public int AccountQueries { get; private set; }

        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken)
        {
            AccountQueries++;
            return Task.FromResult<IReadOnlyList<MailAccount>>([account]);
        }

        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(
            string? accountId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailFolder>>(
                string.IsNullOrWhiteSpace(accountId)
                    ? folders
                    : folders.Where(folder => folder.AccountId == accountId).ToArray());

        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(
            string? accountId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailLabel>>([]);

        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailLabel>>([]);

        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(
            PageRequest page,
            CancellationToken cancellationToken) =>
            PageAsync(messages.Values.Select(message => message.Summary), page);

        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(
            string accountId,
            string folderId,
            PageRequest page,
            CancellationToken cancellationToken) =>
            PageAsync(
                messages.Values
                    .Select(message => message.Summary)
                    .Where(summary => summary.AccountId == accountId && summary.FolderId == folderId),
                page);

        public Task<MailMessage?> ReadMessageAsync(
            string messageId,
            CancellationToken cancellationToken)
        {
            messages.TryGetValue(messageId, out var message);
            return Task.FromResult(message);
        }

        public Task<PageResult<MailMessageSummary>> SearchAsync(
            MailSearchQuery query,
            PageRequest page,
            CancellationToken cancellationToken) =>
            PageAsync(
                messages.Values
                    .Select(message => message.Summary)
                    .Where(summary =>
                        summary.Subject.Contains(query.Query, StringComparison.OrdinalIgnoreCase) ||
                        summary.BodyPreview.Contains(query.Query, StringComparison.OrdinalIgnoreCase)),
                page);

        public Task<QueuedMailOperation> QueueOperationAsync(
            QueuedMailOperation operation,
            CancellationToken cancellationToken)
        {
            QueuedOperations.Add(operation);
            return Task.FromResult(operation);
        }

        public Task<QueuedMailOperation> QueueOperationAsync(
            QueuedMailOperation operation,
            IQueueCreationIdentityAdmission admission,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(admission);
            QueuedOperations.Add(operation);
            return Task.FromResult(operation);
        }

        public Task<QueuedMailOperation> ApplyMessageStateOperationAsync(
            QueuedMailOperation operation,
            IQueueCreationIdentityAdmission admission,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(admission);
            QueuedOperations.Add(operation);
            return Task.FromResult(operation);
        }

        public async Task<string> ApplyMessageMoveOperationAsync(
            QueuedMailOperation operation,
            string destinationFolderId,
            IQueueCreationIdentityAdmission admission,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(admission);
            var previous = operation.MessageId is not null && messages.TryGetValue(operation.MessageId, out var existing)
                ? existing.Summary.FolderId
                : "inbox";
            if (operation.MessageId is not null)
                await MoveMessageToFolderAsync(operation.MessageId, destinationFolderId, cancellationToken);
            QueuedOperations.Add(operation);
            return previous;
        }

        public Task<CalendarSourceReadResult> ReadCalendarOccurrenceSourcesAsync(
            CalendarOccurrenceSourceScope scope,
            CalendarSourceReadLimits limits,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CalendarSourceReadResult(
                CalendarSourceReadStatus.Complete,
                new CalendarOccurrenceSourceSnapshot(scope, calendarEvents.ToArray()),
                calendarEvents.Count,
                null));

        public Task<CalendarMutationContextResult> ReadLocalCalendarMutationContextAsync(
            string selectedEventId,
            CalendarSourceReadLimits limits,
            CancellationToken cancellationToken)
        {
            var found = calendarEvents.FirstOrDefault(item => string.Equals(item.Id, selectedEventId, StringComparison.Ordinal));
            if (found is null)
                return Task.FromResult(new CalendarMutationContextResult(
                    CalendarMutationContextStatus.Missing, null, 0, CalendarMutationContextFailure.SelectedMissing));
            var version = new CalendarRowVersion(found.Id, FakeIncarnationId, 1);
            var guard = new CalendarMutationGuard(version, []);
            return Task.FromResult(new CalendarMutationContextResult(
                CalendarMutationContextStatus.Complete,
                new CalendarMutationContext(found.Id, found, [], guard),
                1,
                null));
        }

        public Task<LocalCalendarMutationResult> ApplyLocalCalendarMutationAsync(
            LocalCalendarMutationRequest request,
            CancellationToken cancellationToken)
        {
            switch (request)
            {
                case CreateLocalCalendarRoot create:
                    calendarEvents.Add(create.Proposed);
                    return Task.FromResult(new LocalCalendarMutationResult(
                        LocalCalendarMutationStatus.Applied, null, [create.Proposed.Id]));
                case DeleteLocalCalendarLeaf delete:
                    calendarEvents.RemoveAll(item => string.Equals(item.Id, delete.EventId, StringComparison.Ordinal));
                    return Task.FromResult(new LocalCalendarMutationResult(
                        LocalCalendarMutationStatus.Applied, null, [delete.EventId]));
                default:
                    throw new NotSupportedException();
            }
        }

        private QueueCreationIdentity BuildIdentity(string accountId) => new(
            accountId,
            FakeIncarnationId,
            MailProviderKind.ImapSmtp,
            account.PrimaryAddress,
            ImapWriterGeneration: FakeWriterGeneration,
            ImapAuthorityDigest: FakeAuthorityDigest);

        public Task<QueueCreationIdentity> CaptureCurrentAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(BuildIdentity(accountId));

        public Task RequireSameCurrentAsync(QueueCreationIdentity expected, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IQueueCreationIdentitySelection> CaptureCurrentSelectionAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult<IQueueCreationIdentitySelection>(new FakeQueueSelection(BuildIdentity(accountId)));

        public Task<IQueueCreationIdentityAdmission> AcquireSameSelectedAdmissionAsync(
            IQueueCreationIdentitySelection selection, CancellationToken cancellationToken) =>
            Task.FromResult<IQueueCreationIdentityAdmission>(new FakeQueueAdmission(selection.Identity));

        public Task<IQueueCreationIdentityAdmission> AcquireSameCurrentAdmissionAsync(
            QueueCreationIdentity expected, string selectedSecretName, string? selectedWriterGeneration, CancellationToken cancellationToken) =>
            Task.FromResult<IQueueCreationIdentityAdmission>(new FakeQueueAdmission(expected));

        public IDisposable RetainOperation(IQueueCreationIdentityAdmission admission, string accountId) => new NoopDisposable();

        public Task<IDraftPublicationCreationSelection> CaptureNewDraftSelectionAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult<IDraftPublicationCreationSelection>(new FakeDraftSelection(
                BuildIdentity(accountId), $"draft-{Guid.NewGuid():N}", $"draft-{Guid.NewGuid():N}"));

        public Task<IDraftPublicationCreationAdmission> AcquireSameDraftAdmissionAsync(
            IDraftPublicationCreationSelection selection, CancellationToken cancellationToken) =>
            Task.FromResult<IDraftPublicationCreationAdmission>(new FakeDraftAdmission(
                selection.Identity, selection.OperationId, selection.MessageId));

        public IDisposable RetainDraftOperation(
            IDraftPublicationCreationAdmission admission, string accountId, string operationId, string messageId) =>
            new NoopDisposable();

        private sealed record FakeQueueSelection(QueueCreationIdentity Identity) : IQueueCreationIdentitySelection;
        private sealed record FakeQueueAdmission(QueueCreationIdentity Identity) : IQueueCreationIdentityAdmission
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
        private sealed record FakeDraftSelection(QueueCreationIdentity Identity, string OperationId, string MessageId)
            : IDraftPublicationCreationSelection;
        private sealed record FakeDraftAdmission(QueueCreationIdentity Identity, string OperationId, string MessageId)
            : IDraftPublicationCreationAdmission
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }

        public Task UpdateMessageStateAsync(
            string messageId,
            bool? isRead,
            bool? isFlagged,
            CancellationToken cancellationToken)
        {
            if (messages.TryGetValue(messageId, out var message))
            {
                messages[messageId] = message with
                {
                    Summary = message.Summary with
                    {
                        IsRead = isRead ?? message.Summary.IsRead,
                        IsFlagged = isFlagged ?? message.Summary.IsFlagged
                    }
                };
            }

            return Task.CompletedTask;
        }

        public Task MoveMessageToFolderAsync(
            string messageId,
            string folderId,
            CancellationToken cancellationToken)
        {
            if (messages.TryGetValue(messageId, out var message))
            {
                messages[messageId] = message with { Summary = message.Summary with { FolderId = folderId } };
            }

            return Task.CompletedTask;
        }

        public Task UpsertContactsAsync(
            IReadOnlyList<Contact> newContacts,
            CancellationToken cancellationToken)
        {
            contacts.AddRange(newContacts);
            return Task.CompletedTask;
        }

        public Task DeleteContactsAsync(
            IReadOnlyList<string> contactIds,
            CancellationToken cancellationToken)
        {
            contacts.RemoveAll(contact => contactIds.Contains(contact.Id, StringComparer.Ordinal));
            return Task.CompletedTask;
        }

        public Task<PageResult<Contact>> ListContactsAsync(
            ContactQuery query,
            PageRequest page,
            CancellationToken cancellationToken)
        {
            var filtered = contacts.Where(contact =>
                string.IsNullOrWhiteSpace(query.Query) ||
                contact.DisplayName.Contains(query.Query, StringComparison.OrdinalIgnoreCase) ||
                contact.EmailAddresses.Any(email => email.Contains(query.Query, StringComparison.OrdinalIgnoreCase)));
            var ordered = filtered.OrderBy(contact => contact.DisplayName).ToArray();
            var items = ordered.Skip(page.Offset).Take(Math.Min(page.Limit, query.Limit)).ToArray();
            return Task.FromResult(new PageResult<Contact>(
                items,
                page.Offset,
                page.Limit,
                ordered.Length,
                page.Offset + items.Length < ordered.Length));
        }

        public Task<ContactCard?> GetContactCardAsync(
            string emailAddress,
            CancellationToken cancellationToken)
        {
            var contact = contacts.FirstOrDefault(item => item.EmailAddresses.Contains(emailAddress, StringComparer.OrdinalIgnoreCase));
            return Task.FromResult<ContactCard?>(contact is null ? null : new ContactCard(contact, 0, null));
        }

        public Task UpsertCalendarEventsAsync(
            IReadOnlyList<CalendarEvent> events,
            CancellationToken cancellationToken)
        {
            calendarEvents.AddRange(events);
            return Task.CompletedTask;
        }

        public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(
            CalendarEventQuery query,
            PageRequest page,
            CancellationToken cancellationToken)
        {
            var filtered = calendarEvents.Where(calendarEvent =>
                (query.StartsAfter is null || calendarEvent.EndsAt >= query.StartsAfter.Value) &&
                (query.EndsBefore is null || calendarEvent.StartsAt <= query.EndsBefore.Value) &&
                (string.IsNullOrWhiteSpace(query.Query) ||
                 calendarEvent.Summary.Contains(query.Query, StringComparison.OrdinalIgnoreCase) ||
                 (calendarEvent.Location?.Contains(query.Query, StringComparison.OrdinalIgnoreCase) ?? false)));
            var ordered = filtered.OrderBy(calendarEvent => calendarEvent.StartsAt).ToArray();
            var items = ordered.Skip(page.Offset).Take(page.Limit).ToArray();
            return Task.FromResult(new PageResult<CalendarEvent>(
                items,
                page.Offset,
                page.Limit,
                ordered.Length,
                page.Offset + items.Length < ordered.Length));
        }

        public Task DeleteCalendarEventAsync(
            string eventId,
            CancellationToken cancellationToken)
        {
            calendarEvents.RemoveAll(calendarEvent => calendarEvent.Id == eventId);
            return Task.CompletedTask;
        }

        private static Task<PageResult<MailMessageSummary>> PageAsync(
            IEnumerable<MailMessageSummary> summaries,
            PageRequest page)
        {
            var ordered = summaries.OrderByDescending(summary => summary.Date).ToArray();
            var items = ordered.Skip(page.Offset).Take(page.Limit).ToArray();
            return Task.FromResult(new PageResult<MailMessageSummary>(
                items,
                page.Offset,
                page.Limit,
                ordered.Length,
                page.Offset + items.Length < ordered.Length));
        }
    }
    internal sealed class AllowedAdmission : IMcpRequestAdmission
    {
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(HelperAccessPermission.Allowed);
    }

}
