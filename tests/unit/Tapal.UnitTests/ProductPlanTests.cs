using Tapal.Core.Product;
using Tapal.Core.Security;
using Tapal.Mcp;

namespace Tapal.UnitTests;

public sealed class ProductPlanTests
{
    [Fact]
    public void Product_plan_locks_avalonia_dotnet_runtime()
    {
        Assert.Equal("Tapal", TapalProductPlan.ProductName);
        Assert.Equal("Avalonia", TapalProductPlan.DesktopTechnology);
        Assert.Equal(".NET + C#", TapalProductPlan.Runtime);
        Assert.Contains(TapalProductPlan.FoundationMilestones, milestone => milestone.Phase == "Phase 10");
    }

    [Fact]
    public void Read_only_agent_policy_cannot_send_or_delete()
    {
        var policy = AgentAccessPolicy.ReadOnly("codex", "Codex");

        Assert.True(policy.Can(AgentPermission.ReadMail));
        Assert.True(policy.Can(AgentPermission.UseAi));
        Assert.False(policy.Can(AgentPermission.SendMail));
        Assert.False(policy.Can(AgentPermission.DeleteMail));
        Assert.Equal(DestructiveActionMode.Deny, policy.DestructiveActions);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("192.168.1.20", false)]
    public void Mcp_loopback_policy_rejects_network_binds(string host, bool expected)
    {
        Assert.Equal(expected, LoopbackBindingPolicy.IsAllowedHost(host));
    }
}
