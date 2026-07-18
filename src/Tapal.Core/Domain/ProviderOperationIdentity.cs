using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public static class ProviderOperationIdentity
{
    public const string HeaderName = "X-Tapal-Operation-Id";

    public static string FromQueueOperation(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(operationId.Trim()));
        return Convert.ToHexString(digest).ToLowerInvariant()[..32];
    }

    public static string ToMessageId(string operationIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationIdentity);
        var normalized = operationIdentity.Trim();
        if (normalized.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not '-' and not '_'))
        {
            throw new ArgumentException(
                "Provider operation identity contains unsupported characters.",
                nameof(operationIdentity));
        }

        return $"{normalized}@tapal.invalid";
    }
}
