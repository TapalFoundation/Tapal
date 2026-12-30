using System.Text.Json;
using System.Text.Json.Nodes;
using Tapal.Ai;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Security;

namespace Tapal.Mcp;

public interface IMcpToolExecutor
{
    IReadOnlyList<McpToolDescriptor> ListTools(AgentClient client);

    Task<McpToolCallResult> ExecuteAsync(
        AgentClient client,
        McpToolCall call,
        CancellationToken cancellationToken);
}

public sealed partial class McpToolExecutor : IMcpToolExecutor
{
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;
    private const int MaxCalendarInviteItems = 100;
    private const int MaxCalendarInviteOutputBytes = 512 * 1024;
    private const int MaxCalendarReplyOutputBytes = 512 * 1024;

    private readonly IMailQueryService queryService;
    private readonly TapalApplicationExtent applicationExtent;
    private readonly IMailCommandService commandService;
    private readonly IMcpAuditSink auditSink;
    private readonly IMcpRateLimiter rateLimiter;
    private readonly IMcpRequestAdmission admission;
    private readonly IPersonalInformationService? personalInformationService;
    private readonly IAiMailboxIntelligenceService? aiService;
    private readonly IQueueCreationIdentityIssuer? queueCreationIdentityIssuer;
    private readonly MailCategorizationService categorizationService = new();
    private readonly IcsCalendarService icsCalendarService = new();
    private static readonly IcsParseLimits McpCalendarBodyLimits = IcsParseLimits.LocalFileDefault with
    {
        MaximumInputCharacters = 1024 * 1024,
        MaximumPhysicalLines = 10_000,
        MaximumLogicalLineCharacters = 64 * 1024,
        MaximumComponents = 1_000,
        MaximumCalendars = 4,
        MaximumEvents = 100,
        MaximumRetainedCharacters = 2 * 1024 * 1024,
        MaximumWorkUnits = 20_000_000
    };

    public McpToolExecutor(
        IMailQueryService queryService,
        IMailCommandService commandService,
        IMcpAuditSink auditSink,
        IMcpRateLimiter rateLimiter,
        IMcpRequestAdmission admission,
        IPersonalInformationService? personalInformationService = null,
        IAiMailboxIntelligenceService? aiService = null,
        IQueueCreationIdentityIssuer? queueCreationIdentityIssuer = null, TapalApplicationExtent? applicationExtent = null)
    {
        this.queryService = queryService;
        this.applicationExtent = applicationExtent ?? TapalApplicationExtent.Full;
        this.commandService = commandService;
        this.auditSink = auditSink;
        this.rateLimiter = rateLimiter;
        this.admission = admission;
        this.personalInformationService = personalInformationService;
        this.aiService = aiService;
        this.queueCreationIdentityIssuer = queueCreationIdentityIssuer;
    }

    public IReadOnlyList<McpToolDescriptor> ListTools(AgentClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.RevokedAt is not null || !applicationExtent.Availability(TapalAppEffect.Helpers).IsAvailable) return [];

