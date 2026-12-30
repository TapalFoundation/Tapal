// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave41RuleOriginalJournalTests
{
    [Fact]
    public async Task Rule_original_journal_observes_established_identity_lists_history_and_holds_malformed_apply()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-journal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var secretsDir = Path.Combine(root, "secrets");
        Directory.CreateDirectory(secretsDir);
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);

        try
        {
            var secrets = new FileDevelopmentSecretStore(secretsDir);
            var nativeStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            using var gate = new SemaphoreSlim(1, 1);

            var enrolled = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                dataDir,
                secrets,
                issuer => new JournalTestNativeBacking(nativeStore, gate, issuer),
                CancellationToken.None);

            var coordinator = new RuleOriginalContinuityStoreCoordinator(
                enrolled.Binding,
                new JournalTestNativeBacking(nativeStore, gate),
                enrolled.PrivateRulesRoot);
            var mailStore = new SqliteLocalMailStore(enrolled.Options, secrets);
            mailStore.BindRuleOriginalContinuityIssuer(coordinator);
            mailStore.BindRuleOriginalSourceInspector(coordinator);
            await mailStore.InitializeAsync(CancellationToken.None);

            try
            {
                var identity = await mailStore.ObserveEstablishedOriginalRuleJournalIdentityAsync(
                    new RuleOriginalJournalIdentityObservationRequest(enrolled.Binding.ProfileFingerprint),
                    CancellationToken.None);
                Assert.Equal(RuleOriginalJournalIdentityDisposition.Observed, identity.Disposition);
                Assert.Equal(0, identity.JournalHeadRevision);

                var history = await mailStore.ListOriginalMailRuleHistoryAsync(CancellationToken.None);
                Assert.Empty(history.Originals);

                var observation = await mailStore.ObserveOriginalRuleExecutionAsync(
                    new RuleOriginalExecutionObservationRequest(
                        Guid.NewGuid().ToString("N"),
                        enrolled.Binding.ProfileFingerprint,
                        Convert.ToHexString(SHA256.HashData([1, 2, 3])).ToLowerInvariant(),
                        Convert.ToHexString(SHA256.HashData([4, 5, 6])).ToLowerInvariant(),
                        enrolled.Binding.DatabaseEpoch,
                        0),
                    CancellationToken.None);
                Assert.Equal(RuleOriginalExecutionObservationDisposition.OriginalMissingHeld, observation.Disposition);
            }
            finally
            {
                await mailStore.CloseSourceStoreLifetimeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class JournalTestNativeBacking(
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        SemaphoreSlim gate,
        IRuleFreshProfileCreationIssuer? freshIssuer = null) : IRuleContinuityNativeBacking
    {
        public async Task<RuleContinuityNativeLease> AcquireAsync(
            RuleContinuityProfileBinding expectedBinding,
            CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            return new Lease(expectedBinding, store, gate, freshIssuer);
        }

        private sealed class Lease(
            RuleContinuityProfileBinding binding,
            ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
            SemaphoreSlim gate,
            IRuleFreshProfileCreationIssuer? freshIssuer) : RuleContinuityNativeLeaseOwner(binding, freshIssuer)
        {
            private int released;
            protected override bool ExclusionIsHeld => Volatile.Read(ref released) == 0;
            protected override void ValidateExclusion() { if (!ExclusionIsHeld) throw new InvalidOperationException("Closed."); }
            protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts) =>
                store.TryGetValue(item, out var bytes) ? (byte[])bytes.Clone() : null;
            protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
            {
                var ok = store.TryAdd(item, (byte[])candidate.Clone());
                facts.WriteState = ok ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
                return ok;
            }
            protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
            {
                store[item] = (byte[])candidate.Clone();
                facts.WriteState = RuleContinuityNativeWriteState.Accepted;
            }
            protected override ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
            {
                if (Interlocked.Exchange(ref released, 1) == 0) facts.Cleanup(() => gate.Release());
                return ValueTask.CompletedTask;
            }
        }
    }
}
