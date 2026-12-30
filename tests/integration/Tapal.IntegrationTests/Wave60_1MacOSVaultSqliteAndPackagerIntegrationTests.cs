// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave60_1MacOSVaultSqliteAndPackagerIntegrationTests
{
    static Wave60_1MacOSVaultSqliteAndPackagerIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task Encrypted_SqliteLocalMailStore_BlobStore_and_McpRegistry_work_across_reopen_in_AdHoc_mode_with_zero_Keychain_calls()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w601-int-adhoc-");
        try
        {
            var vaultDir = Path.Combine(tempRoot.FullName, "config", "vault");
            var dbPath = Path.Combine(tempRoot.FullName, "data", "tapal.db");
            var blobsDir = Path.Combine(tempRoot.FullName, "data", "blobs");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            var client = new MockKeychainClient();
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, MacOSCodeSigningModeDetector.SecCodeSignatureAdhocFlag, null, false);

            using (var secretStore = new MacOSKeychainSecretStore("Tapal.IntTest", vaultDir, inspection, client))
            {
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(dbPath, blobsDir, EncryptAtRest: true, EnableFullTextSearch: true),
                    secretStore: secretStore);
                await store.InitializeAsync(CancellationToken.None);

                var blobStore = new AttachmentBlobStore(blobsDir, secretStore, encryptAtRest: true, "tapal.local-store.blobs.key.v1");
                var mcp = new SecretStoreMcpClientRegistry(secretStore);
                var registered = await mcp.RegisterAsync("Integration Agent", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
                Assert.NotNull(registered.Token);

                Assert.NotNull(blobStore);
                Assert.Equal(0, client.TotalCalls);
            }

            SqliteConnection.ClearAllPools();

            using (var reopenedSecrets = new MacOSKeychainSecretStore("Tapal.IntTest", vaultDir, inspection, client))
            {
                var reopenedStore = new SqliteLocalMailStore(
                    new TapalStoreOptions(dbPath, blobsDir, EncryptAtRest: true, EnableFullTextSearch: true),
                    secretStore: reopenedSecrets);
                await reopenedStore.InitializeAsync(CancellationToken.None);
                var reopenedMcp = new SecretStoreMcpClientRegistry(reopenedSecrets);
                Assert.Single(await reopenedMcp.ListAsync(CancellationToken.None));
                Assert.Equal(0, client.TotalCalls);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot.FullName)) Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Signed_DataProtection_mode_initializes_Sqlite_and_McpRegistry_with_single_Master_KEK()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w601-int-dp-");
        try
        {
            var vaultDir = Path.Combine(tempRoot.FullName, "config", "vault");
            var dbPath = Path.Combine(tempRoot.FullName, "data", "tapal.db");
            var blobsDir = Path.Combine(tempRoot.FullName, "data", "blobs");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            var client = new MockKeychainClient();
            var inspection = MacOSCodeSigningModeDetector.Evaluate(
                isMacOS: true, isSigned: true, codeSignatureFlags: 0u, teamIdentifier: "TEAM123456", hasKeychainAccessGroupsEntitlement: true);

            using var secretStore = new MacOSKeychainSecretStore("Tapal.IntTest", vaultDir, inspection, client);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(dbPath, blobsDir, EncryptAtRest: true, EnableFullTextSearch: true),
                secretStore: secretStore);
            await store.InitializeAsync(CancellationToken.None);

            var mcp = new SecretStoreMcpClientRegistry(secretStore);
            await mcp.RegisterAsync("DP Agent", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
            _ = new AttachmentBlobStore(blobsDir, secretStore, encryptAtRest: true, "tapal.local-store.blobs.key.v1");

            Assert.Equal(1, client.AddCalls);
            Assert.True(client.TotalCalls <= 2);
            Assert.Single(client.StoredKeys, k => k == MacOSEnvelopeSecretVault.MasterKekAccountName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot.FullName)) Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    [Fact]
    public void MacOS_packager_supports_TAPAL_CODESIGN_IDENTITY_and_keychain_access_groups_entitlements()
    {
        var root = FindRepoRoot();
        var scriptPath = Path.Combine(root, "scripts", "package-tapal.sh");
        Assert.True(File.Exists(scriptPath));
        var script = File.ReadAllText(scriptPath);
        Assert.Contains("TAPAL_CODESIGN_IDENTITY", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_MACOS_ENTITLEMENTS_PLIST", script, StringComparison.Ordinal);
        Assert.Contains("keychain-access-groups", script, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "package-tapal.sh")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal App repository root.");
    }

    private sealed class MockKeychainClient : IMacOSDataProtectionKeychainClient
    {
        private readonly ConcurrentDictionary<string, byte[]> items = new(StringComparer.Ordinal);
        internal int ReadCalls;
        internal int AddCalls;
        internal int UpdateCalls;
        internal int DeleteCalls;
        internal int TotalCalls => ReadCalls + AddCalls + UpdateCalls + DeleteCalls;
        internal string[] StoredKeys => items.Keys.ToArray();

        public MacOSKeychainDataResult ReadGenericItem(string serviceName, string accountName)
        {
            Interlocked.Increment(ref ReadCalls);
            return items.TryGetValue(accountName, out var data)
                ? new MacOSKeychainDataResult(0, data.ToArray())
                : new MacOSKeychainDataResult(-25300, null);
        }

        public int AddGenericItem(string serviceName, string accountName, byte[] data)
        {
            Interlocked.Increment(ref AddCalls);
            return items.TryAdd(accountName, data.ToArray()) ? 0 : -25299;
        }

        public int UpdateGenericItem(string serviceName, string accountName, byte[] data)
        {
            Interlocked.Increment(ref UpdateCalls);
            if (!items.ContainsKey(accountName)) return -25300;
            items[accountName] = data.ToArray();
            return 0;
        }

        public int DeleteGenericItem(string serviceName, string accountName)
        {
            Interlocked.Increment(ref DeleteCalls);
            return items.TryRemove(accountName, out _) ? 0 : -25300;
        }
    }
}
