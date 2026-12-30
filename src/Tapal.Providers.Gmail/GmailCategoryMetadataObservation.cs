using System.Runtime.CompilerServices;

namespace Tapal.Providers.Gmail;

/// <summary>
/// An observation from one exact bearer-requested users/me/messages.get
/// response. The request scope is copied from caller settings, not itself a
/// credential attestation. The selected writer compares it with retained
/// current-account admission before storing a category.
/// </summary>
internal sealed class GmailCategoryMetadataObservation
{
    private const int MaximumHistoryDigits = 32;
    private const int MaximumLabelCount = 4096;
    private const int MaximumLabelCharacters = 4096;

    private GmailCategoryMetadataObservation(bool hasExplicitLabelIds, string? historyId,
        GmailCategoryRequestScope? requestScope, string? responseProviderMessageId,
        string? candidateCategoryId)
    {
        HasExplicitLabelIds = hasExplicitLabelIds;
        HistoryId = historyId;
        RequestScope = requestScope;
        ResponseProviderMessageId = responseProviderMessageId;
        CandidateCategoryId = candidateCategoryId;
    }

    internal bool HasExplicitLabelIds { get; }
    internal string? HistoryId { get; }
    internal GmailCategoryRequestScope? RequestScope { get; }
    internal string? ResponseProviderMessageId { get; }
    // This is a source candidate only. It grants no store or UI category claim.
    internal string? CandidateCategoryId { get; }

    internal static GmailCategoryMetadataObservation Capture(
        GmailAccountSettings? settings, string requestedMessageId, string? responseMessageId,
        string? historyId, IReadOnlyList<string>? labelIds)
    {
        var boundedHistory = CanonicalHistoryId(historyId);
        var scope = GmailCategoryRequestScope.TryCapture(settings, requestedMessageId, responseMessageId);
        var category = scope is not null && boundedHistory is not null
            ? SingleSystemCategory(labelIds) : null;
        return new(labelIds is not null, boundedHistory, scope, responseMessageId, category);
    }

    private static string? CanonicalHistoryId(string? value)
    {
        if (value is not { Length: > 0 and <= MaximumHistoryDigits } ||
            value[0] is < '1' or > '9') return null;
        foreach (var character in value)
            if (character is < '0' or > '9') return null;
        return value;
    }

    private static string? SingleSystemCategory(IReadOnlyList<string>? labels)
    {
        if (labels is null || labels.Count > MaximumLabelCount) return null;
        string? found = null;
        foreach (var label in labels)
        {
            if (label is null || label.Length > MaximumLabelCharacters) return null;
            if (!label.StartsWith("CATEGORY_", StringComparison.OrdinalIgnoreCase)) continue;
            if (label is not ("CATEGORY_PERSONAL" or "CATEGORY_SOCIAL" or
                "CATEGORY_PROMOTIONS" or "CATEGORY_UPDATES" or "CATEGORY_FORUMS") ||
                found is not null) return null;
            found = label;
        }
        return found;
    }
}

/// <summary>Caller-supplied scope of the HTTP request, not proof that its token
/// still belongs to this account. Ingestion re-admits that owner.</summary>
internal sealed record GmailCategoryRequestScope(
    string AccountId, string AccountIncarnationId, string WriterGeneration,
    string CredentialSecretName, string EmailAddress, string PrincipalIssuer,
    string PrincipalSubject, string ProviderMessageId)
{
    internal static GmailCategoryRequestScope? TryCapture(
        GmailAccountSettings? settings, string requestedMessageId, string? responseMessageId)
    {
        if (settings?.GooglePrincipal is not { IsValid: true } principal ||
            !Bounded(settings.AccountId, 4096) || !Bounded(settings.WriterGeneration, 256) ||
            !Bounded(settings.CredentialSecretName, 4096) ||
            !Bounded(settings.EmailAddress, 320) ||
            !Bounded(requestedMessageId, 4096) ||
            !string.Equals(requestedMessageId, responseMessageId, StringComparison.Ordinal) ||
            !Guid.TryParseExact(settings.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            !string.Equals(incarnation.ToString("N"), settings.AccountIncarnationId, StringComparison.Ordinal))
            return null;
        return new(settings.AccountId, settings.AccountIncarnationId!, settings.WriterGeneration!,
            settings.CredentialSecretName, settings.EmailAddress, principal.Issuer,
            principal.Subject, requestedMessageId);
    }

    private static bool Bounded(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum;
}

/// <summary>Weakly associate only the exact HTTP-produced record with its
/// observation. Public construction and with-copies do not inherit authority.</summary>
internal static class GmailCategoryMetadataObservations
{
    private static readonly ConditionalWeakTable<GmailMessageSummary, GmailCategoryMetadataObservation> BySummary = new();

    internal static void Attach(GmailMessageSummary summary, GmailCategoryMetadataObservation observation) =>
        BySummary.Add(summary, observation);

    internal static GmailCategoryMetadataObservation? ForExactSummary(GmailMessageSummary summary) =>
        BySummary.TryGetValue(summary, out var observation) ? observation : null;
}
