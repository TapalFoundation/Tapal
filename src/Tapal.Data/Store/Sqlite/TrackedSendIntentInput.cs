// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Tapal.Core.Mail;

namespace Tapal.Data.Store.Sqlite;

// One historical record shape for Data admission and the UI collection facade.
// Passing this validates data only; it cannot grant live effect authority.
internal static class TrackedSendIntentInput
{
    internal const int MaximumPayloadBytes = 64 * 1024 * 1024;

    internal static bool Valid(TrackedSendIntent? value)
    {
        if (value is null || !TrackedSendOperationPayloads.IsCanonicalCorrelation(value.CorrelationId) ||
            value.OperationId != "send-" + value.CorrelationId || value.MarkerVersion != 1 ||
            !TrackedSendOperationPayloads.IsCanonicalCorrelation(value.CriticalRevision) ||
            !TrackedSendOperationPayloads.IsCanonicalCorrelation(value.WatchRevision) || !TrackedSendOperationPayloads.IsCanonicalCorrelation(value.WatchId) ||
            value.RequestedAtUtc == default || value.RequestedAtUtc.Offset != TimeSpan.Zero ||
            value.RequestUtf8Length is <= 0 or > MaximumPayloadBytes ||
            value.SentCheckOrder is < 0 or > TrackedSendIntent.MaximumSentCheckOrder ||
            !MailAssetRestoreOutcomeCodec.Hex(value.RequestSha256, 64) || !Enum.IsDefined(value.WatchState) ||
            value.CreationIdentity is not { } identity ||
            !MailWireTextInput.Valid(identity.AccountId, 16_384) ||
            !MailWireTextInput.Valid(identity.PrimaryAddress, 16_384)) return false;
        // Reuse the queue's canonical persisted identity shape. This validates
        // data only; provider replay still requires the live original account.
        try { SqliteLocalMailStore.RequireQueueCreationIdentityShape(identity, identity.AccountId); }
        catch (InvalidOperationException) { return false; }
        if (identity.ProviderKind == MailProviderKind.Gmail)
            return value.Graph is null &&
                (value.GmailResponseMessageId is null || MailWireTextInput.Valid(value.GmailResponseMessageId, 4096)) &&
                (value.WatchState != TrackedSendWatchState.Activated || value.GmailResponseMessageId is not null);
        return identity.ProviderKind == MailProviderKind.MicrosoftGraph && value.GmailResponseMessageId is null &&
            GraphTrackedSendPhaseInput.Valid(value.Graph) &&
            (value.WatchState != TrackedSendWatchState.Activated || value.Graph?.State == GraphTrackedSendPhaseState.SentObserved);
    }

}
