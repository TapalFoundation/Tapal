// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;

namespace Tapal.Core.Contracts;

/// <summary>One closed persisted Mail tracking shape. Validation grants no live source or account authority.</summary>
public static class MailSubscriptionCatalogueStorageFormat
{
    public const string TableName = "mail_subscription_entries";
    public const int MinimumCatalog = 116;
    public const string EntryTableFingerprint = "96655b080c9db3a8e2f0400eb42b86afe2e04f0a698b3744988e9ca302662efa";
    public const string EntryIndexFingerprint = "e93e3b5677668ceb2a1ad68b6137297c706458fef290cc3a1954e1b8f4b7dea7";
    public const string MigrationFingerprint = "f49dbe1ef0d8d85927e4e0ae19ab07df4d1b11175afcf1b02417c6d09be8c9df";
    public static IReadOnlyList<ProfileLogicalSqlColumn> EntryColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id", "text", 1, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("account_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("account_incarnation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("list_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_database_epoch", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_message_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_message_incarnation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_folder_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("saved_at_utc", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("observed_at_utc", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null)
    ]);
    public const int UserMarkMinimumCatalog = 117;
    public const string UserMarkEntryTableFingerprint = "4a7683e8dbf21332c3dd0956d88d0d33333d7760d496fe6f5ff5e22a552c87bc";
    public const string UserMarkIndexFingerprint = "3ae19b98920420d7841a194987f3387ef99bb00c20a505d2f0b97a2b295a6528";
    public const string UserMarkMigrationFingerprint = "91442d65660a4bff3075285e06500e2aa51486fdfce9f30e55e55c07b9d7467e";
    public static IReadOnlyList<ProfileLogicalSqlColumn> UserMarkEntryColumns { get; } = Array.AsReadOnly(
        EntryColumns.Concat(new ProfileLogicalSqlColumn[]
        {
            new("user_mark_state", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
            new("user_marked_at_utc", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
            new("user_mark_account_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
            new("user_mark_database_epoch", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        }).ToArray());

    // The existing original Mail source identity admits up to 1000 UTF16 units.
    public const int MaximumSourceIdCharacters = 1000;
    // Folder IDs are not members of the narrower Mail lifetime claim. Their
    // original provider/import owner permits 4096 exact UTF16 units.
    public const int MaximumSourceFolderIdCharacters = 4096;
    public const int MaximumSourceFolderIdEncodedBytes = 4 * MaximumSourceFolderIdCharacters;

    public static bool IsValidVersion(MailSubscriptionEntryVersion? value) =>
        value is not null && LocalArchiveGeneration.IsCanonical(value.DatabaseEpoch) &&
        IsNonzeroCanonicalIdentity(value.EntryId) && value.Revision is > 0 and < long.MaxValue;

    public static bool IsValidStoredEntry(MailSubscriptionEntry? value) =>
        value is not null && IsNonzeroCanonicalIdentity(value.Id) &&
        IsStoredSourceId(value.AccountId) && IsNonzeroCanonicalIdentity(value.AccountIncarnationId) &&
        value.ListId is { Length: > 0 and <= MailSubscriptionCatalogueLimits.MaximumListIdCharacters } &&
        !string.IsNullOrWhiteSpace(value.ListId) && !value.ListId.Contains('\0') &&
        LocalArchiveGeneration.IsCanonical(value.SourceDatabaseEpoch) &&
        IsStoredSourceId(value.SourceMessageId) && LocalArchiveGeneration.IsCanonical(value.SourceMessageIncarnation) &&
        IsStoredFolderId(value.SourceFolderId) && IsValidUserMark(value.UserMark) && value.SavedAtUtc.Offset == TimeSpan.Zero &&
        value.ObservedAtUtc.Offset == TimeSpan.Zero && value.Revision is > 0 and < long.MaxValue;

    public static bool IsValidUserMark(MailSubscriptionUserMark? value) => value is null ||
        Enum.IsDefined(value.State) && value.MarkedAtUtc.Offset == TimeSpan.Zero &&
        IsStoredSourceId(value.AccountId) && LocalArchiveGeneration.IsCanonical(value.DatabaseEpoch);

    public static bool TryCaptureStoredUserMark(MailSubscriptionTrackingState? state, string? markedAt,
        string? account, string? epoch, out MailSubscriptionUserMark? value)
    {
        value = null;
        if (state is null) return markedAt is null && account is null && epoch is null;
        if (markedAt is null || account is null || epoch is null ||
            !TryParseStoredInstant(markedAt, out var instant) || !Enum.IsDefined(state.Value) ||
            !IsStoredSourceId(account) || !LocalArchiveGeneration.IsCanonical(epoch)) return false;
        value = new(state.Value, instant, account, epoch); return true;
    }

    // This is an inert storage bound, not the original provider/source parser.
    // Keep and source navigation still use that original owner's positive proof.
    private static bool IsStoredSourceId(string? value) =>
        value is { Length: > 0 and <= MaximumSourceIdCharacters } &&
        !string.IsNullOrWhiteSpace(value) && !value.Contains('\0') &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal);

    // Unlike account/message lifetime IDs, the original folder owner does
    // not normalize leading/trailing whitespace in an otherwise exact ID.
    private static bool IsStoredFolderId(string? value) =>
        value is { Length: > 0 and <= MaximumSourceFolderIdCharacters } &&
        !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

    private static bool IsNonzeroCanonicalIdentity(string? value) =>
        LocalArchiveGeneration.IsCanonical(value) && value != "00000000000000000000000000000000";

    public static bool TryParseStoredInstant(string? stored, out DateTimeOffset value) =>
        DateTimeOffset.TryParseExact(stored, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out value) && value.Offset == TimeSpan.Zero &&
        string.Equals(value.ToString("O", CultureInfo.InvariantCulture), stored, StringComparison.Ordinal);
}
