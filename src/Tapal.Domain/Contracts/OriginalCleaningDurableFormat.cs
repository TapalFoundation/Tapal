// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// The width-only Cleaning document and receipt successor. Structural DATA
/// validation grants no selected writer, source membership or replay permission.
/// Older formats keep their original validators and interpretation.
/// </summary>
public static class OriginalCleaningDurableFormat
{
    public const int IntentDocumentSchema = 3;
    public const int HistoryDocumentSchema = 4;
    public const int ReplayWitnessVersion = 2;
    public const int MaximumFolderReferenceCharacters = 4096;
    // The original bounded two-folder reader admits each native text field
    // within 16KiB before its original materializer. Every supported database
    // encoding therefore yields at most this many UTF16 units. This label is
    // descriptive text, including literal empty/control content, not identity.
    public const int MaximumLabelCharacters = 16 * 1024;
    public const int MaximumLabelUtf8Bytes = 3 * MaximumLabelCharacters;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Reuse the existing strict scalar/UTF8 reference owner. The additional
    // control exclusion matches the actual original provider-reference policy.
    // Exact leading/trailing whitespace is preserved; no normalization occurs.
    public static bool IsFolderReference(string? value) =>
        MailFutureRoutingLedgerStorageFormat.IsSupportedReference(value, MaximumFolderReferenceCharacters) &&
        !value!.Any(char.IsControl);

    public static bool IsLiteralLabel(string? value)
    {
        if (value is null || value.Length > MaximumLabelCharacters) return false;
        try { return StrictUtf8.GetByteCount(value) <= MaximumLabelUtf8Bytes; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool Identity(string? value) =>
        MailFutureRoutingLedgerStorageFormat.IsSupportedReference(value, 2048) &&
        !value!.Any(char.IsControl) && string.Equals(value, value!.Trim(), StringComparison.Ordinal);
    private static bool OptionalIdentity(string? value) => value is null || Identity(value);

    // Only actually wider/non-normalized folder references need receipt2.
    // Narrow existing effects continue producing their original receipt1.
    public static bool RequiresWideReplayWitness(OriginalCleaningReplayWitness witness)
    {
        static bool Wide(string? value) => value is not null &&
            (value.Length > 2048 || !value.AsSpan().SequenceEqual(value.AsSpan().Trim()));
        return Wide(witness.DestinationFolderId) || Wide(witness.Route.SourceFolderId) ||
            Wide(witness.Route.SourceFolderProviderPath) || Wide(witness.Route.DestinationFolderProviderPath) ||
            Wide(witness.CommittedImapSourceLocation?.FolderProviderPath);
    }

    /// <summary>One shared width-2 receipt shape for history and bounded Data reads.</summary>
    public static bool IsReplayWitness(OriginalCleaningReplayWitness? witness)
    {
        if (witness is not { Version: ReplayWitnessVersion, Writer: { } writer, Route: { } route } ||
            witness.Kind is not (MessageOperationKind.Move or MessageOperationKind.Archive or MessageOperationKind.Delete) ||
            witness.CreatedAtUtc.Offset != TimeSpan.Zero ||
            !Identity(witness.QueueOperationId) || !Identity(witness.AccountId) || !Identity(witness.MessageId) ||
            !Identity(witness.LocalIncarnationToken) || !Identity(witness.LocalAccountGeneration) ||
            !Identity(witness.CommittedPlacementGeneration) || !IsFolderReference(witness.DestinationFolderId) ||
            witness.PayloadSha256 is not { Length: 64 } hash ||
            hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !Enum.IsDefined(writer.ProviderKind) || !Identity(writer.AccountId) ||
            writer.AccountId != witness.AccountId || !Identity(writer.AccountIncarnationId) ||
            !Identity(writer.PrimaryAddress) || !OptionalIdentity(writer.PrincipalIssuer) ||
            !OptionalIdentity(writer.PrincipalSubject) || !OptionalIdentity(writer.PrincipalTenantId) ||
            !OptionalIdentity(writer.ImapWriterGeneration) || !OptionalIdentity(writer.ImapAuthorityDigest) ||
            !Enum.IsDefined(route.SourceFolderKind) || !Enum.IsDefined(route.DestinationFolderKind) ||
            !IsFolderReference(route.SourceFolderId) || !IsFolderReference(route.SourceFolderProviderPath) ||
            !Identity(route.SourceProviderMessageId) || !IsFolderReference(route.DestinationFolderProviderPath))
            return false;
        return writer.ProviderKind == MailProviderKind.ImapSmtp
            ? witness.CommittedImapSourceLocation is { } source &&
              IsFolderReference(source.FolderProviderPath) && Identity(source.ProviderMessageId) &&
              source.FolderProviderPath == route.SourceFolderProviderPath &&
              source.ProviderMessageId == route.SourceProviderMessageId
            : witness.CommittedImapSourceLocation is null;
    }
}
