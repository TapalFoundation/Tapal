using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

/// <summary>Resource policy for INI parsing and shallow profile discovery.</summary>
public sealed record ThunderbirdProfileDetectionLimits(
    LocalSourceTextLimits Input,
    int MaximumSections,
    int MaximumKeysPerSection,
    int MaximumProfiles,
    int MaximumExaminedEntries,
    int MaximumAddressBookFilesPerProfile,
    int MaximumPathCharacters,
    int MaximumFieldCharacters,
    int MaximumDiagnostics)
{
    public static ThunderbirdProfileDetectionLimits Default { get; } = new(
        new LocalSourceTextLimits(1024 * 1024, 1024 * 1024, 16384, 16384),
        1024, 64, 1024, 100000, 512, 32768, 16384, 256);

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Input);
        Input.Validate();
        foreach (var value in new[] { MaximumSections, MaximumKeysPerSection, MaximumProfiles,
            MaximumExaminedEntries, MaximumAddressBookFilesPerProfile, MaximumPathCharacters,
            MaximumFieldCharacters, MaximumDiagnostics })
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Array.MaxLength);
        }
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumFieldCharacters, Input.MaximumCharacters);
    }
}

/// <summary>Diagnostics may contain private source paths; not default notifications.</summary>
public sealed record ThunderbirdProfileDetectionResult(
    IReadOnlyList<ThunderbirdProfile> Profiles,
    IReadOnlyList<string> Diagnostics,
    bool IsComplete,
    int ReviewCount);
