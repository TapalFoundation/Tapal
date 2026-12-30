using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.IntegrationTests;

public sealed class ImapMoveIdentityProtocolTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Move_preserves_destination_uid_and_epoch_without_reusing_colliding_source_uid(bool supportsMove)
    {
        await using var server = new MoveTestServer(supportsMove: supportsMove);
        var result = await MoveAsync(server);
        await server.Completion;

        Assert.Equal(new RemoteMessageLocation("Archive", "99", 900), result.Destination);
        Assert.Equal(100u, result.SourceUidValidity);
        Assert.Equal(900u, result.DestinationUidValidity);
        Assert.Equal([43u], server.SourceUids);
        Assert.Equal([42u, 99u], server.DestinationUids);
        Assert.Equal("unrelated destination message", server.DestinationMessages[42]);
        Assert.Equal("moved source message", server.DestinationMessages[99]);
        Assert.DoesNotContain("EXPUNGE", server.Commands);
        Assert.Contains(server.Commands, command => command.StartsWith(supportsMove ? "UID MOVE 42 " : "UID COPY 42 ", StringComparison.Ordinal));
        if (!supportsMove)
        {
            Assert.Contains("UID EXPUNGE 42", server.Commands);
        }
    }

    [Theory]
    [InlineData(false, 900u)]
    [InlineData(true, 0u)]
    public async Task Acknowledged_move_without_usable_copyuid_is_explicitly_unresolved(bool returnsCopyUid, uint destinationValidity)
    {
        await using var server = new MoveTestServer(returnsCopyUid: returnsCopyUid, destinationValidity: destinationValidity);
        var result = await MoveAsync(server);
        await server.Completion;

        Assert.Null(result.Destination);
        Assert.Null(result.DestinationUidValidity);
        Assert.Equal(100u, result.SourceUidValidity);
        Assert.Equal([42u, 99u], server.DestinationUids);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Move_without_uidplus_fails_before_any_mutation(bool supportsMove)
    {
        await using var server = new MoveTestServer(supportsMove: supportsMove, supportsUidPlus: false);
        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => MoveAsync(server));
        Assert.IsType<NotSupportedException>(failure.InnerException);
        await server.Completion;
        AssertNoMutation(server);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("delete")]
    [InlineData("flags")]
    [InlineData("state")]
    public async Task Known_source_epoch_mismatch_fails_before_addressing_reused_uid(string operation)
    {
        await using var server = new MoveTestServer();
        var gateway = server.CreateGateway();
        var message = new RemoteMessageLocation("INBOX", "42", 99);
        async Task InvokeAsync()
        {
            switch (operation)
            {
                case "move":
                    await gateway.MoveMessageAsync(server.Settings, "test-password", message, "Archive", server.CancellationToken);
                    break;
                case "delete":
                    await gateway.DeleteMessageAsync(server.Settings, "test-password", message, true, server.CancellationToken);
                    break;
                case "flags":
                    await gateway.SetMessageFlagsAsync(server.Settings, "test-password", message, true, true, server.CancellationToken);
                    break;
                default:
                    await gateway.GetMessageStateAsync(server.Settings, "test-password", message, server.CancellationToken);
                    break;
            }
        }
        if (operation == "move")
        {
            var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(InvokeAsync);
            Assert.IsType<ProviderMessageIdentityChangedException>(failure.InnerException);
        }
        else
        {
            await Assert.ThrowsAsync<ProviderMessageIdentityChangedException>(InvokeAsync);
        }
        await server.Completion;
        AssertNoMutation(server);
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("UID FETCH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Logout_transport_failure_does_not_discard_acknowledged_move_identity()
    {
        await using var server = new MoveTestServer(disconnectOnLogout: true);
        var result = await MoveAsync(server);
        await server.Completion;
        Assert.Equal(new RemoteMessageLocation("Archive", "99", 900), result.Destination);
        Assert.Equal([43u], server.SourceUids);
        Assert.Contains("LOGOUT", server.Commands);
    }

    [Fact]
    public async Task Missing_source_uid_does_not_copy_or_mutate_destination_collision()
    {
        await using var server = new MoveTestServer(sourceExists: false);
        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => MoveAsync(server));
        Assert.IsType<ProviderMessageNotFoundException>(failure.InnerException);
        await server.Completion;
        Assert.Equal([42u], server.DestinationUids);
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("UID MOVE", StringComparison.Ordinal) || command.StartsWith("UID COPY", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fetched_and_searched_summaries_include_selected_mailbox_epoch(bool search)
    {
        await using var server = new MoveTestServer();
        var gateway = server.CreateGateway();
        var folder = new RemoteMailFolder("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 2, 2, false);
        var summaries = search
            ? await gateway.SearchMessageSummariesAsync(server.Settings, "test-password", folder, 10,
                new RemoteMessageSearchQuery(null, null, null, null, null, false, false, false), server.CancellationToken)
            : await gateway.FetchMessageSummariesAsync(server.Settings, "test-password", folder, 10, server.CancellationToken);
        await server.Completion;
        if (search)
        {
            Assert.Equal(100u, Assert.Single(summaries).UidValidity);
        }
        else
        {
            Assert.NotEmpty(summaries);
            Assert.All(summaries, summary => Assert.Equal(100u, summary.UidValidity));
        }
    }

    [Fact]
    public async Task Missing_destination_preserves_specific_rejection_inside_not_started_wrapper()
    {
        await using var server = new MoveTestServer(destinationExists: false);

        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => MoveAsync(server));

        var original = Assert.IsType<ProviderDestinationNotFoundException>(failure.InnerException);
        Assert.IsType<FolderNotFoundException>(original.InnerException);
        await server.Completion;
        AssertNoMutation(server);
    }

    [Fact]
    public async Task Rejected_authentication_is_not_started_and_never_selects_or_mutates_mail()
    {
        await using var server = new MoveTestServer(rejectAuthentication: true);

        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => MoveAsync(server));

        Assert.IsType<MailKit.Security.AuthenticationException>(failure.InnerException);
        await server.Completion;
        AssertNoMutation(server);
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("SELECT ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SELECT ")]
    [InlineData("UID FETCH ")]
    public async Task Preflight_protocol_rejection_is_wrapped_before_any_move_command(string rejectedPrefix)
    {
        await using var server = new MoveTestServer(rejectCommandPrefix: rejectedPrefix);

        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => MoveAsync(server));

        Assert.IsType<ImapCommandException>(failure.InnerException);
        await server.Completion;
        Assert.Contains(server.Commands, command => command.StartsWith(rejectedPrefix, StringComparison.Ordinal));
        AssertNoMutation(server);
    }

    [Fact]
    public async Task Connection_closed_before_greeting_is_not_started_without_mutation()
    {
        await using var server = new MoveTestServer(disconnectBeforeGreeting: true);

        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => MoveAsync(server));

        Assert.IsType<ImapProtocolException>(failure.InnerException);
        await server.Completion;
        Assert.Empty(server.Commands);
        AssertNoMutation(server);
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_greeting_is_not_started_without_mutation()
    {
        await using var server = new MoveTestServer(pauseBeforeGreeting: true);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(server.CancellationToken);
        var pending = server.CreateGateway().MoveMessageAsync(server.Settings, "test-password",
            new("INBOX", "42", 100), "Archive", cancellation.Token);
        await server.ConnectionAccepted.Task.WaitAsync(server.CancellationToken);

        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAsync<ImapMoveNotStartedException>(() => pending);

        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.Empty(server.Commands);
        AssertNoMutation(server);
        // Dispose cancels the server's held greeting, so no timing-based sleep is required.
    }

    [Fact]
    public async Task Disconnect_after_server_applies_move_is_never_classified_not_started()
    {
        await using var server = new MoveTestServer(disconnectAfterMove: true);

        var failure = await Record.ExceptionAsync(() => MoveAsync(server));

        Assert.NotNull(failure);
        Assert.IsNotType<ImapMoveNotStartedException>(failure);
        Assert.IsType<ImapProtocolException>(failure);
        await server.Completion;
        Assert.Contains(server.Commands, command => command.StartsWith("UID MOVE 42 ", StringComparison.Ordinal));
        Assert.Equal([43u], server.SourceUids);
        Assert.Equal([42u, 99u], server.DestinationUids);
        Assert.Equal("moved source message", server.DestinationMessages[99]);
        Assert.Equal("unrelated destination message", server.DestinationMessages[42]);
    }

    [Fact]
    public async Task Store_rejection_after_acknowledged_copy_is_never_classified_not_started()
    {
        await using var server = new MoveTestServer(supportsMove: false, rejectCommandPrefix: "UID STORE ");

        var failure = await Record.ExceptionAsync(() => MoveAsync(server));

        Assert.NotNull(failure);
        Assert.IsNotType<ImapMoveNotStartedException>(failure);
        Assert.IsType<ImapCommandException>(failure);
        await server.Completion;
        Assert.Contains(server.Commands, command => command.StartsWith("UID COPY 42 ", StringComparison.Ordinal));
        Assert.Contains(server.Commands, command => command.StartsWith("UID STORE 42 ", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, command => command.Contains("EXPUNGE", StringComparison.Ordinal));
        Assert.Equal([42u, 43u], server.SourceUids);
        Assert.Equal([42u, 99u], server.DestinationUids);
        Assert.Equal("moved source message", server.DestinationMessages[99]);
        Assert.Equal("unrelated destination message", server.DestinationMessages[42]);
    }

    private static Task<RemoteMessageMoveResult> MoveAsync(MoveTestServer server) =>
        server.CreateGateway().MoveMessageAsync(server.Settings, "test-password",
            new RemoteMessageLocation("INBOX", "42", 100), "Archive", server.CancellationToken);

    private static void AssertNoMutation(MoveTestServer server)
    {
        Assert.Equal([42u, 43u], server.SourceUids);
        Assert.Equal([42u], server.DestinationUids);
        Assert.DoesNotContain(server.Commands, command => command.Contains("STORE", StringComparison.Ordinal)
            || command.Contains("EXPUNGE", StringComparison.Ordinal) || command.StartsWith("UID MOVE", StringComparison.Ordinal)
            || command.StartsWith("UID COPY", StringComparison.Ordinal));
    }

    // Real MailKit commands, including UIDPLUS's COPY/STORE/UID EXPUNGE fallback.
    // Both folders deliberately contain UID 42; only the source is the moved message.
    private sealed class MoveTestServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        private readonly X509Certificate2 serverCert = LoopbackTlsCertificateHelper.CreateLoopbackServerCertificate();
        private readonly bool supportsMove;
        private readonly bool supportsUidPlus;
        private readonly bool returnsCopyUid;
        private readonly uint destinationValidity;
        private readonly bool disconnectOnLogout;
        private readonly bool destinationExists;
        private readonly bool rejectAuthentication;
        private readonly string? rejectCommandPrefix;
        private readonly bool disconnectBeforeGreeting;
        private readonly bool pauseBeforeGreeting;
        private readonly bool disconnectAfterMove;
        private readonly List<uint> sourceUids;
        private readonly HashSet<uint> deletedUids = [43];

        public MoveTestServer(bool supportsMove = true, bool supportsUidPlus = true, bool returnsCopyUid = true,
            uint destinationValidity = 900, bool disconnectOnLogout = false, bool sourceExists = true,
            bool destinationExists = true, bool rejectAuthentication = false, string? rejectCommandPrefix = null,
            bool disconnectBeforeGreeting = false, bool pauseBeforeGreeting = false, bool disconnectAfterMove = false)
        {
            this.supportsMove = supportsMove;
            this.supportsUidPlus = supportsUidPlus;
            this.returnsCopyUid = returnsCopyUid;
            this.destinationValidity = destinationValidity;
            this.disconnectOnLogout = disconnectOnLogout;
            this.destinationExists = destinationExists;
            this.rejectAuthentication = rejectAuthentication;
            this.rejectCommandPrefix = rejectCommandPrefix;
            this.disconnectBeforeGreeting = disconnectBeforeGreeting;
            this.pauseBeforeGreeting = pauseBeforeGreeting;
            this.disconnectAfterMove = disconnectAfterMove;
            sourceUids = sourceExists ? [42, 43] : [43];
            listener.Start();
            Settings = new ImapSmtpAccountSettings("move-protocol-test", "Protocol test", "test@example.com",
                new MailServerEndpoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, MailTransportSecurity.SslTls),
                null, null, new MailCredentialReference(MailAuthenticationKind.BasicPassword, "test@example.com", "test-secret"));
            Completion = RunAsync();
        }

        public MailKitImapGateway CreateGateway() => new() { TrustedLoopbackServerCertificateForTests = serverCert };

        public ImapSmtpAccountSettings Settings { get; }
        public CancellationToken CancellationToken => timeout.Token;
        public Task Completion { get; }
        public TaskCompletionSource ConnectionAccepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Commands { get; } = [];
        public IReadOnlyList<uint> SourceUids => sourceUids;
        public Dictionary<uint, string> DestinationMessages { get; } = new() { [42] = "unrelated destination message" };
        public IReadOnlyList<uint> DestinationUids => DestinationMessages.Keys.Order().ToArray();
        private string Capabilities => "IMAP4rev1" + (supportsUidPlus ? " UIDPLUS" : "") + (supportsMove ? " MOVE" : "");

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
            ConnectionAccepted.TrySetResult();
            if (disconnectBeforeGreeting) return;
            if (pauseBeforeGreeting) await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken);
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] Test server ready");
            while (await reader.ReadLineAsync(CancellationToken) is { } line)
            {
                var separator = line.IndexOf(' ');
                Assert.True(separator > 0, $"Invalid command: {line}");
                var tag = line[..separator];
                var command = line[(separator + 1)..];
                Commands.Add(command);
                if (rejectCommandPrefix is not null && command.StartsWith(rejectCommandPrefix, StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync($"{tag} NO Synthetic command rejection");
                    continue;
                }
                if (command == "CAPABILITY")
                    await writer.WriteLineAsync($"* CAPABILITY {Capabilities}");
                else if (command.StartsWith("LOGIN ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync(rejectAuthentication
                        ? $"{tag} NO [AUTHENTICATIONFAILED] Synthetic credential rejection"
                        : $"{tag} OK [CAPABILITY {Capabilities}] Authenticated");
                    continue;
                }
                else if (command.StartsWith("LIST ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                    if (destinationExists)
                        await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"Archive\"");
                }
                else if (command.StartsWith("SELECT ", StringComparison.Ordinal) || command.StartsWith("EXAMINE ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("* FLAGS (\\Seen \\Flagged \\Deleted)");
                    await writer.WriteLineAsync($"* {sourceUids.Count} EXISTS");
                    await writer.WriteLineAsync("* 0 RECENT");
                    await writer.WriteLineAsync("* OK [UIDVALIDITY 100] Validity");
                    await writer.WriteLineAsync("* OK [UIDNEXT 44] Next UID");
                    await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Seen \\Flagged \\Deleted)] Flags");
                    await writer.WriteLineAsync($"{tag} OK [{(command.StartsWith("EXAMINE", StringComparison.Ordinal) ? "READ-ONLY" : "READ-WRITE")}] Selected");
                    continue;
                }
                else if (command.StartsWith("UID SEARCH ", StringComparison.Ordinal))
                    await writer.WriteLineAsync("* SEARCH 42");
                else if (command.StartsWith("FETCH ", StringComparison.Ordinal))
                {
                    var includeSummaryFields = command.Contains("ENVELOPE", StringComparison.Ordinal);
                    for (var index = 0; index < sourceUids.Count; index++)
                    {
                        await writer.WriteLineAsync(FormatFetchResponse(index + 1, sourceUids[index], includeSummaryFields));
                    }
                }
                else if (command.StartsWith("UID FETCH ", StringComparison.Ordinal))
                {
                    var uidToken = command["UID FETCH ".Length..].Split(' ', 2)[0];
                    var includeSummaryFields = command.Contains("ENVELOPE", StringComparison.Ordinal);
                    if (uint.TryParse(uidToken, out var requestedUid))
                    {
                        var index = sourceUids.IndexOf(requestedUid);
                        if (index >= 0)
                            await writer.WriteLineAsync(FormatFetchResponse(index + 1, requestedUid, includeSummaryFields));
                    }
                    else if (sourceUids.Contains(42))
                    {
                        await writer.WriteLineAsync(FormatFetchResponse(1, 42, includeSummaryFields));
                    }
                }
                else if (command is "CLOSE" or "UNSELECT")
                {
                }
                else if (command.StartsWith("STATUS ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync($"* STATUS \"INBOX\" (MESSAGES {sourceUids.Count} UIDNEXT 44 UIDVALIDITY 100)");
                }
                else if (command.StartsWith("UID MOVE 42 ", StringComparison.Ordinal) || command.StartsWith("UID COPY 42 ", StringComparison.Ordinal))
                {
                    Assert.True(supportsUidPlus || supportsMove);
                    DestinationMessages.Add(99, "moved source message");
                    if (command.StartsWith("UID MOVE", StringComparison.Ordinal))
                    {
                        sourceUids.Remove(42);
                        if (disconnectAfterMove) return;
                        await writer.WriteLineAsync("* 1 EXPUNGE");
                    }
                    await writer.WriteLineAsync($"{tag} OK {(returnsCopyUid ? $"[COPYUID {destinationValidity} 42 99] " : "")}Moved or copied");
                    continue;
                }
                else if (command == "UID STORE 42 +FLAGS.SILENT (\\Deleted)")
                    deletedUids.Add(42);
                else if (command is "UID EXPUNGE 42" or "EXPUNGE")
                {
                    foreach (var uid in sourceUids.Where(uid => deletedUids.Contains(uid) && (command == "EXPUNGE" || uid == 42)).ToArray())
                    {
                        var sequence = sourceUids.IndexOf(uid) + 1;
                        sourceUids.Remove(uid);
                        await writer.WriteLineAsync($"* {sequence} EXPUNGE");
                    }
                }
                else if (command == "LOGOUT")
                {
                    if (disconnectOnLogout) return;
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

        private static string FormatFetchResponse(int sequence, uint uid, bool includeSummaryFields) =>
            includeSummaryFields
                ? $"* {sequence} FETCH (UID {uid} FLAGS () INTERNALDATE \"14-Sep-2026 10:00:00 +0000\" " +
                  $"ENVELOPE (\"Mon, 14 Sep 2026 10:00:00 +0000\" \"Message {uid}\" " +
                  "((\"Sender\" NIL \"sender\" \"example.com\")) " +
                  "((\"Sender\" NIL \"sender\" \"example.com\")) " +
                  "((\"Sender\" NIL \"sender\" \"example.com\")) " +
                  "((\"Reader\" NIL \"reader\" \"example.com\")) " +
                  $"NIL NIL NIL \"<msg-{uid}@example.com>\") " +
                  "BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" 12 1))"
                : $"* {sequence} FETCH (UID {uid})";

        public async ValueTask DisposeAsync()
        {
            await timeout.CancelAsync();
            listener.Stop();
            try { await Completion; }
            catch (OperationCanceledException) { }
            finally
            {
                timeout.Dispose();
                serverCert.Dispose();
            }
        }
    }
}
