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

public sealed class McpToolExecutor : IMcpToolExecutor
{
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;

    private readonly IMailQueryService queryService;
    private readonly IMailCommandService commandService;
    private readonly IMcpAuditSink auditSink;
    private readonly IMcpRateLimiter rateLimiter;
    private readonly IPersonalInformationService? personalInformationService;
    private readonly IAiMailboxIntelligenceService? aiService;
    private readonly MailCategorizationService categorizationService = new();
    private readonly IcsCalendarService icsCalendarService = new();

    public McpToolExecutor(
        IMailQueryService queryService,
        IMailCommandService commandService,
        IMcpAuditSink auditSink,
        IMcpRateLimiter rateLimiter,
        IPersonalInformationService? personalInformationService = null,
        IAiMailboxIntelligenceService? aiService = null)
    {
        this.queryService = queryService;
        this.commandService = commandService;
        this.auditSink = auditSink;
        this.rateLimiter = rateLimiter;
        this.personalInformationService = personalInformationService;
        this.aiService = aiService;
    }

    public IReadOnlyList<McpToolDescriptor> ListTools(AgentClient client) =>
        McpToolCatalog.Tools.Select(McpToolSchemaFactory.CreateDescriptor).ToArray();

    public async Task<McpToolCallResult> ExecuteAsync(
        AgentClient client,
        McpToolCall call,
        CancellationToken cancellationToken)
    {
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

        try
        {
            var result = await ExecuteAllowedAsync(client, call, cancellationToken);
            await RecordAsync(
                client,
                call.Name,
                result.IsError ? "error" : "allowed",
                result.Message,
                cancellationToken);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await RecordAsync(client, call.Name, "error", exception.Message, cancellationToken);
            return McpToolCallResult.Error(
                exception.Message,
                McpJson.Object(("status", "error"), ("tool", call.Name)));
        }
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
            "calendar_create_event" => await CalendarCreateEventAsync(call.Arguments, cancellationToken),
            "calendar_delete_event" => await CalendarDeleteEventAsync(call.Arguments, cancellationToken),
            "contact_list" => await ContactListAsync(call.Arguments, cancellationToken),
            "contact_search" => await ContactSearchAsync(call.Arguments, cancellationToken),
            "contact_card" => await ContactCardAsync(call.Arguments, cancellationToken),
            "ai_overview" => await AiOverviewAsync(call.Arguments, cancellationToken),
            "ai_summarize_thread" => await AiSummarizeThreadAsync(call.Arguments, cancellationToken),
            "ai_workflow" => await AiWorkflowAsync(call.Arguments, cancellationToken),
            _ => McpToolCallResult.Error($"{call.Name} is preserved in the compatibility catalog but not implemented in this phase.")
        };

    private async Task<McpToolCallResult> ListAccountsAsync(CancellationToken cancellationToken)
    {
        var accounts = await queryService.ListAccountsAsync(cancellationToken);
        var folders = await queryService.ListFoldersAsync(null, cancellationToken);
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
        var accounts = await queryService.ListAccountsAsync(cancellationToken);
        var account = accounts.FirstOrDefault(item => item.Id == accountId) ?? accounts.FirstOrDefault();
        if (account is null)
        {
            return McpToolCallResult.Success("No accounts", McpJson.Object(("account", null)));
        }

        var folders = await queryService.ListFoldersAsync(account.Id, cancellationToken);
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
        var folderId = StringArg(arguments, "folderId");
        var folders = await queryService.ListFoldersAsync(accountId, cancellationToken);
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
        var folders = await queryService.ListFoldersAsync(null, cancellationToken);
        return McpToolCallResult.Success(
            $"{folders.Sum(folder => folder.TotalCount)} message(s)",
            McpJson.Object(
                ("total", folders.Sum(folder => folder.TotalCount)),
                ("unread", folders.Sum(folder => folder.UnreadCount))));
    }

