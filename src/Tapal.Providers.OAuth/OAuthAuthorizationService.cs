using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;

namespace Tapal.Providers.OAuth;

public sealed class OAuthAuthorizationService : IOAuthAuthorizationService
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient httpClient;
    private readonly IOAuthProviderRegistrationSource registrationSource;
    private readonly IOAuthBrowserLauncher browserLauncher;
    private readonly IOAuthLoopbackReceiver loopbackReceiver;
    private readonly OAuthAccessTokenProvider credentialStore;

    public OAuthAuthorizationService(
        HttpClient httpClient,
        IOAuthProviderRegistrationSource registrationSource,
        IOAuthBrowserLauncher browserLauncher,
        IOAuthLoopbackReceiver loopbackReceiver,
        OAuthAccessTokenProvider credentialStore)
    {
        this.httpClient = httpClient;
        this.registrationSource = registrationSource;
        this.browserLauncher = browserLauncher;
        this.loopbackReceiver = loopbackReceiver;
        this.credentialStore = credentialStore;
    }

    public async Task<OAuthAuthorizationResult> AuthorizeAsync(
        OAuthAuthorizationRequest request,
        CancellationToken cancellationToken)
    {
        if (MobileOAuthAdmission.IsUnavailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(MobileOAuthAdmission.UnavailableMessage, noLocalCredentialWritten: true);
        }

        var validationError = Validate(request, out var registration, out var scopes);
        if (validationError is not null)
        {
            return Failure(validationError, noLocalCredentialWritten: true);
        }

        var state = RandomBase64Url(32);
        var nonce = request.ProviderId == "microsoft-graph" ? RandomBase64Url(32) : null;
        var codeVerifier = RandomBase64Url(64);
        var codeChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var timeout = request.Timeout ?? DefaultTimeout;
        timeout = timeout < MinimumTimeout
            ? MinimumTimeout
            : timeout > MaximumTimeout
                ? MaximumTimeout
                : timeout;

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        var exchangeStarted = false;
        try
        {
            await using var callbackSession = await loopbackReceiver.StartAsync(timeoutSource.Token);
            var authorizationUri = BuildAuthorizationUri(
                registration!,
                request.EmailAddress.Trim(),
                scopes,
                callbackSession.RedirectUri,
                state,
                codeChallenge,
                nonce);
            await browserLauncher.OpenAsync(authorizationUri, timeoutSource.Token);
            var callback = callbackSession is IOAuthStateBoundLoopbackSession stateBound
                ? await stateBound.WaitForStateBoundCallbackAsync(state, timeoutSource.Token)
                : await callbackSession.WaitForCallbackAsync(timeoutSource.Token);
            if (!FixedTimeEquals(state, callback.State))
            {
                return Failure("Secure sign-in returned an invalid state value. No account was connected.", noLocalCredentialWritten: true);
            }

            if (!string.IsNullOrWhiteSpace(callback.Error))
            {
                return Failure(SafeAuthorizationError(registration!, callback.Error), noLocalCredentialWritten: true);
            }

            if (string.IsNullOrWhiteSpace(callback.Code))
            {
                return Failure("Secure sign-in did not return an authorization code. No account was connected.", noLocalCredentialWritten: true);
            }

            MicrosoftOAuthPrincipal? microsoftPrincipal = null;
            exchangeStarted = true;
            var token = await credentialStore.ExchangeAndStoreCredentialAsync(
                registration!,
                request.CredentialSecretName,
                scopes,
                async exchangeCancellation =>
                {
                    var issued = await ExchangeCodeAsync(
                        registration!, callback.Code, codeVerifier,
                        callbackSession.RedirectUri, exchangeCancellation);
                    microsoftPrincipal = nonce is null ? null : ReadMicrosoftPrincipal(
                        issued.IdToken, registration!.ClientId, nonce);
                    return issued;
                },
                timeoutSource.Token);
            var grantedScopes = ParseScopes(token.Scope, scopes);
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(token.ExpiresIn ?? 3600, 60, 86_400));
            return new OAuthAuthorizationResult(
                true,
                request.CredentialSecretName,
                OAuthAccessTokenProvider.RefreshSecretName(request.CredentialSecretName),
                expiresAt,
                null,
                grantedScopes,
                microsoftPrincipal);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure("Secure sign-in timed out. Review the account state before retrying.", noLocalCredentialWritten: !exchangeStarted);
        }
        catch (OAuthReconnectRequiredException)
        {
            return Failure($"{registration!.DisplayName} sign-in needs renewal. Review the account before retrying.", noLocalCredentialWritten: !exchangeStarted);
        }
        catch (OAuthConfigurationException)
        {
            return Failure($"{registration!.DisplayName} sign-in configuration needs attention. Review the account before retrying.", noLocalCredentialWritten: !exchangeStarted);
        }
        catch (HttpRequestException)
        {
            return Failure($"{registration!.DisplayName} sign-in could not reach the provider. Check the connection and try again.", noLocalCredentialWritten: !exchangeStarted);
        }
        catch (InvalidOperationException)
        {
            return Failure(SafeOperationalMessage(registration!), noLocalCredentialWritten: !exchangeStarted);
        }
    }

    private async Task<OAuthTokenEndpointResponse> ExchangeCodeAsync(
        OAuthProviderRegistration registration,
        string code,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        if (!OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(registration.TokenEndpoint, out var endpointRefusal))
        {
            throw new OAuthConfigurationException(
                $"Token endpoint for provider '{registration.ProviderId}' was rejected: {endpointRefusal}.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, registration.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = registration.ClientId,
                ["code"] = code,
                ["code_verifier"] = codeVerifier,
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = redirectUri.AbsoluteUri
            })
        };
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
            (int)response.StatusCode >= 500 ||
            !OAuthProtocolCustodyPolicy.IsNonRedirectingResponse(response, out _))
        {
            throw OAuthAccessTokenProvider.TokenFailure(registration, response.StatusCode);
        }

        var token = await OAuthAccessTokenProvider.ReadTokenResponseAsync(response, cancellationToken);
        if (!response.IsSuccessStatusCode || !string.IsNullOrWhiteSpace(token.Error))
        {
            throw OAuthAccessTokenProvider.TokenFailure(registration, token, response.StatusCode);
        }

        return token;
    }

    private string? Validate(
        OAuthAuthorizationRequest request,
        out OAuthProviderRegistration? registration,
        out IReadOnlyList<string> scopes)
    {
        registration = null;
        scopes = [];
        if (!registrationSource.TryGetRegistration(request.ProviderId, out registration))
        {
            return "Secure sign-in is not configured for this provider in the current build.";
        }
        var resolvedRegistration = registration;

        if (string.IsNullOrWhiteSpace(request.EmailAddress) ||
            !request.EmailAddress.Contains('@', StringComparison.Ordinal))
        {
            return "Enter a valid email address before secure sign-in.";
        }

        if (string.IsNullOrWhiteSpace(request.CredentialSecretName) ||
            request.CredentialSecretName.Length > 512 ||
            request.CredentialSecretName.Any(char.IsControl))
        {
            return "Tapal could not prepare secure local credential storage for this account.";
        }

        scopes = request.Scopes
            .Where(scope => !string.IsNullOrWhiteSpace(scope))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (scopes.Count == 0 || scopes.Any(scope => !resolvedRegistration.AllowedScopes.Contains(scope)))
        {
            return $"Tapal blocked an unexpected {resolvedRegistration.DisplayName} permission request.";
        }

        return null;
    }

    private static Uri BuildAuthorizationUri(
        OAuthProviderRegistration registration,
        string emailAddress,
        IReadOnlyList<string> scopes,
        Uri redirectUri,
        string state,
        string codeChallenge,
        string? nonce)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["client_id"] = registration.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["scope"] = string.Join(' ', scopes),
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["login_hint"] = emailAddress
        };
        if (nonce is not null) parameters["nonce"] = nonce;
        foreach (var (name, value) in registration.AuthorizationParameters)
        {
            parameters[name] = value;
        }

        var builder = new UriBuilder(registration.AuthorizationEndpoint)
        {
            Query = string.Join('&', parameters
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{Encode(pair.Key)}={Encode(pair.Value)}"))
        };
        return builder.Uri;
    }

    // The ID token arrives directly from the configured Microsoft token endpoint
    // over TLS after this PKCE/code exchange. Graph access tokens are opaque to
    // this native client; only the ID token is an identity input. The nonce and
    // audience tie this observation to this request and application.
    private static MicrosoftOAuthPrincipal ReadMicrosoftPrincipal(string? idToken, string clientId, string nonce)
    {
        if (string.IsNullOrWhiteSpace(idToken) || idToken.Length > 16_384)
            throw new InvalidOperationException("Secure sign-in did not return a bounded Microsoft identity token.");
        var segments = idToken.Split('.');
        if (segments.Length != 3 || segments[1].Length > 12_000)
            throw new InvalidOperationException("Secure sign-in returned an invalid Microsoft identity token.");
        byte[] bytes;
        try
        {
            var encoded = segments[1].Replace('-', '+').Replace('_', '/');
            bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Secure sign-in returned an invalid Microsoft identity token.");
        }
        if (bytes.Length > 8_192)
            throw new InvalidOperationException("Secure sign-in returned an oversized Microsoft identity token.");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Secure sign-in returned an invalid Microsoft identity token.");
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name is "tid" or "oid" or "sub" or "iss" or "aud" or "azp" or "nonce" or "exp")
                    if (!values.TryAdd(property.Name, property.Value))
                        throw new InvalidOperationException("Secure sign-in returned duplicate Microsoft identity claims.");
            static string? Claim(Dictionary<string, JsonElement> source, string name) =>
                source.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
            var tenant = Claim(values, "tid");
            var user = Claim(values, "oid");
            var subject = Claim(values, "sub");
            var issuer = Claim(values, "iss");
            if (!Guid.TryParse(tenant, out var tenantId) || tenantId == Guid.Empty ||
                !Guid.TryParse(user, out var userId) || userId == Guid.Empty ||
                !MicrosoftOAuthPrincipal.IsValidPairwiseSubject(subject) ||
                !string.Equals(Claim(values, "aud"), clientId, StringComparison.Ordinal) ||
                (values.ContainsKey("azp") && !string.Equals(Claim(values, "azp"), clientId, StringComparison.Ordinal)) ||
                !FixedTimeEquals(nonce, Claim(values, "nonce")) ||
                !values.TryGetValue("exp", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
                !expiry.TryGetInt64(out var expirySeconds) ||
                expirySeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new InvalidOperationException("Secure sign-in could not establish the Microsoft account identity.");
            var canonicalTenant = tenantId.ToString("D");
            var expectedIssuer = $"https://login.microsoftonline.com/{canonicalTenant}/v2.0";
            if (!string.Equals(issuer, expectedIssuer, StringComparison.Ordinal))
                throw new InvalidOperationException("Secure sign-in returned a different Microsoft identity issuer.");
            return new MicrosoftOAuthPrincipal(canonicalTenant, userId.ToString("D"), expectedIssuer, subject);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Secure sign-in returned an invalid Microsoft identity token.");
        }
    }

    private static IReadOnlyList<string> ParseScopes(string? scope, IReadOnlyList<string> fallback) =>
        (string.IsNullOrWhiteSpace(scope)
            ? fallback
            : scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static OAuthAuthorizationResult Failure(string message, bool noLocalCredentialWritten = false) =>
        new(false, null, null, null, message, [], null, noLocalCredentialWritten);

    private static string SafeAuthorizationError(
        OAuthProviderRegistration registration,
        string error) =>
        error switch
        {
            "access_denied" => $"{registration.DisplayName} sign-in was cancelled or denied. No account was connected.",
            "interaction_required" or "login_required" =>
                $"{registration.DisplayName} needs you to sign in again. No account was connected.",
            _ => $"{registration.DisplayName} could not complete secure sign-in. No account was connected."
        };

    private static string SafeOperationalMessage(OAuthProviderRegistration registration) =>
        $"{registration.DisplayName} could not complete secure sign-in. Review the account before retrying.";

    private static bool FixedTimeEquals(string expected, string? actual)
    {
        if (actual is null)
        {
            return false;
        }

        var expectedBytes = Encoding.ASCII.GetBytes(expected);
        var actualBytes = Encoding.ASCII.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static string RandomBase64Url(int byteCount) =>
        Base64Url(RandomNumberGenerator.GetBytes(byteCount));

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Encode(string value) => Uri.EscapeDataString(value);
}
