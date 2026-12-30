using System.Diagnostics;
using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class MailStoreDiskFullTests
{
    [Fact]
    public async Task Sqlite_full_mail_write_is_redacted_and_recovers_without_deleting_existing_data()
    {
        var root = Directory.CreateTempSubdirectory("tapal-mail-full-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Process? child = null;
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        try
        {
            var options = new TapalStoreOptions(Path.Combine(root, "mail.db"), Path.Combine(root, "blobs"), false, true);
            var store = new SqliteLocalMailStore(options);
            await store.UpsertAccountAsync(new MailAccount("baseline", "Retained account",
                "local@example.invalid", MailProviderKind.ImapSmtp, true), timeout.Token);
            await store.UpsertFoldersAsync([
                new MailFolder("inbox", "baseline", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
            ], timeout.Token);
            var summary = new MailMessageSummary("baseline-message", "baseline", "inbox",
                "sender@example.invalid", ["local@example.invalid"], [], "Retained subject", "Retained preview",
                DateTimeOffset.UtcNow, false, false, false, null);
            await store.UpsertMessageAsync(new MailMessage(summary, "Retained complete mail body", null, [], [], false),
                "", timeout.Token);
            var baselineJson = JsonSerializer.Serialize(await store.ReadMessageAsync(summary.Id, timeout.Token));

            var hostAssembly = TestHostArtifacts.Require(TestHostArtifact.ReplayCrashHost);
            var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            foreach (var argument in new[] { hostAssembly, "--mail-full-fixture", root, summary.Id })
                startInfo.ArgumentList.Add(argument);
            child = Process.Start(startInfo);
            Assert.NotNull(child);
            stdout = child.StandardOutput.ReadToEndAsync();
            stderr = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(40));
            Assert.True(child.ExitCode == 0, await stderr);
            var line = Assert.Single((await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries),
                value => value.StartsWith("MAIL_FULL_RESULT ", StringComparison.Ordinal));
            using var result = JsonDocument.Parse(line["MAIL_FULL_RESULT ".Length..]);
            var evidence = result.RootElement;
            Assert.Equal(13, evidence.GetProperty("SqliteErrorCode").GetInt32());
            Assert.Equal("DiskFull", evidence.GetProperty("FailureKind").GetString());
            Assert.Contains("free storage", evidence.GetProperty("UserAction").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(root, evidence.GetProperty("Message").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(root, evidence.GetProperty("UserAction").GetString(), StringComparison.Ordinal);
            Assert.True(evidence.GetProperty("AffectedConnections").GetInt32() > 0);
            Assert.Equal(JsonValueKind.Null, evidence.GetProperty("CallbackFailure").ValueKind);
            Assert.True(evidence.GetProperty("Unregistered").GetBoolean());
            Assert.True(evidence.GetProperty("BaselinePreserved").GetBoolean());
            Assert.True(evidence.GetProperty("FailedWriteAbsent").GetBoolean());
            var recovered = JsonSerializer.Deserialize<MailAccount>(evidence.GetProperty("Recovered").GetRawText());
            Assert.NotNull(recovered);
            Assert.True(File.Exists(options.DatabasePath));
            var fresh = new SqliteLocalMailStore(options);
            Assert.Equal(baselineJson, JsonSerializer.Serialize(await fresh.ReadMessageAsync(summary.Id, timeout.Token)));
            var accounts = await fresh.ListAccountsAsync(timeout.Token);
            Assert.Contains(recovered, accounts);
            Assert.DoesNotContain(accounts, account => account.Id == "disk-full-account");
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }

            await Task.WhenAll(new Task?[] { stdout, stderr }.OfType<Task>()).WaitAsync(TimeSpan.FromSeconds(10));
            child?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }
}