    private async Task<McpToolCallResult> MailStatsAllAsync(CancellationToken cancellationToken)
    {
        var accounts = await queryService.ListAccountsAsync(cancellationToken);
        var folders = await queryService.ListFoldersAsync(null, cancellationToken);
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
        var folderId = StringArg(arguments, "folderId");

        PageResult<MailMessageSummary> messages;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            messages = await queryService.ListUnifiedInboxAsync(page, cancellationToken);
        }
        else
        {
            var folders = await queryService.ListFoldersAsync(accountId, cancellationToken);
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
        var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
        if (message is null)
        {
            return McpToolCallResult.Error(
                "Message not found.",
                McpJson.Object(("status", "not_found"), ("messageId", messageId)));
        }

        return McpToolCallResult.Success(
            message.Summary.Subject,
            McpJson.Object(
                ("summary", ToSummaryDto(message.Summary)),
                ("plainTextBody", message.PlainTextBody),
                ("htmlBody", message.HtmlBody),
                ("calendarEvents", McpJson.Array(icsCalendarService
                    .ParseInvites($"{message.PlainTextBody}\n{message.HtmlBody}")
                    .Select(ToCalendarInviteDto))),
                ("attachments", McpJson.Array(message.Attachments.Select(attachment => McpJson.Object(
                    ("id", attachment.Id),
                    ("fileName", attachment.FileName),
                    ("contentType", attachment.ContentType),
                    ("sizeBytes", attachment.SizeBytes))))),
                ("isBodyTruncated", message.IsBodyTruncated)));
    }

