using Tapal.Mcp;

namespace Tapal.ContractTests;

public sealed class McpCompatibilityCatalogTests
{
    [Fact]
    public void Catalog_preserves_the_legacy_27_tool_contract_and_adds_pim_and_ai_tools()
    {
        Assert.Equal(27, McpToolCatalog.LegacyCompatibilityToolCount);
        Assert.True(McpToolCatalog.Tools.Count >= McpToolCatalog.LegacyCompatibilityToolCount);
        Assert.True(McpToolCatalog.ExtensionToolCount > 0);

        var names = McpToolCatalog.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("mail_accounts", names);
        Assert.Contains("mail_compose", names);
        Assert.Contains("mail_calendar_respond", names);
        Assert.Contains("calendar_delete_event", names);
        Assert.Contains("contact_search", names);
        Assert.Contains("contact_card", names);
        Assert.Contains("ai_overview", names);
        Assert.Contains("ai_workflow", names);
    }

    [Fact]
    public void Destructive_tools_are_explicitly_marked()
    {
        var destructive = McpToolCatalog.Tools
            .Where(tool => tool.Destructive)
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("mail_move", destructive);
        Assert.Contains("mail_trash", destructive);
        Assert.Contains("mail_bulk_delete", destructive);
        Assert.DoesNotContain("mail_read", destructive);
    }
}