        // Discovery must not advertise an unavailable service, an obsolete
        // compatibility stub, or a tool this client cannot even request.
        // The host revalidates the client and helper admission for each list.
        IReadOnlyDictionary<string, JsonElement> emptyArguments = new Dictionary<string, JsonElement>();
        IReadOnlyDictionary<string, JsonElement> previewArguments = new Dictionary<string, JsonElement>
        {
            ["preview"] = JsonSerializer.SerializeToElement(true)
        };
        return McpToolCatalog.Tools
            .Where(tool => tool.Name != "mail_calendar_respond_ui")
            .Where(tool => tool.Category switch
            {
                "Contacts" => personalInformationService is not null,
                "Calendar" when tool.Name.StartsWith("calendar_", StringComparison.Ordinal) =>
                    personalInformationService is not null,
                "AI" => aiService is not null,
                _ => true
            })
            .Where(tool => tool.Name != "mail_calendar_invites" ||
                           client.Policy.Can(AgentPermission.ReadMail))
            .Where(tool => Authorize(client, tool, emptyArguments).Kind != McpAuthorizationKind.Denied ||
                           (tool.Name == "mail_bulk_delete" &&
                            Authorize(client, tool, previewArguments).Kind != McpAuthorizationKind.Denied))
            .Select(McpToolSchemaFactory.CreateDescriptor)
            .ToArray();
    }

    public async Task<McpToolCallResult> ExecuteAsync(
        AgentClient client,
        McpToolCall call,
        CancellationToken cancellationToken)
    {
        var availability = applicationExtent.Availability(TapalAppEffect.Helpers);
        if (!availability.IsAvailable) return McpToolCallResult.Error(availability.Reason!);
        if (McpDraftCodec.IsTool(call.Name))
        {
            try { call = call with { Arguments = new McpDraftCodec(cancellationToken).Capture(call.Name, call.Arguments) }; }
            catch (McpDraftCodecException error) { return DraftFailure(error.IsLimit ? "draft_payload_limit" : "invalid_draft_payload"); }
            catch (OperationCanceledException) { return DraftFailure("draft_cancelled_before_dispatch"); }
            catch (Exception) { return DraftFailure("invalid_draft_payload"); }
        }

        var permission = await admission.ReadAsync(cancellationToken);
        if (permission != HelperAccessPermission.Allowed)
        {
            return McpToolCallResult.Error(HelperAccessAdmission.DenialMessage(permission));
        }

        var tool = McpToolCatalog.Tools.FirstOrDefault(item => item.Name == call.Name);
        if (tool is null)
        {
            return McpToolCallResult.Error($"Unknown MCP tool: {call.Name}");
        }

        if (!rateLimiter.TryConsume(client, DateTimeOffset.UtcNow, out var retryAfter))
        {
            var denied = McpToolCallResult.Error(
                "Rate limit exceeded.",
                McpJson.Object(
                    ("status", "rate_limited"),
                    ("retryAfterSeconds", Math.Ceiling(retryAfter.TotalSeconds))));
            await RecordAsync(client, call.Name, "rate_limited", "Request denied by per-client rate limit", cancellationToken);
            return denied;
        }

        var authorization = Authorize(client, tool, call.Arguments);
        if (authorization.Kind == McpAuthorizationKind.Denied)
        {
            await RecordAsync(client, call.Name, "denied", authorization.Detail, cancellationToken);
            return McpToolCallResult.Error(
                authorization.Detail,
                McpJson.Object(
                    ("status", "denied"),
                    ("tool", call.Name),
                    ("clientId", client.Id)));
        }

        if (authorization.Kind == McpAuthorizationKind.RequiresConfirmation)
        {
            await RecordAsync(client, call.Name, "requires_confirmation", authorization.Detail, cancellationToken);
            return McpToolCallResult.Success(
                authorization.Detail,
                McpJson.Object(
                    ("status", "requires_confirmation"),
                    ("tool", call.Name),
                    ("clientId", client.Id),
                    ("policy", McpClientPolicies.Describe(client.Policy))));
        }

        if (McpCalendarMutationCodec.IsTool(call.Name))
            return await ExecuteCalendarEditToolAsync(client, call, cancellationToken);
        if (McpDraftCodec.IsTool(call.Name) && !McpDraftCodec.IsSend(call.Arguments))
            return await ExecuteDraftToolAsync(client, call, cancellationToken);

        McpToolCallResult result;
        try
        {
            McpOrdinaryArgumentAdmission.Validate(call.Name, call.Arguments);
            result = await ExecuteAllowedAsync(client, call, cancellationToken);
        }
        catch (McpOrdinaryArgumentLimitException)
        {
            result = McpToolCallResult.Error(
                "MCP list or message identifier exceeds its finite limit; no tool action was dispatched.",
                McpJson.Object(("status", "argument_limit"), ("tool", call.Name)));
        }
        catch (McpOrdinaryBatchShapeException)
        {
            result = McpToolCallResult.Error(
                "mail_batch requires an operations array of tool/name objects with optional object arguments; no nested tool was dispatched.",
                McpJson.Object(("status", "invalid_batch"), ("tool", call.Name)));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A downstream failure can occur after a mutation has committed.
            // Never expose its message to the helper or audit it as a tool result.
            result = McpToolCallResult.Error(
                "The MCP tool outcome could not be confirmed. Review current state before retrying.",
                McpJson.Object(("status", "outcome_unknown"), ("tool", call.Name)));
        }

        // Dispatch has finished. An audit storage/subscriber failure cannot turn
        // a completed action into a failed tool call and encourage its replay.
        try
        {
            await RecordAsync(
                client,
                call.Name,
                result.IsError ? "error" : "allowed",
                result.Message,
                cancellationToken);
        }
        catch (Exception)
        {
            var message = $"{result.Message} Audit recording could not be confirmed; the operation result is preserved.";
            if (result.StructuredContent is JsonObject content)
            {
                var details = (JsonObject)content.DeepClone();
                details["auditAttention"] = true;
                return result with { Message = message, StructuredContent = details };
            }

            return result with { Message = message };
        }

        return result;
    }

    private async Task<McpToolCallResult> ExecuteAllowedAsync(
        AgentClient client,
        McpToolCall call,
        CancellationToken cancellationToken) =>
        call.Name switch
        {
            "mail_accounts" => await ListAccountsAsync(cancellationToken),
            "mail_account_stats" => await MailAccountStatsAsync(call.Arguments, cancellationToken),
            "mail_count" => await MailCountAsync(call.Arguments, cancellationToken),
            "mail_count_all" => await MailCountAllAsync(cancellationToken),
            "mail_stats_all" => await MailStatsAllAsync(cancellationToken),
            "mail_list" => await ListMessagesAsync(call.Arguments, cancellationToken),
            "mail_read" => await ReadMessageAsync(call.Arguments, cancellationToken),
            "mail_search" => await SearchAsync(call.Arguments, cancellationToken),
            "mail_triage" => await TriageAsync(call.Arguments, cancellationToken),
            "mail_categorize" => await CategorizeAsync(call.Arguments, cancellationToken),
            "mail_compose" => await ComposeAsync(call.Arguments, cancellationToken),
            "mail_reply" => await ReplyAsync(call.Arguments, cancellationToken),
            "mail_forward" => await ForwardAsync(call.Arguments, cancellationToken),
            "mail_mark_read" => await MarkReadAsync(call.Arguments, cancellationToken),
            "mail_flag" => await FlagAsync(call.Arguments, cancellationToken),
            "mail_move" => await MoveAsync(call.Arguments, cancellationToken),
            "mail_batch" => await BatchAsync(client, call.Arguments, cancellationToken),
            "mail_trash" => await TrashAsync(call.Arguments, cancellationToken),
            "mail_bulk_delete" => await BulkDeleteAsync(call.Arguments, cancellationToken),
            "mail_calendar_invites" => await CalendarInvitesAsync(call.Arguments, cancellationToken),
            "mail_calendar_respond" => await CalendarRespondAsync(call.Arguments, cancellationToken),
            "mail_calendar_respond_ui" => McpToolCallResult.Error("Mail.app UI automation is not used by the native Tapal client; use mail_calendar_respond for iMIP replies."),
            "calendar_list" => await CalendarListAsync(cancellationToken),
            "calendar_events" => await CalendarEventsAsync(call.Arguments, cancellationToken),
            "calendar_search" => await CalendarSearchAsync(call.Arguments, cancellationToken),
            "contact_list" => await ContactListAsync(call.Arguments, cancellationToken),
            "contact_search" => await ContactSearchAsync(call.Arguments, cancellationToken),
            "contact_card" => await ContactCardAsync(call.Arguments, cancellationToken),
            "ai_overview" => await AiOverviewAsync(call.Arguments, cancellationToken),
            "ai_summarize_thread" => await AiSummarizeThreadAsync(call.Arguments, cancellationToken),
            "ai_workflow" => await AiWorkflowAsync(call.Arguments, cancellationToken),
            _ => McpToolCallResult.Error($"{call.Name} is preserved in the compatibility catalog but not implemented in this phase.")
        };

    private static McpToolCallResult LegacySampleMailHeld() =>
        McpToolCallResult.Error(
            "Historical sample mail is held for local review.",
            McpJson.Object(("status", "legacy_sample_held")));

    // A legacy active-store sample account is never exposed to an MCP client,
    // including when its metadata no longer matches the original seed shape.
    private async Task<IReadOnlyList<MailAccount>> ListVisibleMailAccountsAsync(
        CancellationToken cancellationToken) =>
        (await queryService.ListAccountsAsync(cancellationToken))
            .Where(account => !LegacySampleMailboxIdentity.IsReservedAccountId(account.Id))
            .ToArray();

    private async Task<IReadOnlyList<MailFolder>> ListVisibleMailFoldersAsync(
        string? accountId, CancellationToken cancellationToken) =>
        LegacySampleMailboxIdentity.IsReservedAccountId(accountId)
            ? Array.Empty<MailFolder>()
            : (await queryService.ListFoldersAsync(accountId, cancellationToken))
                .Where(folder => !LegacySampleMailboxIdentity.IsReservedAccountId(folder.AccountId))
                .ToArray();

    private async Task<MailMessage?> ReadVisibleMailMessageAsync(
        string messageId, CancellationToken cancellationToken)
    {
        var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
        return message is not null &&
               LegacySampleMailboxIdentity.IsReservedAccountId(message.Summary.AccountId)
            ? null
            : message;
    }

    private async Task<McpToolCallResult> ListAccountsAsync(CancellationToken cancellationToken)
    {
        var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
        var folders = await ListVisibleMailFoldersAsync(null, cancellationToken);
        var result = McpJson.Array(accounts.Select(account =>
            McpJson.Object(
                ("id", account.Id),
                ("displayName", account.DisplayName),
                ("primaryAddress", account.PrimaryAddress),
                ("providerKind", account.ProviderKind.ToString()),
                ("isEnabled", account.IsEnabled),
                ("folders", McpJson.Array(folders
                    .Where(folder => folder.AccountId == account.Id)
                    .Select(folder => McpJson.Object(
                        ("id", folder.Id),
                        ("name", folder.Name),
                        ("kind", folder.Kind.ToString()),
                        ("totalCount", folder.TotalCount),
                        ("unreadCount", folder.UnreadCount))))))));
        var providerCapabilities = McpJson.Array(ProviderCapabilityMatrix.All.Select(profile =>
            McpJson.Object(
                ("id", profile.Id),
                ("displayName", profile.DisplayName),
                ("kind", profile.Kind.ToString()),
                ("status", profile.Status),
                ("capabilities", McpJson.Object(
                    ("supportsThreading", profile.Capabilities.SupportsThreading),
                    ("supportsLabels", profile.Capabilities.SupportsLabels),
                    ("supportsServerSearch", profile.Capabilities.SupportsServerSearch),
                    ("supportsIdle", profile.Capabilities.SupportsIdle),
                    ("supportsDrafts", profile.Capabilities.SupportsDrafts),
                    ("supportsHtmlCompose", profile.Capabilities.SupportsHtmlCompose),
                    ("supportsAttachments", profile.Capabilities.SupportsAttachments),
                    ("supportsCalendarInvites", profile.Capabilities.SupportsCalendarInvites),
                    ("supportsContacts", profile.Capabilities.SupportsContacts),
                    ("supportsPermanentDelete", profile.Capabilities.SupportsPermanentDelete))),
                ("setupNotes", profile.SetupNotes))));

        return McpToolCallResult.Success(
            $"{result.Count} account(s)",
            McpJson.Object(("accounts", result), ("providerCapabilities", providerCapabilities)));
    }

    private async Task<McpToolCallResult> MailAccountStatsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var accountId = StringArg(arguments, "accountId");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return LegacySampleMailHeld();
        var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
        var account = string.IsNullOrWhiteSpace(accountId)
            ? accounts.FirstOrDefault()
            : accounts.FirstOrDefault(item => item.Id == accountId);
        if (account is null)
        {
            return McpToolCallResult.Success("No accounts", McpJson.Object(("account", null)));
        }

        var folders = await ListVisibleMailFoldersAsync(account.Id, cancellationToken);
        return McpToolCallResult.Success(
            $"Stats for {account.DisplayName}",
            McpJson.Object(
                ("account", ToAccountDto(account)),
                ("total", folders.Sum(folder => folder.TotalCount)),
                ("unread", folders.Sum(folder => folder.UnreadCount)),
                ("folders", McpJson.Array(folders.Select(ToFolderDto)))));
    }

    private async Task<McpToolCallResult> MailCountAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var accountId = StringArg(arguments, "accountId");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return LegacySampleMailHeld();
        var folderId = StringArg(arguments, "folderId");
        var folders = await ListVisibleMailFoldersAsync(accountId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(folderId))
        {
            folders = folders.Where(folder => folder.Id == folderId).ToArray();
        }

        return McpToolCallResult.Success(
            $"{folders.Sum(folder => folder.TotalCount)} message(s)",
            McpJson.Object(
                ("total", folders.Sum(folder => folder.TotalCount)),
                ("unread", folders.Sum(folder => folder.UnreadCount))));
    }

    private async Task<McpToolCallResult> MailCountAllAsync(CancellationToken cancellationToken)
    {
        var folders = await ListVisibleMailFoldersAsync(null, cancellationToken);
        return McpToolCallResult.Success(
            $"{folders.Sum(folder => folder.TotalCount)} message(s)",
            McpJson.Object(
                ("total", folders.Sum(folder => folder.TotalCount)),
                ("unread", folders.Sum(folder => folder.UnreadCount))));
    }

    private async Task<McpToolCallResult> MailStatsAllAsync(CancellationToken cancellationToken)
    {
        var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
        var folders = await ListVisibleMailFoldersAsync(null, cancellationToken);
        var accountStats = McpJson.Array(accounts.Select(account => McpJson.Object(
            ("account", ToAccountDto(account)),
            ("total", folders.Where(folder => folder.AccountId == account.Id).Sum(folder => folder.TotalCount)),
            ("unread", folders.Where(folder => folder.AccountId == account.Id).Sum(folder => folder.UnreadCount)))));
        return McpToolCallResult.Success(
            "Mailbox stats",
            McpJson.Object(
                ("accounts", accountStats),
                ("total", folders.Sum(folder => folder.TotalCount)),
                ("unread", folders.Sum(folder => folder.UnreadCount))));
    }

    private async Task<McpToolCallResult> ListMessagesAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var page = Page(arguments);
        var accountId = StringArg(arguments, "accountId");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return LegacySampleMailHeld();
        var folderId = StringArg(arguments, "folderId");

        PageResult<MailMessageSummary> messages;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            messages = await queryService.ListUnifiedInboxAsync(page, cancellationToken);
        }
        else
        {
            var folders = await ListVisibleMailFoldersAsync(accountId, cancellationToken);
            var folder = string.IsNullOrWhiteSpace(folderId)
                ? folders.FirstOrDefault(item => item.Kind == WellKnownFolder.Inbox) ?? folders.FirstOrDefault()
                : folders.FirstOrDefault(item => item.Id == folderId);
            if (folder is null)
            {
                return McpToolCallResult.Error(
                    "Folder not found.",
                    McpJson.Object(("status", "not_found"), ("accountId", accountId), ("folderId", folderId)));
            }

            messages = await queryService.ListMessagesAsync(accountId, folder.Id, page, cancellationToken);
        }

        return McpToolCallResult.Success(
            $"{messages.Total} message(s)",
            PageJson(messages, messages.Items.Select(ToSummaryDto)));
    }

    private async Task<McpToolCallResult> ReadMessageAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var messageId = RequiredString(arguments, "messageId");
        var message = await ReadVisibleMailMessageAsync(messageId, cancellationToken);
        if (message is null)
        {
            return McpToolCallResult.Error(
                "Message not found.",
                McpJson.Object(("status", "not_found"), ("messageId", messageId)));
        }

        if (HasMalformedAttachmentContainer(message))
            return McpToolCallResult.Error("Message attachment metadata needs review; content was held.",
                McpJson.Object(("status", "content_unavailable"), ("messageId", message.Summary.Id)));
        var calendar = ProjectCalendarBody(message, cancellationToken);
        return McpToolCallResult.Success(
            message.Summary.Subject,
            McpJson.Object(
                ("status", message.HasUsableProjection ? "available" : "content_unavailable"),
                ("summary", ToSummaryDto(message.Summary)),
                ("contentObservation", ContentObservationJson(message)),
                ("plainTextBody", message.HasUsableProjection ? message.PlainTextBody : null),
                ("htmlBody", message.HasUsableProjection ? message.HtmlBody : null),
                ("calendarProjectionStatus", calendar.Status),
                ("calendarProjectionScope", "complete_plain_text_body_only"),
                ("attachmentsUninspectedForCalendar", calendar.HasUninspectedAttachment),
                ("calendarEvents", McpJson.Array(calendar.Invites.Select(ToCalendarInviteDto))),
                ("attachments", message.HasUsableProjection ? McpJson.Array(message.Attachments.Select(attachment => McpJson.Object(
                    ("id", attachment.Id),
                    ("fileName", attachment.FileName),
                    ("contentType", attachment.ContentType),
                    ("sizeBytes", attachment.SizeBytes)))) : new JsonArray()),
                ("isBodyTruncated", message.IsBodyTruncated)));
    }

    private sealed record CalendarBodyProjection(
        IReadOnlyList<ParsedCalendarInvite> Invites,
        string Status,
        bool HasUninspectedAttachment);

    private static bool HasMalformedAttachmentContainer(MailMessage message) =>
        message.Attachments is null || message.Attachments.Any(attachment => attachment is null);

    private CalendarBodyProjection ProjectCalendarBody(MailMessage message, CancellationToken cancellationToken)
    {
        // No attachment bytes are inspected in this route. Filename and MIME
        // metadata cannot prove that even a differently named part is unrelated
        // to the calendar response. Hold response preparation for any attachment.
        var attachmentsUninspected = message.Attachments is null || message.Attachments.Count > 0;
        if (HasMalformedAttachmentContainer(message) || !message.HasUsableProjection)
            return new([], "content_unavailable", attachmentsUninspected);

        // A mail body is not an ICS document merely because arbitrary prose or
        // HTML happens to contain calendar markers. Attachment bytes require a
        // separate owner-bound read and are never synthesized into this source.
        var body = message.PlainTextBody;
        if (body is null || body.Length > McpCalendarBodyLimits.MaximumInputCharacters)
            return new([], "source_held", attachmentsUninspected);
        var trimmed = body.Trim();
        if (!trimmed.StartsWith("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase) ||
            !trimmed.EndsWith("END:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            return new([], body.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)
                ? "source_held" : "no_calendar_body", attachmentsUninspected);
        try
        {
            var invites = icsCalendarService.ParseInvites(trimmed, McpCalendarBodyLimits, cancellationToken);
            return new(invites, "complete_plain_text_body", attachmentsUninspected);
        }
        catch (IcsParseException)
        {
            return new([], "source_held", attachmentsUninspected);
        }
    }

    private static JsonObject ContentObservationJson(MailMessage message) => McpJson.Object(
        ("status", message.ContentObservation.Status),
        ("hasProviderHistory", message.ContentObservation.HasProviderHistory),
        ("hasUsableProjection", message.HasUsableProjection),
        ("diagnostics", McpJson.Array(message.ContentObservation.Diagnostics)));

    private static McpToolCallResult ContentUnavailableResult(MailMessage message) =>
        McpToolCallResult.Error("Message content is unavailable; this content action was held.",
            McpJson.Object(("status", "content_unavailable"), ("messageId", message.Summary.Id),
                ("contentObservation", ContentObservationJson(message))));

    private async Task<McpToolCallResult> SearchAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var query = StringArg(arguments, "query", "q") ?? string.Empty;
        var accountIds = StringListArg(arguments, "accountIds", "accounts");
        if (accountIds.Any(LegacySampleMailboxIdentity.IsReservedAccountId))
            return LegacySampleMailHeld();
        var messages = await queryService.SearchAsync(
            new MailSearchQuery(
                query,
                accountIds,
                StringArg(arguments, "folderId"),
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: BoolArg(arguments, false, "unreadOnly"),
                FlaggedOnly: BoolArg(arguments, false, "flaggedOnly")),
            Page(arguments),
            cancellationToken);

        return McpToolCallResult.Success(
            $"{messages.Total} search result(s)",
            PageJson(messages, messages.Items.Select(ToSummaryDto)));
    }

    private async Task<McpToolCallResult> TriageAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var messages = await queryService.ListUnifiedInboxAsync(
            new PageRequest(0, IntArg(arguments, 50, "limit")),
            cancellationToken);
        var triage = categorizationService.Triage(messages.Items);
        var triagedMessages = McpJson.Array(triage.Messages.Select(message => McpJson.Object(
            ("summary", ToSummaryDto(message.Summary)),
            ("priority", message.Priority.ToString()),
            ("label", message.Label))));

        return McpToolCallResult.Success(
            "Inbox triage",
            McpJson.Object(
                ("inboxSample", messages.Items.Count),
                ("totalUnread", triage.TotalUnread),
                ("messages", triagedMessages)));
    }

    private async Task<McpToolCallResult> CategorizeAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var messageId = StringArg(arguments, "messageId");
        var messages = new List<MailMessageSummary>();
        if (!string.IsNullOrWhiteSpace(messageId))
        {
            var message = await ReadVisibleMailMessageAsync(messageId, cancellationToken);
            if (message is null)
            {
                return McpToolCallResult.Error(
                    "Message not found.",
                    McpJson.Object(("status", "not_found"), ("messageId", messageId)));
            }

            messages.Add(message.Summary);
        }
        else
        {
            var page = await queryService.ListUnifiedInboxAsync(new PageRequest(0, 25), cancellationToken);
            messages.AddRange(page.Items);
        }

        return McpToolCallResult.Success(
            "Categorized messages",
            McpJson.Object(
                ("categorization", McpGeneratedJson.ToNode(
                    categorizationService.Categorize(
                        messages,
                        limit: IntArg(arguments, messages.Count, "limit"))))));
    }

    private async Task<McpToolCallResult> ComposeAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var (account, request) = await BuildOutboundRequestAsync(arguments, cancellationToken);
        return await QueueOutboundAsync(
            account.Id,
            request,
            BoolArg(arguments, false, "send", "queueSend"),
            cancellationToken);
    }

    private async Task<McpToolCallResult> ReplyAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var original = await RequireMessageAsync(arguments, cancellationToken);
        if (!original.HasUsableProjection) return ContentUnavailableResult(original);
        BoundDraftSource(original, cancellationToken);
        var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
        var from = StringArg(arguments, "from")
            ?? accounts.FirstOrDefault(account => account.Id == original.Summary.AccountId)?.PrimaryAddress
            ?? string.Empty;
        var request = new SendMailRequest(
            from,
            [original.Summary.From],
            StringListArg(arguments, "cc"),
            StringListArg(arguments, "bcc"),
            PrefixSubject("Re:", StringArg(arguments, "subject") ?? original.Summary.Subject),
            StringArg(arguments, "body", "plainTextBody", "text") ?? (original.Summary.HasKnownDate
                ? $"\n\nOn {original.Summary.Date:u}, {original.Summary.From} wrote:\n{original.PlainTextBody}"
                : $"\n\n{original.Summary.From} wrote (date unknown):\n{original.PlainTextBody}"),
            StringArg(arguments, "htmlBody"),
            []);
        return await QueueOutboundAsync(
            original.Summary.AccountId,
            request,
            BoolArg(arguments, false, "send", "queueSend"),
            cancellationToken);
    }

    private async Task<McpToolCallResult> ForwardAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var original = await RequireMessageAsync(arguments, cancellationToken);
        if (!original.HasUsableProjection) return ContentUnavailableResult(original);
        BoundDraftSource(original, cancellationToken);
        // This compatibility endpoint cannot carry original attachment bytes.
        // Never label an attachment-stripped copy as a complete forward.
        if (original.Summary.HasAttachments || original.Attachments.Count != 0)
            return McpToolCallResult.Error("Forwarding this message requires its original attachments; no draft was queued.",
                McpJson.Object(("status", "attachment_forward_unavailable"), ("messageId", original.Summary.Id)));
        var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
        var request = new SendMailRequest(
            StringArg(arguments, "from")
            ?? accounts.FirstOrDefault(account => account.Id == original.Summary.AccountId)?.PrimaryAddress
            ?? string.Empty,
            StringListArg(arguments, "to"),
            StringListArg(arguments, "cc"),
            StringListArg(arguments, "bcc"),
            PrefixSubject("Fwd:", StringArg(arguments, "subject") ?? original.Summary.Subject),
            StringArg(arguments, "body", "plainTextBody", "text") ?? $"Forwarded message:\nFrom: {original.Summary.From}\nSubject: {original.Summary.Subject}\n\n{original.PlainTextBody}",
            StringArg(arguments, "htmlBody"),
            []);
        return await QueueOutboundAsync(
            original.Summary.AccountId,
            request,
            BoolArg(arguments, false, "send", "queueSend"),
            cancellationToken);
    }

    private async Task<McpToolCallResult> MarkReadAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var isRead = BoolArg(arguments, true, "isRead", "read");
        return await ApplyMessageMutationBatchAsync(
            MessageIds(arguments), "updated", "read-state", ("isRead", isRead),
            async (message, token) => new PreparedMessageMutation(
                isRead ? MessageOperationKind.MarkRead : MessageOperationKind.MarkUnread,
                new MarkReadMailOperation(await RemoteLocationAsync(message, token), isRead)),
            cancellationToken);
    }

    private async Task<McpToolCallResult> FlagAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var isFlagged = BoolArg(arguments, true, "isFlagged", "flagged");
        return await ApplyMessageMutationBatchAsync(
            MessageIds(arguments), "updated", "flag", ("isFlagged", isFlagged),
            async (message, token) => new PreparedMessageMutation(
                isFlagged ? MessageOperationKind.Flag : MessageOperationKind.Unflag,
                new FlagMailOperation(await RemoteLocationAsync(message, token), isFlagged)),
            cancellationToken);
    }

    private async Task<McpToolCallResult> MoveAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var folderId = RequiredString(arguments, "folderId", "destinationFolderId");
        return await ApplyMessageMutationBatchAsync(
            MessageIds(arguments), "moved", "move", ("folderId", folderId),
            async (message, token) =>
            {
                var folders = await ListVisibleMailFoldersAsync(message.Summary.AccountId, token);
                var destination = folders.FirstOrDefault(folder => folder.Id == folderId)
                    ?? throw new InvalidOperationException("The destination folder must belong to the message's account.");
                return new PreparedMessageMutation(
                    MessageOperationKind.Move,
                    new MoveMailOperation(
                        await RemoteLocationAsync(message, folders),
                        destination.ProviderPath ?? destination.Name),
                    destination.Id);
            }, cancellationToken);
    }

    private sealed record PreparedMessageMutation(
        MessageOperationKind Kind, object Payload, string? DestinationFolderId = null);

    private async Task<McpToolCallResult> ApplyMessageMutationBatchAsync(
        IReadOnlyList<string> messageIds,
        string completedStatus,
        string action,
        (string Name, object Value) option,
        Func<MailMessage, CancellationToken, Task<PreparedMessageMutation>> prepare,
        CancellationToken cancellationToken)
    {
        var acknowledged = new List<string>(messageIds.Count);
        var missing = new List<string>();
        for (var index = 0; index < messageIds.Count; index++)
        {
            var messageId = messageIds[index];
            MailMessage? message;
            try
            {
                message = await ReadVisibleMailMessageAsync(messageId, cancellationToken);
            }
            catch (Exception)
            {
                return MutationResult("partial", completedStatus, action, messageIds, acknowledged, missing,
                    messageId, null, index, option);
            }
            if (message is null)
            {
                missing.Add(messageId);
                continue;
            }
            if (!string.Equals(message.Summary.Id, messageId, StringComparison.Ordinal))
            {
                return MutationResult("partial", completedStatus, action, messageIds, acknowledged, missing,
                    messageId, null, index, option);
            }

            PreparedMessageMutation mutation;
            try
            {
                mutation = await prepare(message, cancellationToken);
            }
            catch (Exception)
            {
                return MutationResult("partial", completedStatus, action, messageIds, acknowledged, missing,
                    messageId, null, index, option);
            }

            try
            {
                await QueueOperationAsync(mutation.Kind, message.Summary.AccountId, messageId,
                    mutation.Payload, cancellationToken, mutation.DestinationFolderId);
                acknowledged.Add(messageId);
            }
            catch (McpQueueIdentityHeldException)
            {
                // Identity admission failed before any message/queue command was called.
                return MutationResult("partial", completedStatus, action, messageIds, acknowledged, missing,
                    messageId, null, index, option);
            }
            catch (Exception)
            {
                // The current local transaction may have committed before its acknowledgement failed.
                return MutationResult("uncertain", completedStatus, action, messageIds, acknowledged, missing,
                    null, messageId, index, option);
            }
        }

        var status = missing.Count == 0 ? completedStatus : acknowledged.Count == 0 ? "not_found" : "partial";
        return MutationResult(status, completedStatus, action, messageIds, acknowledged, missing,
            null, null, messageIds.Count, option);
    }

    private static McpToolCallResult MutationResult(
        string status,
        string completedStatus,
        string action,
        IReadOnlyList<string> requested,
        IReadOnlyList<string> acknowledged,
        IReadOnlyList<string> missing,
        string? heldMessageId,
        string? uncertainMessageId,
        int currentIndex,
        (string Name, object Value) option)
    {
        var content = McpJson.Object(
            ("status", status),
            ("requestedMessageIds", requested),
            ("messageIds", acknowledged),
            ("acknowledgedMessageIds", acknowledged),
            ("missingMessageIds", missing),
            ("heldMessageId", heldMessageId),
            ("uncertainMessageId", uncertainMessageId),
            ("notAttemptedMessageIds", requested.Skip(currentIndex + 1).ToArray()),
            ("acknowledgedCount", acknowledged.Count));
        content[option.Name] = McpJson.Node(option.Value);
        var message = status switch
        {
            "uncertain" => $"Acknowledged {acknowledged.Count} local {action} operation(s); the current result is uncertain. Observe the mailbox and operation queue before retrying.",
            "partial" when heldMessageId is not null => $"Acknowledged {acknowledged.Count} local {action} operation(s); a later message was held before mutation.",
            "partial" => $"Acknowledged {acknowledged.Count} local {action} operation(s); missing messages were not changed.",
            "not_found" => "No requested messages were found; no mutation was acknowledged.",
            _ => $"Acknowledged {acknowledged.Count} local {action} operation(s)."
        };
        return status == completedStatus
            ? McpToolCallResult.Success(message, content)
            : McpToolCallResult.Error(message, content);
    }

    private async Task<McpToolCallResult> BatchAsync(
        AgentClient client,
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        if (!arguments.TryGetValue("operations", out var operationsElement) ||
            operationsElement.ValueKind != JsonValueKind.Array)
        {
            return McpToolCallResult.Error("mail_batch requires an operations array.");
        }

        var results = new List<JsonObject>();
        var count = 0;
        foreach (var operation in operationsElement.EnumerateArray())
        {
            if (++count > 25)
            {
                results.Add(McpJson.Object(("status", "skipped"), ("reason", "Batch limit reached")));
                break;
            }

            var name = operation.TryGetProperty("tool", out var toolElement)
                ? toolElement.GetString()
                : operation.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(name) || name == "mail_batch")
            {
                results.Add(McpJson.Object(("status", "error"), ("reason", "Invalid batch tool")));
                continue;
            }

            if (name == "mail_draft_publish")
            {
                results.Add(McpJson.Object(("tool", name), ("status", "standalone_required"),
                    ("reason", "Draft publication requires a standalone call retaining the original saveIntent.")));
                continue;
            }
            if (McpCalendarMutationCodec.IsMutation(name))
            {
                results.Add(McpJson.Object(("tool", name), ("status", "standalone_required"),
                    ("reason", "Conditional calendar mutations require a standalone call.")));
                continue;
            }

            var hasArguments = operation.TryGetProperty("arguments", out var argumentElement) &&
                argumentElement.ValueKind == JsonValueKind.Object;
            IReadOnlyDictionary<string, JsonElement> args;
            if (McpDraftCodec.IsTool(name) && hasArguments)
            {
                var draftArguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                var valid = true;
                foreach (var property in argumentElement.EnumerateObject())
                {
                    if (draftArguments.Count >= 24 || property.Name.Length > 64 ||
                        !draftArguments.TryAdd(property.Name, property.Value)) { valid = false; break; }
                }
                if (!valid)
                {
                    results.Add(McpJson.Object(("tool", name), ("status", "invalid_draft_payload")));
                    continue;
                }
                // ExecuteAsync captures these immutable JSON values under its
                // bounded codec before its first await; do not clone huge values here.
                args = draftArguments;
            }
            else args = hasArguments ? ToDictionary(argumentElement) : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var result = await ExecuteAsync(client, new McpToolCall(name, args), cancellationToken);
            results.Add(McpJson.Object(
                ("tool", name),
                ("isError", result.IsError),
                ("message", result.Message),
                ("structuredContent", result.StructuredContent)));
        }

        return McpToolCallResult.Success("Batch complete", McpJson.Object(("results", results)));
    }

    private async Task<McpToolCallResult> TrashAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken) =>
        await TrashMessageIdsAsync(MessageIds(arguments), cancellationToken);

    private async Task<McpToolCallResult> TrashMessageIdsAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken)
    {
        return await ApplyMessageMutationBatchAsync(
            messageIds, "trashed", "trash", ("permanent", false),
            async (message, token) =>
            {
                var folders = await ListVisibleMailFoldersAsync(message.Summary.AccountId, token);
                var trash = folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Trash)
                    ?? throw new InvalidOperationException("The message's account has no available Trash folder.");
                return new PreparedMessageMutation(
                    MessageOperationKind.Delete,
                    new DeleteMailOperation(await RemoteLocationAsync(message, folders), Permanent: false),
                    trash.Id);
            }, cancellationToken);
    }

    private async Task<McpToolCallResult> BulkDeleteAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var category = StringArg(arguments, "category");
        IReadOnlyList<string>? selectedIds = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            var page = await queryService.ListUnifiedInboxAsync(
                new PageRequest(0, IntArg(arguments, 250, "limit")),
                cancellationToken);
            var categorization = categorizationService.Categorize(page.Items);
            var preview = categorizationService.PreviewCleanup(categorization, category);
            if (!BoolArg(arguments, false, "approved", "confirm"))
            {
                return McpToolCallResult.Success(
                    "Bulk cleanup preview",
                    McpJson.Object(
                        ("status", "preview"),
                        ("preview", McpGeneratedJson.ToNode(preview))));
            }

            selectedIds = preview.MessageIds.Distinct(StringComparer.Ordinal).ToArray();
            if (selectedIds.Count > McpOrdinaryArgumentAdmission.MaximumMessageIds ||
                selectedIds.Any(id => string.IsNullOrWhiteSpace(id) ||
                    id.Length > McpOrdinaryArgumentAdmission.MaximumIdentifierCharacters))
            {
                return McpToolCallResult.Error(
                    "Current category candidates exceed the finite message-ID limit; no trash operation was dispatched.",
                    McpJson.Object(("status", "argument_limit"), ("candidateCount", selectedIds.Count)));
            }
        }

        var previewOnly = BoolArg(arguments, false, "preview", "dryRun");
        if (previewOnly)
        {
            var previewIds = selectedIds ?? MessageIds(arguments);
            return McpToolCallResult.Success(
                $"Previewing {previewIds.Count} message(s)",
                McpJson.Object(
                    ("status", "preview"),
                    ("messageIds", previewIds),
                    ("permanent", false)));
        }

        if (selectedIds is { Count: 0 })
        {
            return McpToolCallResult.Success(
                "No current category candidates matched; no trash operation was dispatched.",
                McpJson.Object(("status", "no_matches"),
                    ("requestedMessageIds", Array.Empty<string>()),
                    ("messageIds", Array.Empty<string>()),
                    ("acknowledgedMessageIds", Array.Empty<string>()),
                    ("missingMessageIds", Array.Empty<string>()),
                    ("heldMessageId", null), ("uncertainMessageId", null),
                    ("notAttemptedMessageIds", Array.Empty<string>()),
                    ("acknowledgedCount", 0), ("permanent", false)));
        }

        return selectedIds is null
            ? await TrashAsync(arguments, cancellationToken)
            : await TrashMessageIdsAsync(selectedIds, cancellationToken);
    }

    private async Task<McpToolCallResult> CalendarInvitesAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var page = await queryService.ListUnifiedInboxAsync(
            new PageRequest(0, Math.Clamp(IntArg(arguments, 100, "limit"), 1, MaxPageSize)),
            cancellationToken);
        var invites = new List<JsonObject>();
        var heldMessages = 0;
        var missingMessages = 0;
        var uninspectedAttachmentMessages = 0;
        var resultLimitMessages = 0;
        var scannedMessages = 0;
        var projectedBytes = 0;
        var resultBudgetExhausted = false;
        foreach (var summary in page.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resultBudgetExhausted)
            {
                resultLimitMessages++;
                continue;
            }
            scannedMessages++;
            var message = await ReadVisibleMailMessageAsync(summary.Id, cancellationToken);
            if (message is null)
            {
                missingMessages++;
                continue;
            }
            if (message.Summary.Id != summary.Id || message.Summary.AccountId != summary.AccountId)
            {
                heldMessages++;
                continue;
            }
            if (message.Attachments is null || message.Attachments.Count > 0)
                uninspectedAttachmentMessages++;
            if (HasMalformedAttachmentContainer(message) || !message.HasUsableProjection)
            {
                heldMessages++;
                continue;
            }

            var calendar = ProjectCalendarBody(message, cancellationToken);
            if (calendar.Status == "source_held") heldMessages++;
            if (calendar.Invites.Count > MaxCalendarInviteItems - invites.Count)
            {
                resultBudgetExhausted = true;
                resultLimitMessages++;
                continue;
            }
            var projected = calendar.Invites.Select(invite => McpJson.Object(
                ("messageId", summary.Id),
                ("subject", summary.Subject),
                ("invite", ToCalendarInviteDto(invite)))).ToArray();
            var messageBytes = 0;
            foreach (var item in projected)
            {
                var itemBytes = JsonSerializer.SerializeToUtf8Bytes(item).Length;
                if (itemBytes > MaxCalendarInviteOutputBytes - projectedBytes - messageBytes)
                {
                    resultBudgetExhausted = true;
                    break;
                }
                messageBytes += itemBytes;
            }
            if (resultBudgetExhausted)
            {
                resultLimitMessages++;
                continue;
            }
            invites.AddRange(projected);
            projectedBytes += messageBytes;
        }

        return McpToolCallResult.Success(
            heldMessages + missingMessages + uninspectedAttachmentMessages + resultLimitMessages == 0
                ? $"{invites.Count} invite(s) in complete plain-text calendar bodies on the scanned page"
                : $"{invites.Count} invite(s) in verified bodies; some calendar sources were held or not scanned",
            McpJson.Object(("items", invites),
                ("status", heldMessages + missingMessages + uninspectedAttachmentMessages + resultLimitMessages == 0
                    ? "complete_for_scanned_body_page" : "partial"),
                ("calendarProjectionScope", "complete_plain_text_body_only"),
                ("pageMessages", page.Items.Count), ("scannedMessages", scannedMessages),
                ("sourceMessageTotal", page.Total),
                ("heldMessages", heldMessages), ("missingMessages", missingMessages),
                ("uninspectedAttachmentMessages", uninspectedAttachmentMessages),
                ("resultLimitMessages", resultLimitMessages),
                ("resultItemLimit", MaxCalendarInviteItems),
                ("resultOutputByteLimit", MaxCalendarInviteOutputBytes)));
    }

    private async Task<McpToolCallResult> CalendarRespondAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var message = await RequireMessageAsync(arguments, cancellationToken);
        if (HasMalformedAttachmentContainer(message))
            return McpToolCallResult.Error("Calendar attachment metadata needs review; no response was prepared.",
                McpJson.Object(("status", "calendar_source_held")));
        if (!message.HasUsableProjection) return ContentUnavailableResult(message);
        BoundDraftSource(message, cancellationToken);
        var calendar = ProjectCalendarBody(message, cancellationToken);
        if (calendar.Status == "source_held" || calendar.HasUninspectedAttachment)
            return McpToolCallResult.Error("Calendar source needs review; no response was prepared.",
                McpJson.Object(("status", "calendar_source_held")));
        if (calendar.Invites.Count != 1)
            return McpToolCallResult.Error(
                "Calendar response requires exactly one verified event; no response was prepared.",
                McpJson.Object(("status", "calendar_source_held")));
        var invite = calendar.Invites[0];
        if (!string.Equals(invite.Method, "REQUEST", StringComparison.Ordinal) ||
            string.Equals(invite.Status, "CANCELLED", StringComparison.Ordinal))
            return McpToolCallResult.Error(
                "Calendar response requires an active meeting request; no response was prepared.",
                McpJson.Object(("status", "calendar_source_held")));

        var attendeeEmail = RequiredString(arguments, "attendeeEmail", "attendee");
        if (string.IsNullOrWhiteSpace(invite.Event.OrganizerEmail) ||
            invite.Event.AttendeeEmails is null ||
            !invite.Event.AttendeeEmails.Contains(attendeeEmail, StringComparer.OrdinalIgnoreCase))
            return McpToolCallResult.Error(
                "Calendar response attendee or organizer needs review; no response was prepared.",
                McpJson.Object(("status", "calendar_source_held")));
        var response = ParseInviteResponse(StringArg(arguments, "response", "status", "mode") ?? "tentative");
        string replyIcs;
        try
        {
            replyIcs = icsCalendarService.GenerateReply(
                invite, attendeeEmail, response, MaxCalendarReplyOutputBytes, cancellationToken);
        }
        catch (IcsGenerationException exception) when (exception.Reason == IcsGenerationFailureReason.OutputLimitExceeded)
        {
            return McpToolCallResult.Error("Calendar reply exceeds the safe output limit; no response was prepared or queued.",
                McpJson.Object(("status", "calendar_reply_limit")));
        }
        catch (Exception exception) when (exception is IcsGenerationException or ArgumentException)
        {
            return McpToolCallResult.Error("Calendar source cannot produce a verified reply; no response was prepared or queued.",
                McpJson.Object(("status", "calendar_reply_source_held")));
        }
        var subject = $"{response}: {invite.Event.Summary}";
        var plainTextBody = $"Calendar response: {response}\n\n{replyIcs}";
        if (subject.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            plainTextBody.Length > DraftRequestCapture.MaximumTextCharacters ||
            attendeeEmail.Length > DraftRequestCapture.MaximumReferenceCharacters ||
            invite.Event.OrganizerEmail.Length > DraftRequestCapture.MaximumReferenceCharacters)
            return McpToolCallResult.Error("Calendar response exceeds the safe draft limit; no response was prepared or queued.",
                McpJson.Object(("status", "calendar_reply_limit")));
        var inviteOutput = ToCalendarInviteDto(invite);
        var replyOutput = McpJson.Object(("replyIcs", replyIcs), ("invite", inviteOutput));
        if (!FitsCalendarReplyOutput(replyOutput))
            return McpToolCallResult.Error("Calendar reply result exceeds the safe output limit; no response was prepared or queued.",
                McpJson.Object(("status", "calendar_reply_limit")));
        var send = BoolArg(arguments, false, "send", "queueSend");
        var request = new SendMailRequest(
            From: attendeeEmail,
            To: string.IsNullOrWhiteSpace(invite.Event.OrganizerEmail) ? [] : [invite.Event.OrganizerEmail],
            Cc: [],
            Bcc: [],
            Subject: subject,
            PlainTextBody: plainTextBody,
            HtmlBody: null,
            Attachments: []);
        var queued = await QueueOutboundAsync(
            message.Summary.AccountId,
            request,
            send,
            cancellationToken);

        // Draft preparation already contains the exact generated ICS in its
        // bounded saveIntent. Preserve its status and never relabel a hold/error.
        if (!send || queued.IsError) return queued;
        var completeOutput = McpJson.Object(("structuredContent", queued.StructuredContent),
            ("replyIcs", replyIcs), ("invite", inviteOutput));
        return FitsCalendarReplyOutput(completeOutput)
            ? McpToolCallResult.Success(queued.Message, completeOutput)
            : McpToolCallResult.Success("Send queued; calendar reply details exceeded the tool output limit.",
                queued.StructuredContent);
    }

    private static bool FitsCalendarReplyOutput(JsonNode output)
    {
        try
        {
            using var counter = new CalendarReplyCountingStream();
            JsonSerializer.Serialize(counter, output);
            return true;
        }
        catch (CalendarReplyOutputLimitException) { return false; }
    }

    private sealed class CalendarReplyOutputLimitException : IOException { }

    private sealed class CalendarReplyCountingStream : Stream
    {
        private int written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Charge(count);
        public override void Write(ReadOnlySpan<byte> buffer) => Charge(buffer.Length);

        private void Charge(int count)
        {
            if (count > MaxCalendarReplyOutputBytes - written) throw new CalendarReplyOutputLimitException();
            written += count;
        }
    }

    private async Task<McpToolCallResult> CalendarListAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var query = new CalendarOccurrenceQuery(now.AddDays(-1), now.AddDays(30), TimeZoneInfo.Utc);
        var result = await QueryCalendarOccurrencesAsync(query, cancellationToken);
        if (!result.IsComplete) return CalendarOccurrenceFailure(result, query);
        return McpToolCallResult.Success(
            "Tapal calendars stored on this device",
            McpJson.Object(
                ("isComplete", true), ("rangeStart", query.RangeStart), ("rangeEnd", query.RangeEnd),
                ("contextTimeZoneId", query.ContextTimeZone.Id), ("accountScope", "allStoredAccountsAndLocal"),
                ("calendars", McpJson.Array(new[]
                {
                    McpJson.Object(
                        ("id", "tapal-local"),
                        ("name", "Tapal calendars stored on this device"),
                        ("upcomingEvents", result.Expansion!.Total),
                        ("countKind", "occurrences"))
                })),
                ("observations", CalendarOccurrenceObservations(result)),
                ("observationCount", result.Expansion!.ObservationCount)));
    }

    private Task<McpToolCallResult> CalendarEventsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken) => CalendarOccurrencePageAsync(arguments, search: false, cancellationToken);

    private Task<McpToolCallResult> CalendarSearchAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken) => CalendarOccurrencePageAsync(arguments, search: true, cancellationToken);

    private async Task<McpToolCallResult> CalendarOccurrencePageAsync(
        IReadOnlyDictionary<string, JsonElement> arguments, bool search, CancellationToken cancellationToken)
    {
        var page = Page(arguments);
        var context = CalendarQueryContext(arguments);
        var (start, end) = CalendarOccurrenceRange(arguments);
        var text = search ? CalendarOccurrenceSearchText(arguments) : null;
        var query = new CalendarOccurrenceQuery(start, end, context, text);
        var result = await QueryCalendarOccurrencesAsync(query, cancellationToken);
        if (!result.IsComplete) return CalendarOccurrenceFailure(result, query);
        // Presentation paging follows complete source acquisition and expansion.
        var expansion = result.Expansion!;
        var items = expansion.Occurrences.Skip(page.Offset).Take(page.Limit).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        return McpToolCallResult.Success(
            $"{items.Length} of {expansion.Total} calendar occurrence(s)",
            McpJson.Object(
                ("isComplete", true),
                ("events", McpJson.Array(items.Select(item => ToCalendarOccurrenceDto(item, context)))),
                ("rangeStart", start), ("rangeEnd", end), ("contextTimeZoneId", context.Id),
                ("accountScope", "allStoredAccountsAndLocal"),
                ("total", expansion.Total), ("countKind", "occurrences"),
                ("offset", page.Offset), ("limit", page.Limit),
                ("hasMore", (long)page.Offset + items.Length < expansion.Total!.Value),
                ("observations", CalendarOccurrenceObservations(result)),
                ("observationCount", expansion.ObservationCount)));
    }

    private Task<CalendarOccurrenceQueryResult> QueryCalendarOccurrencesAsync(
        CalendarOccurrenceQuery query, CancellationToken cancellationToken) =>
        CalendarOccurrenceQueryService.QueryAsync(RequirePersonalInformationService(),
            new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], IncludeLocal: true),
            query, CalendarSourceReadLimits.Default, CalendarOccurrenceLimits.Default, cancellationToken);

    private static McpToolCallResult CalendarOccurrenceFailure(
        CalendarOccurrenceQueryResult result, CalendarOccurrenceQuery query) =>
        McpToolCallResult.Error("Calendar occurrences need review; no partial events or total are available.",
            McpJson.Object(("isComplete", false), ("status", "calendar_occurrences_incomplete"),
                ("sourceStatus", result.SourceStatus), ("sourceFailure", result.SourceFailure),
                ("expansionStatus", result.Expansion?.Status),
                ("rangeStart", query.RangeStart), ("rangeEnd", query.RangeEnd),
                ("contextTimeZoneId", query.ContextTimeZone.Id),
                ("observations", CalendarOccurrenceObservations(result)),
                ("observationCount", result.Expansion?.ObservationCount ?? 0)));

    private static JsonArray CalendarOccurrenceObservations(CalendarOccurrenceQueryResult result) =>
        McpJson.Array(result.Expansion?.Observations.Select(item => item.Code.ToString()).Distinct().ToArray() ?? []);

    private async Task<McpToolCallResult> ContactListAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequirePersonalInformationService();
        var page = Page(arguments);
        var contacts = await service.ListContactsAsync(
            new ContactQuery(string.Empty, page.Limit),
            page,
            cancellationToken);

        return McpToolCallResult.Success(
            $"{contacts.Items.Count} contact(s)",
            McpJson.Object(
                ("contacts", McpJson.Array(contacts.Items.Select(ToContactDto))),
                ("total", contacts.Total),
                ("hasMore", contacts.HasMore)));
    }

    private async Task<McpToolCallResult> ContactSearchAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequirePersonalInformationService();
        var page = Page(arguments);
        var contacts = await service.ListContactsAsync(
            new ContactQuery(StringArg(arguments, "query", "q") ?? string.Empty, page.Limit),
            page,
            cancellationToken);

        return McpToolCallResult.Success(
            $"{contacts.Items.Count} matching contact(s)",
            McpJson.Object(
                ("contacts", McpJson.Array(contacts.Items.Select(ToContactDto))),
                ("total", contacts.Total),
                ("hasMore", contacts.HasMore)));
    }

    private async Task<McpToolCallResult> ContactCardAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequirePersonalInformationService();
        var email = RequiredString(arguments, "email", "emailAddress");
        var card = await service.GetContactCardAsync(email, cancellationToken);
        return card is null
            ? McpToolCallResult.Success("No contact", McpJson.Object(("contact", null)))
            : McpToolCallResult.Success(
                "Contact card",
                McpJson.Object(("contact", ToContactCardDto(card))));
    }

    private async Task<McpToolCallResult> AiOverviewAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequireAiService();
        var overview = await service.GetOverviewAsync(AiOptions(arguments), cancellationToken);
        return McpToolCallResult.Success(
            overview.Options.IsEnabled ? "AI overview" : "Assistant disabled",
            McpJson.Object(
                ("enabled", overview.Options.IsEnabled),
                ("connector", McpGeneratedJson.ToNode(overview.Connector)),
                ("digest", McpGeneratedJson.ToNode(overview.Digest)),
                ("featuredThread", overview.FeaturedThread is null
                    ? null
                    : McpGeneratedJson.ToNode(overview.FeaturedThread)),
                ("priorityInbox", McpJson.Array(overview.PriorityInbox.Select(ToAiPriorityDto))),
                ("followUps", McpGeneratedJson.ToNode(overview.FollowUps.ToArray())),
                ("unsubscribeSuggestions", McpGeneratedJson.ToNode(overview.UnsubscribeSuggestions.ToArray())),
                ("meetingExtractions", McpGeneratedJson.ToNode(overview.MeetingExtractions.ToArray())),
                ("embeddingIndex", McpGeneratedJson.ToNode(overview.EmbeddingIndex)),
                ("policy", "AI tools suggest only; mail sends, deletes, and destructive cleanup remain gated by normal Tapal policy.")));
    }

    private async Task<McpToolCallResult> AiSummarizeThreadAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequireAiService();
        var threadId = RequiredString(arguments, "threadId", "thread");
        var summary = await service.SummarizeThreadAsync(threadId, AiOptions(arguments), cancellationToken);
        return summary is null
            ? McpToolCallResult.Success(
                "No thread summary",
                McpJson.Object(("threadId", threadId), ("summary", null)))
            : McpToolCallResult.Success(
                "Thread summary",
                McpJson.Object(("summary", McpGeneratedJson.ToNode(summary))));
    }

    private async Task<McpToolCallResult> AiWorkflowAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequireAiService();
        var workflow = ParseAiWorkflow(RequiredString(arguments, "workflow", "kind"));
        var result = await service.RunWorkflowAsync(
            new AiWorkflowRequest(
                workflow,
                StringArg(arguments, "messageId", "id"),
                IntArg(arguments, DefaultPageSize, "limit")),
            AiOptions(arguments),
            cancellationToken);
        return McpToolCallResult.Success(
            result.IsEnabled ? "AI workflow complete" : "Assistant disabled",
            McpJson.Object(
                ("result", McpGeneratedJson.ToNode(result)),
                ("policy", result.Disposition == AiActionDisposition.RequiresApproval
                    ? "Suggestions require explicit Tapal approval before any mail mutation."
                    : "Suggestions only; no mail mutation was performed.")));
    }

    private async Task<(MailAccount Account, SendMailRequest Request)> BuildOutboundRequestAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
        var accountId = StringArg(arguments, "accountId");
        var account = !string.IsNullOrWhiteSpace(accountId)
            ? accounts.FirstOrDefault(item => item.Id == accountId)
            : accounts.FirstOrDefault();
        if (account is null)
        {
            throw new InvalidOperationException("No local account is available.");
        }

        return (
            account,
            new SendMailRequest(
                StringArg(arguments, "from") ?? account.PrimaryAddress,
                StringListArg(arguments, "to"),
                StringListArg(arguments, "cc"),
                StringListArg(arguments, "bcc"),
                StringArg(arguments, "subject") ?? "(No subject)",
                StringArg(arguments, "body", "plainTextBody", "text") ?? string.Empty,
                StringArg(arguments, "htmlBody"),
                []));
    }

    private async Task<McpToolCallResult> QueueOutboundAsync(
        string accountId,
        SendMailRequest request,
        bool send,
        CancellationToken cancellationToken)
    {
        var recipientHold = await CheckOutboundBccHoldAsync(accountId, request.Bcc, cancellationToken);
        if (recipientHold is not null) return recipientHold;
        if (!send) return await PrepareMcpDraftAsync(accountId, request, cancellationToken);
        IQueueCreationIdentitySelection selection;
        try { selection = await CaptureMcpQueueSelectionAsync(accountId, cancellationToken); }
        catch (McpQueueIdentityHeldException) { return McpQueueIdentityHeld(accountId); }
        var pending = new QueuedMailOperation(
            Id: $"send-{Guid.NewGuid():N}", Kind: MessageOperationKind.Send, AccountId: accountId,
            MessageId: null, CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Send, request), AttemptCount: 0)
        { CreationIdentity = selection.Identity };
        IQueueCreationIdentityAdmission admission;
        try { admission = await AcquireMcpQueueSelectedAdmissionAsync(selection, cancellationToken); }
        catch (McpQueueIdentityHeldException) { return McpQueueIdentityHeld(accountId); }
        try
        {
            await using (admission)
            {
                var operation = await commandService.QueueOperationAsync(
                    pending with { CreationIdentity = admission.Identity }, admission, cancellationToken);
                return McpToolCallResult.Success(
                    "Send queued",
                    McpJson.Object(
                        ("status", "queued"),
                        ("operationId", operation.Id),
                        ("kind", operation.Kind.ToString()),
                        ("subject", request.Subject)));
            }
        }
        catch (Exception)
        {
            // The command may have committed before acknowledgement failed.
            return McpToolCallResult.Error(
                "The send queue outcome is unknown. Review this exact action before retrying.",
                McpJson.Object(("status", "outcome_unknown"), ("accountId", accountId),
                    ("operationId", pending.Id)));
        }
    }

    private async Task<McpToolCallResult?> CheckOutboundBccHoldAsync(
        string accountId, IReadOnlyList<string>? bcc, CancellationToken cancellationToken,
        QueuedMailOperation? original = null, string? folderId = null)
    {
        if (bcc is not { Count: > 0 }) return null;
        MailProviderKind? providerKind = null;
        try
        {
            var accounts = await ListVisibleMailAccountsAsync(cancellationToken);
            var matches = accounts.Where(account => account.Id == accountId).Take(2).ToArray();
            if (matches.Length == 1) providerKind = matches[0].ProviderKind;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A failed account read cannot establish that Bcc is safe for
            // another provider. Return a local hold before any queue write.
        }
        if (!OutboundRecipientPrivacyAdmission.IsBccHeld(providerKind, bcc)) return null;
        return McpToolCallResult.Error(OutboundRecipientPrivacyAdmission.HoldMessage(providerKind),
            McpJson.Object(("status", providerKind == MailProviderKind.Gmail
                    ? "gmail_bcc_privacy_hold" : "bcc_provider_unverified"),
                ("accountId", accountId), ("operationId", original?.Id),
                ("messageId", original?.MessageId), ("folderId", folderId),
                ("newLocalSaveAcknowledged", false)));
    }

    private async Task QueueOperationAsync(
        MessageOperationKind kind,
        string? accountId,
        string messageId,
        object payload,
        CancellationToken cancellationToken,
        string? destinationFolderId = null)
    {
        var resolvedAccountId = accountId;
        if (string.IsNullOrWhiteSpace(resolvedAccountId))
        {
            resolvedAccountId = (await ReadVisibleMailMessageAsync(messageId, cancellationToken))?.Summary.AccountId;
        }

        if (string.IsNullOrWhiteSpace(resolvedAccountId))
        {
            throw new InvalidOperationException("The message's account is unavailable for this operation.");
        }

        var selection = await CaptureMcpQueueSelectionAsync(resolvedAccountId, cancellationToken);
        var creationIdentity = selection.Identity;
        var operation = new QueuedMailOperation(
            Id: $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Kind: kind,
            AccountId: resolvedAccountId,
            MessageId: messageId,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(kind, payload),
            AttemptCount: 0)
        { CreationIdentity = creationIdentity };
        if (destinationFolderId is not null)
        {
            await using var retained = await AcquireMcpQueueSelectedAdmissionAsync(selection, cancellationToken);
            await commandService.ApplyMessageMoveOperationAsync(
                operation with { CreationIdentity = retained.Identity }, destinationFolderId,
                retained, cancellationToken);
        }
        else if (kind is MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread or
            MessageOperationKind.Flag or MessageOperationKind.Unflag)
        {
            await using var retained = await AcquireMcpQueueSelectedAdmissionAsync(selection, cancellationToken);
            await commandService.ApplyMessageStateOperationAsync(
                operation with { CreationIdentity = retained.Identity }, retained, cancellationToken);
        }
        else
        {
            await using var retained = await AcquireMcpQueueSelectedAdmissionAsync(selection, cancellationToken);
            await commandService.QueueOperationAsync(
                operation with { CreationIdentity = retained.Identity }, retained, cancellationToken);
        }
    }

    private sealed class McpQueueIdentityHeldException : Exception { }

    private async Task<IQueueCreationIdentitySelection> CaptureMcpQueueSelectionAsync(
        string accountId, CancellationToken cancellationToken)
    {
        if (queueCreationIdentityIssuer is not IRetainedQueueCreationIdentityIssuer issuer)
            throw new McpQueueIdentityHeldException();
        try
        {
            var selection = await issuer.CaptureCurrentSelectionAsync(accountId, cancellationToken);
            if (selection.Identity.AccountId != accountId) throw new McpQueueIdentityHeldException();
            return selection;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new McpQueueIdentityHeldException();
        }
    }

    private async Task<IQueueCreationIdentityAdmission> AcquireMcpQueueSelectedAdmissionAsync(
        IQueueCreationIdentitySelection selection, CancellationToken cancellationToken)
    {
        if (queueCreationIdentityIssuer is not IRetainedQueueCreationIdentityIssuer issuer)
            throw new McpQueueIdentityHeldException();
        try { return await issuer.AcquireSameSelectedAdmissionAsync(selection, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new McpQueueIdentityHeldException();
        }
    }

    private async Task<QueueCreationIdentity> CaptureMcpQueueCreationIdentityAsync(
        string accountId, CancellationToken cancellationToken)
    {
        if (queueCreationIdentityIssuer is null) throw new McpQueueIdentityHeldException();
        try
        {
            var identity = await queueCreationIdentityIssuer.CaptureCurrentAsync(accountId, cancellationToken);
            if (identity is null || !string.Equals(identity.AccountId, accountId, StringComparison.Ordinal))
                throw new McpQueueIdentityHeldException();
            return identity;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new McpQueueIdentityHeldException();
        }
    }

    private async Task RequireSameMcpQueueCreationIdentityAsync(
        QueueCreationIdentity identity, CancellationToken cancellationToken)
    {
        if (queueCreationIdentityIssuer is null) throw new McpQueueIdentityHeldException();
        try { await queueCreationIdentityIssuer.RequireSameCurrentAsync(identity, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new McpQueueIdentityHeldException();
        }
    }

    private static McpToolCallResult McpQueueIdentityHeld(string accountId) =>
        McpToolCallResult.Error("The selected account identity needs review; no new local queue action was attempted.",
            McpJson.Object(("status", "queue_creation_identity_held"), ("accountId", accountId)));

    private async Task<RemoteMessageLocation> RemoteLocationAsync(
        MailMessage message,
        CancellationToken cancellationToken) =>
        await RemoteLocationAsync(
            message,
            await ListVisibleMailFoldersAsync(message.Summary.AccountId, cancellationToken));

    private static Task<RemoteMessageLocation> RemoteLocationAsync(
        MailMessage message,
        IReadOnlyList<MailFolder> folders)
    {
        var folder = folders.FirstOrDefault(item => item.Id == message.Summary.FolderId);
        return Task.FromResult(new RemoteMessageLocation(
            folder?.ProviderPath ?? folder?.Name ?? message.Summary.FolderId,
            message.Summary.ProviderMessageId ?? message.Summary.Id));
    }

    private async Task<MailMessage> RequireMessageAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var messageId = RequiredString(arguments, "messageId");
        var message = await ReadVisibleMailMessageAsync(messageId, cancellationToken);
        return message ?? throw new InvalidOperationException($"Message not found: {messageId}");
    }

    private async Task RecordAsync(
        AgentClient client,
        string toolName,
        string outcome,
        string detail,
        CancellationToken cancellationToken)
    {
        await auditSink.RecordAsync(
            new McpAuditEvent(
                DateTimeOffset.UtcNow,
                client.Id,
                client.DisplayName,
                toolName,
                outcome,
                detail),
            cancellationToken);
    }

    private static McpAuthorizationDecision Authorize(
        AgentClient client,
        McpToolDefinition tool,
        IReadOnlyDictionary<string, JsonElement> arguments)
    {
        if (tool.Name == "mail_draft_publish")
            return Require(client.Policy.Can(AgentPermission.DraftMail), "Client cannot publish drafts.");
        if (tool.Name == "mail_calendar_invites" &&
            !client.Policy.Can(AgentPermission.ReadMail))
            return McpAuthorizationDecision.Denied("Reading mail invites requires mail-read permission.");
        if (tool.Name == "mail_calendar_respond")
        {
            if (!client.Policy.Can(AgentPermission.ReadMail) || !client.Policy.Can(AgentPermission.ReadCalendar) ||
                !client.Policy.Can(AgentPermission.DraftMail))
                return McpAuthorizationDecision.Denied("Calendar mail responses require mail-read, calendar-read and draft permissions.");
            var send = McpDraftCodec.IsSend(arguments);
            var sendDecision = send ? AuthorizeMailSend(client) : McpAuthorizationDecision.Allowed();
            if (sendDecision.Kind == McpAuthorizationKind.Denied) return sendDecision;
            var calendar = RequireCalendarMutation(client);
            if (calendar.Kind != McpAuthorizationKind.Allowed) return calendar;
            return sendDecision;
        }
        if (tool.Category == "Calendar")
        {
            return tool.ReadOnly
                ? Require(client.Policy.Can(AgentPermission.ReadCalendar), "Client cannot read calendar data.")
                : RequireCalendarMutation(client);
        }

        if (tool.Category == "Contacts")
        {
            return Require(client.Policy.Can(AgentPermission.ReadContacts), "Client cannot read contacts.");
        }

        if (tool.Category == "AI")
        {
            if (!client.Policy.Can(AgentPermission.ReadMail) || !client.Policy.Can(AgentPermission.UseAi))
                return McpAuthorizationDecision.Denied("Client cannot use AI mail analysis.");
            if (tool.Name == "ai_workflow" &&
                ParseAiWorkflowOrNull(StringArg(arguments, "workflow", "kind") ?? string.Empty) == AiWorkflowKind.MeetingPrep)
                return Require(client.Policy.Can(AgentPermission.ReadCalendar), "Meeting prep requires calendar-read permission.");
            return McpAuthorizationDecision.Allowed();
        }

        if (tool.ReadOnly)
        {
            return Require(client.Policy.Can(AgentPermission.ReadMail), "Client cannot read mail.");
        }

        if (tool.Name is "mail_compose" or "mail_reply" or "mail_forward")
        {
            if ((tool.Name is "mail_reply" or "mail_forward") && !client.Policy.Can(AgentPermission.ReadMail))
                return McpAuthorizationDecision.Denied("Reading source mail to prepare a draft requires mail-read permission.");
            if (!client.Policy.Can(AgentPermission.DraftMail))
            {
                return McpAuthorizationDecision.Denied("Client cannot create drafts.");
            }

            if (!BoolArg(arguments, false, "send", "queueSend"))
            {
                return McpAuthorizationDecision.Allowed();
            }

            return AuthorizeMailSend(client);
        }

        if (tool.Name is "mail_mark_read" or "mail_flag")
        {
            return Require(client.Policy.Can(AgentPermission.ModifyMail), "Client cannot modify mail state.");
        }

        if (tool.Name == "mail_move" && !client.Policy.Can(AgentPermission.ModifyMail))
            return McpAuthorizationDecision.Denied("Client cannot move mail.");

        if (tool.Name == "mail_bulk_delete" &&
            (BoolArg(arguments, false, "preview", "dryRun") ||
             (!string.IsNullOrWhiteSpace(StringArg(arguments, "category")) &&
              !BoolArg(arguments, false, "approved", "confirm"))))
        {
            return Require(client.Policy.Can(AgentPermission.ReadMail), "Client cannot preview bulk cleanup.");
        }

        if (tool.Destructive)
        {
            if (!client.Policy.Can(AgentPermission.ModifyMail) && !client.Policy.Can(AgentPermission.DeleteMail))
            {
                return McpAuthorizationDecision.Denied("Client cannot perform destructive mail actions.");
            }

            return client.Policy.DestructiveActions switch
            {
                DestructiveActionMode.Allow => McpAuthorizationDecision.Allowed(),
                DestructiveActionMode.ConfirmInApp => McpAuthorizationDecision.RequiresConfirmation("Destructive action requires in-app confirmation."),
                _ => McpAuthorizationDecision.Denied("Destructive actions are disabled for this client.")
            };
        }

        return McpAuthorizationDecision.Denied("Client policy does not allow this tool.");
    }

    private static McpAuthorizationDecision AuthorizeMailSend(AgentClient client)
    {
        if (!client.Policy.Can(AgentPermission.SendMail))
            return McpAuthorizationDecision.Denied("Client cannot send mail.");
        return client.Policy.SendActions switch
        {
            SendActionMode.Allow => McpAuthorizationDecision.Allowed(),
            SendActionMode.ConfirmInApp => McpAuthorizationDecision.RequiresConfirmation("Send requires in-app confirmation."),
            SendActionMode.DraftOnly => McpAuthorizationDecision.RequiresConfirmation("Client is draft-only; sending requires in-app confirmation."),
            _ => McpAuthorizationDecision.Denied("Client cannot send mail.")
        };
    }

    private static McpAuthorizationDecision RequireCalendarMutation(AgentClient client)
    {
        if (!client.Policy.Can(AgentPermission.ModifyCalendar))
        {
            return McpAuthorizationDecision.Denied("Client cannot modify calendar data.");
        }

        return client.Policy.DestructiveActions == DestructiveActionMode.Allow
            ? McpAuthorizationDecision.Allowed()
            : McpAuthorizationDecision.RequiresConfirmation("Calendar mutation requires in-app confirmation.");
    }

    private static McpAuthorizationDecision Require(bool condition, string detail) =>
        condition ? McpAuthorizationDecision.Allowed() : McpAuthorizationDecision.Denied(detail);

    private IPersonalInformationService RequirePersonalInformationService() =>
        personalInformationService ??
        throw new InvalidOperationException("Tapal personal information store is not available.");

    private IAiMailboxIntelligenceService RequireAiService() =>
        aiService ??
        throw new InvalidOperationException("Tapal AI service is not available.");

    private static McpToolCallResult EmptyCalendar(string message) =>
        McpToolCallResult.Success(message, McpJson.Object(("items", new JsonArray())));

    private static AiAnalysisOptions AiOptions(IReadOnlyDictionary<string, JsonElement> arguments) =>
        new(
            IsEnabled: true,
            UseLocalEmbeddings: BoolArg(arguments, false, "useLocalEmbeddings", "embeddings"),
            AllowCloudConnectors: false,
            Limit: Math.Clamp(IntArg(arguments, DefaultPageSize, "limit"), 1, MaxPageSize));

    private static AiWorkflowKind ParseAiWorkflow(string value) =>
        ParseAiWorkflowOrNull(value) ?? throw new InvalidOperationException($"Unknown AI workflow: {value}");

    // Authorization and dispatch share one mapping so aliases cannot bypass calendar permission.
    private static AiWorkflowKind? ParseAiWorkflowOrNull(string value) =>
        value.Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "summarize_inbox" or "summary" or "digest" => AiWorkflowKind.SummarizeInbox,
            "prepare_reply" or "reply" => AiWorkflowKind.PrepareReply,
            "clean_newsletters" or "newsletters" or "cleanup" => AiWorkflowKind.CleanNewsletters,
            "extract_tasks" or "tasks" => AiWorkflowKind.ExtractTasks,
            "meeting_prep" or "meetings" => AiWorkflowKind.MeetingPrep,
            "follow_up_reminders" or "follow_ups" or "followups" => AiWorkflowKind.FollowUpReminders,
            _ => null
        };

    private static PageRequest Page(IReadOnlyDictionary<string, JsonElement> arguments) =>
        new(
            Math.Max(0, IntArg(arguments, 0, "offset")),
            Math.Clamp(IntArg(arguments, DefaultPageSize, "limit"), 1, MaxPageSize));

    private static JsonObject PageJson<T>(PageResult<T> page, IEnumerable<JsonObject> items) =>
        McpJson.Object(
            ("offset", page.Offset),
            ("limit", page.Limit),
            ("total", page.Total),
            ("hasMore", page.HasMore),
            ("items", McpJson.Array(items)));

    private static IReadOnlyList<string> MessageIds(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var ids = StringListArg(arguments, "messageIds", "ids");
        var single = StringArg(arguments, "messageId", "id");
        if (single?.Length > McpOrdinaryArgumentAdmission.MaximumIdentifierCharacters)
            throw new McpOrdinaryArgumentLimitException();
        if (!string.IsNullOrWhiteSpace(single))
        {
            ids = ids.Concat([single]).ToArray();
        }

        if (ids.Count == 0)
        {
            throw new InvalidOperationException("At least one messageId is required.");
        }

        var distinct = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length > McpOrdinaryArgumentAdmission.MaximumMessageIds)
            throw new McpOrdinaryArgumentLimitException();
        return distinct;
    }

    private static IReadOnlyDictionary<string, JsonElement> ToDictionary(JsonElement element)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            // The parent batch JSON remains alive through awaited nested dispatch.
            dictionary[property.Name] = property.Value;
        }

        return dictionary;
    }

    private static string RequiredString(
        IReadOnlyDictionary<string, JsonElement> arguments,
        params string[] names) =>
        StringArg(arguments, names) ??
        throw new InvalidOperationException($"{string.Join(" or ", names)} is required.");

    private static string? StringArg(
        IReadOnlyDictionary<string, JsonElement> arguments,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetValue(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }

            if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                return value.ToString();
            }
        }

        return null;
    }

    private static int IntArg(
        IReadOnlyDictionary<string, JsonElement> arguments,
        int fallback,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (arguments.TryGetValue(name, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number))
            {
                return number;
            }
        }

        return fallback;
    }

    private static bool BoolArg(
        IReadOnlyDictionary<string, JsonElement> arguments,
        bool fallback,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetValue(name, out var value))
            {
                continue;
            }

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }

            if (value.ValueKind == JsonValueKind.String &&
                bool.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return fallback;
    }

    private static DateTimeOffset? DateArg(
        IReadOnlyDictionary<string, JsonElement> arguments,
        params string[] names)
    {
        var value = StringArg(arguments, names);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static IReadOnlyList<string> StringListArg(
        IReadOnlyDictionary<string, JsonElement> arguments,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetValue(name, out var value))
            {
                continue;
            }

            if (name is "messageIds" or "ids" or "accountIds" or "accounts" or "to" or "cc" or "bcc")
                McpOrdinaryArgumentAdmission.ValidateList(name, value);

            if (value.ValueKind == JsonValueKind.Array)
            {
                return value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .ToArray();
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()
                    ?.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(item => item.Length > 0)
                    .ToArray() ?? [];
            }
        }

        return [];
    }

    private static IReadOnlyList<int> IntListArg(
        IReadOnlyDictionary<string, JsonElement> arguments,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetValue(name, out var value))
            {
                continue;
            }

            IEnumerable<int> values = value.ValueKind switch
            {
                JsonValueKind.Array => value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out _))
                    .Select(item =>
                    {
                        item.TryGetInt32(out var parsed);
                        return parsed;
                    }),
                JsonValueKind.String => value.GetString()
                    ?.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(part => int.TryParse(part, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : -1) ?? [],
                JsonValueKind.Number when value.TryGetInt32(out var number) => [number],
                _ => []
            };

            return values
                .Where(minutes => minutes is >= 0 and <= 10080)
                .Distinct()
                .ToArray();
        }

        return [];
    }

    private static JsonObject ToAccountDto(MailAccount account) =>
        McpJson.Object(
            ("id", account.Id),
            ("displayName", account.DisplayName),
            ("primaryAddress", account.PrimaryAddress),
            ("providerKind", account.ProviderKind.ToString()),
            ("isEnabled", account.IsEnabled));

    private static JsonObject ToFolderDto(MailFolder folder) =>
        McpJson.Object(
            ("id", folder.Id),
            ("accountId", folder.AccountId),
            ("name", folder.Name),
            ("kind", folder.Kind.ToString()),
            ("providerPath", folder.ProviderPath),
            ("totalCount", folder.TotalCount),
            ("unreadCount", folder.UnreadCount));

    private static JsonObject ToSummaryDto(MailMessageSummary summary) =>
        McpJson.Object(
            ("id", summary.Id),
            ("accountId", summary.AccountId),
            ("folderId", summary.FolderId),
            ("from", summary.From),
            ("to", summary.To),
            ("cc", summary.Cc),
            ("subject", summary.Subject),
            ("bodyPreview", summary.BodyPreview),
            ("date", summary.HasKnownDate ? (DateTimeOffset?)summary.Date : null),
            ("hasKnownDate", summary.HasKnownDate),
            ("isRead", summary.IsRead),
            ("isFlagged", summary.IsFlagged),
            ("hasAttachments", summary.HasAttachments),
            ("threadId", summary.ThreadId));

    private static JsonObject ToCalendarInviteDto(ParsedCalendarInvite invite) =>
        McpJson.Object(
            ("method", invite.Method),
            ("status", invite.Status),
            ("id", invite.Event.Id),
            ("externalUid", invite.Event.ExternalUid),
            ("summary", invite.Event.Summary),
            ("startsAt", invite.Event.StartsAt),
            ("endsAt", invite.Event.EndsAt),
            ("location", invite.Event.Location),
            ("organizerEmail", invite.Event.OrganizerEmail),
            ("attendeeEmails", invite.Event.AttendeeEmails),
            ("recurrenceRule", invite.Event.RecurrenceRule),
            ("reminderMinutesBefore", invite.Event.ReminderMinutesBefore),
            ("reminderOffsetsMinutesBefore", invite.Event.ReminderOffsetsMinutesBefore),
            ("timeZoneId", invite.Event.TimeZoneId),
            ("availabilityStatus", invite.Event.AvailabilityStatus));

    private static TimeZoneInfo CalendarQueryContext(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var id = TimeZoneInfo.Utc.Id;
        if (arguments.TryGetValue("timeZoneId", out var value))
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 1024 } supplied)
                throw new ArgumentException("Calendar timeZoneId must identify an available system time zone.");
            id = supplied;
        }
        if (id.IndexOfAny([';', ':', '\r', '\n']) >= 0 || !CalendarTimeZoneIds.TryFind(id, out var zone))
            throw new ArgumentException("Calendar timeZoneId must identify an available system time zone.");
        return zone;
    }

    private static (DateTimeOffset Start, DateTimeOffset End) CalendarOccurrenceRange(
        IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var start = CalendarOccurrenceDate(arguments, "startsAfter", "from", "start");
        var end = CalendarOccurrenceDate(arguments, "endsBefore", "to", "end");
        if (start is null && end is null)
        {
            var now = DateTimeOffset.UtcNow;
            return (now.AddDays(-1), now.AddDays(30));
        }
        try
        {
            start ??= end!.Value.AddDays(-30);
            end ??= start.Value.AddDays(30);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ArgumentException("The supplied calendar range cannot form a finite thirty-day interval; provide both bounds.");
        }
        if (start.Value >= end.Value)
            throw new ArgumentException("Calendar startsAfter must be earlier than endsBefore.");
        return (start.Value, end.Value);
    }

    private static DateTimeOffset? CalendarOccurrenceDate(IReadOnlyDictionary<string, JsonElement> arguments,
        params string[] names)
    {
        DateTimeOffset? result = null;
        string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];
        foreach (var name in names)
        {
            if (!arguments.TryGetValue(name, out var value)) continue;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 64 } text ||
                !DateTimeOffset.TryParseExact(text, formats, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                throw new ArgumentException("Calendar range bounds must be ISO dates or timestamps; omitted offsets mean UTC.");
            if (result is not null && result.Value != parsed)
                throw new ArgumentException("Conflicting calendar range aliases were supplied.");
            result = parsed;
        }
        return result;
    }

    private static string CalendarOccurrenceSearchText(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        string? result = null;
        foreach (var name in new[] { "query", "q" })
        {
            if (!arguments.TryGetValue(name, out var value)) continue;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 65536 } text)
                throw new ArgumentException("Calendar query must be a string of at most 65536 characters.");
            if (result is not null && !string.Equals(result, text, StringComparison.Ordinal))
                throw new ArgumentException("Conflicting calendar search aliases were supplied.");
            result = text;
        }
        return result ?? string.Empty;
    }

    private static JsonObject ToCalendarOccurrenceDto(CalendarOccurrence occurrence, TimeZoneInfo context)
    {
        var item = occurrence.SourceEvent;
        var timing = occurrence.Timing;
        return McpJson.Object(
            ("occurrenceKey", occurrence.OccurrenceKey),
            ("masterEventId", occurrence.MasterEventId), ("sourceEventId", occurrence.SourceEventId),
            ("sourceAccountId", occurrence.SourceAccountId), ("originalStart", CalendarTemporalValueDto(occurrence.OriginalStart)),
            ("isSeriesMember", occurrence.IsSeriesMember), ("isSeriesStart", occurrence.IsSeriesStart), ("isOverride", occurrence.IsOverride),
            ("externalUid", item.ExternalUid), ("summary", item.Summary),
            ("startsAt", timing.StartsAt), ("endsAt", timing.EndsAt),
            ("location", item.Location), ("organizerEmail", item.OrganizerEmail), ("attendeeEmails", item.AttendeeEmails),
            ("reminderMinutesBefore", item.ReminderMinutesBefore), ("reminderOffsetsMinutesBefore", item.ReminderOffsetsMinutesBefore),
            ("availabilityStatus", item.AvailabilityStatus), ("contextTimeZoneId", context.Id),
            ("temporal", McpJson.Object(("start", CalendarTemporalValueDto(timing.Start)),
                ("end", CalendarTemporalValueDto(timing.End)), ("durationKind", timing.DurationKind),
                ("nominalDuration", timing.NominalDuration is null ? null : McpJson.Object(
                    ("nominalDays", timing.NominalDuration.NominalDays), ("elapsedSeconds", timing.NominalDuration.ElapsedSeconds))),
                ("timeZoneDefinitionCount", timing.TimeZones.Count))));
    }

    private static JsonObject ToCalendarEventDto(CalendarEvent calendarEvent) => ToCalendarEventDto(calendarEvent, TimeZoneInfo.Utc, new CalendarSourceZoneSession(), CancellationToken.None);

    private static JsonObject ToCalendarEventDto(CalendarEvent calendarEvent, TimeZoneInfo context,
        CalendarSourceZoneSession sourceZoneSession, CancellationToken cancellationToken)
    {
        var start = calendarEvent.StartsAt;
        var end = calendarEvent.EndsAt;
        if (calendarEvent.Temporal is not null)
        {
            var resolved = CalendarTemporalResolver.Resolve(calendarEvent.Temporal, context, sourceZoneSession, cancellationToken);
            if (!resolved.IsResolved) throw new InvalidOperationException("The calendar event cannot be resolved in the requested context.");
            start = resolved.StartsAt; end = resolved.EndsAt;
        }
        return McpJson.Object(
            ("id", calendarEvent.Id),
            ("externalUid", calendarEvent.ExternalUid),
            ("summary", calendarEvent.Summary),
            ("startsAt", start),
            ("endsAt", end),
            ("location", calendarEvent.Location),
            ("organizerEmail", calendarEvent.OrganizerEmail),
            ("attendeeEmails", calendarEvent.AttendeeEmails),
            ("recurrenceRule", calendarEvent.RecurrenceRule),
            ("reminderMinutesBefore", calendarEvent.ReminderMinutesBefore),
            ("reminderOffsetsMinutesBefore", calendarEvent.ReminderOffsetsMinutesBefore),
            ("timeZoneId", calendarEvent.TimeZoneId),
            ("availabilityStatus", calendarEvent.AvailabilityStatus),
            ("contextTimeZoneId", context.Id),
            ("temporal", CalendarTemporalDto(calendarEvent.Temporal)));
    }

    private static JsonObject? CalendarTemporalDto(CalendarTemporalMetadata? temporal) => temporal is null ? null :
        McpJson.Object(("version", temporal.Version), ("start", CalendarTemporalValueDto(temporal.Start)),
            ("end", CalendarTemporalValueDto(temporal.End)), ("endForm", temporal.EndForm),
            ("recurrenceId", CalendarTemporalValueDto(temporal.RecurrenceId)),
            ("duration", temporal.Duration is null ? null : McpJson.Object(
                ("nominalDays", temporal.Duration.NominalDays), ("elapsedSeconds", temporal.Duration.ElapsedSeconds))),
            ("recurrenceDateCount", temporal.RecurrenceDates.Count), ("exclusionDateCount", temporal.ExclusionDates.Count),
            ("timeZoneDefinitionCount", temporal.TimeZones.Count),
            ("scope", "Base event times; recurrence expansion and source timezone definitions are not included in this summary."));

    private static JsonObject? CalendarTemporalValueDto(CalendarTemporalValue? value) => value is null ? null :
        McpJson.Object(("kind", value.Kind), ("value", value.Value.ToString(
            value.Kind == CalendarTemporalKind.Date ? "yyyy-MM-dd" : "O", System.Globalization.CultureInfo.InvariantCulture)),
            ("timeZoneId", value.TimeZoneId));

    private static JsonObject ToContactDto(Contact contact) =>
        McpJson.Object(
            ("id", contact.Id),
            ("displayName", contact.DisplayName),
            ("emailAddresses", contact.EmailAddresses));

    private static JsonObject ToContactCardDto(ContactCard card) =>
        McpJson.Object(
            ("contact", ToContactDto(card.Contact)),
            ("relatedMessageCount", card.RelatedMessageCount),
            ("lastMessageAt", card.LastMessageAt));

    private static JsonObject ToAiPriorityDto(AiPriorityInboxItem item) =>
        McpJson.Object(
            ("messageId", item.Message.Id),
            ("subject", item.Message.Subject),
            ("from", item.Message.From),
            ("date", item.Message.HasKnownDate ? (DateTimeOffset?)item.Message.Date : null),
            ("hasKnownDate", item.Message.HasKnownDate),
            ("isRead", item.Message.IsRead),
            ("isFlagged", item.Message.IsFlagged),
            ("score", item.Score),
            ("reason", item.Reason));

    private static CalendarInviteResponse ParseInviteResponse(string value) =>
        value.ToLowerInvariant() switch
        {
            "accept" or "accepted" => CalendarInviteResponse.Accept,
            "decline" or "declined" => CalendarInviteResponse.Decline,
            _ => CalendarInviteResponse.Tentative
        };

    private static string PrefixSubject(string prefix, string subject) =>
        subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? subject : $"{prefix} {subject}";

    private sealed record McpAuthorizationDecision(
        McpAuthorizationKind Kind,
        string Detail)
    {
        public static McpAuthorizationDecision Allowed() =>
            new(McpAuthorizationKind.Allowed, "Allowed");

        public static McpAuthorizationDecision Denied(string detail) =>
            new(McpAuthorizationKind.Denied, detail);

        public static McpAuthorizationDecision RequiresConfirmation(string detail) =>
            new(McpAuthorizationKind.RequiresConfirmation, detail);
    }

    private enum McpAuthorizationKind
    {
        Allowed,
        Denied,
        RequiresConfirmation
    }
}
