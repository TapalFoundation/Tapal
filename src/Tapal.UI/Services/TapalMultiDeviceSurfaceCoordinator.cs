// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Core.Layout;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Presentation;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer coordinator adopting the Wave 12E C1480 multi-device contract quartet:
/// <see cref="IAdaptivePostureNavigationPlanner"/>, <see cref="ICrossDeviceContinuityHandoffCoordinator"/>,
/// <see cref="IGlanceProjectionEvaluator"/>, and <see cref="IMultimodalInputMaterialResolver"/>.
/// </summary>
public sealed class TapalMultiDeviceSurfaceCoordinator
{
    public const string DefaultAppId = "tapal";

    private readonly IAdaptivePostureNavigationPlanner navigationPlanner;
    private readonly ICrossDeviceContinuityHandoffCoordinator continuityCoordinator;
    private readonly IGlanceProjectionEvaluator glanceEvaluator;
    private readonly IMultimodalInputMaterialResolver multimodalResolver;
    private readonly ContinuityTransportRoutingCoordinator transportRoutingCoordinator = new();
    private readonly NativeSurfaceGeometryEpochGuard surfaceGeometryEpochGuard = new();

    public TapalMultiDeviceSurfaceCoordinator(
        IAdaptivePostureNavigationPlanner? navigationPlanner = null,
        ICrossDeviceContinuityHandoffCoordinator? continuityCoordinator = null,
        IGlanceProjectionEvaluator? glanceEvaluator = null,
        IMultimodalInputMaterialResolver? multimodalResolver = null)
    {
        this.navigationPlanner = navigationPlanner ?? new AdaptivePostureNavigationPlanner();
        this.continuityCoordinator = continuityCoordinator ?? new CrossDeviceContinuityHandoffCoordinator();
        this.glanceEvaluator = glanceEvaluator ?? new GlanceProjectionEvaluator();
        this.multimodalResolver = multimodalResolver ?? new MultimodalInputMaterialResolver();
    }

    public ContinuityHandoffState ContinuityState => continuityCoordinator.State;

    public long ContinuityEpoch => continuityCoordinator.CurrentEpoch;

    public ContinuityHandoffOffer? ActiveContinuityOffer => continuityCoordinator.ActiveOffer;

    public ContinuityTransportRoutePhase TransportRoutePhase => transportRoutingCoordinator.Phase;

    public long HighestTransportGeneration => transportRoutingCoordinator.HighestGeneration;

    public long CurrentSurfaceGeometryEpoch => surfaceGeometryEpochGuard.CurrentEpoch;

    public AdaptiveNavigationPlan ResolveWorkspaceNavigation(
        WindowRegionSnapshot regionSnapshot,
        double appliedFontScale,
        AdaptivePreservedInteractionState interactionState)
    {
        ArgumentNullException.ThrowIfNull(regionSnapshot);
        ArgumentNullException.ThrowIfNull(interactionState);
        return navigationPlanner.Resolve(regionSnapshot, appliedFontScale, interactionState);
    }

    public GlanceProjectionSnapshot EvaluateGlance(GlanceProjectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return glanceEvaluator.Evaluate(request);
    }

    public ContinuityHandoffReceipt PrepareContinuityOffer(
        string offerId,
        string routeKey,
        long monotonicEpoch,
        string replayNonce,
        DateTimeOffset nowUtc,
        TimeSpan ttl,
        string? selectionId = null,
        string? draftSummaryToken = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(replayNonce);
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Continuity offer lifetime must be positive.");
        }

        var utcNow = nowUtc.ToUniversalTime();
        var offer = new ContinuityHandoffOffer(
            OfferId: offerId.Trim(),
            AppId: DefaultAppId,
            RouteKey: routeKey.Trim(),
            MonotonicEpoch: monotonicEpoch,
            ReplayNonce: replayNonce.Trim(),
            CreatedAtUtc: utcNow,
            ExpiresAtUtc: utcNow.Add(ttl),
            SelectionId: selectionId,
            DraftSummaryToken: draftSummaryToken,
            TransfersNativeHandle: false,
            AuthorizesPrivilegedAction: false);

        return continuityCoordinator.PrepareOffer(offer, utcNow);
    }

    public ContinuityHandoffReceipt TryAcceptContinuityOffer(
        string offerId,
        ContinuityRecipientIdentity recipient,
        DateTimeOffset nowUtc,
        bool isDeviceLocked = false,
        bool isOffline = false,
        bool isAuthExpired = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        ArgumentNullException.ThrowIfNull(recipient);
        return continuityCoordinator.TryAccept(
            offerId,
            recipient,
            nowUtc.ToUniversalTime(),
            isDeviceLocked,
            isOffline,
            isAuthExpired);
    }

    public ContinuityHandoffReceipt CancelContinuityOffer(string offerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        return continuityCoordinator.Cancel(offerId);
    }

    public ContinuityHandoffReceipt MarkContinuityReconnecting(string offerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        return continuityCoordinator.MarkReconnecting(offerId);
    }

    public ContinuityHandoffReceipt MarkContinuityUnknownOutcome(string offerId, Exception? failure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        return continuityCoordinator.MarkUnknownOutcome(offerId, failure);
    }

    public MultimodalSurfaceResolution ResolveMultimodalSurface(
        MultimodalPlatformCapabilities capabilities,
        MultimodalAccessibilityPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(preferences);
        return multimodalResolver.Resolve(capabilities, preferences);
    }

    public ContinuityTransportRouteReceipt RegisterTransportRoute(
        ContinuityTransportRouteCandidate candidate,
        bool usedNonceOnlyWithoutIssuer = false) =>
        transportRoutingCoordinator.RegisterRouteCandidate(candidate, usedNonceOnlyWithoutIssuer);

    public ContinuityTransportRouteReceipt TryAcceptTransportRoute(
        string routeId,
        string transportIssuerId,
        long sessionGeneration,
        ContinuityRecipientIdentity recipient,
        bool isDeviceUnlocked) =>
        transportRoutingCoordinator.TryAcceptRoute(
            routeId,
            transportIssuerId,
            sessionGeneration,
            recipient,
            isDeviceUnlocked);

    public ContinuityTransportRouteReceipt RetireTransportRoute(string routeId, Action? ownerCleanupAction = null) =>
        transportRoutingCoordinator.RetireRoute(routeId, ownerCleanupAction);

    public long InvalidateSurfaceGeometry(object? replacementContentViewToken = null) =>
        surfaceGeometryEpochGuard.Invalidate(replacementContentViewToken);

    public bool TryAdmitSurfaceMeasurement(
        long capturedEpoch,
        object? capturedContentViewToken,
        NativeSurfacePixelRect candidateRect,
        out NativeSurfacePixelRect admittedRect) =>
        surfaceGeometryEpochGuard.TryAdmitMeasurement(
            capturedEpoch,
            capturedContentViewToken,
            candidateRect,
            out admittedRect);
}
