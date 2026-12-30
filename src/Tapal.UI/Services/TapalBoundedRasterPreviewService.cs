// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Media;
using Innvt.Framework.Core.Media;
using FrameworkRasterHeaderAdmission = Innvt.Framework.Core.Media.SupportedRasterHeaderAdmission;

namespace Tapal.App.Services;

/// <summary>
/// Tapal production wrapper over Framework Wave 12G <see cref="FrameworkRasterHeaderAdmission"/>
/// and <see cref="BoundedRasterCodecCustody"/> (<c>C1151-R885-S01</c>). Enforces bounded
/// pre-decode dimension/memory budgets and the 2-slot native codec concurrency gate.
/// </summary>
public sealed class TapalBoundedRasterPreviewService
{
    private readonly IBoundedRasterHeaderInspector _headerInspector;
    private readonly BoundedRasterCodecCustody _codecCustody;

    public TapalBoundedRasterPreviewService(
        IBoundedRasterHeaderInspector? headerInspector = null,
        BoundedRasterCodecCustody? codecCustody = null)
    {
        _headerInspector = headerInspector ?? new FrameworkRasterHeaderAdmission();
        _codecCustody = codecCustody ?? new BoundedRasterCodecCustody(BoundedRasterPolicy.UpperCodecSlots);
    }

    public int OccupiedSlots => _codecCustody.OccupiedSlots;
    public Exception? FirstFailure => _codecCustody.FirstFailure;

    public BoundedRasterDecodePlan EvaluatePreviewHeader(
        ReadOnlySpan<byte> headerBytes,
        long totalEncodedBytes,
        int? requestedMaxEdge = 2048,
        BoundedRasterPolicy? policy = null) =>
        _headerInspector.EvaluateHeaderPlan(
            headerBytes,
            totalEncodedBytes,
            policy ?? BoundedRasterPolicy.TapalPreviewDefault,
            requestedMaxEdge);

    public bool TryAcquireDecodeSlot(IDisposable? codecHandle, out string? slotToken) =>
        _codecCustody.TryAcquireCodecSlot(codecHandle, out slotToken);

    public BoundedRasterSlotState TryReleaseDecodeSlot(string slotToken, out Exception? failure) =>
        _codecCustody.TryReleaseCodecSlot(slotToken, out failure);
}
