namespace Tapal.Data.Store;

/// <summary>
/// Immutable, parser-side Gmail metadata evidence for one mapped local message.
/// Internal to Data and its Gmail friend assembly. This is not current-account
/// admission and does not itself authorize a SQLite write or public category.
/// </summary>
internal sealed class GmailCategoryMetadataProof
{
    private GmailCategoryMetadataProof(
        string accountId, string accountIncarnationId, string writerGeneration,
        string credentialSecretName, string mailboxEmailAddress,
        string principalIssuer, string principalSubject,
        string requestedProviderMessageId, string responseProviderMessageId,
        string localMessageId, string historyId, string? candidateCategoryId,
        bool hasExplicitLabelIds)
    {
        AccountId = accountId;
        AccountIncarnationId = accountIncarnationId;
        WriterGeneration = writerGeneration;
        CredentialSecretName = credentialSecretName;
        MailboxEmailAddress = mailboxEmailAddress;
        PrincipalIssuer = principalIssuer;
        PrincipalSubject = principalSubject;
        RequestedProviderMessageId = requestedProviderMessageId;
        ResponseProviderMessageId = responseProviderMessageId;
        LocalMessageId = localMessageId;
        HistoryId = historyId;
        CandidateCategoryId = candidateCategoryId;
        HasExplicitLabelIds = hasExplicitLabelIds;
    }

    internal string AccountId { get; }
    internal string AccountIncarnationId { get; }
    internal string WriterGeneration { get; }
    internal string CredentialSecretName { get; }
    internal string MailboxEmailAddress { get; }
    internal string PrincipalIssuer { get; }
    internal string PrincipalSubject { get; }
    internal string RequestedProviderMessageId { get; }
    internal string ResponseProviderMessageId { get; }
    internal string LocalMessageId { get; }
    internal string HistoryId { get; }
    // Null means a history-bearing Unknown observation, including absent or
    // ambiguous category labels. It never means a negative category claim.
    internal string? CandidateCategoryId { get; }
    internal bool HasExplicitLabelIds { get; }

    internal static GmailCategoryMetadataProof? TryCreate(
        string? accountId, string? accountIncarnationId, string? writerGeneration,
        string? credentialSecretName, string? mailboxEmailAddress,
        string? principalIssuer, string? principalSubject,
        string? requestedProviderMessageId, string? responseProviderMessageId,
        string? localMessageId, string? historyId, string? candidateCategoryId,
        bool hasExplicitLabelIds)
    {
        if (!Bounded(accountId, 4096) || !CanonicalGeneration(accountIncarnationId) ||
            !CanonicalGeneration(writerGeneration) ||
            !Bounded(credentialSecretName, 4096) || !Bounded(mailboxEmailAddress, 320) ||
            principalIssuer is not "https://accounts.google.com" ||
            !AsciiSubject(principalSubject) ||
            !Bounded(requestedProviderMessageId, 4096) ||
            !string.Equals(requestedProviderMessageId, responseProviderMessageId, StringComparison.Ordinal) ||
            !LowerHex(localMessageId, 64) || !CanonicalHistory(historyId) ||
            (candidateCategoryId is not null && !hasExplicitLabelIds) ||
            (candidateCategoryId is not null && candidateCategoryId is not
                ("CATEGORY_PERSONAL" or "CATEGORY_SOCIAL" or "CATEGORY_PROMOTIONS" or
                 "CATEGORY_UPDATES" or "CATEGORY_FORUMS")))
            return null;

        return new GmailCategoryMetadataProof(accountId!, accountIncarnationId!, writerGeneration!,
            credentialSecretName!, mailboxEmailAddress!, principalIssuer!, principalSubject!,
            requestedProviderMessageId!, responseProviderMessageId!, localMessageId!, historyId!,
            candidateCategoryId, hasExplicitLabelIds);
    }

    private static bool Bounded(string? value, int maximum) =>
        value is { Length: > 0 } && value.Length <= maximum &&
        !string.IsNullOrWhiteSpace(value) && value.IndexOf('\0') < 0;

    private static bool CanonicalGeneration(string? value) =>
        value is { Length: 32 } && Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty && string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static bool LowerHex(string? value, int exactLength)
    {
        if (value?.Length != exactLength) return false;
        foreach (var character in value)
            if (!((character >= '0' && character <= '9') ||
                  (character >= 'a' && character <= 'f'))) return false;
        return true;
    }

    private static bool CanonicalHistory(string? value)
    {
        if (value is not { Length: > 0 and <= 32 } || value[0] is < '1' or > '9') return false;
        foreach (var character in value)
            if (character is < '0' or > '9') return false;
        return true;
    }

    private static bool AsciiSubject(string? value)
    {
        if (value is not { Length: > 0 and <= 255 }) return false;
        foreach (var character in value)
            if (character is < '!' or > '~') return false;
        return true;
    }
}
