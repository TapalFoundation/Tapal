// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class Wave51PureSoftwareZeroBuildUnitTests
{
    private static readonly string SampleDigest1 = new('a', 64);
    private static readonly string SampleDigest2 = new('b', 64);
    private static readonly string SampleDigest3 = new('c', 64);
    private static readonly string SampleDigest4 = new('d', 64);
    private static readonly string SampleDigest5 = new('e', 64);

    [Fact]
    public void Schema123_format_and_codec_constants_match_carrier_policy_and_distinct_wire_frames()
    {
        Assert.Equal(123, StopRetentionAndVcardOriginFormat.SourceCatalog);
        Assert.Equal(138, StopRetentionAndVcardOriginFormat.KnownTableCount);
        Assert.Equal(137, StopRetentionAndVcardOriginFormat.SelectedTableCount);
        Assert.Equal(157, StopRetentionAndVcardOriginFormat.SelectedSchemaObjectCount);
        Assert.Equal(113, StopRetentionAndVcardOriginFormat.Capture);
        Assert.Equal(114, StopRetentionAndVcardOriginFormat.CaptureMailHistory);
        Assert.Equal(115, StopRetentionAndVcardOriginFormat.CaptureMailBodyHistory);
        Assert.Equal(14, StopRetentionAndVcardOriginFormat.SqlTable);
        Assert.Equal(14, StopRetentionAndVcardOriginFormat.QueuedSql);
        Assert.Equal(9, StopRetentionAndVcardOriginFormat.LogicalSection);
        Assert.Equal(7, StopRetentionAndVcardOriginFormat.RulesArchive);
        Assert.Equal(15, StopRetentionAndVcardOriginFormat.PhotoScope);
        Assert.Equal(14, StopRetentionAndVcardOriginFormat.InheritedCapture(StopRetentionAndVcardOriginFormat.Capture));

        Assert.True(ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(123));
        Assert.Equal(14, ProfileTransferSqlTableArchiveCodec.PayloadSchemaForCatalog(123));

        var vcardSpec = ProfileTransferSqlCarrierPolicy.Specification(StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, 123);
        var admissionSpec = ProfileTransferSqlCarrierPolicy.Specification(StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, 123);
        var tombstoneSpec = ProfileTransferSqlCarrierPolicy.Specification(StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, 123);

        Assert.Equal(StopRetentionAndVcardOriginFormat.LocalImportVcardOriginWitnessesFingerprint, vcardSpec.SchemaSha256);
        Assert.Equal(StopRetentionAndVcardOriginFormat.ProviderContentStopRemovalAdmissionsFingerprint, admissionSpec.SchemaSha256);
        Assert.Equal(StopRetentionAndVcardOriginFormat.ProviderContentStopRemovalTombstonesFingerprint, tombstoneSpec.SchemaSha256);

        Assert.Equal("TPCA0113"u8.ToArray(), ProfileTransferCaptureArchiveCodec.HeaderMagicForSchema(113).ToArray());
        Assert.Equal("TPCA0114"u8.ToArray(), ProfileTransferCaptureArchiveCodec.HeaderMagicForSchema(114).ToArray());
        Assert.Equal("TPCA0115"u8.ToArray(), ProfileTransferCaptureArchiveCodec.HeaderMagicForSchema(115).ToArray());
    }

    [Fact]
    public void AccountRemovalTerminalReceiptPolicy_enforces_cross_store_evidence_and_sealed_digest_L1796_L1859_L1860_L1866()
    {
        var opId = Guid.NewGuid();
        var localGen = Guid.NewGuid().ToString("N");
        var incarnationId = Guid.NewGuid().ToString("N");
        var reviewedWriter = Guid.NewGuid().ToString("N");
        var removalWriter = Guid.NewGuid().ToString("N");
        var completedAt = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        var candidate = new AccountRemovalTerminalCandidate(
            AccountId: "acct-oauth-1",
            OperationId: opId,
            LocalGeneration: localGen,
            Mode: AccountRemovalTerminalMode.DeleteLocalData,
            AccountIncarnationId: incarnationId,
            ReviewedProviderProfileId: "gmail",
            ReviewedPrimaryAddress: "user@example.test",
            ReviewedProviderKind: MailProviderKind.Gmail,
            ReviewedWriterGeneration: reviewedWriter,
            RemovalWriterGeneration: removalWriter,
            WitnessProviderProfileId: "gmail",
            AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
            CredentialUserName: "user@example.test",
            SecretName: "mail.account.acct-oauth-1.credential",
            HasPrincipalSnapshot: true,
            MicrosoftPrincipal: null,
            GooglePrincipal: new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, "google-sub-123"),
            CompletedAtUtc: completedAt);

        var validComponents = new AccountRemovalComponentReceipts(
            AccountRemovalComponentStatus.VerifiedComplete, SampleDigest1,
            AccountRemovalComponentStatus.VerifiedComplete, SampleDigest2,
            AccountRemovalComponentStatus.VerifiedComplete, SampleDigest3,
            AccountRemovalComponentStatus.VerifiedComplete, SampleDigest4,
            AccountRemovalComponentStatus.VerifiedComplete, SampleDigest5,
            HasLegacySampleOrForeignAssociationHold: false);

        var admission = AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(candidate, validComponents);
        Assert.True(admission.CanPublishTerminalReceipt);
        Assert.True(admission.IsCompletionVerified);
        Assert.False(admission.HeldForReview);
        Assert.Equal(64, admission.SealedCompletionDigest?.Length);

        var verified = AccountRemovalTerminalReceiptPolicy.VerifySealedReceipt(
            candidate, candidate, validComponents, admission.SealedCompletionDigest);
        Assert.True(verified.CanPublishTerminalReceipt);
        Assert.True(verified.IsCompletionVerified);

        // Hold checks: missing reviewed provider kind, missing principal snapshot, legacy sample hold, incomplete component.
        var missingKind = AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(
            candidate with { ReviewedProviderKind = null }, validComponents);
        Assert.False(missingKind.CanPublishTerminalReceipt);
        Assert.True(missingKind.HeldForReview);
        Assert.Equal("missing_legacy_reviewed_provider_kind_hold", missingKind.RefusalReason);

        var missingPrincipal = AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(
            candidate with { HasPrincipalSnapshot = false }, validComponents);
        Assert.False(missingPrincipal.CanPublishTerminalReceipt);
        Assert.Equal("missing_principal_snapshot_hold", missingPrincipal.RefusalReason);

        var legacyHold = AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(
            candidate, validComponents with { HasLegacySampleOrForeignAssociationHold = true });
        Assert.False(legacyHold.CanPublishTerminalReceipt);
        Assert.Equal("legacy_sample_or_foreign_association_hold", legacyHold.RefusalReason);

        var incompletePop = AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(
            candidate, validComponents with { PopStatus = AccountRemovalComponentStatus.HeldForReview });
        Assert.False(incompletePop.CanPublishTerminalReceipt);
        Assert.Equal("incomplete_or_held_component_receipt", incompletePop.RefusalReason);

        var badGoogle = AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(
            candidate with { GooglePrincipal = new GoogleOAuthPrincipal("https://wrong.example", "sub") }, validComponents);
        Assert.False(badGoogle.CanPublishTerminalReceipt);
        Assert.Equal("malformed_google_principal_snapshot", badGoogle.RefusalReason);

        var tamperedDigest = AccountRemovalTerminalReceiptPolicy.VerifySealedReceipt(
            candidate, candidate, validComponents, SampleDigest5);
        Assert.False(tamperedDigest.CanPublishTerminalReceipt);
        Assert.Equal("sealed_completion_digest_mismatch", tamperedDigest.RefusalReason);

        var driftedReceipt = AccountRemovalTerminalReceiptPolicy.VerifySealedReceipt(
            candidate, candidate with { RemovalWriterGeneration = Guid.NewGuid().ToString("N") },
            validComponents, admission.SealedCompletionDigest);
        Assert.False(driftedReceipt.CanPublishTerminalReceipt);
        Assert.Equal("terminal_receipt_identity_mismatch", driftedReceipt.RefusalReason);
    }

    [Fact]
    public void CleanupNotificationIdentityPolicy_enforces_incarnation_scope_and_redaction_L2199()
    {
        var inc = Guid.NewGuid().ToString("N");
        var validInput = new CleanupNotificationAdmissionInput(
            BatchId: "batch-w51-01",
            AccountId: "acct-clean-1",
            AccountIncarnationId: inc,
            SourceScopeFingerprint: SampleDigest1,
            HasSourceScope: true,
            IsQuietOrFocusSuppressed: false,
            AccountConfiguredInCurrentProfile: true,
            CurrentProfileAccountIncarnationId: inc,
            SenderGroupKey: "billing@private-vendor.example",
            IsHistoricalImportOrUnscopedBatch: false,
            RequestedCount: 12,
            ResolvedCount: 12,
            AttentionCount: 0);

        var emitted = CleanupNotificationIdentityPolicy.Evaluate(validInput);
        Assert.True(emitted.ShouldEmitNativeNotification);
        Assert.False(emitted.HeldForReview);
        Assert.Equal(64, emitted.CanonicalDeduplicationKey?.Length);
        Assert.DoesNotContain("billing@private-vendor.example", emitted.RedactedSummaryTitle, StringComparison.OrdinalIgnoreCase);

        var quiet = CleanupNotificationIdentityPolicy.Evaluate(validInput with { IsQuietOrFocusSuppressed = true });
        Assert.False(quiet.ShouldEmitNativeNotification);
        Assert.False(quiet.HeldForReview);
        Assert.Equal(emitted.CanonicalDeduplicationKey, quiet.CanonicalDeduplicationKey);

        var unscoped = CleanupNotificationIdentityPolicy.Evaluate(validInput with { IsHistoricalImportOrUnscopedBatch = true });
        Assert.False(unscoped.ShouldEmitNativeNotification);
        Assert.True(unscoped.HeldForReview);
        Assert.Equal("missing_or_historical_source_scope", unscoped.HoldReason);

        var unconfigured = CleanupNotificationIdentityPolicy.Evaluate(validInput with { AccountConfiguredInCurrentProfile = false });
        Assert.False(unconfigured.ShouldEmitNativeNotification);
        Assert.True(unconfigured.HeldForReview);
        Assert.Equal("account_absent_from_current_profile", unconfigured.HoldReason);

        var mismatch = CleanupNotificationIdentityPolicy.Evaluate(validInput with { CurrentProfileAccountIncarnationId = Guid.NewGuid().ToString("N") });
        Assert.False(mismatch.ShouldEmitNativeNotification);
        Assert.True(mismatch.HeldForReview);
        Assert.Equal("account_incarnation_mismatch", mismatch.HoldReason);
    }

    [Fact]
    public void PreparedSendCredentialProvenancePolicy_holds_credential_and_incarnation_drift_L2605()
    {
        var inc1 = Guid.NewGuid().ToString("N");
        var gen1 = Guid.NewGuid().ToString("N");
        var original = new PreparedSendCredentialProvenance(
            OperationId: "send-op-01",
            AccountId: "acct-send-1",
            AccountIncarnationId: inc1,
            WriterGeneration: gen1,
            ProviderProfileId: "custom-imap-smtp",
            AuthenticationKind: MailAuthenticationKind.BasicPassword,
            CredentialUserName: "sender@example.test",
            BaseSecretName: "mail.account.acct-send-1.credential",
            PrincipalFingerprint: SampleDigest2,
            ScheduledSendToken: null);

        var digest = PreparedSendCredentialProvenancePolicy.ComputeProvenanceDigest(original);
        Assert.Equal(64, digest.Length);

        var exact = PreparedSendCredentialProvenancePolicy.EvaluateRecoveryContinuation(original, digest, original);
        Assert.Equal(PreparedSendContinuationDisposition.AllowExactContinuation, exact.Disposition);
        Assert.True(exact.RetainOriginalMarker);
        Assert.Equal(digest, exact.ProvenanceDigest);

        var incarnationDrift = PreparedSendCredentialProvenancePolicy.EvaluateRecoveryContinuation(
            original, digest, original with { AccountIncarnationId = Guid.NewGuid().ToString("N") });
        Assert.Equal(PreparedSendContinuationDisposition.HoldRequireReviewAndCopy, incarnationDrift.Disposition);
        Assert.True(incarnationDrift.RetainOriginalMarker);
        Assert.Equal("credential_or_account_generation_changed", incarnationDrift.Reason);

        var missingSelected = PreparedSendCredentialProvenancePolicy.EvaluateRecoveryContinuation(original, digest, null);
        Assert.Equal(PreparedSendContinuationDisposition.HoldRequireReviewAndCopy, missingSelected.Disposition);
        Assert.True(missingSelected.RetainOriginalMarker);

        var wrongDigest = PreparedSendCredentialProvenancePolicy.EvaluateRecoveryContinuation(original, SampleDigest3, original);
        Assert.Equal(PreparedSendContinuationDisposition.HoldRequireReviewAndCopy, wrongDigest.Disposition);
        Assert.Equal("original_provenance_digest_mismatch", wrongDigest.Reason);

        var malformedToken = PreparedSendCredentialProvenancePolicy.EvaluateRecoveryContinuation(
            original with { ScheduledSendToken = "invalid\nscheduled\ttoken" }, digest, original);
        Assert.Equal(PreparedSendContinuationDisposition.RefuseMalformed, malformedToken.Disposition);
        Assert.True(malformedToken.RetainOriginalMarker);
    }
}
