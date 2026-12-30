// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.AI.Abstractions;
using Tapal.Ai;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public enum AssistantModuleDomain
{
    Mail = 0,
    Conversations = 1,
    CalendarAndJournal = 2,
    Todo = 3,
    Cleaning = 4,
    Files = 5
}

public enum AssistantCapabilityKind
{
    Read = 0,
    Draft = 1,
    Propose = 2,
    Apply = 3
}

public sealed record AssistantModuleCapabilityDescriptor(
    string CapabilityId,
    AssistantModuleDomain Domain,
    AssistantCapabilityKind Kind,
    string OwnerServiceName,
    bool RequiresExplicitReviewConfirmation,
    bool UsableWithoutAi,
    bool IsAutonomousMutationAllowed);

public sealed record AssistantShellBindingDescriptor(
    string SurfaceKey,
    bool UsesCanonicalAdaptiveShell,
    bool SingleAssistantTreeRetained,
    bool LegacyPrimaryInspectorRemoved,
    double WideBreakpointDip,
    double CompactBreakpointDip);

public sealed record RemoteGatewayConsentDisclosure(
    bool ExplicitUserOptIn,
    bool AllowSilentFallbackFromLocal,
    string ProcessorName,
    string AccountId,
    IReadOnlyList<string> SelectedFieldNames,
    int AttachmentCount);

public sealed record RemoteGatewayExecutionVerdict(
    bool Admitted,
    string ExecutedRoute,
    string? RefusalCode,
    string DisclosureSummary);

public sealed record CleaningEnrichmentDecision(
    bool DeterministicGroupingCompleted,
    bool OptionalAiEnrichmentApplied,
    string NormalizedGroupName,
    string RouteUsed);

public sealed record AvaNativeProfileMetadataDescriptor(
    string DistributionOrigin,
    bool IsCurrentlyAvailable,
    string ActualExecutionLocation,
    uint CAbiVersion,
    string NegotiatedProtocolVersion,
    bool PreservesFrozenV02Compatibility,
    string EffectiveModelIdentity,
    bool IsModelIdentityUnknown);

/// <summary>
/// Tapal single-assistant capability backbone (<c>CP-019</c>, <c>L2996..L3002</c>, <c>L1566</c>, <c>L1645</c>,
/// <c>L3955..L3960</c>): registered cross-module typed capabilities, canonical AdaptiveShell descriptor,
/// strict opt-in consent without silent OS-local->cloud fallback, post-deterministic Cleaning enrichment,
/// Ava native profile metadata segregation, and foreign-owner callback retirement tracking.
/// </summary>
public sealed class TapalAssistantCapabilityBackboneService
{
    private static readonly string[] DisallowedAutonomousActions =
    [
        "send", "delete", "junk", "unsubscribe", "export"
    ];

    private readonly IUnifiedAiClient? _unifiedAiClient;
    private readonly TapalMailFirecrawlSanitizerService? _firecrawlSanitizer;
    private readonly object _gate = new();
    private readonly Dictionary<string, AssistantModuleCapabilityDescriptor> _capabilities = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeNativeSessions = new(StringComparer.Ordinal);
    private int _enteredCallbacks;

    public TapalAssistantCapabilityBackboneService(
        IUnifiedAiClient? unifiedAiClient = null,
        TapalMailFirecrawlSanitizerService? firecrawlSanitizer = null)
    {
        _unifiedAiClient = unifiedAiClient;
        _firecrawlSanitizer = firecrawlSanitizer;
        RegisterDefaultCapabilities();
    }

    public IReadOnlyList<AssistantModuleCapabilityDescriptor> RegisteredCapabilities
    {
        get
        {
            lock (_gate)
                return _capabilities.Values.OrderBy(c => c.CapabilityId, StringComparer.Ordinal).ToArray();
        }
    }

    public AssistantShellBindingDescriptor CanonicalAdaptiveShellBinding { get; } = new(
        SurfaceKey: "Tapal.Assistant.WorkflowChatView",
        UsesCanonicalAdaptiveShell: true,
        SingleAssistantTreeRetained: true,
        LegacyPrimaryInspectorRemoved: true,
        WideBreakpointDip: 1024.0,
        CompactBreakpointDip: 640.0);

