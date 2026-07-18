using System.Net;

namespace Tapal.Mcp;

public static class LoopbackBindingPolicy
{
    public static bool IsAllowedHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim().Trim('[', ']');
        if (IPAddress.TryParse(trimmed, out var address))
        {
            return IPAddress.IsLoopback(address);
        }

        return string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase);
    }
}
