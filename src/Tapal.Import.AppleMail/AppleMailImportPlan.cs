namespace Tapal.Import.AppleMail;

public static class AppleMailImportPlan
{
    public const string ImporterId = "apple-mail-import";

    public static IReadOnlyList<string> MigrationInputs { get; } =
    [
        "Mail.app accounts and configured mailbox names",
        ".emlx message files",
        "Envelope Index metadata",
        "Calendar invite MIME parts",
        "Current Tapal categorization and triage rules"
    ];
}
