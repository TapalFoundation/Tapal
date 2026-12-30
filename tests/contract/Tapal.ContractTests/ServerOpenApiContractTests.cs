using System.Text.Json;

namespace Tapal.ContractTests;

public sealed class ServerOpenApiContractTests
{
    [Fact]
    public void Promoted_server_contract_exposes_only_the_documented_api_surface()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(ContractPath()));
        var root = document.RootElement;
        var paths = root.GetProperty("paths");

        Assert.Equal("3.1.1", root.GetProperty("openapi").GetString());
        Assert.Equal(
            [
                "/api/v1/assistant/text-transform",
                "/api/v1/assistant/text-transform/capabilities",
                "/api/version",
            ],
            paths.EnumerateObject().Select(path => path.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.True(paths.GetProperty("/api/version").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/v1/assistant/text-transform/capabilities").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/v1/assistant/text-transform").TryGetProperty("post", out _));
    }

    [Fact]
    public void Promoted_server_contract_contains_no_workspace_paths_or_secrets()
    {
        var contract = File.ReadAllText(ContractPath());

        Assert.DoesNotContain("/Users/", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("client_secret", contract, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", contract, StringComparison.OrdinalIgnoreCase);
    }

    private static string ContractPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "contracts", "tapal-server.openapi.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("Could not locate the promoted Tapal Server OpenAPI contract.");
    }
}
