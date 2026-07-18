using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.Data.Store;
using Tapal.Mcp;

namespace Tapal.Bootstrap;

public static class TapalRuntime
{
    public static async Task<int> RunMcpStdioAsync(
        string? rootDirectory,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        await using var services = AppCompositionRoot.Build(rootDirectory);
        var store = services.GetRequiredService<ILocalMailStore>();
        await store.InitializeAsync(cancellationToken);

        var server = services.GetRequiredService<McpSdkStdioServer>();
        return await server.RunAsync(accessToken, cancellationToken);
    }
}
