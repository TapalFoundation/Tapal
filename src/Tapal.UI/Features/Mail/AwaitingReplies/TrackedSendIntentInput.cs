// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.App.Services;

internal static class TrackedSendIntentInput
{
    internal const int MaximumRecords = MailReplyWatchPendingSentInput.MaximumRecords;
    internal const int MaximumPayloadBytes = Tapal.Data.Store.Sqlite.TrackedSendIntentInput.MaximumPayloadBytes;
    internal const int MaximumImmutableIdCharacters = GraphTrackedSendCaptureLimits.MaximumImmutableIdCharacters;

    internal static bool Valid(TrackedSendIntent? value) =>
        Tapal.Data.Store.Sqlite.TrackedSendIntentInput.Valid(value);

    internal static bool ValidSet(IReadOnlyList<TrackedSendIntent>? values) =>
        values is { Count: <= MaximumRecords } && values.All(Valid) &&
        values.Select(value => value.OperationId).Distinct(StringComparer.Ordinal).Count() == values.Count &&
        values.Select(value => value.WatchId).Distinct(StringComparer.Ordinal).Count() == values.Count;

}
