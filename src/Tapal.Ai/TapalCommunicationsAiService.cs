// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Text;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.Chat.Abstractions;
using Tapal.Core.Domain;

namespace Tapal.Ai;

public sealed record TapalChatTurnInput(
    string MessageId,
    string Sender,
    DateTimeOffset SentAtUtc,
    string Body)
{
    public static TapalChatTurnInput FromPeerChatMessage(PeerChatMessageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var content = snapshot.Kind == PeerChatContentKind.PlainText
            ? snapshot.Content
            : $"[{snapshot.Kind} message content omitted]";
        return new TapalChatTurnInput(
            snapshot.Version.Source.MessageId,
            snapshot.SenderId,
            snapshot.SentAtUtc,
            content);
    }
}

public sealed record TapalCalendarEventInput(
    string EventId,
    string Title,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    IReadOnlyList<string> Participants,
    string? Notes = null)
{
    public static TapalCalendarEventInput FromCalendarOccurrence(
        AiCalendarOccurrenceSource source,
        string title,
        IReadOnlyList<string>? participants = null,
        string? notes = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new TapalCalendarEventInput(
            source.OccurrenceKey,
            string.IsNullOrWhiteSpace(title) ? "(Untitled event)" : title.Trim(),
            source.StartsAt,
            source.EndsAt,
            participants ?? [],
            notes);
    }
}