    public bool TryRegisterCapability(AssistantModuleCapabilityDescriptor descriptor, out string? refusalCode)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.CapabilityId) || string.IsNullOrWhiteSpace(descriptor.OwnerServiceName))
        {
            refusalCode = "invalid_capability_descriptor";
            return false;
        }

        // Autonomous irreversible actions are unconditionally forbidden.
        if (descriptor.IsAutonomousMutationAllowed &&
            DisallowedAutonomousActions.Any(a => descriptor.CapabilityId.Contains(a, StringComparison.OrdinalIgnoreCase)))
        {
            refusalCode = "autonomous_dangerous_mutation_forbidden";
            return false;
        }

        lock (_gate)
            _capabilities[descriptor.CapabilityId.Trim()] = descriptor;

        refusalCode = null;
        return true;
    }

    public bool TryEvaluateInvocation(
        string capabilityId,
        bool userReviewConfirmed,
        bool aiEnabled,
        out string? refusalCode)
    {
        if (string.IsNullOrWhiteSpace(capabilityId))
        {
            refusalCode = "missing_capability_id";
            return false;
        }

        AssistantModuleCapabilityDescriptor? cap;
        lock (_gate)
            _capabilities.TryGetValue(capabilityId.Trim(), out cap);

        if (cap is null)
        {
            refusalCode = "unregistered_capability";
            return false;
        }

        if (!aiEnabled && !cap.UsableWithoutAi)
        {
            refusalCode = "ai_disabled_unavailable";
            return false;
        }

        if (cap.RequiresExplicitReviewConfirmation && !userReviewConfirmed)
        {
            refusalCode = "explicit_review_confirmation_required";
            return false;
        }

        refusalCode = null;
        return true;
    }

    public RemoteGatewayExecutionVerdict EvaluateGatewayConsentRoute(
        RemoteGatewayConsentDisclosure disclosure,
        bool osLocalAvailable)
    {
        ArgumentNullException.ThrowIfNull(disclosure);

        // OS-local mode never silently falls back to the private gateway without explicit opt-in.
        if (!disclosure.ExplicitUserOptIn)
        {
            return osLocalAvailable
                ? new(false, "os-local-held", "remote_opt_in_not_granted", "Explicit consent required before leaving device.")
                : new(false, "unavailable", "os_local_unavailable_no_silent_gateway_fallback", "Local assistance is unavailable and remote opt-in is off.");
        }

        if (string.IsNullOrWhiteSpace(disclosure.ProcessorName) ||
            string.IsNullOrWhiteSpace(disclosure.AccountId) ||
            disclosure.SelectedFieldNames.Count == 0)
        {
            return new(false, "refused", "incomplete_remote_consent_disclosure", "Processor, account, and selected fields must be disclosed.");
        }

        var summary = $"Processor={disclosure.ProcessorName}; Account={disclosure.AccountId}; Fields={string.Join(",", disclosure.SelectedFieldNames)}; Attachments={disclosure.AttachmentCount}";
        return new(true, "consented-private-gateway", null, summary);
    }

    public CleaningEnrichmentDecision EvaluateCleaningEnrichment(
        bool deterministicGroupingCompleted,
        string deterministicGroupName,
        bool aiEnrichmentOptIn,
        bool aiAvailable,
        string? enrichedCandidateLabel = null)
    {
        if (!deterministicGroupingCompleted || string.IsNullOrWhiteSpace(deterministicGroupName))
        {
            return new(false, false, deterministicGroupName ?? string.Empty, "deterministic-required-first");
        }

        if (!aiEnrichmentOptIn || !aiAvailable || string.IsNullOrWhiteSpace(enrichedCandidateLabel))
        {
            return new(true, false, deterministicGroupName.Trim(), "deterministic-only");
        }

        var route = _unifiedAiClient is not null ? "unified-ai-governed" : "model-port-governed";
        return new(true, true, enrichedCandidateLabel.Trim(), route);
    }

    public AvaNativeProfileMetadataDescriptor CreateMetadataDescriptor(
        string distributionOrigin,
        bool isCurrentlyAvailable,
        string actualExecutionLocation,
        string? effectiveModelIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionOrigin);
        ArgumentException.ThrowIfNullOrWhiteSpace(actualExecutionLocation);

        var unknown = string.IsNullOrWhiteSpace(effectiveModelIdentity);
        return new AvaNativeProfileMetadataDescriptor(
            DistributionOrigin: distributionOrigin.Trim(),
            IsCurrentlyAvailable: isCurrentlyAvailable,
            ActualExecutionLocation: actualExecutionLocation.Trim(),
            CAbiVersion: 1U,
            NegotiatedProtocolVersion: "0.2",
            PreservesFrozenV02Compatibility: true,
            EffectiveModelIdentity: unknown ? "unknown" : effectiveModelIdentity!.Trim(),
            IsModelIdentityUnknown: unknown);
    }

    public void RegisterNativeSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
            _activeNativeSessions.Add(sessionId.Trim());
    }

    public bool TryEnterNativeCallback(string sessionId)
    {
        lock (_gate)
        {
            if (!_activeNativeSessions.Contains(sessionId))
                return false;
            _enteredCallbacks++;
            return true;
        }
    }

    public void ExitNativeCallback()
    {
        lock (_gate)
        {
            if (_enteredCallbacks > 0)
                _enteredCallbacks--;
        }
    }

    public bool TryRetireForeignNativeOwner(string sessionId, out string? holdReason)
    {
        lock (_gate)
        {
            if (_enteredCallbacks > 0)
            {
                holdReason = "active_native_callbacks_in_flight";
                return false;
            }

            _activeNativeSessions.Remove(sessionId);
            holdReason = null;
            return true;
        }
    }

    public int ActiveNativeSessionCount
    {
        get
        {
            lock (_gate)
                return _activeNativeSessions.Count;
        }
    }

    private void RegisterDefaultCapabilities()
    {
        TryRegisterCapability(new("mail.read.summary", AssistantModuleDomain.Mail, AssistantCapabilityKind.Read, "MailQueryService", false, true, false), out _);
        TryRegisterCapability(new("mail.draft.reply", AssistantModuleDomain.Mail, AssistantCapabilityKind.Draft, "ComposerService", true, true, false), out _);
        TryRegisterCapability(new("conversations.propose.digest", AssistantModuleDomain.Conversations, AssistantCapabilityKind.Propose, "TapalConversationAndBulkScopeService", true, true, false), out _);
        TryRegisterCapability(new("calendar.journal.draft", AssistantModuleDomain.CalendarAndJournal, AssistantCapabilityKind.Draft, "JournalAndCalendarService", true, true, false), out _);
        TryRegisterCapability(new("todo.apply.local_task", AssistantModuleDomain.Todo, AssistantCapabilityKind.Apply, "PersonalInformationService", true, true, false), out _);
        TryRegisterCapability(new("cleaning.propose.cleanup", AssistantModuleDomain.Cleaning, AssistantCapabilityKind.Propose, "CleaningAssistantService", true, true, false), out _);
    }
}