    private async Task<McpToolCallResult> SearchAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var query = StringArg(arguments, "query", "q") ?? string.Empty;
        var messages = await queryService.SearchAsync(
            new MailSearchQuery(
                query,
                StringListArg(arguments, "accountIds", "accounts"),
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
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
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
        var accounts = await queryService.ListAccountsAsync(cancellationToken);
        var from = StringArg(arguments, "from")
            ?? accounts.FirstOrDefault(account => account.Id == original.Summary.AccountId)?.PrimaryAddress
            ?? string.Empty;
        var request = new SendMailRequest(
            from,
            [original.Summary.From],
            StringListArg(arguments, "cc"),
            StringListArg(arguments, "bcc"),
            PrefixSubject("Re:", StringArg(arguments, "subject") ?? original.Summary.Subject),
            StringArg(arguments, "body") ?? $"\n\nOn {original.Summary.Date:u}, {original.Summary.From} wrote:\n{original.PlainTextBody}",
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
        var accounts = await queryService.ListAccountsAsync(cancellationToken);
        var request = new SendMailRequest(
            StringArg(arguments, "from")
            ?? accounts.FirstOrDefault(account => account.Id == original.Summary.AccountId)?.PrimaryAddress
            ?? string.Empty,
            StringListArg(arguments, "to"),
            StringListArg(arguments, "cc"),
            StringListArg(arguments, "bcc"),
            PrefixSubject("Fwd:", StringArg(arguments, "subject") ?? original.Summary.Subject),
            StringArg(arguments, "body") ?? $"Forwarded message:\nFrom: {original.Summary.From}\nSubject: {original.Summary.Subject}\n\n{original.PlainTextBody}",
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
        var messageIds = MessageIds(arguments);
        foreach (var messageId in messageIds)
        {
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
            if (message is null)
            {
                continue;
            }

            await commandService.UpdateMessageStateAsync(messageId, isRead, null, cancellationToken);
            await QueueOperationAsync(
                isRead ? MessageOperationKind.MarkRead : MessageOperationKind.MarkUnread,
                message.Summary.AccountId,
                messageId,
                new MarkReadMailOperation(await RemoteLocationAsync(message, cancellationToken), isRead),
                cancellationToken);
        }

        return McpToolCallResult.Success(
            $"Updated {messageIds.Count} message(s)",
            McpJson.Object(("status", "updated"), ("messageIds", messageIds), ("isRead", isRead)));
    }

    private async Task<McpToolCallResult> FlagAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var isFlagged = BoolArg(arguments, true, "isFlagged", "flagged");
        var messageIds = MessageIds(arguments);
        foreach (var messageId in messageIds)
        {
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
            if (message is null)
            {
                continue;
            }

            await commandService.UpdateMessageStateAsync(messageId, null, isFlagged, cancellationToken);
            await QueueOperationAsync(
                isFlagged ? MessageOperationKind.Flag : MessageOperationKind.Unflag,
                message.Summary.AccountId,
                messageId,
                new FlagMailOperation(await RemoteLocationAsync(message, cancellationToken), isFlagged),
                cancellationToken);
        }

        return McpToolCallResult.Success(
            $"Updated {messageIds.Count} message(s)",
            McpJson.Object(
                ("status", "updated"),
                ("messageIds", messageIds),
                ("isFlagged", isFlagged)));
    }

    private async Task<McpToolCallResult> MoveAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var folderId = RequiredString(arguments, "folderId", "destinationFolderId");
        var messageIds = MessageIds(arguments);
        foreach (var messageId in messageIds)
        {
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
            if (message is null)
            {
                continue;
            }

            var folders = await queryService.ListFoldersAsync(message.Summary.AccountId, cancellationToken);
            var destination = folders.FirstOrDefault(folder => folder.Id == folderId);
            await commandService.MoveMessageToFolderAsync(messageId, folderId, cancellationToken);
            await QueueOperationAsync(
                MessageOperationKind.Move,
                message.Summary.AccountId,
                messageId,
                new MoveMailOperation(
                    await RemoteLocationAsync(message, folders),
                    destination?.ProviderPath ?? destination?.Name ?? folderId),
                cancellationToken);
        }

        return McpToolCallResult.Success(
            $"Moved {messageIds.Count} message(s)",
            McpJson.Object(("status", "moved"), ("messageIds", messageIds), ("folderId", folderId)));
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

            var args = operation.TryGetProperty("arguments", out var argumentElement) &&
                       argumentElement.ValueKind == JsonValueKind.Object
                ? ToDictionary(argumentElement)
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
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
        CancellationToken cancellationToken)
    {
        var messageIds = MessageIds(arguments);
        var moved = new List<string>();
        foreach (var messageId in messageIds)
        {
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
            if (message is null)
            {
                continue;
            }

            var trash = (await queryService.ListFoldersAsync(message.Summary.AccountId, cancellationToken))
                .FirstOrDefault(folder => folder.Kind == WellKnownFolder.Trash);
            if (trash is null)
            {
                continue;
            }

            await commandService.MoveMessageToFolderAsync(messageId, trash.Id, cancellationToken);
            await QueueOperationAsync(
                MessageOperationKind.Delete,
                message.Summary.AccountId,
                messageId,
                new DeleteMailOperation(await RemoteLocationAsync(message, cancellationToken), Permanent: false),
                cancellationToken);
            moved.Add(messageId);
        }

        return McpToolCallResult.Success(
            $"Moved {moved.Count} message(s) to Trash",
            McpJson.Object(("status", "trashed"), ("messageIds", moved)));
    }

    private async Task<McpToolCallResult> BulkDeleteAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var category = StringArg(arguments, "category");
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

            arguments = new Dictionary<string, JsonElement>(arguments, StringComparer.Ordinal)
            {
                ["messageIds"] = McpJson.Element(McpJson.Array(preview.MessageIds))
            };
        }

        var previewOnly = BoolArg(arguments, false, "preview", "dryRun");
        if (previewOnly)
        {
            var previewIds = MessageIds(arguments);
            return McpToolCallResult.Success(
                $"Previewing {previewIds.Count} message(s)",
                McpJson.Object(
                    ("status", "preview"),
                    ("messageIds", previewIds),
                    ("permanent", false)));
        }

