// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public sealed record MessageTrustSignals(
    string AccountId,
    string AccountIncarnationId,
    string MessageId,
    string MessageIncarnationToken,
    string SenderAddress,
    long ViewGeneration,
    bool HasRemoteTrackerBlocked,
    bool HasSuspiciousLink,
    bool HasSenderAuthFailure,
    bool HasPhishingWarning,
    bool IsUnsupportedEncryptedMail,
    bool IsSafeSenderOrRemoteContentOptIn);

public sealed record MessageTrustBandView(
    bool IsExpandableBandVisible,
    bool AttachmentAndLinkProtectionRemainsActive,
    IReadOnlyList<string> RiskBadges,
    string PhishingReportDisclosure,
    string EncryptionDisclosure);

public enum TrustLinkActionKind
{
    Open = 0,
    Copy = 1,
    Cancel = 2
}

public sealed record TrustLinkActionDecision(
    bool IsAdmitted,
    TrustLinkActionKind Action,
    string? NormalizedDestinationHost,
    bool DestinationAndSenderDisclosed,
    string? RefusalReason);

/// <summary>
/// Expandable message trust band and pre-launch link Open/Copy/Cancel owner (<c>L2655</c>).
/// Enforces sender/account/row/view-generation equality and guarantees safe-sender never weakens link/attachment safety.
/// </summary>
public sealed class TapalMessageTrustBandService
{
    public MessageTrustBandView BuildTrustBand(MessageTrustSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        var badges = new List<string>();
        if (signals.HasRemoteTrackerBlocked) badges.Add("Remote images / trackers blocked");
        if (signals.HasSuspiciousLink) badges.Add("Suspicious destination link");
        if (signals.HasSenderAuthFailure) badges.Add("Sender authentication unverified");
        if (signals.HasPhishingWarning) badges.Add("Phishing warning");
        if (signals.IsUnsupportedEncryptedMail) badges.Add("Encrypted content requires provider or local key support");

        return new MessageTrustBandView(
            IsExpandableBandVisible: badges.Count > 0,
            AttachmentAndLinkProtectionRemainsActive: true,
            RiskBadges: badges,
            PhishingReportDisclosure: "Reporting spam or phishing sends this message identifier and headers to your mail provider.",
            EncryptionDisclosure: signals.IsUnsupportedEncryptedMail
                ? "S/MIME or PGP decryption is not performed locally for this message."
                : "Message envelope verified locally.");
    }

    public TrustLinkActionDecision EvaluateExternalLinkAction(
        MessageTrustSignals captured,
        MessageTrustSignals current,
        string candidateUrl,
        TrustLinkActionKind requestedAction)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(current);

        if (requestedAction == TrustLinkActionKind.Cancel)
        {
            return new(true, TrustLinkActionKind.Cancel, null, true, null);
        }

        if (!string.Equals(captured.AccountId, current.AccountId, StringComparison.Ordinal) ||
            !string.Equals(captured.AccountIncarnationId, current.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(captured.MessageId, current.MessageId, StringComparison.Ordinal) ||
            !string.Equals(captured.MessageIncarnationToken, current.MessageIncarnationToken, StringComparison.Ordinal) ||
            !string.Equals(captured.SenderAddress, current.SenderAddress, StringComparison.OrdinalIgnoreCase) ||
            captured.ViewGeneration != current.ViewGeneration)
        {
            return new(false, requestedAction, null, false, "account_row_sender_or_view_changed");
        }

        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return new(false, requestedAction, null, false, "unsupported_link_scheme");
        }

