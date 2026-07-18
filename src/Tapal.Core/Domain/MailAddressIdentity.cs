using System.Net.Mail;

namespace Tapal.Core.Domain;

public static class MailAddressIdentity
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (MailAddress.TryCreate(trimmed, out var address) && address.Address.Contains('@', StringComparison.Ordinal))
        {
            return address.Address.Trim().ToLowerInvariant();
        }

        var start = trimmed.LastIndexOf('<');
        var end = trimmed.IndexOf('>', Math.Max(0, start + 1));
        if (start >= 0 && end > start)
        {
            trimmed = trimmed[(start + 1)..end].Trim();
        }

        return trimmed.Contains('@', StringComparison.Ordinal)
            ? trimmed.ToLowerInvariant()
            : string.Empty;
    }
}