public sealed record TapalUnifiedIntelligenceResult(
    bool Succeeded,
    string Domain,
    string Operation,
    string Content,
    IReadOnlyList<string> KeyPoints,
    AiBackendKind ExecutedBackend,
    AiActionDisposition Disposition,
    AiSafetyDecision? SafetyDecision = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Unified email, calendar, and peer-chat AI intelligence service routing all local
/// (<c>Ava Core</c>) and explicitly governed cloud requests strictly through <see cref="IUnifiedAiClient"/>.
/// </summary>
public interface ITapalCommunicationsAiService
{
    Task<TapalUnifiedIntelligenceResult> SummarizeEmailThreadAsync(
        IReadOnlyList<MailMessageSummary> messages,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default);

    Task<TapalUnifiedIntelligenceResult> DraftEmailReplyAsync(
        MailMessageSummary message,
        string plainTextBody,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default);

    Task<TapalUnifiedIntelligenceResult> TriageEmailInboxAsync(
        IReadOnlyList<MailMessageSummary> messages,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default);

    Task<TapalUnifiedIntelligenceResult> PrepareCalendarBriefAsync(
        IReadOnlyList<TapalCalendarEventInput> events,
        IReadOnlyList<MailMessageSummary>? relatedMail = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default);

    Task<TapalUnifiedIntelligenceResult> SummarizeChatConversationAsync(
        string conversationTitle,
        IReadOnlyList<TapalChatTurnInput> turns,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default);

    Task<TapalUnifiedIntelligenceResult> DraftChatReplyAsync(
        string conversationTitle,
        IReadOnlyList<TapalChatTurnInput> turns,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default);

    Task<AiEmbeddingResponse> ComputeSemanticEmbeddingsAsync(
        IReadOnlyList<string> texts,
        AiRoutingPolicy? routing = null,
        int? expectedDimensions = null,
        CancellationToken ct = default);

    Task<AiSafetyDecision> ScreenInboundSafetyAsync(string content, CancellationToken ct = default);

    Task<AiSafetyDecision> ScreenCloudEgressSafetyAsync(
        string content,
        bool allowRedaction = true,
        CancellationToken ct = default);

    Task<TapalGatewayProbeResult> CheckGatewayReadinessAsync(CancellationToken ct = default) =>
        Task.FromResult(new TapalGatewayProbeResult(
            TapalGatewayStatus.Disabled, null, null, null, "gateway_not_configured",
            "No private server gateway client is configured."));

    Task<TapalGatewayTransformResult> TransformTextWithGatewayAsync(
        TapalGatewayTransformRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(new TapalGatewayTransformResult(
            TapalGatewayStatus.Disabled, request.RequestId, request.Operation, null, true,
            Array.Empty<string>(), null, null, null, "gateway_not_configured",
            "No private server gateway client is configured."));

    Task<AiTextTransformResult> TransformTextStatelessAsync(
        AiTextTransformRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(new AiTextTransformResult(
            Succeeded: false,
            WasCancelled: false,
            TransformedText: string.Empty,
            ExecutedBackend: AiBackendKind.Unknown,
            ModelProvenance: null,
            Usage: null,
            ErrorCode: "stateless_transform_unavailable",
            ErrorMessage: "Stateless text transform client is unavailable."));

    Task<TapalUnifiedIntelligenceResult> DraftEmailReplyWithLanguageTrackAsync(
        MailMessageSummary message,
        string plainTextBody,
        AiLanguageTrack languageTrack,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default) =>
        DraftEmailReplyAsync(
            message,
            plainTextBody,
            instruction,
            TapalAiLanguageTrack.WithLanguageTrack(routing ?? AiRoutingPolicy.OfflineOnlyDefault, languageTrack),
            ct);

    Task<TapalUnifiedIntelligenceResult> DraftChatReplyWithLanguageTrackAsync(
        string conversationTitle,
        IReadOnlyList<TapalChatTurnInput> turns,
        AiLanguageTrack languageTrack,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default) =>
        DraftChatReplyAsync(
            conversationTitle,
            turns,
            instruction,
            TapalAiLanguageTrack.WithLanguageTrack(routing ?? AiRoutingPolicy.OfflineOnlyDefault, languageTrack),
            ct);
}

public sealed class TapalCommunicationsAiService : ITapalCommunicationsAiService
{
    private const int MaxPromptChars = 16_000;
    private const int MaxContextItems = 12;

    private readonly IUnifiedAiClient _unifiedClient;
    private readonly ITapalGatewayClient? _gatewayClient;
    private readonly IAiAnalysisPolicy? _analysisPolicy;
    private readonly IUnifiedAiTextTransformClient _textTransformClient;
    private readonly ITapalLocalExecutionEvidenceSource? _localExecutionEvidenceSource;
    private readonly TimeProvider _timeProvider;

    public TapalCommunicationsAiService(
        IUnifiedAiClient unifiedClient,
        ITapalGatewayClient? gatewayClient = null,
        IAiAnalysisPolicy? analysisPolicy = null,
        IUnifiedAiTextTransformClient? textTransformClient = null,
        ITapalLocalExecutionEvidenceSource? localExecutionEvidenceSource = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(unifiedClient);
        _unifiedClient = unifiedClient;
        _gatewayClient = gatewayClient;
        _analysisPolicy = analysisPolicy;
        _localExecutionEvidenceSource = localExecutionEvidenceSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _textTransformClient = textTransformClient ??
            (analysisPolicy is not null
                ? new TapalUnifiedAiTextTransformClient(unifiedClient, analysisPolicy, localExecutionEvidenceSource, _timeProvider)
                : new Innvt.Framework.AI.Ava.AvaStatelessTextTransformClient(unifiedClient));
    }

    public Task<AiTextTransformResult> TransformTextStatelessAsync(
        AiTextTransformRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var effectiveRouting = TapalAiLanguageTrack.ApplyToRouting(
            request.Routing,
            explicitTrack: null,
            targetLanguageTag: request.TargetLanguageTag,
            sampleTexts: [request.InputText]);

        var effectiveRequest = ReferenceEquals(effectiveRouting, request.Routing)
            ? request
            : request with { Routing = effectiveRouting };

        return _textTransformClient.TransformTextAsync(effectiveRequest, ct);
    }

    public async Task<TapalGatewayProbeResult> CheckGatewayReadinessAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Cancelled, null, null, null, "cancelled",
                "Private gateway readiness check was cancelled.");
        }

        if (_analysisPolicy is not null)
        {
            var policy = await _analysisPolicy.ApplyAsync(
                new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: false),
                ct).ConfigureAwait(false);
            if (!policy.IsEnabled)
            {
                return new TapalGatewayProbeResult(
                    TapalGatewayStatus.Disabled, null, null, null, "tapal_ai_disabled_by_policy",
                    "Private server gateway access is disabled by Assistant privacy policy.");
            }
        }

        if (_gatewayClient is null || !_gatewayClient.IsConfigured)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Disabled, null, null, null, "gateway_not_configured",
                "No private server gateway endpoint is configured.");
        }

        return await _gatewayClient.ProbeReadinessAsync(ct).ConfigureAwait(false);
    }

    public async Task<TapalGatewayTransformResult> TransformTextWithGatewayAsync(
        TapalGatewayTransformRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ct.IsCancellationRequested)
        {
            return new TapalGatewayTransformResult(
                TapalGatewayStatus.Cancelled, request.RequestId, request.Operation, null, true,
                Array.Empty<string>(), null, null, null, "cancelled",
                "Private gateway text transform was cancelled.");
        }

        if (_analysisPolicy is not null)
        {
            var policy = await _analysisPolicy.ApplyAsync(
                new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: false),
                ct).ConfigureAwait(false);
            if (!policy.IsEnabled)
            {
                return new TapalGatewayTransformResult(
                    TapalGatewayStatus.Disabled, request.RequestId, request.Operation, null, true,
                    Array.Empty<string>(), null, null, null, "tapal_ai_disabled_by_policy",
                    "Private server gateway access is disabled by Assistant privacy policy.");
            }
        }

        if (_gatewayClient is null || !_gatewayClient.IsConfigured)
        {
            return new TapalGatewayTransformResult(
                TapalGatewayStatus.Disabled, request.RequestId, request.Operation, null, true,
                Array.Empty<string>(), null, null, null, "gateway_not_configured",
                "No private server gateway endpoint is configured.");
        }

        var egressDecision = await ScreenCloudEgressSafetyAsync(request.Text, allowRedaction: true, ct).ConfigureAwait(false);
        if (egressDecision.Action is AiSafetyAction.Block or AiSafetyAction.RouteLocalOnly)
        {
            return new TapalGatewayTransformResult(
                TapalGatewayStatus.Error,
                request.RequestId,
                request.Operation,
                null,
                true,
                Array.Empty<string>(),
                request.SourceLanguage,
                request.TargetLanguage,
                null,
                egressDecision.DiagnosticCode ?? "safety_blocked",
                egressDecision.Reason ?? "Private gateway egress blocked by System-1 safety guard.");
        }

        var governedRequest = egressDecision.Action == AiSafetyAction.RedactAndAllow &&
                              egressDecision.RedactedContent is { } redacted
            ? request with { Text = redacted }
            : request;

        return await _gatewayClient.TransformTextAsync(governedRequest, ct).ConfigureAwait(false);
    }

    public Task<TapalUnifiedIntelligenceResult> SummarizeEmailThreadAsync(
        IReadOnlyList<MailMessageSummary> messages,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return Task.FromResult(FailureResult(
                "email", "summarize_thread", "empty_input", "At least one email message is required to summarize a thread."));
        }

        var prompt = BuildEmailThreadPrompt("Summarize this email thread into concise action items and decisions.", messages);
        return ExecutePromptAsync("email", "summarize_thread", prompt, routing, ct);
    }

    public Task<TapalUnifiedIntelligenceResult> DraftEmailReplyAsync(
        MailMessageSummary message,
        string plainTextBody,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(plainTextBody);

        var sb = new StringBuilder();
        sb.AppendLine("Draft a concise, polite email reply suggestion (never auto-send).");
        if (!string.IsNullOrWhiteSpace(instruction))
            sb.Append("Instruction: ").AppendLine(Truncate(instruction.Trim(), 500));
        sb.Append("From: ").AppendLine(message.From);
        sb.Append("Subject: ").AppendLine(message.Subject);
        sb.AppendLine("Body:");
        sb.AppendLine(Truncate(plainTextBody.Trim(), 8_000));

        var effectiveRouting = TapalAiLanguageTrack.ApplyToRouting(
            routing ?? AiRoutingPolicy.OfflineOnlyDefault,
            explicitTrack: null,
            targetLanguageTag: null,
            sampleTexts: [instruction, message.Subject, plainTextBody]);

        return ExecutePromptAsync("email", "draft_reply", sb.ToString().Trim(), effectiveRouting, ct);
    }

    public Task<TapalUnifiedIntelligenceResult> DraftEmailReplyWithLanguageTrackAsync(
        MailMessageSummary message,
        string plainTextBody,
        AiLanguageTrack languageTrack,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default) =>
        DraftEmailReplyAsync(
            message,
            plainTextBody,
            instruction,
            TapalAiLanguageTrack.WithLanguageTrack(routing ?? AiRoutingPolicy.OfflineOnlyDefault, languageTrack),
            ct);

    public Task<TapalUnifiedIntelligenceResult> TriageEmailInboxAsync(
        IReadOnlyList<MailMessageSummary> messages,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return Task.FromResult(FailureResult(
                "email", "triage_inbox", "empty_input", "At least one email message is required for inbox triage."));
        }

        var prompt = BuildEmailThreadPrompt("Rank these email messages by urgency, sender actionability, and phishing risk.", messages);
        return ExecutePromptAsync("email", "triage_inbox", prompt, routing, ct);
    }

    public Task<TapalUnifiedIntelligenceResult> PrepareCalendarBriefAsync(
        IReadOnlyList<TapalCalendarEventInput> events,
        IReadOnlyList<MailMessageSummary>? relatedMail = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0 && (relatedMail is null || relatedMail.Count == 0))
        {
            return Task.FromResult(FailureResult(
                "calendar", "prepare_brief", "empty_input", "At least one calendar event or related message is required."));
        }

        var sb = new StringBuilder();
        sb.AppendLine("Prepare a focused pre-meeting brief with agenda points and follow-ups.");
        foreach (var ev in events.Take(MaxContextItems))
        {
            sb.Append("- Event: ").Append(ev.Title)
              .Append(" | ").Append(ev.StartsAt.ToString("O", CultureInfo.InvariantCulture))
              .Append(" to ").AppendLine(ev.EndsAt.ToString("O", CultureInfo.InvariantCulture));
            if (ev.Participants.Count > 0)
                sb.Append("  Participants: ").AppendLine(string.Join(", ", ev.Participants.Take(10)));
            if (!string.IsNullOrWhiteSpace(ev.Notes))
                sb.Append("  Notes: ").AppendLine(Truncate(ev.Notes.Trim(), 600));
        }

        if (relatedMail is { Count: > 0 })
        {
            sb.AppendLine("Related mail context:");
            foreach (var mail in relatedMail.Take(6))
            {
                sb.Append("  * From ").Append(mail.From)
                  .Append(" | Subject: ").Append(mail.Subject)
                  .Append(" | Preview: ").AppendLine(Truncate(mail.BodyPreview.Trim(), 300));
            }
        }

        return ExecutePromptAsync("calendar", "prepare_brief", Truncate(sb.ToString().Trim(), MaxPromptChars), routing, ct);
    }

    public Task<TapalUnifiedIntelligenceResult> SummarizeChatConversationAsync(
        string conversationTitle,
        IReadOnlyList<TapalChatTurnInput> turns,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationTitle);
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count == 0)
        {
            return Task.FromResult(FailureResult(
                "chat", "summarize_conversation", "empty_input", "At least one chat message is required."));
        }

        var prompt = BuildChatPrompt(
            $"Summarize the peer chat conversation '{conversationTitle.Trim()}' into key decisions and open questions.",
            turns);
        return ExecutePromptAsync("chat", "summarize_conversation", prompt, routing, ct);
    }

    public Task<TapalUnifiedIntelligenceResult> DraftChatReplyAsync(
        string conversationTitle,
        IReadOnlyList<TapalChatTurnInput> turns,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationTitle);
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count == 0)
        {
            return Task.FromResult(FailureResult(
                "chat", "draft_reply", "empty_input", "At least one chat turn is required to draft a reply."));
        }

        var header = new StringBuilder()
            .Append("Draft a concise peer chat reply suggestion for '")
            .Append(conversationTitle.Trim())
            .Append("' (suggest-only; never auto-send).");
        if (!string.IsNullOrWhiteSpace(instruction))
            header.Append(" Instruction: ").Append(Truncate(instruction.Trim(), 400));

        var prompt = BuildChatPrompt(header.ToString(), turns);
        var effectiveRouting = TapalAiLanguageTrack.ApplyToRouting(
            routing ?? AiRoutingPolicy.OfflineOnlyDefault,
            explicitTrack: null,
            targetLanguageTag: null,
            sampleTexts: [prompt]);

        return ExecutePromptAsync("chat", "draft_reply", prompt, effectiveRouting, ct);
    }

    public Task<TapalUnifiedIntelligenceResult> DraftChatReplyWithLanguageTrackAsync(
        string conversationTitle,
        IReadOnlyList<TapalChatTurnInput> turns,
        AiLanguageTrack languageTrack,
        string? instruction = null,
        AiRoutingPolicy? routing = null,
        CancellationToken ct = default) =>
        DraftChatReplyAsync(
            conversationTitle,
            turns,
            instruction,
            TapalAiLanguageTrack.WithLanguageTrack(routing ?? AiRoutingPolicy.OfflineOnlyDefault, languageTrack),
            ct);

    public Task<AiEmbeddingResponse> ComputeSemanticEmbeddingsAsync(
        IReadOnlyList<string> texts,
        AiRoutingPolicy? routing = null,
        int? expectedDimensions = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var effectiveRouting = routing ?? AiRoutingPolicy.OfflineOnlyDefault;
        var request = new AiEmbeddingRequest(
            Inputs: [.. texts],
            Routing: effectiveRouting,
            ExpectedDimensions: expectedDimensions);
        return _unifiedClient.CreateEmbeddingsAsync(request, ct);
    }

    public Task<AiSafetyDecision> ScreenInboundSafetyAsync(string content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return _unifiedClient.EvaluateAsync(
            new AiSafetyCheckRequest(
                Content: content,
                Direction: AiSafetyDirection.InboundPrompt,
                TargetBackend: AiBackendKind.LocalAvaCore,
                AllowRedaction: false),
            ct);
    }

    public Task<AiSafetyDecision> ScreenCloudEgressSafetyAsync(
        string content,
        bool allowRedaction = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return _unifiedClient.EvaluateAsync(
            new AiSafetyCheckRequest(
                Content: content,
                Direction: AiSafetyDirection.OutboundCloudPayload,
                TargetBackend: AiBackendKind.CloudProvider,
                AllowRedaction: allowRedaction),
            ct);
    }

    private async Task<TapalUnifiedIntelligenceResult> ExecutePromptAsync(
        string domain,
        string operation,
        string prompt,
        AiRoutingPolicy? routing,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var effectiveRouting = routing ?? AiRoutingPolicy.OfflineOnlyDefault;
        effectiveRouting.Validate();

        if (effectiveRouting.Mode == AiExecutionRoutingMode.OfflineOnly)
        {
            if (effectiveRouting.AllowCloudEgress ||
                (effectiveRouting.ExplicitProviderId is { } explicitProvider &&
                 explicitProvider.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase)))
            {
                return FailureResult(
                    domain,
                    operation,
                    "tapal_local_only_route_conflict",
                    "Offline-only AI prompt routing cannot specify a cloud provider.");
            }

            if (_localExecutionEvidenceSource is not null)
            {
                var evidence = await _localExecutionEvidenceSource.CaptureAsync(ct).ConfigureAwait(false);
                var validation = evidence.EvaluateLocalOnlyEntry(
                    _timeProvider.GetUtcNow(),
                    _localExecutionEvidenceSource.CurrentPolicyGeneration,
                    _localExecutionEvidenceSource.ExpectedProviderInstanceId);
                if (!validation.IsAllowed)
                {
                    return FailureResult(
                        domain,
                        operation,
                        validation.ErrorCode ?? "tapal_local_execution_refused",
                        validation.ErrorMessage ?? "Local-only AI execution was refused.");
                }
            }
        }

        var boundedPrompt = Truncate(prompt, MaxPromptChars);
        var inboundDecision = await ScreenInboundSafetyAsync(boundedPrompt, ct).ConfigureAwait(false);
        if (inboundDecision.Action == AiSafetyAction.Block)
        {
            return new TapalUnifiedIntelligenceResult(
                Succeeded: false,
                Domain: domain,
                Operation: operation,
                Content: string.Empty,
                KeyPoints: [],
                ExecutedBackend: AiBackendKind.Unknown,
                Disposition: AiActionDisposition.SuggestOnly,
                SafetyDecision: inboundDecision,
                ErrorCode: inboundDecision.DiagnosticCode ?? "safety_blocked",
                ErrorMessage: inboundDecision.Reason ?? "Request blocked by Tapal System-1 safety guard.");
        }

        var request = new AiChatRequest(
            Messages: [new AiChatMessage(AiChatRole.User, boundedPrompt)],
            Routing: effectiveRouting);

        var completion = await _unifiedClient.CompleteChatAsync(request, ct).ConfigureAwait(false);
        if (!completion.Succeeded)
        {
            return new TapalUnifiedIntelligenceResult(
                Succeeded: false,
                Domain: domain,
                Operation: operation,
                Content: completion.Content,
                KeyPoints: [],
                ExecutedBackend: completion.ExecutedBackend,
                Disposition: AiActionDisposition.SuggestOnly,
                SafetyDecision: completion.SafetyDecision ?? inboundDecision,
                ErrorCode: completion.ErrorCode ?? "ai_completion_failed",
                ErrorMessage: completion.ErrorMessage ?? "Unified AI completion failed.");
        }

        var keyPoints = completion.Content
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();

        return new TapalUnifiedIntelligenceResult(
            Succeeded: true,
            Domain: domain,
            Operation: operation,
            Content: completion.Content,
            KeyPoints: keyPoints,
            ExecutedBackend: completion.ExecutedBackend,
            Disposition: AiActionDisposition.SuggestOnly,
            SafetyDecision: completion.SafetyDecision ?? inboundDecision);
    }

    private static TapalUnifiedIntelligenceResult FailureResult(
        string domain,
        string operation,
        string errorCode,
        string errorMessage) =>
        new(
            Succeeded: false,
            Domain: domain,
            Operation: operation,
            Content: string.Empty,
            KeyPoints: [],
            ExecutedBackend: AiBackendKind.Unknown,
            Disposition: AiActionDisposition.SuggestOnly,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage);

    private static string BuildEmailThreadPrompt(string instruction, IReadOnlyList<MailMessageSummary> messages)
    {
        var sb = new StringBuilder();
        sb.AppendLine(instruction);
        foreach (var message in messages.Take(MaxContextItems))
        {
            sb.Append("- From: ").Append(message.From)
              .Append(" | Subject: ").Append(message.Subject)
              .Append(" | Read: ").Append(message.IsRead)
              .Append(" | Flagged: ").AppendLine(message.IsFlagged.ToString());
            if (!string.IsNullOrWhiteSpace(message.BodyPreview))
                sb.Append("  Preview: ").AppendLine(Truncate(message.BodyPreview.Trim(), 600));
        }

        return Truncate(sb.ToString().Trim(), MaxPromptChars);
    }

    private static string BuildChatPrompt(string instruction, IReadOnlyList<TapalChatTurnInput> turns)
    {
        var sb = new StringBuilder();
        sb.AppendLine(instruction);
        foreach (var turn in turns.Take(MaxContextItems))
        {
            sb.Append('[').Append(turn.SentAtUtc.ToString("O", CultureInfo.InvariantCulture)).Append("] ")
              .Append(turn.Sender).Append(": ")
              .AppendLine(Truncate(turn.Body.Trim(), 600));
        }

        return Truncate(sb.ToString().Trim(), MaxPromptChars);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
