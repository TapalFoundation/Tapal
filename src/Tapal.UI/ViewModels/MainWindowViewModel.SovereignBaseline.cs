// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Services;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalSovereignFoundationService? sovereignFoundationService;
    private SovereignHostingMode activeSovereignHostingMode = SovereignHostingMode.LocalOnly;
    private string sovereignHostingTargetEndpoint = string.Empty;
    private bool isSovereignModeSwitchConfirmed;
    private string sovereignHostingModeStatus =
        "Local-only mode active. Mail, calendar, contacts, tasks, and journal work on this device without a mandatory Innvt account or paid tier.";

    internal TapalSovereignFoundationService SovereignFoundation =>
        sovereignFoundationService ??= new TapalSovereignFoundationService();

    public SovereignHostingMode ActiveSovereignHostingMode => activeSovereignHostingMode;

    public string SovereignHostingTargetEndpoint
    {
        get => sovereignHostingTargetEndpoint;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(sovereignHostingTargetEndpoint, normalized, StringComparison.Ordinal)) return;
            sovereignHostingTargetEndpoint = normalized;
            OnPropertyChanged(nameof(SovereignHostingTargetEndpoint));
        }
    }

    public bool IsSovereignModeSwitchConfirmed
    {
        get => isSovereignModeSwitchConfirmed;
        set
        {
            if (isSovereignModeSwitchConfirmed == value) return;
            isSovereignModeSwitchConfirmed = value;
            OnPropertyChanged(nameof(IsSovereignModeSwitchConfirmed));
        }
    }

    public string SovereignHostingModeStatus
    {
        get => sovereignHostingModeStatus;
        private set
        {
            if (string.Equals(sovereignHostingModeStatus, value, StringComparison.Ordinal)) return;
            sovereignHostingModeStatus = value;
            OnPropertyChanged(nameof(SovereignHostingModeStatus));
        }
    }

    public string SovereignHostingModeDisclosure
    {
        get
        {
            var topology = SovereignFoundation.GetHostingTopology(activeSovereignHostingMode);
            return $"{topology.Mode}: {topology.TrustAnchorDescription} {topology.MetadataBoundaryDescription}";
        }
    }

    public bool IsLocalOnlyHostingMode => activeSovereignHostingMode == SovereignHostingMode.LocalOnly;
    public bool IsPersonalServerHostingMode => activeSovereignHostingMode == SovereignHostingMode.PersonalServer;
    public bool IsOrganizationServerHostingMode => activeSovereignHostingMode == SovereignHostingMode.OrganizationServer;
    public bool IsFederatedHostingMode => activeSovereignHostingMode == SovereignHostingMode.Federated;

    [RelayCommand]
    private void SelectLocalOnlyHostingMode()
    {
        var result = TrySwitchSovereignHostingMode(
            SovereignHostingMode.LocalOnly,
            hasExplicitUserConfirmation: true,
            hasValidatedEndpointOrLocalReturn: true);
        SovereignHostingModeStatus = result.ModeSwitchAllowed
            ? "Local-only baseline active. All local stores and drafts stay isolated on this device."
            : result.DisclosureSummary;
    }

    [RelayCommand]
    private void SelectPersonalServerHostingMode() =>
        SwitchRemoteSovereignMode(SovereignHostingMode.PersonalServer, "Personal Server");

    [RelayCommand]
    private void SelectOrganizationServerHostingMode() =>
        SwitchRemoteSovereignMode(SovereignHostingMode.OrganizationServer, "Organization Server");

    [RelayCommand]
    private void SelectFederatedHostingMode() =>
        SwitchRemoteSovereignMode(SovereignHostingMode.Federated, "Federated");

    private void SwitchRemoteSovereignMode(SovereignHostingMode targetMode, string label)
    {
        var hasValidatedEndpoint = TryValidateHttpsOrigin(sovereignHostingTargetEndpoint);
        if (!hasValidatedEndpoint)
        {
            SovereignHostingModeStatus =
                $"{label} not enabled: enter an explicit https:// server origin first. Existing local data stays untouched.";
            return;
        }

        var result = TrySwitchSovereignHostingMode(
            targetMode,
            hasExplicitUserConfirmation: isSovereignModeSwitchConfirmed,
            hasValidatedEndpointOrLocalReturn: hasValidatedEndpoint);
        SovereignHostingModeStatus = result.ModeSwitchAllowed
            ? $"{label} mode selected (local core workflows remain preserved)."
            : $"{label} held: {result.DisclosureSummary}";
    }

    private static bool TryValidateHttpsOrigin(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        return Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(uri.Host);
    }

    internal OfflineCollaborationTransitionResult TrySwitchSovereignHostingMode(
        SovereignHostingMode targetMode,
        bool hasExplicitUserConfirmation,
        bool hasValidatedEndpointOrLocalReturn,
        bool isProviderOutageActive = false,
        SovereignEgressAdmissionRequest? egressRequest = null)
    {
        var result = SovereignFoundation.EvaluateOfflineCollaborationTransition(
            new SovereignModeTransitionRequest(
                activeSovereignHostingMode,
                targetMode,
                hasExplicitUserConfirmation,
                hasValidatedEndpointOrLocalReturn,
                isProviderOutageActive),
            egressRequest,
            incomingEvent: null,
            DateTimeOffset.UtcNow,
            isFinancialOrAuditDomain: false,
            remoteEventRequestsMutationAuthority: false);

        if (result.ModeSwitchAllowed && result.OutcomeState == OfflineDomainOutcomeState.Accepted)
        {
            activeSovereignHostingMode = result.ActiveMode;
            OnPropertyChanged(nameof(ActiveSovereignHostingMode));
            OnPropertyChanged(nameof(SovereignHostingModeDisclosure));
            OnPropertyChanged(nameof(IsLocalOnlyHostingMode));
            OnPropertyChanged(nameof(IsPersonalServerHostingMode));
            OnPropertyChanged(nameof(IsOrganizationServerHostingMode));
            OnPropertyChanged(nameof(IsFederatedHostingMode));
        }

        return result;
    }

    internal PrivacyMatrixEvaluationResult EvaluateSovereignPrivacyMatrix(
        int contextRevision,
        IReadOnlyList<PrivacyDependencyDisclosureEntry> entries) =>
        SovereignFoundation.ValidatePrivacyDisclosureMatrix(activeSovereignHostingMode, contextRevision, entries);
}
