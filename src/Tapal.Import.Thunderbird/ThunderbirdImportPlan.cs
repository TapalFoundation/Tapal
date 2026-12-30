namespace Tapal.Import.Thunderbird;

public static class ThunderbirdImportPlan
{
    public const string ImporterId = "thunderbird-import";

    // Account identities and credentials are not migrated by this importer.
    public static IReadOnlyList<string> MigrationInputs { get; } =
    [
        "Selected Thunderbird profile",
        "Local mbox and maildir-style message stores",
        "Supported address-book files",
        "Supported local filters from msgFilterRules.dat"
    ];
}
