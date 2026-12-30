namespace Tapal.Import.AppleMail;

public static class AppleMailImportPlan
{
    public const string ImporterId = "apple-mail-import";

    // This list describes importer inputs, not Mail.app capabilities or layout hints.
    public static IReadOnlyList<string> MigrationInputs { get; } =
    [
        ".emlx message files under the selected Mail library",
        "Lexical mailbox paths from the selected library",
        "Supported local rules from SyncedRules.plist",
        "Local signatures from .mailsignature files"
    ];
}
