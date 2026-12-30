using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tapal.Mcp;

public sealed class McpStdioServer
{
    private const int MaximumRequestBytes = 1024 * 1024;
    private const int ReadBufferCharacters = 4096;
    private const string InvalidJsonMessage = "Invalid JSON request.";
    private const string OversizedRequestMessage = "MCP request exceeds the 1 MiB limit.";

    private readonly IMcpClientRegistry clientRegistry;
    private readonly McpJsonRpcEndpoint endpoint;
    private readonly IMcpRequestAdmission admission;

    public McpStdioServer(
        IMcpClientRegistry clientRegistry,
        McpJsonRpcEndpoint endpoint,
        IMcpRequestAdmission admission)
    {
        this.clientRegistry = clientRegistry;
        this.endpoint = endpoint;
        this.admission = admission;
    }

    public async Task<int> RunAsync(
        TextReader input,
        TextWriter output,
        string? token,
        CancellationToken cancellationToken)
    {
        var client = await clientRegistry.AuthenticateAsync(token, cancellationToken);
        if (client is null || !McpStdioRequestLedger.TryCreate(client, out var requestIds))
        {
            await Console.Error.WriteLineAsync("Tapal MCP token is missing, invalid, or revoked.");
            return 2;
        }

        var requestLedger = requestIds!;

        var permission = await admission.ReadAsync(cancellationToken);
        if (permission != HelperAccessPermission.Allowed)
        {
            await Console.Error.WriteLineAsync(HelperAccessAdmission.DenialMessage(permission));
            return 3;
        }

        var session = new McpAlternateProtocolSession();
        try
        {
            var lineReader = new BoundedLineReader(input);
            while (true)
            {
                var request = await lineReader.ReadLineAsync(cancellationToken);
                if (request.TooLong)
                {
                    await WriteParseErrorAsync(output, OversizedRequestMessage);
                    return 4;
                }

                var line = request.Line;
                if (line is null)
                {
                    return 0;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    await WriteParseErrorAsync(output, InvalidJsonMessage);
                    continue;
                }

                using (document)
                {
                    var requestRoot = document.RootElement;
                    if (McpStdioRequestLedger.IsRequestEnvelope(requestRoot))
                    {
                        // A revoked or different authenticated identity must not
                        // spend this connection's IDs. The endpoint repeats its
                        // own fresh authentication and helper/executor gates.
                        var currentClient = await clientRegistry.AuthenticateAsync(token, cancellationToken);
                        if (currentClient is null || !requestLedger.MatchesIdentity(currentClient))
                        {
                            await WriteRequestErrorAsync(output, requestRoot, -32001,
                                "MCP client identity is no longer valid for this stdio session.");
                            return 2;
                        }
                        var currentPermission = await admission.ReadAsync(cancellationToken);
                        if (currentPermission != HelperAccessPermission.Allowed)
                        {
                            await WriteRequestErrorAsync(output, requestRoot, -32003,
                                HelperAccessAdmission.DenialMessage(currentPermission));
                            return 3;
                        }

                        var decision = requestLedger.Reserve(requestRoot.GetProperty("id"));
                        if (decision != McpStdioRequestIdDecision.Accepted)
                        {
                            var message = decision switch
                            {
                                McpStdioRequestIdDecision.Duplicate => "MCP request ID was already used in this stdio session.",
                                McpStdioRequestIdDecision.Exhausted => "MCP stdio request-ID capacity is exhausted; start a new session.",
                                _ => "MCP request ID is invalid or exceeds the stdio limit."
                            };
                            await WriteRequestErrorAsync(output, requestRoot, -32600, message);
                            // Never evict an old ID or execute the rejected request.
                            return decision == McpStdioRequestIdDecision.Exhausted ? 6 : 5;
                        }

                        if (requestRoot.GetProperty("method").GetString() != "initialize")
                        {
                            // Couple transport identity to the actual initialized
                            // session before dispatch. If authentication changed
                            // during initialize, this run cannot borrow that other
                            // identity's session. Endpoint authentication is repeated.
                            var readiness = session.CheckReady(currentClient);
                            if (readiness != McpAlternateSessionDecision.Accepted)
                            {
                                await WriteRequestErrorAsync(output, requestRoot, -32002,
                                    "MCP session is not ready for this stdio client.");
                                if (readiness is McpAlternateSessionDecision.WrongIdentity or
                                    McpAlternateSessionDecision.InvalidIdentity or McpAlternateSessionDecision.Closed)
                                    return 2;
                                continue;
                            }
                        }
                    }
                    var response = await endpoint.HandleStdioSessionAsync(
                        requestRoot, token, session, cancellationToken);
                    if (response is not null)
                    {
                        await output.WriteLineAsync(endpoint.Serialize(response));
                        await output.FlushAsync();
                    }
                }
            }
        }
        finally
        {
            session.Close();
            requestLedger.Close();
        }
    }

