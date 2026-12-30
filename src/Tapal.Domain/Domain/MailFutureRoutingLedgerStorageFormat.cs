// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>One closed future-ledger DATA policy, never account, rule, native or provider authority.</summary>
public static class MailFutureRoutingLedgerStorageFormat
{
    public const int MinimumCatalog = 118;
    public const string ActivationTable = "rule_future_activations", WorkTable = "rule_future_arrivals";
    public const int KnownTableCount = 132, SelectedTableCount = 131;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static InvalidDataException Invalid() => new("The future-routing ledger projection is invalid or exceeds its finite policy.");
    public const string MigrationFingerprint = "29a24b36320b7ca66db67a8d21ccb9840310048b05c72de60eb44f0cec61b129";
    public const string RuleFutureActivationsFingerprint = "38aab15f31de39387b04cbc2f24f69bec7feefde26c097d938a22b28fdf325f0";
    public const string IxRuleFutureActiveListFingerprint = "6b260c151fb721e7841cb0f9a9a65bf34d91673133c4bbdc6883ab9176baf4d3";
    public const string IxRuleFutureOwnerFingerprint = "53698fe08b8b0e800bde8699b9ead1da0df8ba4dbb04d8429e7548b63ca48405";
    public const string RuleFutureArrivalsFingerprint = "8ef656531db74e440972b2ce16a97c8c2055edf64db218cbf6349eafb1c3d7b8";
    public const string IxRuleFuturePendingFingerprint = "760450525efa021d4199fd96652545bc11b8e50f460e33c2bbbf3dc714800327";
    public const string RuleFutureActivationNoReplaceFingerprint = "098e710f7386265cac091ed8dc28190bc8915344af62ef47f973ab5a0968ba25";
    public const string RuleFutureCursorMonotoneFingerprint = "fc8a5aa944e6e8583137a9e838cfffb4ec1e5c1955f428f5af30a4f08b42497e";
    public const string RuleFutureWorkNoReplaceFingerprint = "fafbba6ad789151c8a910c604408e72fe796ac9237a20d6a99c849747af002fa";
    public const string RuleFutureWorkParentFingerprint = "29968e4cd9c39df45f632f06f43430fde1b6d387733cb8933c37b90c3ac4b201";
    public const string RestoreImportItemsV10Fingerprint = "8e9be1b448d4c6158836ed0fc7328cc095b5daed069e6918f6e6e398d45b8057";
    public const string RestoreImportQuarantineItemsV10Fingerprint = "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6";
    public const string RestoreImportItemObservationsV10Fingerprint = "62922322925be8e166097fd618f68dffc42e01f2ebf5888021dee7601f68fa96";
    public const string RestoreImportTypedIdentityMapsV10Fingerprint = "11fa39ecc93acc9508310d3499c304207cd64dd87c424b5ca318df96714eb975";
    public const string RuleOriginalPreviewCapturesFingerprint = "f601aa9deb8bd58619d72eecf3d97b93b3daf5d188ccb6e01d87b35ce7f7ebeb";
    public const string RuleOriginalCaptureGuardLegacyInsertFingerprint = "a9a509a1b7408e165dfcebe2216aeecce316d047e190d72a70d92103e707f556";
    public const string RuleOriginalCaptureGuardInsertFingerprint = "7cfd899ac7722d6c3b8ae61cc06d2ea1348d3344d28ba3677ff428f5af5e7aac";
    public const string RuleOriginalCaptureImmutableFingerprint = "987e59531b67d7ae4b3a3f6e2032cf7f869a76f21a58f2c988a98b7795253592";
    public const string RuleOriginalCaptureNoDeleteFingerprint = "f441be79ed62dc53eca9cecdda33c2a4960b34fb3dff7e902883ed1348a3e745";
    public const string RuleOriginalCaptureHeadInsertFingerprint = "c96868b92241168fa57be805909cc422d57c2e96a11e80668e5f1327c474c56b";
    public const string RuleOriginalCaptureHeadTerminalFingerprint = "650dda1a50a0e35ad8c9faa371a59d9bca6a37df589ab62acfa925ae99028f49";
    public const string RuleOriginalUndoInsertGuardFingerprint = "6a83ee92d2d615d4f3bfb97ffeca0009f859815cee34a1b0c360e3a449d8a513";
    public const string RuleOriginalUndoGuardLegacyFingerprint = "ea2b9e925c4c96ae4d0629de4cc2ac3c32d349d0e75cdfef2dd018e69446a0a0";
    public const string RuleOriginalUndoGuardCaptureFingerprint = "2913e02fcdb0fcf26cd82ad8b1e1595585ce3e443335b933c03a8c692e3d7c07";
    public const string RuleFutureWorkCurrentUpdateFingerprint = "bfc10ad18e742caca33c5e734826e8b56249d93d26dd4d427f49ce5846133e07";
    public const string RuleFutureWorkDeleteFingerprint = "b2258610b3f34696947c4b0f4516052aa9f7505ad160a72aac936178a3c8e054";
    public const string RuleFutureActivationDeleteFingerprint = "95d1ac0efb41ee3902e3efb936c4b71e7675448e249c56e3433bcb991fa0eb1a";
    public static IReadOnlyList<ProfileLogicalSqlColumn> ActivationColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id", "text", 1, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("original_activation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("owner_account_id", "text", 0, ProfileLogicalSqlReferenceKind.ForeignRow, "accounts"),
        new("source_account_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_account_incarnation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_database_epoch", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("observed_list_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("rule_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("rule_fingerprint", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("provider_kind", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("primary_address", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("writer_generation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("imap_authority_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_folder_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_folder_provider_path", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_uid_validity", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("activation_uidnext_floor", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("destination_folder_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("destination_folder_provider_path", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("destination_uid_validity", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("phase", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_phase", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("scanned_through_uid", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("high_water_exclusive", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("hold_reason", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("created_at", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("updated_at", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("activation_input_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("base_file_generation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("base_file_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("preparation_message_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("preparation_message_incarnation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("preparation_content_witness", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("preparation_raw_pointer_witness", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("preparation_raw_mime_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("published_file_generation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("published_file_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("page_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("page_request_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("page_input_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("page_cohort_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("page_expected_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_committed_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_after_uid", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_through_uid", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_high_water_exclusive", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_uid_validity", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_requested_span", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("page_observed_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
    ]);
    public const int MaximumActivationTextCharacters = 39239;
    public const int MaximumActivationEncodedTextBytes = 4 * MaximumActivationTextCharacters;
    public static IReadOnlyList<ProfileLogicalSqlColumn> WorkColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("activation_id", "text", 1, ProfileLogicalSqlReferenceKind.ForeignRow, ActivationTable),
        new("observed_uid", "integer", 2, ProfileLogicalSqlReferenceKind.None, null),
        new("original_page_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("original_page_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("state", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_state", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("source_message_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_message_incarnation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("content_witness", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("raw_pointer_witness", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("raw_mime_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("observed_list_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("execution_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("hold_reason", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("created_at", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("updated_at", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
    ]);
    public const int MaximumWorkTextCharacters = 1639;
    public const int MaximumWorkEncodedTextBytes = 4 * MaximumWorkTextCharacters;
    // Per-model/command/readback/refusal overlap in the original purpose owner.
    // These finite payload/reference obligations are not heap/native reservations.
    public const long ActivationReceiverBytes = 8L * MaximumActivationEncodedTextBytes + 32768 + 1024L * 8;
    public const long WorkReceiverBytes = 8L * MaximumWorkEncodedTextBytes + 16384 + 512L * 8;
    public const long ActivationValidationBytes = 2L * MaximumActivationEncodedTextBytes + 8192 + 256L * 8;
    public const long WorkValidationBytes = 2L * MaximumWorkEncodedTextBytes + 4096 + 128L * 8;
    public const int MaximumScopeReferenceCharacters = 4096;
    public const int DefinitionMaximumTextCharacters = 8192 + 5 * MaximumScopeReferenceCharacters + 32 + ObservedMailingListIdentity.MaximumCharacters + 12;
    public const long DefinitionFingerprintWorkingBytes = 8L * DefinitionMaximumTextCharacters + 8192;
    public const long DefinitionFingerprintOwnedCharacters = 64;

    public static bool IsSupportedReference(string? value, int maximumCharacters = MaximumScopeReferenceCharacters) =>
        value is { Length: > 0 } && value.Length <= maximumCharacters &&
        !string.IsNullOrWhiteSpace(value) && !value.Contains('\0') && ValidUtf8(value, 4 * maximumCharacters);
    private static bool ValidUtf8(string value, int maximumBytes)
    { try { return Utf8.GetByteCount(value) <= maximumBytes; } catch (EncoderFallbackException) { return false; } }
    public static bool IsSupportedScope(MailFutureListRoutingScope? scope) => scope is not null &&
        IsSupportedReference(scope.AccountId) && Identity(scope.AccountIncarnationId) &&
        ObservedMailingListIdentity.IsSupported(scope.ObservedListId) &&
        IsSupportedReference(scope.SourceFolderId) && IsSupportedReference(scope.SourceFolderProviderPath) &&
        IsSupportedReference(scope.DestinationFolderId) && IsSupportedReference(scope.DestinationFolderProviderPath) &&
        scope.SourceFolderId != scope.DestinationFolderId && scope.SourceFolderProviderPath != scope.DestinationFolderProviderPath;
    public static bool Identity(string? value) => LocalArchiveGeneration.IsCanonical(value) &&
        value != "00000000000000000000000000000000";
    public static bool Hash(string? value)
    { if (value is null || value.Length != 64) return false;
      foreach (var c in value) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false; return true; }

    /// <summary>Pure operational identity. Caller prepays the declared bounded hash/output overlap.
    /// It does not prove enabled/current file custody or an activation ACK.</summary>
    public static string CreateOperationalFingerprint(string ruleId, MailFutureListRoutingScope scope, bool stopProcessing)
    {
        if (!IsSupportedReference(ruleId,8192) || !IsSupportedScope(scope)) throw new ArgumentException("Choose one supported future-list definition.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:future-list-definition:v1\0"u8);
        Field(ruleId); Field(scope.AccountId); Field(scope.AccountIncarnationId); Field(scope.ObservedListId);
        Field(scope.SourceFolderId); Field(scope.SourceFolderProviderPath); Field(scope.DestinationFolderId);
        Field(scope.DestinationFolderProviderPath); Field("MoveToFolder");
        Span<byte> flag = stackalloc byte[1]; flag[0] = stopProcessing ? (byte)1 : (byte)0; hash.AppendData(flag);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
        void Field(string value) => AppendLedgerField(hash,value);
    }
    // Purpose-specific framed hashes. Callers prepay the finite request/cohort
    // destinations; no serialized DTO, sender-time boundary or supplied digest
    // becomes provider authority. Empty/null remain different field values.
    public static string CreatePreparationFingerprint(MailFutureRoutingPrepareRequest request)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:future-list-prepare:v1\0"u8);
        AppendLedgerField(hash,request.ActivationId);AppendLedgerField(hash,request.RuleId);
        AppendLedgerField(hash,CreateOperationalFingerprint(request.RuleId,request.ProposedScope,request.StopProcessing));
        AppendLedgerField(hash,request.PreparationSource.AccountId);AppendLedgerField(hash,request.PreparationSource.AccountIncarnationId);
        AppendLedgerField(hash,request.PreparationSource.MessageId);AppendLedgerField(hash,request.PreparationSource.MessageLocalIncarnationToken);
        AppendLedgerField(hash,request.ExpectedContentWitness);AppendLedgerField(hash,request.ExpectedRawPointerWitness);
        AppendLedgerField(hash,request.ExpectedRawMimeSha256);AppendLedgerField(hash,request.ExpectedDocumentGeneration);
        AppendLedgerField(hash,request.ExpectedDocumentFingerprint);AppendLedgerField(hash,request.ExpectedDatabaseEpoch);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public static string CreateActivationInputFingerprint(string requestFingerprint,QueueCreationIdentity identity,
        uint sourceUidValidity,uint activationUidnextFloor,uint destinationUidValidity)
    {
        if(!Hash(requestFingerprint)) throw Invalid();
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:future-list-activation-input:v1\0"u8);
        AppendLedgerField(hash,requestFingerprint);AppendLedgerField(hash,identity.AccountId);AppendLedgerField(hash,identity.AccountIncarnationId);
        AppendLedgerField(hash,((int)identity.ProviderKind).ToString(CultureInfo.InvariantCulture));AppendLedgerField(hash,identity.PrimaryAddress);
        AppendLedgerField(hash,identity.ImapWriterGeneration);AppendLedgerField(hash,identity.ImapAuthorityDigest);
        AppendLedgerField(hash,sourceUidValidity.ToString(CultureInfo.InvariantCulture));
        AppendLedgerField(hash,activationUidnextFloor.ToString(CultureInfo.InvariantCulture));
        AppendLedgerField(hash,destinationUidValidity.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public static string CreatePageRequestFingerprint(MailFutureRoutingPageRequest request)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:future-list-page-request:v1\0"u8);
        AppendLedgerField(hash,request.ActivationId);AppendLedgerField(hash,request.ExpectedRevision.ToString(CultureInfo.InvariantCulture));
        AppendLedgerField(hash,request.PageId);AppendLedgerField(hash,request.ExpectedDocumentGeneration);
        AppendLedgerField(hash,request.ExpectedDocumentFingerprint);AppendLedgerField(hash,request.ExpectedDatabaseEpoch);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public static string CreatePageCohortFingerprint(MailFutureRoutingObservedPage page)
    {
        if(page.PositiveSnapshots.Count>256) throw new InvalidDataException("The original UID page exceeds its finite purpose policy.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:future-list-page-cohort:v1\0"u8);
        void Number(long value) => AppendLedgerField(hash,value.ToString(CultureInfo.InvariantCulture));
        Number(page.UidValidity);Number(page.HighWaterExclusive);Number(page.RequestedAfterUid);
        Number(page.RequestedUidSpan);Number(page.ScannedThroughUid);Number(page.PositiveSnapshots.Count);
        foreach(var item in page.PositiveSnapshots)
        {
            var m=item.Summary;AppendLedgerField(hash,m.Id);AppendLedgerField(hash,m.AccountId);AppendLedgerField(hash,m.FolderId);
            AppendLedgerField(hash,m.From);Number(m.To.Count);foreach(var address in m.To) AppendLedgerField(hash,address);
            Number(m.Cc.Count);foreach(var address in m.Cc) AppendLedgerField(hash,address);
            AppendLedgerField(hash,m.Subject);AppendLedgerField(hash,m.BodyPreview);
            Number(m.Date.Ticks);Number(m.Date.Offset.Ticks);Number(m.HasKnownDate?1:0);
            Number(m.IsRead?1:0);Number(m.IsFlagged?1:0);Number(m.HasAttachments?1:0);
            AppendLedgerField(hash,m.ThreadId);AppendLedgerField(hash,m.ProviderMessageId);
            AppendLedgerField(hash,item.Location.FolderProviderPath);AppendLedgerField(hash,item.Location.ProviderMessageId);
            Number(item.Location.UidValidity??0);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public static string CreatePageInputFingerprint(string requestFingerprint,string cohortFingerprint,MailFutureRoutingActivation activation,IReadOnlyList<MailFutureRoutingWork>? actualWork=null)
    {
        if(!Hash(requestFingerprint)||!Hash(cohortFingerprint)) throw new ArgumentException("Choose exact page witnesses.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:future-list-page-input:v1\0"u8);
        AppendLedgerField(hash,requestFingerprint);AppendLedgerField(hash,cohortFingerprint);
        AppendLedgerField(hash,activation.ActivationInputSha256);AppendLedgerField(hash,activation.RuleFingerprint);
        if(actualWork is not null)
        {
            if(actualWork.Count>256) throw Invalid();
            AppendLedgerField(hash,actualWork.Count.ToString(CultureInfo.InvariantCulture));
            foreach(var work in actualWork)
            {
                Validate(work);AppendLedgerField(hash,work.ObservedUid.ToString(CultureInfo.InvariantCulture));
                AppendLedgerField(hash,((int)work.State).ToString(CultureInfo.InvariantCulture));
                AppendLedgerField(hash,work.SourceMessageId);AppendLedgerField(hash,work.SourceMessageIncarnation);
                AppendLedgerField(hash,((int)work.HoldReason).ToString(CultureInfo.InvariantCulture));
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    private static void AppendLedgerField(IncrementalHash hash,string? value)
    {
        Span<byte> length=stackalloc byte[4];
        if(value is null) { BinaryPrimitives.WriteInt32LittleEndian(length,-1);hash.AppendData(length);return; }
        var bytes=Utf8.GetBytes(value);
        try { BinaryPrimitives.WriteInt32LittleEndian(length,bytes.Length);hash.AppendData(length);hash.AppendData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public static bool IsLedgerTable(string name) => name is ActivationTable or WorkTable;
    // Exact unchanged activation/work schemas. A catalog label is data only;
    // the original row fingerprint and inactive restore path remain required.
    public static bool IsSourceCatalog(int? catalog) => catalog is
        118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or
        MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog;
    public static int MaximumEncodedTextBytes(string table, string column) => (table,column) switch
    {
        (ActivationTable,"id") => 128,
        (ActivationTable,"original_activation_id") => 128,
        (ActivationTable,"owner_account_id") => 16384,
        (ActivationTable,"source_account_id") => 16384,
        (ActivationTable,"source_account_incarnation_id") => 128,
        (ActivationTable,"source_database_epoch") => 128,
        (ActivationTable,"observed_list_id") => 1012,
        (ActivationTable,"rule_id") => 32768,
        (ActivationTable,"rule_fingerprint") => 256,
        (ActivationTable,"provider_kind") => 256,
        (ActivationTable,"primary_address") => 16384,
        (ActivationTable,"writer_generation") => 128,
        (ActivationTable,"imap_authority_sha256") => 256,
        (ActivationTable,"source_folder_id") => 16384,
        (ActivationTable,"source_folder_provider_path") => 16384,
        (ActivationTable,"destination_folder_id") => 16384,
        (ActivationTable,"destination_folder_provider_path") => 16384,
        (ActivationTable,"created_at") => 132,
        (ActivationTable,"updated_at") => 132,
        (ActivationTable,"activation_input_sha256") => 256,
        (ActivationTable,"base_file_generation") => 128,
        (ActivationTable,"base_file_sha256") => 256,
        (ActivationTable,"preparation_message_id") => 4000,
        (ActivationTable,"preparation_message_incarnation") => 128,
        (ActivationTable,"preparation_content_witness") => 256,
        (ActivationTable,"preparation_raw_pointer_witness") => 256,
        (ActivationTable,"preparation_raw_mime_sha256") => 256,
        (ActivationTable,"published_file_generation") => 128,
        (ActivationTable,"published_file_sha256") => 256,
        (ActivationTable,"page_id") => 128,
        (ActivationTable,"page_request_sha256") => 256,
        (ActivationTable,"page_input_sha256") => 256,
        (ActivationTable,"page_cohort_sha256") => 256,
        (WorkTable,"activation_id") => 128,
        (WorkTable,"original_page_id") => 128,
        (WorkTable,"source_message_id") => 4000,
        (WorkTable,"source_message_incarnation") => 128,
        (WorkTable,"content_witness") => 256,
        (WorkTable,"raw_pointer_witness") => 256,
        (WorkTable,"raw_mime_sha256") => 256,
        (WorkTable,"observed_list_id") => 1012,
        (WorkTable,"execution_id") => 128,
        (WorkTable,"created_at") => 132,
        (WorkTable,"updated_at") => 132,
        _ => throw Invalid(),
    };
    public static bool IsNullable(string table, string column) => (table,column) switch
    {
        (ActivationTable,"published_file_generation") => true,
        (ActivationTable,"published_file_sha256") => true,
        (ActivationTable,"page_id") => true,
        (ActivationTable,"page_request_sha256") => true,
        (ActivationTable,"page_input_sha256") => true,
        (ActivationTable,"page_cohort_sha256") => true,
        (ActivationTable,"page_expected_revision") => true,
        (ActivationTable,"page_committed_revision") => true,
        (ActivationTable,"page_after_uid") => true,
        (ActivationTable,"page_through_uid") => true,
        (ActivationTable,"page_high_water_exclusive") => true,
        (ActivationTable,"page_uid_validity") => true,
        (ActivationTable,"page_requested_span") => true,
        (ActivationTable,"page_observed_count") => true,
        (WorkTable,"source_message_id") => true,
        (WorkTable,"source_message_incarnation") => true,
        (WorkTable,"content_witness") => true,
        (WorkTable,"raw_pointer_witness") => true,
        (WorkTable,"raw_mime_sha256") => true,
        (WorkTable,"observed_list_id") => true,
        (WorkTable,"execution_id") => true,
        _ => false,
    };
    public static void Validate(MailFutureRoutingActivation value)
    {
        if (!IsSupportedScope(value.Scope) || !Identity(value.Id) || !Identity(value.OriginalActivationId) ||
            !IsSupportedReference(value.OwnerAccountId) || !LocalArchiveGeneration.IsCanonical(value.SourceDatabaseEpoch) ||
            !IsSupportedReference(value.RuleId,8192) || !Hash(value.RuleFingerprint) || value.ProviderKind!="ImapSmtp" ||
            !IsSupportedReference(value.PrimaryAddress) || !Identity(value.WriterGeneration) || !Hash(value.ImapAuthoritySha256) ||
            value.SourceUidValidity==0 || value.DestinationUidValidity==0 || value.ActivationUidnextFloor==0 ||
            value.HighWaterExclusive<value.ActivationUidnextFloor || value.ScannedThroughUid<value.ActivationUidnextFloor-1 ||
            value.ScannedThroughUid>=value.HighWaterExclusive || value.Revision is <1 or >=long.MaxValue ||
            value.OriginalRevision is <1 or >=long.MaxValue || !Enum.IsDefined(value.Phase) || !Enum.IsDefined(value.OriginalPhase) ||
            !Enum.IsDefined(value.HoldReason) || value.CreatedAt.Offset!=TimeSpan.Zero || value.UpdatedAt.Offset!=TimeSpan.Zero ||
            value.UpdatedAt<value.CreatedAt || !Hash(value.ActivationInputSha256) ||
            !Identity(value.BaseFileGeneration) || !Hash(value.BaseFileSha256) ||
            !IsSupportedReference(value.PreparationMessageId,1000) || !Identity(value.PreparationMessageIncarnation) ||
            !Hash(value.PreparationContentWitness) || !Hash(value.PreparationRawPointerWitness) || !Hash(value.PreparationRawMimeSha256) ||
            value.Phase!=MailFutureRoutingPhase.ImportedInert && (value.Id!=value.OriginalActivationId || value.OwnerAccountId!=value.SourceAccountId ||
                value.Phase!=value.OriginalPhase || value.Revision!=value.OriginalRevision) ||
            (value.PublishedFileGeneration is null)!=(value.PublishedFileSha256 is null) ||
            value.PublishedFileGeneration is not null && (!Identity(value.PublishedFileGeneration) || !Hash(value.PublishedFileSha256)) ||
            value.Phase==MailFutureRoutingPhase.Active && value.PublishedFileGeneration is null) throw Invalid();
        if (value.PageId is null && value.PageRequestSha256 is null && value.PageInputSha256 is null && value.PageCohortSha256 is null && value.PageExpectedRevision is null && value.PageCommittedRevision is null && value.PageAfterUid is null && value.PageThroughUid is null && value.PageHighWaterExclusive is null && value.PageUidValidity is null && value.PageRequestedSpan is null && value.PageObservedCount is null) return;
        if (value.PageId is null || value.PageRequestSha256 is null || value.PageInputSha256 is null || value.PageCohortSha256 is null || value.PageExpectedRevision is null || value.PageCommittedRevision is null || value.PageAfterUid is null || value.PageThroughUid is null || value.PageHighWaterExclusive is null || value.PageUidValidity is null || value.PageRequestedSpan is null || value.PageObservedCount is null) throw Invalid();
        if (!Identity(value.PageId) || !Hash(value.PageRequestSha256) || !Hash(value.PageInputSha256) || !Hash(value.PageCohortSha256) ||
            value.PageExpectedRevision is <1 or >=long.MaxValue || value.PageCommittedRevision<=value.PageExpectedRevision ||
            value.PageCommittedRevision>(value.Phase==MailFutureRoutingPhase.ImportedInert ? value.OriginalRevision : value.Revision) || value.PageUidValidity!=value.SourceUidValidity ||
            value.PageHighWaterExclusive is 0 || value.PageHighWaterExclusive>value.HighWaterExclusive ||
            value.PageAfterUid<value.ActivationUidnextFloor-1 || value.PageAfterUid>=value.PageHighWaterExclusive ||
            value.PageRequestedSpan is <1 or >256 || value.PageObservedCount is <0 || value.PageObservedCount>value.PageRequestedSpan ||
            value.PageThroughUid!=(uint)Math.Min((ulong)value.PageHighWaterExclusive.Value-1,
                (ulong)value.PageAfterUid.Value+(uint)value.PageRequestedSpan.Value) ||
            value.PageThroughUid>value.ScannedThroughUid) throw Invalid();
    }
    public static void Validate(MailFutureRoutingWork value)
    {
        if (!Identity(value.ActivationId) || value.ObservedUid==0 || !Identity(value.OriginalPageId) ||
            value.OriginalPageRevision is <1 or >=long.MaxValue || value.Revision is <1 or >=long.MaxValue ||
            value.OriginalRevision is <1 or >=long.MaxValue || !Enum.IsDefined(value.State) || !Enum.IsDefined(value.OriginalState) ||
            !Enum.IsDefined(value.HoldReason) || value.CreatedAt.Offset!=TimeSpan.Zero || value.UpdatedAt.Offset!=TimeSpan.Zero ||
            value.UpdatedAt<value.CreatedAt || value.State!=MailFutureRoutingWorkState.ImportedInert &&
                (value.State!=value.OriginalState || value.Revision!=value.OriginalRevision)) throw Invalid();
        if ((value.SourceMessageId is null)!=(value.SourceMessageIncarnation is null) || value.SourceMessageId is not null &&
            (!IsSupportedReference(value.SourceMessageId,1000) || !Identity(value.SourceMessageIncarnation))) throw Invalid();
        var noProof = value.ContentWitness is null && value.RawPointerWitness is null && value.RawMimeSha256 is null && value.ObservedListId is null;
        if (!noProof && (!IsSupportedReference(value.SourceMessageId,1000) || !Identity(value.SourceMessageIncarnation) ||
            !Hash(value.ContentWitness) || !Hash(value.RawPointerWitness) || !Hash(value.RawMimeSha256) ||
            !ObservedMailingListIdentity.IsSupported(value.ObservedListId))) throw Invalid();
        if ((value.State is MailFutureRoutingWorkState.VerifiedNoMatch or MailFutureRoutingWorkState.ExecutionLinked or
                MailFutureRoutingWorkState.KnownComplete or MailFutureRoutingWorkState.ExecutionUnknown) && noProof ||
            (value.State is MailFutureRoutingWorkState.ExecutionLinked or MailFutureRoutingWorkState.KnownComplete or MailFutureRoutingWorkState.ExecutionUnknown) &&
                !Identity(value.ExecutionId) || value.ExecutionId is not null && !Identity(value.ExecutionId)) throw Invalid();
    }
    private static void RequireRow(ProfileTransferSqlArchiveRow row, string table)
    {
        if (row.TableName!=table || !IsSourceCatalog(row.SourceCatalog) || row.SourceRowId is not null) throw Invalid();
        var columns=table==ActivationTable ? ActivationColumns : WorkColumns;
        var fingerprint=table==ActivationTable ? RuleFutureActivationsFingerprint : RuleFutureArrivalsFingerprint;
        if (row.SourceSchemaSha256!=fingerprint || row.Fields.Count!=columns.Count) throw Invalid();
        for(var i=0;i<columns.Count;i++) if(row.Fields[i].Name!=columns[i].Name) throw Invalid();
    }
    private static ProfileTransferSqlValue Field(ProfileTransferSqlArchiveRow row,string name)
    { foreach(var field in row.Fields) if(field.Name==name) return field.Value; throw Invalid(); }
    private static string? Text(ProfileTransferSqlArchiveRow row,string name,int maximumCharacters,bool optional=false)
    {
        var value=Field(row,name);
        if(optional && value.Kind==ProfileTransferSqlValueKind.Null && value.Text is null && value.Presence==ProfileTransferSqlPresence.Null) return null;
        if(value.Kind!=ProfileTransferSqlValueKind.Text || value.Disposition!=ProfileTransferSqlDisposition.TextObservation ||
            value.Presence!=ProfileTransferSqlPresence.Present || !IsSupportedReference(value.Text,maximumCharacters)) throw Invalid();
        return value.Text;
    }
    private static long? Number(ProfileTransferSqlArchiveRow row,string name,long minimum,long maximum,bool optional=false)
    {
        var value=Field(row,name);
        if(optional && value.Kind==ProfileTransferSqlValueKind.Null && value.Text is null && value.Presence==ProfileTransferSqlPresence.Null) return null;
        if(value.Kind!=ProfileTransferSqlValueKind.Integer || value.Disposition!=ProfileTransferSqlDisposition.IntegerObservation ||
            value.NumberBits<minimum || value.NumberBits>maximum || value.Text is not null || value.Presence!=ProfileTransferSqlPresence.Present) throw Invalid();
        return value.NumberBits;
    }
    private static DateTimeOffset Instant(ProfileTransferSqlArchiveRow row,string name) =>
        MailSubscriptionCatalogueStorageFormat.TryParseStoredInstant(Text(row,name,33)!,out var result) ? result : throw Invalid();
    public static long EncodedMetadataBytes(ProfileTransferSqlArchiveRow row,ProfileLogicalSqlTextEncoding encoding)
    {
        if(!IsSourceCatalog(row.SourceCatalog) || !IsLedgerTable(row.TableName)) throw Invalid();
        long bytes=0;
        foreach(var field in row.Fields)
            bytes=checked(bytes+(field.Value.Kind==ProfileTransferSqlValueKind.Null ? 0 :
                field.Value.Kind==ProfileTransferSqlValueKind.Integer ? 8 :
                field.Value.Kind==ProfileTransferSqlValueKind.Text && field.Value.Text is { } text ?
                    encoding==ProfileLogicalSqlTextEncoding.Utf8 ? Utf8.GetByteCount(text):2L*text.Length : throw Invalid()));
        return bytes;
    }
    public static long RequiredValidationBytes(ProfileTransferSqlArchiveRow row,ProfileLogicalSqlTextEncoding encoding) =>
        checked(6L*EncodedMetadataBytes(row,encoding)+8192+128L*row.Fields.Count);
    public static long RequiredReceiverBytes(ProfileTransferSqlArchiveRow row,ProfileLogicalSqlTextEncoding encoding) =>
        checked(16L*EncodedMetadataBytes(row,encoding)+32768+512L*row.Fields.Count);

    public static MailFutureRoutingActivation CaptureActivation(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row,ActivationTable);
        var result=new MailFutureRoutingActivation(
            new MailFutureListRoutingScope(Text(row,"source_account_id",4096)!, Text(row,"source_account_incarnation_id",32)!, Text(row,"observed_list_id",253)!, Text(row,"source_folder_id",4096)!, Text(row,"source_folder_provider_path",4096)!, Text(row,"destination_folder_id",4096)!, Text(row,"destination_folder_provider_path",4096)!),
            Text(row,"id",32)!,
            Text(row,"original_activation_id",32)!,
            Text(row,"owner_account_id",4096)!,
            Text(row,"source_database_epoch",32)!,
            Text(row,"rule_id",8192)!,
            Text(row,"rule_fingerprint",64)!,
            Text(row,"provider_kind",64)!,
            Text(row,"primary_address",4096)!,
            Text(row,"writer_generation",32)!,
            Text(row,"imap_authority_sha256",64)!,
            checked((uint)Number(row,"source_uid_validity",1,4294967295)!.Value),
            checked((uint)Number(row,"activation_uidnext_floor",1,4294967295)!.Value),
            checked((uint)Number(row,"destination_uid_validity",1,4294967295)!.Value),
            checked((MailFutureRoutingPhase)Number(row,"phase",0,4)!.Value),
            checked((MailFutureRoutingPhase)Number(row,"original_phase",0,4)!.Value),
            Number(row,"revision",1,9223372036854775806)!.Value,
            Number(row,"original_revision",1,9223372036854775806)!.Value,
            checked((uint)Number(row,"scanned_through_uid",0,4294967294)!.Value),
            checked((uint)Number(row,"high_water_exclusive",1,4294967295)!.Value),
            checked((MailFutureRoutingHold)Number(row,"hold_reason",0,10)!.Value),
            Instant(row,"created_at"),
            Instant(row,"updated_at"),
            Text(row,"activation_input_sha256",64)!,
            Text(row,"base_file_generation",32)!,
            Text(row,"base_file_sha256",64)!,
            Text(row,"preparation_message_id",1000)!,
            Text(row,"preparation_message_incarnation",32)!,
            Text(row,"preparation_content_witness",64)!,
            Text(row,"preparation_raw_pointer_witness",64)!,
            Text(row,"preparation_raw_mime_sha256",64)!,
            Text(row,"published_file_generation",32,true),
            Text(row,"published_file_sha256",64,true),
            Text(row,"page_id",32,true),
            Text(row,"page_request_sha256",64,true),
            Text(row,"page_input_sha256",64,true),
            Text(row,"page_cohort_sha256",64,true),
            checked((long?)Number(row,"page_expected_revision",1,9223372036854775806,true)),
            checked((long?)Number(row,"page_committed_revision",1,9223372036854775806,true)),
            checked((uint?)Number(row,"page_after_uid",0,4294967294,true)),
            checked((uint?)Number(row,"page_through_uid",0,4294967294,true)),
            checked((uint?)Number(row,"page_high_water_exclusive",1,4294967295,true)),
            checked((uint?)Number(row,"page_uid_validity",1,4294967295,true)),
            checked((int?)Number(row,"page_requested_span",1,256,true)),
            checked((int?)Number(row,"page_observed_count",0,256,true)));
        Validate(result); return result;
    }
    public static MailFutureRoutingWork CaptureWork(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row,WorkTable);
        var result=new MailFutureRoutingWork(
            Text(row,"activation_id",32)!,
            checked((uint)Number(row,"observed_uid",1,4294967295)!.Value),
            Text(row,"original_page_id",32)!,
            Number(row,"original_page_revision",1,9223372036854775806)!.Value,
            Number(row,"revision",1,9223372036854775806)!.Value,
            Number(row,"original_revision",1,9223372036854775806)!.Value,
            checked((MailFutureRoutingWorkState)Number(row,"state",0,7)!.Value),
            checked((MailFutureRoutingWorkState)Number(row,"original_state",0,7)!.Value),
            Text(row,"source_message_id",1000,true),
            Text(row,"source_message_incarnation",32,true),
            Text(row,"content_witness",64,true),
            Text(row,"raw_pointer_witness",64,true),
            Text(row,"raw_mime_sha256",64,true),
            Text(row,"observed_list_id",253,true),
            Text(row,"execution_id",32,true),
            checked((MailFutureRoutingHold)Number(row,"hold_reason",0,10)!.Value),
            Instant(row,"created_at"),
            Instant(row,"updated_at"));
        Validate(result); return result;
    }
}