        return new(true, requestedAction, uri.IdnHost, DestinationAndSenderDisclosed: true, RefusalReason: null);
    }

    public OpenInProviderFallbackDecision EvaluateOpenInProviderFallback(
        OpenInProviderFallbackRequest request,
        OpenInProviderFallbackRequest currentSelection)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(currentSelection);

        if (!string.Equals(request.AccountId, currentSelection.AccountId, StringComparison.Ordinal) ||
            !string.Equals(request.AccountIncarnationId, currentSelection.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(request.MessageId, currentSelection.MessageId, StringComparison.Ordinal) ||
            !string.Equals(request.MessageIncarnationToken, currentSelection.MessageIncarnationToken, StringComparison.Ordinal) ||
            request.ProviderKind != currentSelection.ProviderKind ||
            request.ViewGeneration != currentSelection.ViewGeneration)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "selection_or_incarnation_changed",
                DisclosureSummary: "Open in provider held: message selection or account incarnation changed.");
        }

        if (!request.IsUnsupportedEncryptedMail)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: false,
                RefusalReason: "not_unsupported_encrypted_mail",
                DisclosureSummary: "Open in provider fallback applies only to unsupported S/MIME or OpenPGP encrypted messages.");
        }

        if (!request.UserExplicitlyConfirmed || string.IsNullOrWhiteSpace(request.ProviderMessageId))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: string.IsNullOrWhiteSpace(request.ProviderMessageId)
                    ? "missing_provider_message_identity"
                    : "explicit_confirmation_required",
                DisclosureSummary: "S/MIME and OpenPGP content cannot be decrypted locally in Tapal. Confirm opening this message in your certified webmail provider.");
        }

        var encodedId = Uri.EscapeDataString(request.ProviderMessageId.Trim());
        Uri? certifiedUri = request.ProviderKind switch
        {
            Tapal.Core.Domain.MailProviderKind.Gmail =>
                new Uri($"https://mail.google.com/mail/u/0/#all/{encodedId}", UriKind.Absolute),
            Tapal.Core.Domain.MailProviderKind.MicrosoftGraph =>
                new Uri($"https://outlook.office.com/mail/deeplink/read/{encodedId}", UriKind.Absolute),
            _ => null
        };

        if (certifiedUri is null ||
            certifiedUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(certifiedUri.UserInfo) ||
            ContainsForbiddenAuthToken(certifiedUri.AbsoluteUri))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "no_certified_provider_web_route",
                DisclosureSummary: $"No certified token-free webmail fallback exists for {request.ProviderKind}; inspect encrypted S/MIME or OpenPGP mail directly in a supported client.");
        }

        return new(
            IsAdmitted: true,
            DestinationHost: certifiedUri.IdnHost,
            DestinationUri: certifiedUri.AbsoluteUri,
            DisclosesUnsupportedLocalState: true,
            RefusalReason: null,
            DisclosureSummary: $"Tapal cannot decrypt S/MIME/PGP locally. Opening message for {request.AccountEmail} in {certifiedUri.IdnHost} (no credentials included).");
    }

    private const string BusinessOutlookWebLinkPrefix = "https://outlook.office365.com/owa/?";

    /// <summary>
    /// Full Graph "Open in provider" binding (<c>L2736</c> / <c>CP-007</c>): requires a trusted
    /// no-redirect/no-cookie HTTP 200 Graph <c>webLink</c> observation matching the exact provider
    /// message ID (no ItemID equivalence relaxation), bound tenant+principal ownership (excluding personal
    /// consumer links), verified unsupported encrypted MIME packaging, and confirmation-time selection equality.
    /// </summary>
    public OpenInProviderFallbackDecision EvaluateObservedGraphOpenInProviderFallback(
        GraphOpenInProviderBindingRequest initialSnapshot,
        GraphOpenInProviderBindingRequest confirmationSnapshot)
    {
        ArgumentNullException.ThrowIfNull(initialSnapshot);
        ArgumentNullException.ThrowIfNull(confirmationSnapshot);

        if (!string.Equals(initialSnapshot.AccountId, confirmationSnapshot.AccountId, StringComparison.Ordinal) ||
            !string.Equals(initialSnapshot.AccountIncarnationId, confirmationSnapshot.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(initialSnapshot.TenantId, confirmationSnapshot.TenantId, StringComparison.Ordinal) ||
            !string.Equals(initialSnapshot.PrincipalObjectId, confirmationSnapshot.PrincipalObjectId, StringComparison.Ordinal) ||
            !string.Equals(initialSnapshot.MessageId, confirmationSnapshot.MessageId, StringComparison.Ordinal) ||
            !string.Equals(initialSnapshot.MessageIncarnationToken, confirmationSnapshot.MessageIncarnationToken, StringComparison.Ordinal) ||
            !string.Equals(initialSnapshot.ProviderMessageId, confirmationSnapshot.ProviderMessageId, StringComparison.Ordinal) ||
            initialSnapshot.ViewGeneration != confirmationSnapshot.ViewGeneration ||
            initialSnapshot.IsPersonalConsumerAccount != confirmationSnapshot.IsPersonalConsumerAccount)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "graph_selection_or_principal_changed",
                DisclosureSummary: "Open in provider held: account, tenant principal, selected message, or view changed before confirmation.");
        }

        if (confirmationSnapshot.IsPersonalConsumerAccount)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "personal_consumer_graph_web_route_held",
                DisclosureSummary: "Personal consumer Graph web links remain held until an explicitly certified consumer route exists.");
        }

        if (string.IsNullOrWhiteSpace(confirmationSnapshot.AccountId) ||
            string.IsNullOrWhiteSpace(confirmationSnapshot.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(confirmationSnapshot.TenantId) ||
            string.IsNullOrWhiteSpace(confirmationSnapshot.PrincipalObjectId) ||
            string.IsNullOrWhiteSpace(confirmationSnapshot.ProviderMessageId))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "missing_bound_graph_principal_or_message_id",
                DisclosureSummary: "Open in provider held: verified Microsoft tenant/principal identity or provider message ID is missing.");
        }

        if (!confirmationSnapshot.IsUnsupportedEncryptedMimeObserved ||
            string.IsNullOrWhiteSpace(confirmationSnapshot.ObservedMimePackagingKind))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: false,
                RefusalReason: "mime_security_observation_not_unsupported_encrypted",
                DisclosureSummary: "Open in provider requires a freshly verified unsupported S/MIME or OpenPGP MIME observation.");
        }

        if (!confirmationSnapshot.UserExplicitlyConfirmed)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "explicit_confirmation_required",
                DisclosureSummary: $"S/MIME or OpenPGP packaging ({confirmationSnapshot.ObservedMimePackagingKind}) cannot be decrypted locally. Confirm opening in Outlook on the web.");
        }

        var route = confirmationSnapshot.ObservedWebRoute;
        if (route is null ||
            !route.ObservedFromHttp200 ||
            !route.UsesTrustedNoRedirectNoCookieTransport ||
            !string.Equals(route.ProviderMessageId, confirmationSnapshot.ProviderMessageId, StringComparison.Ordinal))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "unverified_or_untrusted_graph_web_route",
                DisclosureSummary: "Open in provider held: Graph webLink was not observed via HTTP 200 on the trusted no-redirect/no-cookie transport.");
        }

        if (!IsStrictBusinessOutlookWebLink(route.WebLink, confirmationSnapshot.ProviderMessageId) ||
            !Uri.TryCreate(route.WebLink, UriKind.Absolute, out var validatedUri))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "graph_weblink_itemid_or_host_not_admitted",
                DisclosureSummary: "Open in provider held: Graph returned webLink host or ItemID did not strictly match the selected business Outlook message.");
        }

        return new(
            IsAdmitted: true,
            DestinationHost: validatedUri.IdnHost,
            DestinationUri: validatedUri.AbsoluteUri,
            DisclosesUnsupportedLocalState: true,
            RefusalReason: null,
            DisclosureSummary: $"Tapal cannot decrypt {confirmationSnapshot.ObservedMimePackagingKind} locally. Opening verified business Graph message for {confirmationSnapshot.AccountEmail} in {validatedUri.IdnHost} (no credentials included).");
    }

    internal static bool IsStrictBusinessOutlookWebLink(string? value, string providerMessageId)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 ||
            !value.StartsWith(BusinessOutlookWebLinkPrefix, StringComparison.Ordinal) ||
            value.Any(static ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch == '\\' || ch == '#') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.IdnHost, "outlook.office365.com", StringComparison.Ordinal) ||
            uri.Port != 443 || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 ||
            !string.Equals(uri.AbsolutePath, "/owa/", StringComparison.Ordinal) ||
            ContainsForbiddenAuthToken(value))
        {
            return false;
        }

        var itemIdSeen = false;
        var exvsurlSeen = false;
        var viewmodelSeen = false;
        var ispopoutSeen = false;
        var query = value[BusinessOutlookWebLinkPrefix.Length..];
        foreach (var field in query.Split('&'))
        {
            var equals = field.IndexOf('=');
            if (equals <= 0 || equals == field.Length - 1) return false;
            var name = field[..equals];
            var encoded = field[(equals + 1)..];
            switch (name)
            {
                case "ItemID" when !itemIdSeen:
                    if (!string.Equals(Uri.UnescapeDataString(encoded), providerMessageId, StringComparison.Ordinal))
                        return false;
                    itemIdSeen = true;
                    break;
                case "exvsurl" when !exvsurlSeen:
                    if (encoded != "1") return false;
                    exvsurlSeen = true;
                    break;
                case "viewmodel" when !viewmodelSeen:
                    if (encoded != "ReadMessageItem") return false;
                    viewmodelSeen = true;
                    break;
                case "ispopout" when !ispopoutSeen:
                    if (encoded is not ("0" or "1")) return false;
                    ispopoutSeen = true;
                    break;
                default:
                    return false;
            }
        }

        return itemIdSeen && exvsurlSeen && viewmodelSeen;
    }

    private static bool ContainsForbiddenAuthToken(string url) =>
        url.Contains("access_token=", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("id_token=", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("refresh_token=", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("client_secret=", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("bearer", StringComparison.OrdinalIgnoreCase);
}

public sealed record GraphObservedWebRouteEvidence(
    string ProviderMessageId,
    string WebLink,
    bool ObservedFromHttp200,
    bool UsesTrustedNoRedirectNoCookieTransport);

public sealed record GraphOpenInProviderBindingRequest(
    string AccountId,
    string AccountIncarnationId,
    string AccountEmail,
    string TenantId,
    string PrincipalObjectId,
    bool IsPersonalConsumerAccount,
    string MessageId,
    string MessageIncarnationToken,
    string ProviderMessageId,
    bool IsUnsupportedEncryptedMimeObserved,
    string ObservedMimePackagingKind,
    GraphObservedWebRouteEvidence? ObservedWebRoute,
    bool UserExplicitlyConfirmed,
    long ViewGeneration);

public sealed record OpenInProviderFallbackRequest(
    string AccountId,
    string AccountIncarnationId,
    string AccountEmail,
    Tapal.Core.Domain.MailProviderKind ProviderKind,
    string MessageId,
    string MessageIncarnationToken,
    string? ProviderMessageId,
    bool IsUnsupportedEncryptedMail,
    bool UserExplicitlyConfirmed,
    long ViewGeneration);

public sealed record OpenInProviderFallbackDecision(
    bool IsAdmitted,
    string? DestinationHost,
    string? DestinationUri,
    bool DisclosesUnsupportedLocalState,
    string? RefusalReason,
    string DisclosureSummary);
