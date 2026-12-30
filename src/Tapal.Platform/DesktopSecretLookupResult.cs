using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("Tapal.UnitTests")]

namespace Tapal.Platform;

// The native adapter transfers ownership of the copied secret bytes to this result.
internal readonly record struct DesktopSecretLookupResult(int Status, byte[]? Secret)
{
    internal string? Decode(int notFoundStatus, Encoding encoding, string store, string statusName)
    {
        try
        {
            if (Status == notFoundStatus)
            {
                return null;
            }

            if (Status != 0 || Secret is null)
            {
                throw new InvalidOperationException(
                    $"Could not read secret from {store}. {statusName}: {Status}.");
            }

            return encoding.GetString(Secret);
        }
        finally
        {
            if (Secret is not null)
            {
                CryptographicOperations.ZeroMemory(Secret);
            }
        }
    }
}
