// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave60_1MacOSKeychainAndCloseCustodyUnitTests
{
    private static readonly string[] StartupSecretNames =
    [
        "tapal.local-store.key",
        "tapal.local-store.key.blobs.v1",
        "tapal.account-configuration.key.v1",
        "tapal.local-tasks.sqlite.key.v1",
        "tapal.local-tasks.key.v1",
        "tapal.composer-recovery.key.v1",
        "tapal.saved-searches.key.v1",
        SecretRegistryStorage.Name,
        "tapal.stop.history.head.v1",
        "tapal.task-unfinished-work.key.v1",
        "tapal.journal-unfinished-work.key.v1",
        "tapal.mail-reminder-defaults-unfinished-work.key.v1",
        "tapal.settings-identity-unfinished-work.key.v1",
        "tapal.account-setup-unfinished-work.key.v1",
        "tapal.reply-deadline-unfinished-work.key.v1",
        "tapal.calendar-unfinished-work.key.v1",
        "tapal.undo-send-window-unfinished-work.key.v1",
        "tapal.settings-sender-unfinished-work.key.v1"
    ];

    [Theory]
    [InlineData(true, true, 0x0002u, "TEAM123456", true, MacOSSecretCustodyMode.AdHocLocalEnvelope)]
    [InlineData(true, false, 0x0000u, "TEAM123456", true, MacOSSecretCustodyMode.AdHocLocalEnvelope)]
    [InlineData(true, true, 0x0000u, null, true, MacOSSecretCustodyMode.AdHocLocalEnvelope)]
    [InlineData(true, true, 0x0000u, "   ", true, MacOSSecretCustodyMode.AdHocLocalEnvelope)]
    [InlineData(true, true, 0x0000u, "TEAM123456", false, MacOSSecretCustodyMode.AdHocLocalEnvelope)]
    [InlineData(false, true, 0x0000u, "TEAM123456", true, MacOSSecretCustodyMode.AdHocLocalEnvelope)]
    [InlineData(true, true, 0x0000u, "TEAM123456", true, MacOSSecretCustodyMode.DataProtectionKeychainMasterKek)]
    public void Signing_mode_detector_selects_DataProtection_only_when_team_signed_and_entitled(
        bool isMacOS,
        bool isSigned,
        uint flags,
        string? teamId,
        bool hasEntitlement,
        MacOSSecretCustodyMode expectedMode)
    {
        var actual = MacOSCodeSigningModeDetector.Evaluate(isMacOS, isSigned, flags, teamId, hasEntitlement);
        Assert.Equal(expectedMode, actual.CustodyMode);
    }

    [Fact]
    public async Task AdHoc_local_envelope_stores_18_secrets_with_zero_keychain_calls_and_private_permissions()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w601-adhoc-");
        try
        {
            var client = new MockDataProtectionClient();
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, MacOSCodeSigningModeDetector.SecCodeSignatureAdhocFlag, null, false);

            using (var store = new MacOSKeychainSecretStore("Tapal.Test", root.FullName, inspection, client))
            {
                Assert.Equal(MacOSSecretCustodyMode.AdHocLocalEnvelope, store.CustodyMode);
                foreach (var key in StartupSecretNames)
                {
                    Assert.Null(await store.ReadAsync(key, CancellationToken.None));
                }

                foreach (var key in StartupSecretNames)
                {
                    var expected = $"secret-value-for-{key}";
                    Assert.Equal(expected, await store.GetOrCreateAsync(key, expected, CancellationToken.None));
                }

                Assert.Equal(0, client.TotalCalls);
                Assert.Equal(0, store.KeychainCallCount);
            }

            var envelopePath = Path.Combine(root.FullName, "tapal-secrets.envelope.v1.json");
            var kekPath = Path.Combine(root.FullName, "tapal-master.kek.v1");
            Assert.True(File.Exists(envelopePath));
            Assert.True(File.Exists(kekPath));
            var rawEnvelopeText = await File.ReadAllTextAsync(envelopePath);
            Assert.DoesNotContain("secret-value-for-", rawEnvelopeText, StringComparison.Ordinal);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(root.FullName));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(envelopePath));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(kekPath));
            }

            using var reopened = new MacOSKeychainSecretStore("Tapal.Test", root.FullName, inspection, client);
            foreach (var key in StartupSecretNames)
            {
                Assert.Equal($"secret-value-for-{key}", await reopened.ReadAsync(key, CancellationToken.None));
            }

            await reopened.SaveAsync(StartupSecretNames[0], "rotated-value", CancellationToken.None);
            Assert.Equal("rotated-value", await reopened.ReadAsync(StartupSecretNames[0], CancellationToken.None));
            await reopened.DeleteAsync(StartupSecretNames[^1], CancellationToken.None);
            Assert.Null(await reopened.ReadAsync(StartupSecretNames[^1], CancellationToken.None));
            Assert.Equal(0, client.TotalCalls);
        }
        finally
        {
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Signed_DataProtection_mode_makes_zero_cold_reads_and_caches_single_Master_KEK()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w601-dp-");
        try
        {
            var client = new MockDataProtectionClient();
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, codeSignatureFlags: 0u, teamIdentifier: "TEAM123456", hasKeychainAccessGroupsEntitlement: true);

            using (var store = new MacOSKeychainSecretStore("Tapal.Test", root.FullName, inspection, client))
            {
                Assert.Equal(MacOSSecretCustodyMode.DataProtectionKeychainMasterKek, store.CustodyMode);

                // Cold Welcome screen reads on empty vault must not hit Keychain.
                foreach (var key in StartupSecretNames)
                {
                    Assert.Null(await store.ReadAsync(key, CancellationToken.None));
                }
                Assert.Equal(0, client.TotalCalls);

                // Writing 18+ distinct secrets stores only ONE Master KEK item in Keychain and caches it.
                foreach (var key in StartupSecretNames)
                {
                    await store.SaveAsync(key, $"dp-secret-{key}", CancellationToken.None);
                }

                Assert.Equal(1, client.ReadCalls);
                Assert.Equal(1, client.AddCalls);
                Assert.Equal(2, client.TotalCalls);
                Assert.Single(client.StoredKeys);
                Assert.Equal(MacOSEnvelopeSecretVault.MasterKekAccountName, client.StoredKeys[0]);

                // Repeated reads stay 100% cached in memory.
                for (var i = 0; i < 3; i++)
                {
                    foreach (var key in StartupSecretNames)
                    {
                        Assert.Equal($"dp-secret-{key}", await store.ReadAsync(key, CancellationToken.None));
                    }
                }
                Assert.Equal(2, client.TotalCalls);
            }

            // Reopening across sessions reads the ONE Master KEK once and decrypts all 18 secrets.
            using var reopened = new MacOSKeychainSecretStore("Tapal.Test", root.FullName, inspection, client);
            foreach (var key in StartupSecretNames)
            {
                Assert.Equal($"dp-secret-{key}", await reopened.ReadAsync(key, CancellationToken.None));
            }
            Assert.Equal(3, client.TotalCalls);
        }
        finally
        {
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(-128)]
    [InlineData(-25293)]
    [InlineData(-25308)]
    public async Task Keychain_deny_latches_for_session_with_zero_followup_prompts(int denyStatus)
    {
        var root = Directory.CreateTempSubdirectory("tapal-w601-deny-");
        try
        {
            var client = new MockDataProtectionClient
            {
                OnRead = (_, _) => new MacOSKeychainDataResult(denyStatus, null)
            };
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, codeSignatureFlags: 0u, teamIdentifier: "TEAM123456", hasKeychainAccessGroupsEntitlement: true);

            using var store = new MacOSKeychainSecretStore("Tapal.Test", root.FullName, inspection, client);

            var ex1 = await Assert.ThrowsAsync<MacOSKeychainAccessDeniedException>(
                () => store.SaveAsync("tapal.local-store.key", "abc", CancellationToken.None));
            Assert.Equal(denyStatus, ex1.OsStatus);
            Assert.True(store.IsKeychainAccessDenied);
            Assert.Equal(1, client.TotalCalls);

            // Subsequent Read, Save, and GetOrCreate fail immediately with ZERO additional Keychain calls.
            await Assert.ThrowsAsync<MacOSKeychainAccessDeniedException>(
                () => store.ReadAsync("tapal.local-store.key", CancellationToken.None));
            await Assert.ThrowsAsync<MacOSKeychainAccessDeniedException>(
                () => store.SaveAsync("tapal.account-configuration.key.v1", "xyz", CancellationToken.None));
            await Assert.ThrowsAsync<MacOSKeychainAccessDeniedException>(
                () => store.GetOrCreateAsync("tapal.composer-recovery.key.v1", "cand", CancellationToken.None));
            Assert.Equal(1, client.TotalCalls);
        }
        finally
        {
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task CancelPendingKeychainWait_and_BeginShutdown_unblock_blocked_keychain_wait_in_under_200ms()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w601-cancel-");
        using var entered = new ManualResetEventSlim(false);
        using var releaseNative = new ManualResetEventSlim(false);
        try
        {
            var client = new MockDataProtectionClient
            {
                OnRead = (_, _) =>
                {
                    entered.Set();
                    releaseNative.Wait(TimeSpan.FromSeconds(5));
                    return new MacOSKeychainDataResult(-128, null);
                }
            };
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, codeSignatureFlags: 0u, teamIdentifier: "TEAM123456", hasKeychainAccessGroupsEntitlement: true);

            using var store = new MacOSKeychainSecretStore("Tapal.Test", root.FullName, inspection, client);

            var pendingTask = store.SaveAsync("tapal.local-store.key", "abc", CancellationToken.None);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

            var sw = Stopwatch.StartNew();
            store.CancelPendingKeychainWait();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingTask);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 200, $"CancelPendingKeychainWait took {sw.ElapsedMilliseconds} ms.");

            // Shutdown latch blocks any later reads/writes with 0 Keychain calls.
            var callsBeforeShutdown = client.TotalCalls;
            store.BeginShutdown();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.ReadAsync("tapal.local-store.key", CancellationToken.None));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.SaveAsync("tapal.local-store.key", "def", CancellationToken.None));
            Assert.Equal(callsBeforeShutdown, client.TotalCalls);
        }
        finally
        {
            releaseNative.Set();
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public void MacRulesContinuityNativeLease_uses_local_custody_without_keychain_calls_when_adhoc()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w601-rules-");
        try
        {
            var binding = new RuleContinuityProfileBinding(new string('a', 32), new string('b', 64), new string('c', 32));
            var client = new MockDataProtectionClient();
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, MacOSCodeSigningModeDetector.SecCodeSignatureAdhocFlag, null, false);
            var lease = new MacRulesContinuityNativeLease(binding, inspection, root.FullName, client);
            var facts = new RuleContinuityNativeCallFacts();

            Assert.Null(lease.ReadForTesting(RuleContinuityNativeItem.MarkerKey, facts));
            var key = RandomNumberGenerator.GetBytes(RuleContinuityNativeLeaseOwner.MarkerKeyBytes);
            Assert.True(lease.AddForTesting(RuleContinuityNativeItem.MarkerKey, key, facts));
            Assert.False(lease.AddForTesting(RuleContinuityNativeItem.MarkerKey, key, facts));
            Assert.Equal(key, lease.ReadForTesting(RuleContinuityNativeItem.MarkerKey, facts));
            Assert.Equal(0, client.TotalCalls);
        }
        finally
        {
            if (Directory.Exists(root.FullName)) Directory.Delete(root.FullName, recursive: true);
        }
    }

    private sealed class MockDataProtectionClient : IMacOSDataProtectionKeychainClient
    {
        private readonly ConcurrentDictionary<string, byte[]> store = new(StringComparer.Ordinal);
        internal Func<string, string, MacOSKeychainDataResult>? OnRead { get; init; }
        internal int ReadCalls;
        internal int AddCalls;
        internal int UpdateCalls;
        internal int DeleteCalls;
        internal int TotalCalls => ReadCalls + AddCalls + UpdateCalls + DeleteCalls;
        internal string[] StoredKeys => store.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

        public MacOSKeychainDataResult ReadGenericItem(string serviceName, string accountName)
        {
            Interlocked.Increment(ref ReadCalls);
            if (OnRead is not null)
            {
                return OnRead(serviceName, accountName);
            }

            return store.TryGetValue(accountName, out var bytes)
                ? new MacOSKeychainDataResult(0, bytes.ToArray())
                : new MacOSKeychainDataResult(-25300, null);
        }

        public int AddGenericItem(string serviceName, string accountName, byte[] data)
        {
            Interlocked.Increment(ref AddCalls);
            return store.TryAdd(accountName, data.ToArray()) ? 0 : -25299;
        }

        public int UpdateGenericItem(string serviceName, string accountName, byte[] data)
        {
            Interlocked.Increment(ref UpdateCalls);
            if (!store.ContainsKey(accountName)) return -25300;
            store[accountName] = data.ToArray();
            return 0;
        }

        public int DeleteGenericItem(string serviceName, string accountName)
        {
            Interlocked.Increment(ref DeleteCalls);
            return store.TryRemove(accountName, out _) ? 0 : -25300;
        }
    }
}
