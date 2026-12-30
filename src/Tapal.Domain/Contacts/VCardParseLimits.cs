namespace Tapal.Core.Contacts;

/// <summary>Direct-file projection policy, not vCard format maxima.</summary>
public sealed record VCardParseLimits(
    int MaximumInputCharacters, int MaximumPhysicalLines, int MaximumLogicalLineCharacters,
    int MaximumCards, int MaximumPropertiesPerCard, int MaximumParametersPerProperty,
    int MaximumEmailsPerCard, int MaximumFieldCharacters, int MaximumPhotoUriCharacters,
    int MaximumProjectedCharacters, long MaximumWorkUnits)
{
    public static VCardParseLimits LocalFileDefault { get; } = new(
        16 * 1024 * 1024, 100_000, 1024 * 1024, 10_000, 256, 32,
        64, 64 * 1024, 1024 * 1024, 16 * 1024 * 1024, 256L * 1024 * 1024);

    public void Validate()
    {
        foreach (var value in new[] { MaximumInputCharacters, MaximumPhysicalLines, MaximumLogicalLineCharacters,
                     MaximumCards, MaximumPropertiesPerCard, MaximumParametersPerProperty, MaximumEmailsPerCard,
                     MaximumFieldCharacters, MaximumPhotoUriCharacters, MaximumProjectedCharacters })
            if (value <= 0 || value > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(VCardParseLimits));
        if (MaximumLogicalLineCharacters > MaximumInputCharacters ||
            MaximumFieldCharacters > MaximumProjectedCharacters || MaximumPhotoUriCharacters > MaximumProjectedCharacters ||
            MaximumWorkUnits <= 0) throw new ArgumentOutOfRangeException(nameof(VCardParseLimits));
    }
}

public enum VCardParseFailureReason { InvalidStructure, UnsupportedFeature, LimitExceeded }

/// <summary>Whole-file hold; no accepted contact prefix is returned.</summary>
public sealed class VCardParseException(VCardParseFailureReason reason, string message) : FormatException(message)
{
    public VCardParseFailureReason Reason { get; } = reason;
}
