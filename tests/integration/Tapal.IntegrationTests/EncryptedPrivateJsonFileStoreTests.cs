using System.Text.Json;
using Tapal.Core.Contracts;
using System.Text.Json.Serialization;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class EncryptedPrivateJsonFileStoreTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly EncryptedPrivateJsonTestContext JsonContext =
        new(new JsonSerializerOptions(JsonOptions));

    [Fact]
    public async Task Private_template_identity_and_saved_search_documents_migrate_without_plaintext_payloads()
    {
        var root = Directory.CreateTempSubdirectory("tapal-private-json-migration-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var templatePath = Path.Combine(platform.Paths.ConfigDirectory, "composer-templates.json");
            var identityPath = Path.Combine(platform.Paths.ConfigDirectory, "local-identities.json");
            var searchPath = Path.Combine(platform.Paths.ConfigDirectory, "tapal-saved-searches.json");
            await File.WriteAllTextAsync(
                templatePath,
                JsonSerializer.Serialize(
                    new ComposerTemplateDocument(
                        ComposerTemplateService.CurrentSchemaVersion,
                        [
                            new ComposerTemplate(
                                "template-private",
                                "Private board reply",
                                "Confidential subject",
                                "Confidential template body",
                                DateTimeOffset.UtcNow)
                        ]),
                    JsonOptions));
            await File.WriteAllTextAsync(
                identityPath,
                JsonSerializer.Serialize(
                    new[]
                    {
                        new LocalIdentityProfile(
                            "account-private",
                            [
                                new MailIdentity(
                                    "identity-private",
                                    "account-private",
                                    "private@example.com",
                                    "Private Person",
                                    "<p>Confidential signature</p>")
                            ])
                    },
                    JsonOptions));
            await File.WriteAllTextAsync(
                searchPath,
                JsonSerializer.Serialize(
                    new SavedSearchDocument(
                        1,
                        DateTimeOffset.UtcNow,
                        [
                            new SavedSearchDefinition(
                                "search-private",
                                "Board acquisition",
                                "confidential merger",
                                "counsel@example.com",
                                string.Empty,
                                string.Empty,
                                string.Empty,
                                null,
                                null,
                                null,
                                null,
                                false,
                                false,
                                true)
                        ]),
                    JsonOptions));

            var legacyTemplateBytes = await File.ReadAllBytesAsync(templatePath);
            var templateService = new ComposerTemplateService(platform);
            var template = Assert.Single(
                await templateService.ListAsync(CancellationToken.None),
                item => item.Id == "template-private");
            Assert.Equal(legacyTemplateBytes, await File.ReadAllBytesAsync(templatePath));

            await templateService.SaveAsync(
                template.Id,
                template.Name,
                template.Subject,
                template.Body,
                CancellationToken.None);

            var identity = Assert.Single(await new LocalIdentityStore(platform).ListAsync(CancellationToken.None));
            var search = Assert.Single(await new SavedSearchStore(platform).LoadAsync(CancellationToken.None));

            Assert.Equal("Confidential subject", template.Subject);
            Assert.Equal("private@example.com", Assert.Single(identity.Identities).EmailAddress);
            Assert.Equal("confidential merger", search.SearchText);
            Assert.False(search.HasOpenReminder);
            Assert.False(search.IsCleanupCandidate);
            Assert.False(search.ImportedOnly);
            await AssertEncryptedWithoutAsync(
                templatePath,
                "Private board reply",
                "Confidential subject",
                "Confidential template body");
            await AssertEncryptedWithoutAsync(
                identityPath,
                "private@example.com",
                "Private Person",
                "Confidential signature");
            await AssertEncryptedWithoutAsync(
                searchPath,
                "Board acquisition",
                "confidential merger",
                "counsel@example.com");
        }
        finally
        {
            DeleteTree(root);
        }
    }

    [Fact]
    public async Task Cleaning_decision_history_and_receipt_documents_migrate_without_plaintext_payloads()
    {
        var root = Directory.CreateTempSubdirectory("tapal-cleaning-json-migration-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var preferencePath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-preferences.json");
            var unsubscribePath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-unsubscribe-history.json");
            var batchPath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-operation-batches.json");
            var runPath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-assistant-runs.json");
            var now = DateTimeOffset.UtcNow;
            var preference = new CleaningGroupPreference(
                "sender:private@example.com",
                "Private Sender",
                CleaningGroupPreferenceKind.Keep,
                null,
                null,
                now,
                "Keep this private sender",
                AccountId: "account-private");
            var unsubscribe = new CleaningUnsubscribeHistoryItem(
                "unsubscribe-private",
                now,
                preference.GroupId,
                preference.GroupTitle,
                "One-click",
                CleaningUnsubscribeState.Requested,
                "https://private.example.com/unsubscribe/token",
                "Private unsubscribe receipt",
                200);
            var batch = new CleaningOperationBatchRecord(
                "batch-private",
                now,
                now,
                preference.GroupId,
                preference.GroupTitle,
                "archive",
                "Archive",
                CleaningOperationBatchState.Completed,
                1,
                1,
                0,
                0,
                [
                    new CleaningOperationBatchItem(
                        "message-private",
                        "account-private",
                        "Archive",
                        CleaningOperationItemState.QueuedForProviderReplay,
                        "Private operation receipt",
                        "operation-private")
                ]);
            var run = new CleaningAssistantRunSnapshot(
                "scan-private",
                now,
                1,
                1,
                0,
                1,
                [
                    new CleaningAssistantPersistedGroup(
                        preference.GroupId,
                        CleaningGroupKind.Sender,
                        preference.GroupTitle,
                        1,
                        1,
                        0,
                        1,
                        1,
                        1,
                        ["account-private"],
                        CleaningRiskLevel.Low,
                        90,
                        "Archive",
                        "One-click ready",
                        ["private signal"],
                        ["message-private"],
                        [new CleaningUnsubscribeOption("One-click", unsubscribe.Target, "POST", "Private option")])
                ]);
            await File.WriteAllTextAsync(
                preferencePath,
                JsonSerializer.Serialize(
                    new CleaningPreferenceDocument(CleaningPreferenceService.CurrentSchemaVersion, [preference], []),
                    JsonOptions));
            await File.WriteAllTextAsync(
                unsubscribePath,
                JsonSerializer.Serialize(
                    new CleaningUnsubscribeHistoryDocument(
                        CleaningUnsubscribeHistoryStore.CurrentSchemaVersion,
                        [unsubscribe]),
                    JsonOptions));
            await File.WriteAllTextAsync(
                batchPath,
                JsonSerializer.Serialize(
                    new CleaningOperationBatchDocument(CleaningOperationBatchStore.CurrentSchemaVersion, [batch]),
                    JsonOptions));
            await File.WriteAllTextAsync(
                runPath,
                JsonSerializer.Serialize(
                    new CleaningAssistantRunDocument(CleaningAssistantRunStore.CurrentSchemaVersion, [run]),
                    JsonOptions));

            var legacyUnsubscribeBytes = await File.ReadAllBytesAsync(unsubscribePath);
            var legacyRunBytes = await File.ReadAllBytesAsync(runPath);

            var loadedPreferences = await new CleaningPreferenceService(platform).LoadAsync(CancellationToken.None);
            Assert.Single(loadedPreferences.Preferences);
            var unsubscribeStore = new CleaningUnsubscribeHistoryStore(platform);
            Assert.Single(await unsubscribeStore.ListRecentAsync(CancellationToken.None));
            Assert.Equal(legacyUnsubscribeBytes, await File.ReadAllBytesAsync(unsubscribePath));
            Assert.Single(await new CleaningOperationBatchStore(platform).ListRecentAsync(CancellationToken.None));
            var runStore = new CleaningAssistantRunStore(platform);
            Assert.Single(await runStore.ListRecentAsync(CancellationToken.None));
            Assert.Equal(legacyRunBytes, await File.ReadAllBytesAsync(runPath));

            await unsubscribeStore.AppendAsync(
                preference.GroupId,
                preference.GroupTitle,
                "One-click",
                CleaningUnsubscribeState.Requested,
                unsubscribe.Target,
                "Private unsubscribe receipt",
                200,
                CancellationToken.None);
            await runStore.SaveAsync(
                new CleaningAssistantScanResult(
                    1,
                    1,
                    0,
                    now.AddMinutes(1),
                    [
                        new CleaningGroupCandidate(
                            preference.GroupId,
                            CleaningGroupKind.Sender,
                            preference.GroupTitle,
                            "Private detail",
                            "Private evidence",
                            1,
                            1,
                            0,
                            1,
                            1,
                            1,
                            ["account-private"],
                            now,
                            now,
                            CleaningRiskLevel.Low,
                            90,
                            "Archive",
                            "One-click ready",
                            ["private signal"],
                            ["message-private"],
                            ["message-private"],
                            [],
                            [new CleaningUnsubscribeOption("One-click", unsubscribe.Target, "POST", "Private option")],
                            [])
                    ]),
                CancellationToken.None);

            await AssertEncryptedWithoutAsync(
                preferencePath,
                "private@example.com",
                "Private Sender",
                "Keep this private sender");
            await AssertEncryptedWithoutAsync(
                unsubscribePath,
                unsubscribe.Target,
                "Private unsubscribe receipt");
            await AssertEncryptedWithoutAsync(
                batchPath,
                "message-private",
                "operation-private",
                "Private operation receipt");
            await AssertEncryptedWithoutAsync(
                runPath,
                "scan-private",
                "private signal",
                "Private option");
        }
        finally
        {
            DeleteTree(root);
        }
    }

    [Fact]
    public async Task Private_document_store_is_last_call_wins_and_fails_closed_on_tamper_or_missing_key()
    {
        var root = Directory.CreateTempSubdirectory("tapal-private-json-order-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "private-fixture.json");
            const string keyName = "tapal.test.private-fixture.key.v1";
            var store = new EncryptedPrivateJsonFileStore(
                platform,
                path,
                keyName,
                "Tapal.Test.PrivateFixture.v1");
            var writes = Enumerable.Range(0, 32)
                .Select(index => store.SaveAsync(
                    new PrivateFixtureDocument(1, index, $"Private value {index:D2}"),
                    JsonContext.PrivateFixtureDocument,
                    CancellationToken.None))
                .ToArray();
            await Task.WhenAll(writes);

            var latest = await store.LoadAsync<PrivateFixtureDocument>(
                JsonContext.PrivateFixtureDocument,
                document => document.SchemaVersion == 1,
                CancellationToken.None);
            Assert.NotNull(latest);
            Assert.Equal(31, latest.Sequence);

            var staleWrites = Enumerable.Range(32, 16)
                .Select(index => store.SaveAsync(
                    new PrivateFixtureDocument(1, index, $"Private value {index:D2}"),
                    JsonContext.PrivateFixtureDocument,
                    CancellationToken.None))
                .ToList();
            staleWrites.Add(store.ClearAsync(CancellationToken.None));
            await Task.WhenAll(staleWrites);
            Assert.False(File.Exists(path));

            await store.SaveAsync(
                new PrivateFixtureDocument(1, 99, "Authenticated private value"),
                JsonContext.PrivateFixtureDocument,
                CancellationToken.None);
            var envelope = JsonSerializer.Deserialize<EncryptedPrivateJsonDocument>(
                await File.ReadAllTextAsync(path),
                JsonOptions);
            Assert.NotNull(envelope);
            var tampered = envelope with
            {
                Ciphertext = (envelope.Ciphertext[0] == 'A' ? 'B' : 'A') + envelope.Ciphertext[1..]
            };
            var tamperedText = JsonSerializer.Serialize(tampered, JsonOptions);
            await File.WriteAllTextAsync(path, tamperedText);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.LoadAsync<PrivateFixtureDocument>(
                    JsonContext.PrivateFixtureDocument,
                    document => document.SchemaVersion == 1,
                    CancellationToken.None));
            Assert.Equal(tamperedText, await File.ReadAllTextAsync(path));

            await platform.SecretStore.DeleteAsync(keyName, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.LoadAsync<PrivateFixtureDocument>(
                    JsonContext.PrivateFixtureDocument,
                    document => document.SchemaVersion == 1,
                    CancellationToken.None));
            Assert.Equal(tamperedText, await File.ReadAllTextAsync(path));
        }
        finally
        {
            DeleteTree(root);
        }
    }

    private static async Task AssertEncryptedWithoutAsync(string path, params string[] privateValues)
    {
        var encrypted = await File.ReadAllTextAsync(path);
        Assert.Contains("AES-256-GCM", encrypted, StringComparison.Ordinal);
        foreach (var privateValue in privateValues)
        {
            Assert.DoesNotContain(privateValue, encrypted, StringComparison.Ordinal);
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
        }
    }

    private static void DeleteTree(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

}

internal sealed record PrivateFixtureDocument(int SchemaVersion, int Sequence, string Value);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PrivateFixtureDocument))]
internal sealed partial class EncryptedPrivateJsonTestContext : JsonSerializerContext;
