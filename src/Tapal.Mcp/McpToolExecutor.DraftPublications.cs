using System.Text.Json;
using System.Text.Json.Nodes;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Mcp;

public sealed partial class McpToolExecutor
{
    private async Task<McpToolCallResult> ExecuteDraftToolAsync(AgentClient client, McpToolCall call, CancellationToken ct)
    {
        McpToolCallResult result;
        try
        {
            result = call.Name switch
            {
                "mail_draft_publish" => await PublishMcpDraftAsync(call.Arguments, ct),
                "mail_draft_observe" => await ObserveMcpDraftAsync(call.Arguments, ct),
                _ => await ExecuteAllowedAsync(client, call, ct)
            };
        }
        catch (McpDraftCodecException error) { result = DraftFailure(error.IsLimit ? "draft_payload_limit" : "invalid_draft_payload"); }
        catch (OperationCanceledException) { result = call.Name == "mail_draft_publish" ? DraftUnknownFromArguments(call.Arguments) : DraftFailure(call.Name == "mail_draft_observe" ? "draft_observation_cancelled" : "draft_preparation_cancelled"); }
        catch (Exception) { result = call.Name == "mail_draft_publish" ? DraftUnknownFromArguments(call.Arguments) : DraftFailure(call.Name == "mail_draft_observe" ? "draft_observation_unavailable" : "draft_preparation_unavailable"); }
        // Dispatch has finished. Audit cannot replace an acknowledged or uncertain
        // publication result, disclose payloads, or cause another dispatch.
        try { await RecordAsync(client, call.Name, result.IsError ? "draft_attention" : "draft_result", "Local draft tool returned a result", ct); }
        catch (Exception)
        {
            if (result.StructuredContent is JsonObject content) content["auditAttention"] = true;
        }
        return result;
    }

