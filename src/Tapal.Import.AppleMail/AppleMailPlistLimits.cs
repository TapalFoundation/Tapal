namespace Tapal.Import.AppleMail;

public sealed record AppleMailPlistReadLimits(
    int MaximumSourceBytes, int MaximumXmlBytes, int MaximumXmlCharacters,
    int MaximumErrorBytes, int MaximumNodes, int MaximumDepth,
    int MaximumFieldCharacters, TimeSpan ConversionTimeout)
{
    public static AppleMailPlistReadLimits Default { get; } = new(
        8 * 1024 * 1024, 16 * 1024 * 1024, 16 * 1024 * 1024,
        64 * 1024, 200000, 64, 64 * 1024, TimeSpan.FromSeconds(10));

    public void Validate()
    {
        foreach (var limit in new[] { MaximumSourceBytes, MaximumXmlBytes, MaximumXmlCharacters,
            MaximumErrorBytes, MaximumNodes, MaximumDepth, MaximumFieldCharacters })
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(limit, Array.MaxLength);
        }
        if (MaximumDepth > 256) throw new ArgumentOutOfRangeException(nameof(MaximumDepth));
        if (MaximumFieldCharacters > MaximumXmlCharacters) throw new ArgumentOutOfRangeException(nameof(MaximumFieldCharacters));
        if (ConversionTimeout <= TimeSpan.Zero || ConversionTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(ConversionTimeout));
    }
}

public sealed record AppleMailRuleParseLimits(
    AppleMailPlistReadLimits Source, int MaximumFiles, int MaximumDictionaryEntries,
    int MaximumArrayItems, int MaximumRules, int MaximumRetainedCharacters,
    int MaximumErrors, int MaximumPathCharacters)
{
    public static AppleMailRuleParseLimits Default { get; } = new(AppleMailPlistReadLimits.Default,
        256, 1024, 10000, 10000, 32 * 1024 * 1024, 256, 32768);

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Source);
        Source.Validate();
        foreach (var limit in new[] { MaximumFiles, MaximumDictionaryEntries, MaximumArrayItems,
            MaximumRules, MaximumRetainedCharacters, MaximumErrors, MaximumPathCharacters })
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(limit, Array.MaxLength);
        }
    }
}
