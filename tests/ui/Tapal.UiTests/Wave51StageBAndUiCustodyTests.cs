// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Tapal.App.Services;

namespace Tapal.UiTests;

public sealed class Wave51StageBAndUiCustodyTests
{
    [Fact]
    public void AccountCredentialRegistryV1ObserverPolicy_validates_canonical_payloads_non_mutating_L1826_L1833()
    {
        var epoch = Guid.NewGuid().ToString("N");
        var docRev = Guid.NewGuid().ToString("N");
        var proposedRev = Guid.NewGuid().ToString("N");
        var payloadDigest = "sha256:" + new string('a', 64);
        var prevDigest = "sha256:" + new string('b', 64);

        var upgradePendingJson =
            $$"""{"schemaVersion":1,"authorityEpoch":"{{epoch}}","revision":1,"previousDigest":null,"phase":"upgradePending","configuration":{"schemaVersion":2,"documentRevision":"{{docRev}}","payloadDigest":"{{payloadDigest}}","authorityRevision":null,"authorityDigest":null},"upgradePublication":{"proposedConfigRevision":"{{proposedRev}}"},"records":[]}""";
        var upgradePendingBytes = Encoding.UTF8.GetBytes(upgradePendingJson);

        var activeJson =
            $$"""{"schemaVersion":1,"authorityEpoch":"{{epoch}}","revision":2,"previousDigest":"{{prevDigest}}","phase":"active","configuration":{"schemaVersion":3,"documentRevision":"{{docRev}}","payloadDigest":"{{payloadDigest}}","authorityRevision":1,"authorityDigest":"{{prevDigest}}"},"upgradePublication":null,"records":[]}""";
        var activeBytes = Encoding.UTF8.GetBytes(activeJson);

        var heldConfigObs = new AccountConfigurationExactSchema2Observation(
            AccountConfigurationExactSchema2ObservationStatus.HeldForReview);
        var missingConfigObs = new AccountConfigurationExactSchema2Observation(
            AccountConfigurationExactSchema2ObservationStatus.MissingUnproven);
        var matchingSchema2Obs = new AccountConfigurationExactSchema2Observation(
            AccountConfigurationExactSchema2ObservationStatus.AuthenticatedSchema2, docRev, payloadDigest);
        var mismatchedSchema2Obs = new AccountConfigurationExactSchema2Observation(
            AccountConfigurationExactSchema2ObservationStatus.AuthenticatedSchema2, docRev, "sha256:" + new string('c', 64));

        var heldConfig = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(activeBytes, heldConfigObs);
        Assert.Equal(CredentialRegistryV1ObservationStatus.HeldConfigurationMismatch, heldConfig.Status);
        Assert.False(heldConfig.MutatedStorage);

        var absentMissing = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(null, missingConfigObs);
        Assert.Equal(CredentialRegistryV1ObservationStatus.AbsentExactKey, absentMissing.Status);
        Assert.Equal("registry_exact_key_absent", absentMissing.RedactedDiagnosticCode);
        Assert.False(absentMissing.MutatedStorage);

        var absentAuthenticated = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(null, matchingSchema2Obs);
        Assert.Equal(CredentialRegistryV1ObservationStatus.AbsentExactKey, absentAuthenticated.Status);
        Assert.Equal("registry_absent_with_authenticated_config", absentAuthenticated.RedactedDiagnosticCode);

        var observedPending = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(upgradePendingBytes, matchingSchema2Obs);
        Assert.Equal(CredentialRegistryV1ObservationStatus.AuthenticatedUpgradePending, observedPending.Status);
        Assert.Equal(epoch, observedPending.AuthorityEpoch);
        Assert.Equal(1UL, observedPending.Revision);
        Assert.Equal(
            AccountCredentialRegistryV1ObserverPolicy.ComputeDomainSeparatedDigest(upgradePendingBytes),
            observedPending.DomainSeparatedDigest);
        Assert.False(observedPending.MutatedStorage);

        var digestMismatch = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(upgradePendingBytes, mismatchedSchema2Obs);
        Assert.Equal(CredentialRegistryV1ObservationStatus.HeldConfigurationMismatch, digestMismatch.Status);
        Assert.Equal("upgrade_pending_config_digest_mismatch", digestMismatch.RedactedDiagnosticCode);

        var activeDigest = AccountCredentialRegistryV1ObserverPolicy.ComputeDomainSeparatedDigest(activeBytes);
        var observedActive = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(activeBytes, missingConfigObs, activeDigest);
        Assert.Equal(CredentialRegistryV1ObservationStatus.AuthenticatedActive, observedActive.Status);
        Assert.Equal(epoch, observedActive.AuthorityEpoch);
        Assert.Equal(2UL, observedActive.Revision);
        Assert.Equal(activeDigest, observedActive.DomainSeparatedDigest);
        Assert.False(observedActive.MutatedStorage);

        var wrongExpectedDigest = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(
            activeBytes, missingConfigObs, new string('f', 64));
        Assert.Equal(CredentialRegistryV1ObservationStatus.HeldUnsupportedOrCorrupt, wrongExpectedDigest.Status);

        var nonCanonical = AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(
            Encoding.UTF8.GetBytes("{ \"phase\": \"active\" }"), missingConfigObs);
        Assert.Equal(CredentialRegistryV1ObservationStatus.HeldUnsupportedOrCorrupt, nonCanonical.Status);

        // Selection transition matrix across all 6 kinds.
        var inc1 = Guid.NewGuid().ToString("N");
        var inc2 = Guid.NewGuid().ToString("N");

        var initialOk = AccountCredentialRegistryV1ObserverPolicy.EvaluateSelectionTransition(
            CredentialSelectionTransitionKind.InitialSelection, "acct-1", null, inc1,
            "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-1");
        Assert.True(initialOk.IsAllowedWithoutExplicitReset);
        Assert.False(initialOk.RequiresReviewedReselection);

        var initialNoInc = AccountCredentialRegistryV1ObserverPolicy.EvaluateSelectionTransition(
            CredentialSelectionTransitionKind.InitialSelection, "acct-1", null, null,
            "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-1");
        Assert.False(initialNoInc.IsAllowedWithoutExplicitReset);
        Assert.True(initialNoInc.RequiresReviewedReselection);

        var reconnectOk = AccountCredentialRegistryV1ObserverPolicy.EvaluateSelectionTransition(
            CredentialSelectionTransitionKind.ReconnectSameIdentity, "acct-1", inc1, inc1,
            "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-1");
        Assert.True(reconnectOk.IsAllowedWithoutExplicitReset);

        var reconnectChanged = AccountCredentialRegistryV1ObserverPolicy.EvaluateSelectionTransition(
            CredentialSelectionTransitionKind.ReconnectSameIdentity, "acct-1", inc1, inc2,
            "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-1");
        Assert.False(reconnectChanged.IsAllowedWithoutExplicitReset);
        Assert.True(reconnectChanged.RequiresReviewedReselection);

        foreach (var restricted in new[]
        {
            CredentialSelectionTransitionKind.ProfileOrAuthChange,
            CredentialSelectionTransitionKind.UsernameOrPrincipalChange,
            CredentialSelectionTransitionKind.AccountRecreation,
            CredentialSelectionTransitionKind.MergeRoute
        })
        {
            var verdict = AccountCredentialRegistryV1ObserverPolicy.EvaluateSelectionTransition(
                restricted, "acct-1", inc1, inc1, "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-1");
            Assert.False(verdict.IsAllowedWithoutExplicitReset);
            Assert.True(verdict.RequiresReviewedReselection);
        }
    }

