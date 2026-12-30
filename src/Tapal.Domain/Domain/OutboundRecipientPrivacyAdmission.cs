namespace Tapal.Core.Domain;

/// <summary>
/// Provider-aware hold shared by UI and MCP admission. Local editor recovery
/// may retain a Bcc draft, but no new send or provider draft is acknowledged
/// while Gmail delivered-recipient privacy remains unverified.
/// </summary>
public static class OutboundRecipientPrivacyAdmission
{
    public const string GmailBccHoldMessage =
        "Gmail Bcc send and provider draft are held until recipient-view privacy is verified. Keep the original message for review; no new send or draft operation was queued.";

    public const string ProviderUnverifiedBccHoldMessage =
        "The sending provider could not be verified for this Bcc message. Keep the original content for review; no new operation was queued.";

    public static bool IsBccHeld(MailProviderKind? providerKind, string? bccInput) =>
        !string.IsNullOrWhiteSpace(bccInput) && providerKind is null or MailProviderKind.Gmail;

    public static bool IsBccHeld(MailProviderKind? providerKind, IReadOnlyList<string>? bcc) =>
        bcc is { Count: > 0 } && providerKind is null or MailProviderKind.Gmail;

    public static string HoldMessage(MailProviderKind? providerKind) =>
        providerKind == MailProviderKind.Gmail ? GmailBccHoldMessage : ProviderUnverifiedBccHoldMessage;
}
