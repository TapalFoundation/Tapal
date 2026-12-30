// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<MessageStateEffectResult> ApplyOriginalMessageStateEffectAsync(
        MessageStateEffectRequest request, CancellationToken token) =>
        ApplyOriginalMessageStateEffectCoreAsync(request, null, null, token);

    public Task<MessageStateEffectResult> ApplyOriginalMessageStateEffectAsync(
        MessageStateEffectRequest request, QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission, CancellationToken token) =>
        ApplyOriginalMessageStateEffectCoreAsync(request, operation, admission, token);

    private async Task<MessageStateEffectResult> ApplyOriginalMessageStateEffectCoreAsync(
        MessageStateEffectRequest request, QueuedMailOperation? operation,
        IQueueCreationIdentityAdmission? admission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = request.Source;
        ArgumentNullException.ThrowIfNull(source);
        var attempted = operation?.Id;
        MessageStateEffectResult Result(MessageStateEffectDisposition state,
            string? detail = null) => new(state, source, request.Kind,
                state == MessageStateEffectDisposition.Committed ? attempted : null,
                state == MessageStateEffectDisposition.Unconfirmed ? attempted : null,
                false, detail);
        if ((operation is null) != (admission is null) ||
            request.Kind is not (MessageOperationKind.MarkRead or
                MessageOperationKind.Flag or MessageOperationKind.Unflag) ||
            request.SourceLocation is not { UidValidity: null })
            return Result(MessageStateEffectDisposition.NoEffect,
                "The exact original state request is unavailable.");

        var location = request.SourceLocation;
        if (operation is not null)
        {
            if (operation.Kind != request.Kind ||
                operation.AccountId != source.AccountId ||
                operation.MessageId != source.MessageId ||
                operation.CreationIdentity != admission!.Identity ||
                source.AccountIncarnationId is not null &&
                    admission.Identity.AccountIncarnationId != source.AccountIncarnationId)
                return Result(MessageStateEffectDisposition.NoEffect,
                    "The selected account writer no longer matches this original message.");
            ValidateFreshMessageOperation(operation, token);
            var payloadMatches = request.Kind == MessageOperationKind.MarkRead
                ? ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(operation)
                    is { IsRead: true } read && read.Message == location
                : ProviderNeutralMailOperationPayloads.Deserialize<FlagMailOperation>(operation)
                    is { } flag && flag.IsFlagged == (request.Kind == MessageOperationKind.Flag) &&
                    flag.Message == location;
            if (!payloadMatches)
                return Result(MessageStateEffectDisposition.NoEffect,
                    "The provider state payload differs from the original message route.");
        }

        MessageStateEffectResult? acknowledged = null;
        try
        {
            bool committed;
            if (operation is not null)
                committed = await ApplyMessageStateOperationCoreAsync(operation, admission!,
                    null, null, token, request,
                    () => acknowledged = Result(MessageStateEffectDisposition.Committed),
                    () => acknowledged = Result(MessageStateEffectDisposition.NoEffect));
            else
            {
                var read = request.Kind == MessageOperationKind.MarkRead ? true : (bool?)null;
                var flagged = request.Kind == MessageOperationKind.MarkRead ? (bool?)null :
                    request.Kind == MessageOperationKind.Flag;
                committed = await UpdateMessageStateCoreAsync(source.AccountId, source.MessageId,
                    source.MessageLocalIncarnationToken, read, flagged, null, null, token,
                    request, () => acknowledged = Result(MessageStateEffectDisposition.Committed),
                    () => acknowledged = Result(MessageStateEffectDisposition.NoEffect));
            }
            return acknowledged ?? Result(committed
                ? MessageStateEffectDisposition.Unconfirmed
                : MessageStateEffectDisposition.NoEffect,
                committed ? "The local transaction returned without its commit receipt." :
                    "The original row, source route or clicked state changed.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return (acknowledged ?? Result(MessageStateEffectDisposition.Unconfirmed,
                error.GetType().Name)) with
            {
                // The original Full must retain the physical fault even when no
                // semantic result was returned before retirement.
                CleanupHeld = true,
                ReviewDetail = error.GetType().Name,
                Failure = error
            };
        }
    }

    private static async Task<bool> MatchesExplicitMessageStateSourceAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        ExplicitMessageStateSource source, CancellationToken token)
    {
        var matches = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM messages m
              JOIN accounts a ON a.id COLLATE BINARY = m.account_id
              JOIN account_removal_generations g ON g.account_id COLLATE BINARY = a.id
              JOIN message_row_incarnations i ON i.message_id COLLATE BINARY = m.id
              WHERE m.id COLLATE BINARY = $message
                AND m.account_id COLLATE BINARY = $account
                AND g.generation COLLATE BINARY = $generation
                AND a.provider_kind COLLATE BINARY = $providerKind
                AND typeof(a.is_enabled) = 'integer' AND a.is_enabled = 1
                AND NOT EXISTS(SELECT 1 FROM account_removal_intents removal
                               WHERE removal.account_id COLLATE BINARY = a.id)
                AND NOT EXISTS(SELECT 1 FROM restored_account_reservations restored
                               WHERE restored.account_id COLLATE BINARY = a.id)
                AND ((a.account_incarnation_id IS NULL AND $incarnation IS NULL)
                     OR (typeof(a.account_incarnation_id) = 'text' AND
                         a.account_incarnation_id COLLATE BINARY = $incarnation))
                AND i.incarnation COLLATE BINARY = $row);
            """, token, transaction,
            ("$message", source.MessageId), ("$account", source.AccountId),
            ("$generation", source.LocalAccountGeneration),
            ("$providerKind", source.ProviderKind.ToString()),
            ("$incarnation", source.AccountIncarnationId),
            ("$row", source.MessageLocalIncarnationToken));
        return matches == 1;
    }

    // Consumed by both existing state-transaction producers. A displayed row
    // token alone is insufficient: ordinary state/folder/provider updates can
    // preserve that token while changing what a clicked toggle means.
    private async Task<bool> MatchesOriginalMessageStateRequestAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        MessageStateEffectRequest request, CancellationToken token)
    {
        var source = request.Source;
        var location = request.SourceLocation;
        if (source is null || !IsExactMailSourceLifetimeId(source.AccountId) ||
            !IsExactMailSourceLifetimeId(source.MessageId) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(source.AccountId) ||
            !Guid.TryParseExact(source.LocalAccountGeneration, "N", out var generation) ||
            generation == Guid.Empty || generation.ToString("N") != source.LocalAccountGeneration ||
            source.AccountIncarnationId is not null &&
                !IsCanonicalMailSourceAccountIncarnation(source.AccountIncarnationId) ||
            !Enum.IsDefined(source.ProviderKind) ||
            !IsValidMessageIncarnation(source.MessageLocalIncarnationToken) ||
            !IsExactMailSourceLifetimeId(request.SourceFolderId) ||
            request.SourceLocation is not { UidValidity: null } ||
            !IsProviderFetchIdentity(location.FolderProviderPath) ||
            !IsProviderFetchIdentity(location.ProviderMessageId) ||
            request.Kind is not (MessageOperationKind.MarkRead or
                MessageOperationKind.Flag or MessageOperationKind.Unflag) ||
            request.Kind != MessageOperationKind.MarkRead &&
                request.ExpectedCurrentValue == (request.Kind == MessageOperationKind.Flag) ||
            !await MatchesExplicitMessageStateSourceAsync(connection, transaction, source, token))
            return false;

        var summary = await ReadSummaryAsync(connection, source.MessageId, token, transaction);
        if (summary is null || summary.AccountId != source.AccountId ||
            summary.LocalIncarnationToken != source.MessageLocalIncarnationToken ||
            summary.FolderId != request.SourceFolderId ||
            (summary.ProviderMessageId ?? summary.Id) != location.ProviderMessageId)
            return false;
        var current = request.Kind == MessageOperationKind.MarkRead
            ? summary.IsRead : summary.IsFlagged;
        var desired = request.Kind != MessageOperationKind.Unflag;
        if (current != request.ExpectedCurrentValue || current == desired) return false;

        return await MatchesOriginalMessageStateRouteAsync(connection,transaction,request,token);
    }

    // SAME original state folder/provider-path predicate. The subscription
    // source/protection reader admits its actual scalar inputs before this join.
    private const string OriginalMessageStateFolderPathSql =
        "(CASE WHEN f.provider_path IS NULL OR trim(f.provider_path) = '' THEN f.name ELSE f.provider_path END)";

    private static async Task<bool> MatchesOriginalMessageStateRouteAsync(SqliteConnection connection,
        SqliteTransaction transaction,MessageStateEffectRequest request,CancellationToken token)
    {
        var source=request.Source;var location=request.SourceLocation;
        var folderMatches = await ScalarAsync<long>(connection, $"""
            SELECT EXISTS(SELECT 1 FROM folders f
              WHERE f.id COLLATE BINARY = $folderId
                AND f.account_id COLLATE BINARY = $accountId
                AND {OriginalMessageStateFolderPathSql} COLLATE BINARY = $providerPath);
            """, token, transaction,
            ("$folderId", request.SourceFolderId),
            ("$accountId", source.AccountId),
            ("$providerPath", location.FolderProviderPath));
        return folderMatches == 1;
    }
}