    [Fact]
    public void TapalLifetimeAndStopRosterCustodyService_enforces_smart_caps_stop_roster_and_retention_L1173_L1185()
    {
        var custody = new TapalLifetimeAndStopRosterCustodyService();
        var inc1 = Guid.NewGuid().ToString("N");
        var inc2 = Guid.NewGuid().ToString("N");

        Assert.True(custody.AdmitBoundedSmartAddressRead(7, isDisposing: false, hasOwnedCloseToken: true).IsAdmitted);
        Assert.False(custody.AdmitBoundedSmartAddressRead(8, isDisposing: false, hasOwnedCloseToken: true).IsAdmitted);
        Assert.False(custody.AdmitBoundedSmartAddressRead(0, isDisposing: true, hasOwnedCloseToken: true).IsAdmitted);

        var validRoster = custody.ValidateStopRosterCommonIncarnation(
            "acct-1",
            [("t1", "acct-1", inc1), ("t2", "acct-1", inc1)]);
        Assert.True(validRoster.CanOfferJournalStop);
        Assert.Equal(inc1, validRoster.CommonAccountIncarnationId);
        Assert.Equal(2, validRoster.ValidatedTicketCount);

        var mixedRoster = custody.ValidateStopRosterCommonIncarnation(
            "acct-1",
            [("t1", "acct-1", inc1), ("t2", "acct-1", inc2)]);
        Assert.False(mixedRoster.CanOfferJournalStop);

        var selfDrain = custody.AdvanceStopProducerAndPublicationSequence(
            effectCompletedAndJoined: true, effectAdmissionClosed: true,
            historicalReceiptPresented: false, presentationClosed: false,
            actorThreadBlockedBySelfWait: true);
        Assert.False(selfDrain.OverallCompletionSignaled);
        Assert.False(selfDrain.AvoidedActorSelfDrain);

        var ordered = custody.AdvanceStopProducerAndPublicationSequence(
            effectCompletedAndJoined: true, effectAdmissionClosed: true,
            historicalReceiptPresented: true, presentationClosed: true,
            actorThreadBlockedBySelfWait: false);
        Assert.True(ordered.OverallCompletionSignaled);
        Assert.True(ordered.AvoidedActorSelfDrain);

        var now = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var ambiguous = custody.EvaluateRetentionAndPreclaimAdmission(
            now,
            [(now.AddDays(-120), now.AddDays(-119), now.AddDays(-121), true)],
            currentIncarnationCount: 10, currentGlobalCount: 10,
            maxIncarnationCap: 4096, maxGlobalCap: 16384,
            priorRetirementCommitAmbiguous: true);
        Assert.False(ambiguous.IsAdmitted);
        Assert.True(ambiguous.AmbiguousCommitHeldUnconfirmed);

        var admittedRetention = custody.EvaluateRetentionAndPreclaimAdmission(
            now,
            [(now.AddDays(-120), now.AddDays(-119), now.AddDays(-121), true)],
            currentIncarnationCount: 10, currentGlobalCount: 10,
            maxIncarnationCap: 4096, maxGlobalCap: 16384,
            priorRetirementCommitAmbiguous: false);
        Assert.True(admittedRetention.IsAdmitted);
        Assert.Equal(1, admittedRetention.RetiredCompleteRosters);

        var uiOnlyExpiry = custody.EvaluateUnclaimedSlotExpiryEligibility(
            "op-1", unclaimedNotAttemptedSlots: 2,
            hasDurableProducerJoinedNoEffectReceipt: false, disposalJoined: true, inferredFromUiDisappearanceOnly: true);
        Assert.False(uiOnlyExpiry.CanAllowNormalExpiry);

        var durableExpiry = custody.EvaluateUnclaimedSlotExpiryEligibility(
            "op-1", unclaimedNotAttemptedSlots: 2,
            hasDurableProducerJoinedNoEffectReceipt: true, disposalJoined: true, inferredFromUiDisappearanceOnly: false);
        Assert.True(durableExpiry.CanAllowNormalExpiry);
    }

