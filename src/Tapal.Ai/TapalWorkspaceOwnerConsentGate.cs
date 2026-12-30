// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.AI.Abstractions;

namespace Tapal.Ai;

/// <summary>
/// Thread-safe, fail-closed implementation of Framework's <see cref="IAiWorkspaceOwnerConsentGate"/>
/// (<c>R917 / C1422</c>). Defaults to denied when unconfigured, tracks monotonic consent generations
/// across revocations, and refuses cloud egress unless explicitly authorized.
/// </summary>
public sealed class TapalWorkspaceOwnerConsentGate : IAiWorkspaceOwnerConsentGate
{
    private readonly object _gateLock = new();
    private readonly Func<string, bool, AiWorkspaceConsentDecision>? _evaluator;
    private AiWorkspaceConsentStatus _status;
    private ulong _consentGeneration;
    private string? _workspaceScopeId;
    private string? _denialReason;

    public TapalWorkspaceOwnerConsentGate(
        AiWorkspaceConsentStatus initialStatus = AiWorkspaceConsentStatus.Denied,
        string? workspaceScopeId = null,
        ulong initialGeneration = 1,
        string? denialReason = null)
    {
        if (!Enum.IsDefined(initialStatus))
            throw new ArgumentOutOfRangeException(nameof(initialStatus), initialStatus, "Undefined workspace consent status.");

        _status = initialStatus;
        _workspaceScopeId = NormalizeScopeId(workspaceScopeId);
        _consentGeneration = initialStatus is AiWorkspaceConsentStatus.Unknown or AiWorkspaceConsentStatus.Denied
            ? (initialGeneration == 0 ? 0UL : initialGeneration)
            : Math.Max(1UL, initialGeneration);
        _denialReason = denialReason;
    }

    public TapalWorkspaceOwnerConsentGate(Func<string, bool, AiWorkspaceConsentDecision> evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        _evaluator = evaluator;
    }

    public static TapalWorkspaceOwnerConsentGate FromAiAnalysisOptions(
        AiAnalysisOptions options,
        string? workspaceScopeId = null,
        ulong generation = 1)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsEnabled)
        {
            return new TapalWorkspaceOwnerConsentGate(
                AiWorkspaceConsentStatus.Denied,
                workspaceScopeId,
                generation,
                "workspace_owner_ai_disabled_by_policy");
        }

        var status = options.AllowCloudConnectors
            ? AiWorkspaceConsentStatus.AuthorizedWithCloudEgress
            : AiWorkspaceConsentStatus.AuthorizedLocalOnly;

        return new TapalWorkspaceOwnerConsentGate(status, workspaceScopeId, generation);
    }

    public static async Task<TapalWorkspaceOwnerConsentGate> ResolveFromPolicyAsync(
        IAiAnalysisPolicy analysisPolicy,
        string? workspaceScopeId = null,
        ulong generation = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysisPolicy);
        var resolved = await analysisPolicy.ApplyAsync(
            new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: true, AllowCloudConnectors: true),
            cancellationToken).ConfigureAwait(false);
        return FromAiAnalysisOptions(resolved, workspaceScopeId, generation);
    }

    public ulong CurrentGeneration
    {
        get
        {
            lock (_gateLock)
            {
                return _consentGeneration;
            }
        }
    }

    public AiWorkspaceConsentStatus CurrentStatus
    {
        get
        {
            lock (_gateLock)
            {
                return _status;
            }
        }
    }

    public void AuthorizeLocalOnly(string? workspaceScopeId = null)
    {
        lock (_gateLock)
        {
            _status = AiWorkspaceConsentStatus.AuthorizedLocalOnly;
            if (workspaceScopeId is not null)
                _workspaceScopeId = NormalizeScopeId(workspaceScopeId);
            _denialReason = null;
            _consentGeneration = checked(_consentGeneration + 1);
        }
    }

    public void AuthorizeWithCloudEgress(string? workspaceScopeId = null)
    {
        lock (_gateLock)
        {
            _status = AiWorkspaceConsentStatus.AuthorizedWithCloudEgress;
            if (workspaceScopeId is not null)
                _workspaceScopeId = NormalizeScopeId(workspaceScopeId);
            _denialReason = null;
            _consentGeneration = checked(_consentGeneration + 1);
        }
    }

    public void Revoke(string reason = "workspace_owner_consent_revoked")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gateLock)
        {
            _status = AiWorkspaceConsentStatus.Revoked;
            _denialReason = reason.Trim();
            _consentGeneration = checked(_consentGeneration + 1);
        }
    }

    public AiWorkspaceConsentDecision TryAuthorize(string operationName, bool requiresCloudEgress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationName);

        if (_evaluator is not null)
            return _evaluator(operationName, requiresCloudEgress);

        lock (_gateLock)
        {
            return _status switch
            {
                AiWorkspaceConsentStatus.AuthorizedWithCloudEgress => new AiWorkspaceConsentDecision(
                    IsAuthorized: true,
                    Status: _status,
                    ConsentGeneration: _consentGeneration,
                    WorkspaceScopeId: _workspaceScopeId,
                    AllowCloudEgress: true,
                    DenialReason: null),

                AiWorkspaceConsentStatus.AuthorizedLocalOnly when !requiresCloudEgress => new AiWorkspaceConsentDecision(
                    IsAuthorized: true,
                    Status: _status,
                    ConsentGeneration: _consentGeneration,
                    WorkspaceScopeId: _workspaceScopeId,
                    AllowCloudEgress: false,
                    DenialReason: null),

                AiWorkspaceConsentStatus.AuthorizedLocalOnly => new AiWorkspaceConsentDecision(
                    IsAuthorized: false,
                    Status: AiWorkspaceConsentStatus.AuthorizedLocalOnly,
                    ConsentGeneration: _consentGeneration,
                    WorkspaceScopeId: _workspaceScopeId,
                    AllowCloudEgress: false,
                    DenialReason: "workspace_owner_cloud_egress_denied"),

                AiWorkspaceConsentStatus.Revoked => new AiWorkspaceConsentDecision(
                    IsAuthorized: false,
                    Status: _status,
                    ConsentGeneration: _consentGeneration,
                    WorkspaceScopeId: _workspaceScopeId,
                    AllowCloudEgress: false,
                    DenialReason: _denialReason ?? "workspace_owner_consent_revoked"),

                AiWorkspaceConsentStatus.NotEnrolled => new AiWorkspaceConsentDecision(
                    IsAuthorized: false,
                    Status: _status,
                    ConsentGeneration: _consentGeneration,
                    WorkspaceScopeId: _workspaceScopeId,
                    AllowCloudEgress: false,
                    DenialReason: _denialReason ?? "workspace_owner_consent_not_enrolled"),

                _ => new AiWorkspaceConsentDecision(
                    IsAuthorized: false,
                    Status: _status,
                    ConsentGeneration: _consentGeneration,
                    WorkspaceScopeId: _workspaceScopeId,
                    AllowCloudEgress: false,
                    DenialReason: _denialReason ?? "workspace_owner_consent_denied"),
            };
        }
    }

    private static string? NormalizeScopeId(string? workspaceScopeId) =>
        string.IsNullOrWhiteSpace(workspaceScopeId) ? null : workspaceScopeId.Trim();
}
