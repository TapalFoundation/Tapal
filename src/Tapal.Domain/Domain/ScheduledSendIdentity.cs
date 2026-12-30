namespace Tapal.Core.Domain;

/// <summary>
/// The bounded identity accepted for a newly issued scheduled-send row token.
/// Historical recovery markers retain their original identities for review.
/// </summary>
public static class ScheduledSendIdentity
{
    public static bool IsCanonicalId(string? id)
    {
        if (id is null || id.Length != 37 || !id.StartsWith("send-", StringComparison.Ordinal))
            return false;

        var hasNonzeroDigit = false;
        for (var index = 5; index < id.Length; index++)
        {
            var character = id[index];
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
            hasNonzeroDigit |= character != '0';
        }
        return hasNonzeroDigit;
    }
}
