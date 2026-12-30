// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalCleanupExclusionsPolicyService? cleanupExclusionsPolicyService;
    private TapalLegacyModelRetirementPolicyService? legacyModelRetirementPolicyService;
    private TapalOsLocalEnrichmentDisclosureService? osLocalEnrichmentDisclosureService;
    private TapalDomainStrictnessBoundaryService? domainStrictnessBoundaryService;
    private TapalAccountContentAndImportOwnershipService? accountContentAndImportOwnershipService;
    private TapalReaderActionsOwnershipService? readerActionsOwnershipService;
    private TapalLabelSaveAndMoveOwnershipService? labelSaveAndMoveOwnershipService;
    private TapalRulesAndHelperOwnershipService? rulesAndHelperOwnershipService;
    private TapalFocusAndCorrectionOwnershipService? focusAndCorrectionOwnershipService;

    internal TapalCleanupExclusionsPolicyService CleanupExclusionsPolicy =>
        cleanupExclusionsPolicyService ??= new TapalCleanupExclusionsPolicyService();

    internal TapalLegacyModelRetirementPolicyService LegacyModelRetirementPolicy =>
        legacyModelRetirementPolicyService ??= new TapalLegacyModelRetirementPolicyService();

    internal TapalOsLocalEnrichmentDisclosureService OsLocalEnrichmentDisclosure =>
        osLocalEnrichmentDisclosureService ??= new TapalOsLocalEnrichmentDisclosureService();

    internal TapalDomainStrictnessBoundaryService DomainStrictnessBoundary =>
        domainStrictnessBoundaryService ??= new TapalDomainStrictnessBoundaryService();

    internal TapalAccountContentAndImportOwnershipService AccountContentAndImportOwnership =>
        accountContentAndImportOwnershipService ??= new TapalAccountContentAndImportOwnershipService();

    internal TapalReaderActionsOwnershipService ReaderActionsOwnership =>
        readerActionsOwnershipService ??= new TapalReaderActionsOwnershipService();

    internal TapalLabelSaveAndMoveOwnershipService LabelSaveAndMoveOwnership =>
        labelSaveAndMoveOwnershipService ??= new TapalLabelSaveAndMoveOwnershipService();

    internal TapalRulesAndHelperOwnershipService RulesAndHelperOwnership =>
        rulesAndHelperOwnershipService ??= new TapalRulesAndHelperOwnershipService();

    internal TapalFocusAndCorrectionOwnershipService FocusAndCorrectionOwnership =>
        focusAndCorrectionOwnershipService ??= new TapalFocusAndCorrectionOwnershipService();

    public OsLocalEnrichmentCapabilityDisclosure GetCurrentOsLocalEnrichmentDisclosure(
        string osPlatform,
        bool isHardwareSupported,
        bool isPermissionGranted) =>
        OsLocalEnrichmentDisclosure.BuildDisclosure(osPlatform, isHardwareSupported, isPermissionGranted);

    public IReadOnlyList<FocusCandidateItem> ProjectVipAwareFocusItems(
        IReadOnlyList<FocusCandidateItem> items,
        string capturedAccountId,
        long capturedViewportGeneration,
        long currentViewportGeneration) =>
        FocusAndCorrectionOwnership.OrderFocusCandidates(items, capturedAccountId, capturedViewportGeneration, currentViewportGeneration);

    public LabelSaveTargetResolution ResolveLabelSaveTarget(
        string selectedAccountId,
        string selectedAccountIncarnationId,
        string targetStableLabelId,
        IReadOnlyList<(string AccountId, string AccountIncarnationId, string StableLabelId)> rebuiltRows) =>
        LabelSaveAndMoveOwnership.ResolveLabelTargetAcrossItemsRebuild(
            selectedAccountId, selectedAccountIncarnationId, targetStableLabelId, rebuiltRows);
}