    [Fact]
    public void PlaintextLocalTaskRecoveryPlanner_post_terminal_rollback_journal_guard_and_exception_contracts_L2677()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w51-scratch", $"w51-ui-tasks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "local-tasks.db");
            var clear = PlaintextLocalTaskRecoveryPlanner.EvaluatePostTerminalRollbackJournalGuard(dbPath);
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.NoPlaintextDatabase, clear.Disposition);
            Assert.False(clear.HasRollbackJournal);
            Assert.False(clear.MutatedDisk);

            File.WriteAllBytes(dbPath + "-journal", [0x01]);
            var held = PlaintextLocalTaskRecoveryPlanner.EvaluatePostTerminalRollbackJournalGuard(dbPath);
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.HeldRollbackJournalPresent, held.Disposition);
            Assert.True(held.HasRollbackJournal);
            Assert.False(held.MutatedDisk);
            Assert.Equal("post_terminal_rollback_journal_present", held.HoldCode);

            var ptEx = new PlaintextLocalTaskDatabaseHeldException();
            var jrEx = new LocalTaskRollbackJournalHeldException();
            Assert.IsAssignableFrom<IOException>(ptEx);
            Assert.IsAssignableFrom<IOException>(jrEx);
            Assert.False(string.IsNullOrWhiteSpace(PlaintextLocalTaskDatabaseHeldException.RecoveryMessage));
            Assert.False(string.IsNullOrWhiteSpace(LocalTaskRollbackJournalHeldException.RecoveryMessage));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
            var parent = Path.GetDirectoryName(root);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
            }
        }
    }
}