    private async Task WriteRequestErrorAsync(TextWriter output, JsonElement request,
        int code, string message)
    {
        var id = request.TryGetProperty("id", out var value) && McpStdioRequestLedger.IsBoundedId(value)
            ? JsonNode.Parse(value.GetRawText()) : null;
        await output.WriteLineAsync(endpoint.Serialize(McpJson.Object(
            ("jsonrpc", "2.0"), ("id", id),
            ("error", McpJson.Object(("code", code), ("message", message))))));
        await output.FlushAsync();
    }

    private async Task WriteParseErrorAsync(TextWriter output, string message)
    {
        await output.WriteLineAsync(endpoint.Serialize(McpJson.Object(
            ("jsonrpc", "2.0"),
            ("id", null),
            ("error", McpJson.Object(
                ("code", -32700),
                ("message", message))))));
        await output.FlushAsync();
    }

    private readonly record struct BoundedLineResult(string? Line, bool TooLong);

    private sealed class BoundedLineReader
    {
        private readonly TextReader input;
        private readonly char[] buffer = new char[ReadBufferCharacters];
        private int bufferedCharacters;
        private int nextCharacter;
        private bool skipLineFeed;

        public BoundedLineReader(TextReader input)
        {
            this.input = input;
        }

        public async Task<BoundedLineResult> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = new StringBuilder();
            var utf8Bytes = 0;
            var pendingHighSurrogate = false;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (nextCharacter == bufferedCharacters)
                {
                    bufferedCharacters = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
                    nextCharacter = 0;
                    if (bufferedCharacters == 0)
                    {
                        if (pendingHighSurrogate)
                        {
                            utf8Bytes += 3;
                        }

                        return utf8Bytes > MaximumRequestBytes
                            ? new BoundedLineResult(null, true)
                            : new BoundedLineResult(line.Length == 0 ? null : line.ToString(), false);
                    }
                }

                var character = buffer[nextCharacter++];
                if (skipLineFeed)
                {
                    skipLineFeed = false;
                    if (character == '\n')
                    {
                        continue;
                    }
                }

                if (character is '\r' or '\n')
                {
                    if (pendingHighSurrogate)
                    {
                        utf8Bytes += 3;
                    }

                    skipLineFeed = character == '\r';
                    return utf8Bytes > MaximumRequestBytes
                        ? new BoundedLineResult(null, true)
                        : new BoundedLineResult(line.ToString(), false);
                }

                if (pendingHighSurrogate)
                {
                    utf8Bytes += char.IsLowSurrogate(character) ? 4 : 3;
                    pendingHighSurrogate = false;
                    if (char.IsLowSurrogate(character))
                    {
                        line.Append(character);
                        if (utf8Bytes > MaximumRequestBytes)
                        {
                            return new BoundedLineResult(null, true);
                        }

                        continue;
                    }
                }

                if (char.IsHighSurrogate(character))
                {
                    pendingHighSurrogate = true;
                }
                else
                {
                    utf8Bytes += character <= 0x7f ? 1 : character <= 0x7ff ? 2 : 3;
                }

                line.Append(character);
                if (utf8Bytes > MaximumRequestBytes)
                {
                    return new BoundedLineResult(null, true);
                }
            }
        }
    }
}
