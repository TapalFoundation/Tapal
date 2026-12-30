namespace Tapal.Platform;

/// <summary>Canonical Windows target identifiers and the transaction-owned namespace.</summary>
internal static class WindowsCredentialTargetPolicy
{
    internal const string RegistryTargetPrefix = "Tapal/tapal.mcp.registry.v2/";

    internal static void RequireOrdinaryTarget(string target)
    {
        // Check the COMPLETE native target, not just account name or service. A
        // different service/name slash split can otherwise address the same item.
        for (var index = 0; index < RegistryTargetPrefix.Length; index++)
        {
            if (index == target.Length) return;
            var character = target[index];
            // Once an ASCII mismatch proves the namespace distinct, the remaining
            // identifier may contain Unicode (including restored account IDs).
            // Before that, reject ambiguous Unicode instead of guessing native
            // equivalence with the reserved ASCII prefix. Never remap a name.
            if (character > 0x7f)
                throw new ArgumentException("The credential target cannot be distinguished from the reserved helper namespace.", "name");
            if (AsciiUpper(character) != AsciiUpper(RegistryTargetPrefix[index])) return;
        }
        throw new InvalidOperationException("Helper registry credentials require transaction-owned access.");
    }

    internal static string RegistryTarget(Guid targetGeneration)
    {
        if (targetGeneration == Guid.Empty)
            throw new InvalidOperationException("A helper registry target generation is required.");
        return RegistryTargetPrefix + targetGeneration.ToString("N");
    }

    private static char AsciiUpper(char character) =>
        character is >= 'a' and <= 'z' ? (char)(character - ('a' - 'A')) : character;
}
