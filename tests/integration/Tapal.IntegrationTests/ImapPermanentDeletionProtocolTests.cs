using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.IntegrationTests;

public sealed class ImapPermanentDeletionProtocolTests
{
    [Fact]
    public async Task Permanent_deletion_retains_unrelated_messages_already_marked_deleted()
    {
        await using var server = new DeletionTestServer(supportsUidPlus: true);

        await server.CreateGateway().DeleteMessageAsync(
            server.Settings,
            "test-password",
            new RemoteMessageLocation("INBOX", "42"),
            permanent: true,
            server.CancellationToken);
        await server.Completion;

        Assert.Equal([43u], server.MessageUids);
        Assert.Equal([43u], server.DeletedUids);
        Assert.Contains("UID EXPUNGE 42", server.Commands);
        Assert.DoesNotContain("EXPUNGE", server.Commands);
    }

    [Fact]
    public async Task Permanent_deletion_without_uidplus_fails_before_changing_any_flags()
    {
        await using var server = new DeletionTestServer(supportsUidPlus: false);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            server.CreateGateway().DeleteMessageAsync(
                server.Settings,
                "test-password",
                new RemoteMessageLocation("INBOX", "42"),
                permanent: true,
                server.CancellationToken));
        await server.Completion;

        Assert.Contains("UIDPLUS", exception.Message, StringComparison.Ordinal);
        Assert.Equal([42u, 43u], server.MessageUids);
        Assert.Equal([43u], server.DeletedUids);
        Assert.DoesNotContain(server.Commands, command => command.Contains("STORE", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, command => command.Contains("EXPUNGE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nonpermanent_deletion_does_not_expunge_messages(bool supportsUidPlus)
    {
        await using var server = new DeletionTestServer(supportsUidPlus);

        await server.CreateGateway().DeleteMessageAsync(
            server.Settings,
            "test-password",
            new RemoteMessageLocation("INBOX", "42"),
            permanent: false,
            server.CancellationToken);
        await server.Completion;

        Assert.Equal([42u, 43u], server.MessageUids);
        Assert.Equal([42u, 43u], server.DeletedUids);
        Assert.DoesNotContain(server.Commands, command => command.Contains("EXPUNGE", StringComparison.Ordinal));
    }

    // Exercise the real MailKit gateway over loopback. The server implements both
    // EXPUNGE forms so a regression to folder-wide deletion removes UID 43 and fails.
    private sealed class DeletionTestServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        private readonly X509Certificate2 serverCert = LoopbackTlsCertificateHelper.CreateLoopbackServerCertificate();
        private readonly bool supportsUidPlus;
        private readonly List<uint> messageUids = [42, 43];
        private readonly HashSet<uint> deletedUids = [43];

        public DeletionTestServer(bool supportsUidPlus)
        {
            this.supportsUidPlus = supportsUidPlus;
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Settings = new ImapSmtpAccountSettings(
                "protocol-test",
                "Protocol test",
                "test@example.com",
                new MailServerEndpoint("127.0.0.1", port, MailTransportSecurity.SslTls),
                Smtp: null,
                Pop3: null,
                new MailCredentialReference(MailAuthenticationKind.BasicPassword, "test@example.com", "test-secret"));
            Completion = RunAsync();
        }

        public MailKitImapGateway CreateGateway() => new() { TrustedLoopbackServerCertificateForTests = serverCert };

        public ImapSmtpAccountSettings Settings { get; }
        public CancellationToken CancellationToken => timeout.Token;
        public Task Completion { get; }
        public List<string> Commands { get; } = [];
        public IReadOnlyList<uint> MessageUids => messageUids;
        public IReadOnlyList<uint> DeletedUids => deletedUids.Order().ToArray();

        private string Capabilities => supportsUidPlus ? "IMAP4rev1 UIDPLUS" : "IMAP4rev1";

        private async Task RunAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(CancellationToken);
            await using var networkStream = client.GetStream();
            await using var stream = new SslStream(networkStream, leaveInnerStreamOpen: true);
            await stream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    ClientCertificateRequired = false
                },
                CancellationToken);
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true)
            {
                NewLine = "\r\n",
                AutoFlush = true
            };
            await writer.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] Test server ready");

            while (await reader.ReadLineAsync(CancellationToken) is { } line)
            {
                var separator = line.IndexOf(' ');
                Assert.True(separator > 0, $"Invalid IMAP command: {line}");
                var tag = line[..separator];
                var command = line[(separator + 1)..];
                Commands.Add(command);

                if (command == "CAPABILITY")
                {
                    await writer.WriteLineAsync($"* CAPABILITY {Capabilities}");
                }
                else if (command.StartsWith("LOGIN ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync($"{tag} OK [CAPABILITY {Capabilities}] Authenticated");
                    continue;
                }
                else if (command.StartsWith("LIST ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                }
                else if (command.StartsWith("SELECT ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("* FLAGS (\\Seen \\Deleted)");
                    await writer.WriteLineAsync($"* {messageUids.Count} EXISTS");
                    await writer.WriteLineAsync("* 0 RECENT");
                    await writer.WriteLineAsync("* OK [UIDVALIDITY 1] Validity");
                    await writer.WriteLineAsync("* OK [UIDNEXT 44] Next UID");
                    await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Seen \\Deleted)] Flags");
                    await writer.WriteLineAsync($"{tag} OK [READ-WRITE] Selected");
                    continue;
                }
                else if (command is "UID FETCH 42 UID" or "UID FETCH 42 (UID)")
                {
                    await writer.WriteLineAsync("* 1 FETCH (UID 42)");
                }
                else if (command == "UID STORE 42 +FLAGS.SILENT (\\Deleted)")
                {
                    deletedUids.Add(42);
                }
                else if (command is "UID EXPUNGE 42" or "EXPUNGE")
                {
                    var expunged = messageUids.Where(uid =>
                        deletedUids.Contains(uid) && (command == "EXPUNGE" || uid == 42)).ToArray();
                    foreach (var uid in expunged)
                    {
                        var sequence = messageUids.IndexOf(uid) + 1;
                        messageUids.Remove(uid);
                        deletedUids.Remove(uid);
                        await writer.WriteLineAsync($"* {sequence} EXPUNGE");
                    }
                }
                else if (command == "LOGOUT")
                {
                    await writer.WriteLineAsync("* BYE Logging out");
                    await writer.WriteLineAsync($"{tag} OK Logged out");
                    return;
                }
                else
                {
                    await writer.WriteLineAsync($"{tag} BAD Unsupported test command");
                    throw new InvalidOperationException($"Unexpected IMAP test command: {command}");
                }

                await writer.WriteLineAsync($"{tag} OK Completed");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await timeout.CancelAsync();
            listener.Stop();
            try
            {
                await Completion;
            }
            catch (OperationCanceledException)
            {
                // Bound a failed client/server exchange without leaking the listener.
            }
            finally
            {
                timeout.Dispose();
                serverCert.Dispose();
            }
        }
    }
}
