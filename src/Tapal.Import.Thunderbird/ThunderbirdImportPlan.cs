namespace Tapal.Import.Thunderbird;

public static class ThunderbirdImportPlan
{
    public const string ImporterId = "thunderbird-import";

    public static IReadOnlyList<string> MigrationInputs { get; } =
    [
        "Thunderbird profile discovery",
        "Configured accounts and identities",
        "Local folder/message stores",
        "Address books where available"
    ];
}