        return await TrashAsync(arguments, cancellationToken);
    }

    private async Task<McpToolCallResult> CalendarInvitesAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var page = await queryService.ListUnifiedInboxAsync(
            new PageRequest(0, IntArg(arguments, 100, "limit")),
            cancellationToken);
        var invites = new List<JsonObject>();
        foreach (var summary in page.Items)
        {
            var message = await queryService.ReadMessageAsync(summary.Id, cancellationToken);
            if (message is null)
            {
                continue;
            }

            var parsed = icsCalendarService.ParseInvites($"{message.PlainTextBody}\n{message.HtmlBody}");
            invites.AddRange(parsed.Select(invite => McpJson.Object(
                ("messageId", summary.Id),
                ("subject", summary.Subject),
                ("invite", ToCalendarInviteDto(invite)))));
        }

        return McpToolCallResult.Success(
            $"{invites.Count} invite(s)",
            McpJson.Object(("items", invites)));
    }

    private async Task<McpToolCallResult> CalendarRespondAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var message = await RequireMessageAsync(arguments, cancellationToken);
        var invite = icsCalendarService.ParseInvites($"{message.PlainTextBody}\n{message.HtmlBody}").FirstOrDefault();
        if (invite is null)
        {
            return McpToolCallResult.Error("No iCalendar invite found in the message.");
        }

        var attendeeEmail = RequiredString(arguments, "attendeeEmail", "attendee");
        var response = ParseInviteResponse(StringArg(arguments, "response", "status", "mode") ?? "tentative");
        var replyIcs = icsCalendarService.GenerateReply(invite, attendeeEmail, response);
        var request = new SendMailRequest(
            From: attendeeEmail,
            To: string.IsNullOrWhiteSpace(invite.Event.OrganizerEmail) ? [] : [invite.Event.OrganizerEmail],
            Cc: [],
            Bcc: [],
            Subject: $"{response}: {invite.Event.Summary}",
            PlainTextBody: $"Calendar response: {response}\n\n{replyIcs}",
            HtmlBody: null,
            Attachments: []);
        var queued = await QueueOutboundAsync(
            message.Summary.AccountId,
            request,
            BoolArg(arguments, false, "send", "queueSend"),
            cancellationToken);

        return McpToolCallResult.Success(
            queued.Message,
            McpJson.Object(
                ("structuredContent", queued.StructuredContent),
                ("replyIcs", replyIcs),
                ("invite", ToCalendarInviteDto(invite))));
    }

    private async Task<McpToolCallResult> CalendarListAsync(CancellationToken cancellationToken)
    {
        var service = RequirePersonalInformationService();
        var now = DateTimeOffset.UtcNow;
        var upcoming = await service.ListCalendarEventsAsync(
            new CalendarEventQuery(now.AddDays(-1), now.AddDays(30), null),
            new PageRequest(0, 100),
            cancellationToken);

        return McpToolCallResult.Success(
            "Tapal local calendar",
            McpJson.Object(
                ("calendars", McpJson.Array(new[]
                {
                    McpJson.Object(
                        ("id", "tapal-local"),
                        ("name", "Tapal Local Calendar"),
                        ("upcomingEvents", upcoming.Total))
                }))));
    }

    private async Task<McpToolCallResult> CalendarEventsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var page = Page(arguments);
        var service = RequirePersonalInformationService();
        var events = await service.ListCalendarEventsAsync(
            new CalendarEventQuery(
                DateArg(arguments, "startsAfter", "from", "start"),
                DateArg(arguments, "endsBefore", "to", "end"),
                null),
            page,
            cancellationToken);

        return McpToolCallResult.Success(
            $"{events.Items.Count} calendar event(s)",
            McpJson.Object(
                ("events", McpJson.Array(events.Items.Select(ToCalendarEventDto))),
                ("total", events.Total),
                ("hasMore", events.HasMore)));
    }

    private async Task<McpToolCallResult> CalendarSearchAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var page = Page(arguments);
        var service = RequirePersonalInformationService();
        var query = StringArg(arguments, "query", "q") ?? string.Empty;
        var events = await service.ListCalendarEventsAsync(
            new CalendarEventQuery(
                DateArg(arguments, "startsAfter", "from", "start"),
                DateArg(arguments, "endsBefore", "to", "end"),
                query),
            page,
            cancellationToken);

        return McpToolCallResult.Success(
            $"{events.Items.Count} matching calendar event(s)",
            McpJson.Object(
                ("events", McpJson.Array(events.Items.Select(ToCalendarEventDto))),
                ("total", events.Total),
                ("hasMore", events.HasMore)));
    }

    private async Task<McpToolCallResult> CalendarCreateEventAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequirePersonalInformationService();
        var startsAt = DateArg(arguments, "startsAt", "start") ??
            throw new InvalidOperationException("startsAt is required.");
        var endsAt = DateArg(arguments, "endsAt", "end") ?? startsAt.AddHours(1);
        var reminderOffsets = IntListArg(arguments, "reminderOffsetsMinutesBefore", "reminderMinutesBeforeOffsets", "remindersBefore");
        if (reminderOffsets.Count == 0 && arguments.ContainsKey("reminderMinutesBefore"))
        {
            reminderOffsets = [IntArg(arguments, 0, "reminderMinutesBefore")];
        }

        var calendarEvent = new CalendarEvent(
            Id: StringArg(arguments, "id", "eventId") ?? $"event-{Guid.NewGuid():N}",
            ExternalUid: StringArg(arguments, "externalUid", "uid"),
            Summary: RequiredString(arguments, "summary", "title"),
            StartsAt: startsAt,
            EndsAt: endsAt,
            Location: StringArg(arguments, "location"),
            OrganizerEmail: StringArg(arguments, "organizerEmail", "organizer"),
            AttendeeEmails: StringListArg(arguments, "attendeeEmails", "attendees"),
            RecurrenceRule: StringArg(arguments, "recurrenceRule", "rrule"),
            ReminderMinutesBefore: reminderOffsets.Count == 0 ? null : reminderOffsets[0],
            TimeZoneId: StringArg(arguments, "timeZoneId", "timezone"),
            AvailabilityStatus: StringArg(arguments, "availabilityStatus", "availability", "busyStatus"),
            ReminderOffsetsMinutesBefore: reminderOffsets);

        await service.UpsertCalendarEventsAsync([calendarEvent], cancellationToken);
        return McpToolCallResult.Success(
            "Calendar event saved",
            McpJson.Object(("calendarEvent", ToCalendarEventDto(calendarEvent))));
    }

    private async Task<McpToolCallResult> CalendarDeleteEventAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        var service = RequirePersonalInformationService();
        var eventId = RequiredString(arguments, "eventId", "id");
        await service.DeleteCalendarEventAsync(eventId, cancellationToken);
        return McpToolCallResult.Success(
            "Calendar event deleted",
            McpJson.Object(("eventId", eventId)));
    }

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
            "AI overview",
            McpJson.Object(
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
            "AI workflow complete",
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
        var accounts = await queryService.ListAccountsAsync(cancellationToken);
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
        var operationKind = send ? MessageOperationKind.Send : MessageOperationKind.SaveDraft;
        object payload = send
            ? request
            : new SaveDraftOperation(
                request,
                await DraftsFolderProviderPathAsync(accountId, cancellationToken));
        var operation = await commandService.QueueOperationAsync(
            new QueuedMailOperation(
                Id: $"{operationKind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
                Kind: operationKind,
                AccountId: accountId,
                MessageId: null,
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(operationKind, payload),
                AttemptCount: 0),
            cancellationToken);

        return McpToolCallResult.Success(
            send ? "Send queued" : "Draft queued",
            McpJson.Object(
                ("status", "queued"),
                ("operationId", operation.Id),
                ("kind", operation.Kind.ToString()),
                ("subject", request.Subject)));
    }

    private async Task<string> DraftsFolderProviderPathAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        var draftsFolder = (await queryService.ListFoldersAsync(accountId, cancellationToken))
            .FirstOrDefault(folder => folder.Kind == WellKnownFolder.Drafts);
        return draftsFolder?.ProviderPath
            ?? draftsFolder?.Name
            ?? "Drafts";
    }

    private async Task QueueOperationAsync(
        MessageOperationKind kind,
        string? accountId,
        string messageId,
        object payload,
        CancellationToken cancellationToken)
    {
        var resolvedAccountId = accountId;
        if (string.IsNullOrWhiteSpace(resolvedAccountId))
        {
            resolvedAccountId = (await queryService.ReadMessageAsync(messageId, cancellationToken))?.Summary.AccountId;
        }

        if (string.IsNullOrWhiteSpace(resolvedAccountId))
        {
            return;
        }

        await commandService.QueueOperationAsync(
            new QueuedMailOperation(
                Id: $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
                Kind: kind,
                AccountId: resolvedAccountId,
                MessageId: messageId,
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(kind, payload),
                AttemptCount: 0),
            cancellationToken);
    }

    private async Task<RemoteMessageLocation> RemoteLocationAsync(
        MailMessage message,
        CancellationToken cancellationToken) =>
        await RemoteLocationAsync(
            message,
            await queryService.ListFoldersAsync(message.Summary.AccountId, cancellationToken));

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
        var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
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
            return Require(
                client.Policy.Can(AgentPermission.ReadMail) && client.Policy.Can(AgentPermission.UseAi),
                "Client cannot use AI mail analysis.");
        }

        if (tool.ReadOnly)
        {
            return Require(client.Policy.Can(AgentPermission.ReadMail), "Client cannot read mail.");
        }

        if (tool.Name is "mail_compose" or "mail_reply" or "mail_forward")
        {
            if (!client.Policy.Can(AgentPermission.DraftMail))
            {
                return McpAuthorizationDecision.Denied("Client cannot create drafts.");
            }

            if (!BoolArg(arguments, false, "send", "queueSend"))
            {
                return McpAuthorizationDecision.Allowed();
            }

            return client.Policy.SendActions switch
            {
                SendActionMode.Allow => McpAuthorizationDecision.Allowed(),
                SendActionMode.ConfirmInApp => McpAuthorizationDecision.RequiresConfirmation("Send requires in-app confirmation."),
                SendActionMode.DraftOnly => McpAuthorizationDecision.RequiresConfirmation("Client is draft-only; sending requires in-app confirmation."),
                _ => McpAuthorizationDecision.Denied("Client cannot send mail.")
            };
        }

        if (tool.Name is "mail_mark_read" or "mail_flag")
        {
            return Require(client.Policy.Can(AgentPermission.ModifyMail), "Client cannot modify mail state.");
        }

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
        value.Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "summarize_inbox" or "summary" or "digest" => AiWorkflowKind.SummarizeInbox,
            "prepare_reply" or "reply" => AiWorkflowKind.PrepareReply,
            "clean_newsletters" or "newsletters" or "cleanup" => AiWorkflowKind.CleanNewsletters,
            "extract_tasks" or "tasks" => AiWorkflowKind.ExtractTasks,
            "meeting_prep" or "meetings" => AiWorkflowKind.MeetingPrep,
            "follow_up_reminders" or "follow_ups" or "followups" => AiWorkflowKind.FollowUpReminders,
            _ => throw new InvalidOperationException($"Unknown AI workflow: {value}")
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
        if (!string.IsNullOrWhiteSpace(single))
        {
            ids = ids.Concat([single]).ToArray();
        }

        if (ids.Count == 0)
        {
            throw new InvalidOperationException("At least one messageId is required.");
        }

        return ids.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyDictionary<string, JsonElement> ToDictionary(JsonElement element)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            dictionary[property.Name] = property.Value.Clone();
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
            ("date", summary.Date),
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

    private static JsonObject ToCalendarEventDto(CalendarEvent calendarEvent) =>
        McpJson.Object(
            ("id", calendarEvent.Id),
            ("externalUid", calendarEvent.ExternalUid),
            ("summary", calendarEvent.Summary),
            ("startsAt", calendarEvent.StartsAt),
            ("endsAt", calendarEvent.EndsAt),
            ("location", calendarEvent.Location),
            ("organizerEmail", calendarEvent.OrganizerEmail),
            ("attendeeEmails", calendarEvent.AttendeeEmails),
            ("recurrenceRule", calendarEvent.RecurrenceRule),
            ("reminderMinutesBefore", calendarEvent.ReminderMinutesBefore),
            ("reminderOffsetsMinutesBefore", calendarEvent.ReminderOffsetsMinutesBefore),
            ("timeZoneId", calendarEvent.TimeZoneId),
            ("availabilityStatus", calendarEvent.AvailabilityStatus));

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
            ("date", item.Message.Date),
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