    private async Task<McpToolCallResult> PrepareMcpDraftAsync(string accountId, SendMailRequest request, CancellationToken ct)
    {
        var bound = new McpDraftCodec(ct);
        bound.CheckText(accountId, 4096, true);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return LegacySampleMailHeld();
        bound.CheckText(request.From); bound.CheckText(request.Subject);
        bound.CheckText(request.PlainTextBody, McpDraftCodec.MaximumText);
        if (request.HtmlBody is not null) bound.CheckText(request.HtmlBody, McpDraftCodec.MaximumText);
        if (request.ClientOperationId is not null) bound.CheckText(request.ClientOperationId);
        var count = 0;
        foreach (var addresses in new[] { request.To, request.Cc, request.Bcc })
        {
            if (addresses is null || addresses.Count > 1024 - count) throw new McpDraftCodecException(true);
            count += addresses.Count;
            foreach (var address in addresses) bound.CheckText(address, 4096);
        }
        if (request.Attachments is null || request.Attachments.Count != 0) throw new McpDraftCodecException();
        using var captured = DraftRequestCapture.Capture(request, ct);
        var folders = await queryService.ListFoldersAsync(accountId, ct);
        var draftFolder = folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Drafts && folder.AccountId == accountId);
        if (draftFolder is null) return DraftFailure("drafts_folder_missing");
        bound.CheckText(draftFolder.Id, 4096, true);
        var path = draftFolder.ProviderPath ?? draftFolder.Name;
        bound.CheckText(path, 4096);
        QueueCreationIdentity creationIdentity;
        try { creationIdentity = await CaptureMcpQueueCreationIdentityAsync(accountId, ct); }
        catch (McpQueueIdentityHeldException) { return DraftFailure("draft_creation_identity_held"); }
        var operation = new QueuedMailOperation($"draft-{Guid.NewGuid():N}", MessageOperationKind.SaveDraft,
            accountId, $"draft-{Guid.NewGuid():N}", DateTimeOffset.UtcNow, captured.Serialize(path, ct), 0)
        { CreationIdentity = creationIdentity };
        try { await RequireSameMcpQueueCreationIdentityAsync(creationIdentity, ct); }
        catch (McpQueueIdentityHeldException) { return DraftFailure("draft_creation_identity_held"); }
        var intent = McpDraftCodec.IntentNode(operation, draftFolder.Id);
        // Admit the actual future publish envelope, not merely its smaller source
        // fields. This also rejects output escaping growth before advertising it.
        McpDraftCodec.BoundOutput(intent);
        using (var document = JsonDocument.Parse(intent.ToJsonString()))
        {
            var args = document.RootElement.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
            _ = new McpDraftCodec(ct).Capture("mail_draft_publish", args);
        }
        // A v2 saveIntent does not seal the original private credential selector.
        // Keep the exact intent for reconciliation, but do not advertise a first
        // publication that the safe bare route deliberately refuses.
        var output = McpJson.Object(("status", "draft_prepared_held"), ("draftSaved", false),
            ("subject", captured.Subject), ("saveIntent", intent));
        McpDraftCodec.BoundOutput(output);
        ct.ThrowIfCancellationRequested();
        return McpToolCallResult.Error("Draft intent was prepared but publication is held until its original selected account can be securely bound. Nothing was saved; retain the exact saveIntent for review.", output);
    }

    private async Task<McpToolCallResult> PublishMcpDraftAsync(IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var (operation, folderId) = new McpDraftCodec(ct).ReadIntent(arguments);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(operation.AccountId))
            return LegacySampleMailHeld();
        ct.ThrowIfCancellationRequested();
        SaveDraftOperation retainedDraft;
        try { retainedDraft = ProviderNeutralMailOperationPayloads.Deserialize<SaveDraftOperation>(operation, ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return DraftFailure("invalid_draft_payload", operation, folderId);
        }
        var recipientHold = await CheckOutboundBccHoldAsync(operation.AccountId, retainedDraft.Draft.Bcc,
            ct, operation, folderId);
        if (recipientHold is not null) return recipientHold;
        // A caller-held v2 claim is untrusted. Compare the whole current local
        // identity before historical observation. The serialized intent omits
        // the original private credential selector, so the bare store route
        // cannot start Planned or the first draft/queue insertion.
        if (operation.CreationIdentity is not { } creationIdentity)
            return DraftFailure("draft_creation_identity_held", operation, folderId);
        try { await RequireSameMcpQueueCreationIdentityAsync(creationIdentity, ct); }
        catch (McpQueueIdentityHeldException)
        {
            return DraftFailure("draft_creation_identity_held", operation, folderId);
        }
        DraftPublicationResult? returned = null;
        var cleanupAttention = false;
        try { returned = await commandService.PublishDraftOperationAsync(operation, folderId, ct); }
        catch (DraftPublicationAcknowledgedException error) { returned = error.Result; cleanupAttention = true; }
        catch (DraftPublicationRefusedException error) { returned = error.Result; }
        catch (Exception)
        {
            // The invocation may have committed before failing/cancellation.
            // Preserve the original identity; never retry or create another ID.
            return DraftFailure("draft_outcome_unknown", operation, folderId);
        }
        try { return FormatDraftResult(returned, operation, folderId, cleanupAttention); }
        catch (Exception)
        {
            return McpToolCallResult.Error("Draft result details could not be presented. Retain the original saveIntent and review this operation.",
                McpJson.Object(("status", "draft_result_attention"),
                    ("reportedAcknowledgement", returned?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted),
                    ("accountId", operation.AccountId), ("operationId", operation.Id), ("messageId", operation.MessageId),
                    ("folderId", folderId), ("cleanupAttention", cleanupAttention)));
        }
    }

    private static McpToolCallResult FormatDraftResult(DraftPublicationResult? result,
        QueuedMailOperation operation, string folderId, bool cleanupAttention)
    {
        var knownKind = result is not null && Enum.IsDefined(result.Kind);
        var acknowledged = knownKind && result!.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted;
        var valid = knownKind && ValidDraftIdentity(result!.Identity) && result.Identity.AccountId == operation.AccountId &&
            result.Identity.OperationId == operation.Id && result.Identity.MessageId == operation.MessageId && result.Identity.FolderId == folderId &&
            (result.Reason is null || Enum.IsDefined(result.Reason.Value)) &&
            (result.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted or DraftPublicationWriteKind.Pending
                ? result.Reason is null : result.Reason is not null);
        if (!valid)
            return McpToolCallResult.Error("The draft service returned inconsistent result details. Retain the original saveIntent and review this operation.",
                McpJson.Object(("status", "draft_result_attention"), ("reportedAcknowledgement", acknowledged),
                    ("accountId", operation.AccountId), ("operationId", operation.Id), ("messageId", operation.MessageId),
                    ("folderId", folderId), ("cleanupAttention", cleanupAttention)));
        var status = result!.Kind switch
        {
            DraftPublicationWriteKind.Committed => "draft_saved",
            DraftPublicationWriteKind.AlreadyCommitted => "draft_already_saved",
            DraftPublicationWriteKind.Pending => "draft_pending_review",
            DraftPublicationWriteKind.Held => "draft_held",
            DraftPublicationWriteKind.NotAdmitted => "draft_not_admitted",
            _ => "draft_request_conflict"
        };
        var content = McpJson.Object(("status", status), ("historicalLocalSaveAcknowledged", acknowledged),
            ("identity", DraftIdentityNode(result.Identity)), ("reason", result.Reason), ("cleanupAttention", cleanupAttention));
        return new(!acknowledged,
            acknowledged ? "The local draft and initial queue entry were saved. This does not confirm provider delivery or current row existence."
                : "Draft publication requires review. Retain the original saveIntent; do not create a replacement identity or resume automatically.", content);
    }

    private async Task<McpToolCallResult> ObserveMcpDraftAsync(IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var codec = new McpDraftCodec(ct);
        var account = codec.Text(arguments["accountId"], true);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(account))
            return LegacySampleMailHeld();
        var operation = codec.Text(arguments["operationId"], true);
        var result = await commandService.ObserveDraftPublicationAsync(account, operation, ct);
        if (result is null || !Enum.IsDefined(result.Kind)) return DraftFailure("draft_observation_invalid");
        if (result.Kind == DraftPublicationObservationKind.Unknown)
            return result.Receipt is null
                ? McpToolCallResult.Success("No retained publication was observed for this account and operation. Do not infer permission to retry automatically.",
                    McpJson.Object(("status", "draft_not_observed"), ("accountId", account), ("operationId", operation)))
                : DraftFailure("draft_observation_invalid");
        var receipt = result.Receipt;
        if (receipt is null || !ValidDraftIdentity(receipt.Identity) || receipt.Identity.AccountId != account ||
            receipt.Identity.OperationId != operation || receipt.PreparedAt.Offset != TimeSpan.Zero ||
            (receipt.TerminalAt is { } terminal && terminal.Offset != TimeSpan.Zero) ||
            (receipt.HoldReason is { } reason && !Enum.IsDefined(reason)) ||
            (result.Kind == DraftPublicationObservationKind.Planned ? receipt.TerminalAt is not null || receipt.HoldReason is not null
                : receipt.ScopeIsCurrent || receipt.TerminalAt is null ||
                    (result.Kind == DraftPublicationObservationKind.Committed ? receipt.HoldReason is not null : receipt.HoldReason is null)))
            return DraftFailure("draft_observation_invalid");
        return McpToolCallResult.Success("Historical local draft publication observed; this neither resumes work nor confirms current mail or provider delivery.",
            McpJson.Object(("status", "draft_observed"), ("state", result.Kind), ("identity", DraftIdentityNode(receipt.Identity)),
                ("scopeIsCurrent", receipt.ScopeIsCurrent), ("preparedAt", receipt.PreparedAt),
                ("terminalAt", receipt.TerminalAt), ("reason", receipt.HoldReason)));
    }

    private static bool ValidDraftIdentity(DraftPublicationIdentity? identity)
    {
        if (identity is null || identity.RequestVersion != 1 || identity.RequestSha256 is not { Length: 64 } hash ||
            hash.Any(value => value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))) return false;
        try
        {
            var codec = new McpDraftCodec(CancellationToken.None);
            codec.CheckText(identity.AccountId, 4096, true); codec.CheckText(identity.OperationId, 4096, true);
            codec.CheckText(identity.MessageId, 4096, true); codec.CheckText(identity.FolderId, 4096, true);
            return true;
        }
        catch (McpDraftCodecException) { return false; }
    }

    private static JsonObject DraftIdentityNode(DraftPublicationIdentity identity) => McpJson.Object(
        ("accountId", identity.AccountId), ("operationId", identity.OperationId), ("messageId", identity.MessageId),
        ("folderId", identity.FolderId), ("requestVersion", identity.RequestVersion), ("requestSha256", identity.RequestSha256));

    private static McpToolCallResult DraftFailure(string status, QueuedMailOperation? operation = null, string? folderId = null) =>
        McpToolCallResult.Error("The draft action needs review. No new success is claimed; retain any original saveIntent and use mail_draft_observe after an uncertain publication.",
            McpJson.Object(("status", status), ("accountId", operation?.AccountId), ("operationId", operation?.Id),
                ("messageId", operation?.MessageId), ("folderId", folderId)));

    private static McpToolCallResult DraftUnknownFromArguments(IReadOnlyDictionary<string, JsonElement> arguments) =>
        McpToolCallResult.Error("Draft publication outcome is uncertain. Retain the original saveIntent and observe the original operation.",
            McpJson.Object(("status", "draft_outcome_unknown"),
                ("accountId", arguments["accountId"].GetString()), ("operationId", arguments["operationId"].GetString()),
                ("messageId", arguments["messageId"].GetString()), ("folderId", arguments["folderId"].GetString())));

    private static void BoundDraftSource(MailMessage message, CancellationToken ct)
    {
        var codec = new McpDraftCodec(ct);
        codec.CheckText(message.Summary.From); codec.CheckText(message.Summary.Subject);
        if (message.PlainTextBody is not null) codec.CheckText(message.PlainTextBody, McpDraftCodec.MaximumText);
        if (message.HtmlBody is not null) codec.CheckText(message.HtmlBody, McpDraftCodec.MaximumText);
    }
}
