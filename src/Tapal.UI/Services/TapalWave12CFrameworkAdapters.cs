// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Chat.Abstractions;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer adapters for Framework Wave 12C sovereign hosting/disclosure contracts,
/// extended read-only peer-chat boundaries, and fail-closed window region observations.
/// </summary>
public static class TapalWave12CFrameworkAdapters
{
    public const int DefaultRichTextMaxUtf8Bytes = 32 * 1024;

    public static SovereignModeDecision EvaluateLocalFirstOperation(
        OperationOnlineRequirement requirement,
        bool isServerReachable,
        SovereignHostingMode mode = SovereignHostingMode.LocalOnly) =>
        SovereignModePolicyEvaluator.EvaluateOperation(mode, requirement, isServerReachable);

    public static PrivacyDisclosureRecord CreateAiDisclosure(
        string featureId,
        bool allowCloudEgress,
        string sourceEpoch,
        string contextRevision,
        bool consented,
        DateTimeOffset? consentedAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceEpoch);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextRevision);

        return new PrivacyDisclosureRecord(
            FeatureId: featureId,
            DependencyKind: allowCloudEgress ? ExternalDependencyKind.ExternalProvider : ExternalDependencyKind.LocalModel,
            ExecutionLocation: allowCloudEgress ? DependencyExecutionLocation.ThirdPartyCloud : DependencyExecutionLocation.LocalDevice,
            SourceEpoch: sourceEpoch,
            ContextRevision: contextRevision,
            Consented: consented,
            HasCostOrQuotaImpact: allowCloudEgress,
            ConsentedAtUtc: consentedAtUtc?.ToUniversalTime());
    }

    public static bool IsDisclosureCurrentForLocalMode(
        PrivacyDisclosureRecord disclosure,
        string expectedSourceEpoch,
        string expectedContextRevision,
        SovereignHostingMode mode = SovereignHostingMode.LocalOnly) =>
        SovereignModePolicyEvaluator.IsConsentCurrent(
            disclosure,
            mode,
            expectedSourceEpoch,
            expectedContextRevision);

    public static PortableArchiveDisclosure CreatePortableArchiveDisclosure(
        string formatVersion,
        bool includesAttachments,
        bool hasUnavailableEncryptedHistory,
        bool providerIdentityChanged,
        string? notes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(formatVersion);
        return new PortableArchiveDisclosure(
            PortableArchiveKind.PortableDomainArchive,
            formatVersion,
            includesAttachments,
            hasUnavailableEncryptedHistory,
            providerIdentityChanged,
            notes);
    }

    public static PeerChatReadOnlyHistoryState ReducePeerChatReadOnlyHistory(
        PeerChatStoreVersion storeVersion,
        PeerChatAccountReference account,
        PeerChatHistoryPage<PeerChatConversationSnapshot> conversationsPage,
        PeerChatConversationReference? selectedConversation = null,
        PeerChatHistoryPage<PeerChatMessageSnapshot>? messagesPage = null)
    {
        ArgumentNullException.ThrowIfNull(storeVersion);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(conversationsPage);

        var state = PeerChatReadOnlyHistoryReducer.CreateInitial(storeVersion, account);
        state = PeerChatReadOnlyHistoryReducer.BeginConversationsRead(
            state,
            new PeerChatHistoryPageRequest(conversationsPage.Offset, Math.Clamp(conversationsPage.Limit, 1, PeerChatReadOnlyHistoryReducer.MaximumPageLimit)));
        state = PeerChatReadOnlyHistoryReducer.ApplyConversationsPage(state, conversationsPage, storeVersion);

        if (selectedConversation is not null && state.Phase == PeerChatHistoryLoadPhase.ConversationsReady)
        {
            state = PeerChatReadOnlyHistoryReducer.SelectConversation(state, selectedConversation);
            if (messagesPage is not null)
            {
                state = PeerChatReadOnlyHistoryReducer.BeginMessagesRead(
                    state,
                    new PeerChatHistoryPageRequest(messagesPage.Offset, Math.Clamp(messagesPage.Limit, 1, PeerChatReadOnlyHistoryReducer.MaximumPageLimit)));
                state = PeerChatReadOnlyHistoryReducer.ApplyMessagesPage(state, selectedConversation, messagesPage);
            }
        }

        return state;
    }

    public static PeerChatRichTextPolicy DefaultPeerChatRichTextPolicy { get; } =
        new(
            MaximumFormattedUtf8Bytes: DefaultRichTextMaxUtf8Bytes,
            AllowMentions: true,
            AllowCodeBlocks: true,
            AllowQuotes: true,
            StripRawHtmlTags: true);

    public static WindowRegionSnapshot CaptureWorkspaceRegionSnapshot(
        double widthDip,
        double heightDip,
        long generation,
        ReadOnlySpan<WindowReservedRegion> reservedRegions,
        CapabilityKnowledgeKind knowledge = CapabilityKnowledgeKind.Received) =>
        new(knowledge, widthDip, heightDip, generation, reservedRegions);
}
