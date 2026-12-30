// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Capabilities;

namespace Tapal.Core.Domain;

public enum TapalAppEffect
{
    ProviderMailChanges,
    PersonalInformation,
    Assistant,
    Automation,
    ImportOrCleanup,
    Helpers,
    NativeIntegration,
    ExternalMessageContent,
    LocalTaskJournal
}

// Product selection, captured once by the original composition. Availability
// narrows this process; it never replaces user consent or source/store admission.
public sealed class TapalApplicationExtent
{
    private TapalApplicationExtent(bool mailReceivePreview, bool taskJournalPreview = false)
    {
        IsMailReceivePreview = mailReceivePreview;
        IsTaskJournalPreview = taskJournalPreview;
    }
    public static TapalApplicationExtent Full { get; } = new(false);
    public static TapalApplicationExtent MailReceivePreview { get; } = new(true);
    public static TapalApplicationExtent TaskJournalPreview { get; } = new(true, true);
    public bool IsTaskJournalPreview { get; }
    public bool IsMailReceivePreview { get; }
    private static readonly CapabilityAvailability OutgoingPaused = CapabilityAvailability.Unavailable(
        "Receiving is available. Provider changes, provider Drafts and sending are paused in this preview.");
    private static readonly CapabilityAvailability FeatureUnavailable = CapabilityAvailability.Unavailable(
        "This feature is unavailable in the receive and local-work preview.");
    public CapabilityAvailability Availability(TapalAppEffect effect) => !IsMailReceivePreview
        ? CapabilityAvailability.Ready
        : IsTaskJournalPreview && effect == TapalAppEffect.LocalTaskJournal ? CapabilityAvailability.Ready
        : effect == TapalAppEffect.ProviderMailChanges ? OutgoingPaused : FeatureUnavailable;
    public void Require(TapalAppEffect effect)
    {
        var actual = Availability(effect);
        if (!actual.IsAvailable) throw new InvalidOperationException(actual.Reason);
    }
}
