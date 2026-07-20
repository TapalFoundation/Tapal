using System.Text.Json;

namespace Tapal.Mcp;

public sealed class McpStdioServer
{
    private readonly IMcpClientRegistry clientRegistry;
    private readonly McpJsonRpcEndpoint endpoint;

    public McpStdioServer(
        IMcpClientRegistry clientRegistry,
        McpJsonRpcEndpoint endpoint)
    {
        this.clientRegistry = clientRegistry;
        this.endpoint = endpoint;
    }

    public async Task<int> RunAsync(
        TextReader input,
        TextWriter output,
        string? token,
        CancellationToken cancellationToken)
    {
        var client = await clientRegistry.AuthenticateAsync(token, cancellationToken);
        if (client is null)
        {
            await Console.Error.WriteLineAsync("Tapal MCP token is missing, invalid, or revoked.");
            return 2;
        }

        string? line;
        while ((line = await input.ReadLineAsync(cancellationToken)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var response = await endpoint.HandleAsync(document.RootElement, token, cancellationToken);
                if (response is not null)
                {
                    await output.WriteLineAsync(endpoint.Serialize(response));
                    await output.FlushAsync();
                }
            }
            catch (JsonException exception)
            {
                await output.WriteLineAsync(endpoint.Serialize(McpJson.Object(
                    ("jsonrpc", "2.0"),
                    ("id", null),
                    ("error", McpJson.Object(
                        ("code", -32700),
                        ("message", exception.Message))))));
                await output.FlushAsync();
            }
        }

        return 0;
    }
}
