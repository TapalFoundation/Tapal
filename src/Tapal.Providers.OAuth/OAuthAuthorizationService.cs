using System.Net;
using System.Security.Cryptography;
using System.Text;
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
        var validationError = Validate(request, out var registration, out var scopes);
        if (validationError is not null)
        {
            return Failure(validationError);
        }

        var state = RandomBase64Url(32);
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

        try
        {
            await using var callbackSession = await loopbackReceiver.StartAsync(timeoutSource.Token);
            var authorizationUri = BuildAuthorizationUri(
                registration!,
                request.EmailAddress.Trim(),
                scopes,
                callbackSession.RedirectUri,
                state,
                codeChallenge);
            await browserLauncher.OpenAsync(authorizationUri, timeoutSource.Token);
            var callback = await callbackSession.WaitForCallbackAsync(timeoutSource.Token);
            if (!FixedTimeEquals(state, callback.State))
            {
                return Failure("Secure sign-in returned an invalid state value. No account was connected.");
            }

            if (!string.IsNullOrWhiteSpace(callback.Error))
            {
                return Failure(SafeAuthorizationError(registration!, callback.Error));
            }

            if (string.IsNullOrWhiteSpace(callback.Code))
            {
                return Failure("Secure sign-in did not return an authorization code. No account was connected.");
            }

            var token = await ExchangeCodeAsync(
                registration!,
                callback.Code,
                codeVerifier,
                callbackSession.RedirectUri,
                timeoutSource.Token);
            await credentialStore.StoreCredentialAsync(
                registration!,
                request.CredentialSecretName,
                token,
                scopes,
                timeoutSource.Token);
            var grantedScopes = ParseScopes(token.Scope, scopes);
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(token.ExpiresIn ?? 3600, 60, 86_400));
            return new OAuthAuthorizationResult(
                true,
                request.CredentialSecretName,
                OAuthAccessTokenProvider.RefreshSecretName(request.CredentialSecretName),
                expiresAt,
                null,
                grantedScopes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure("Secure sign-in timed out. No account was connected; try again when the browser is ready.");
        }
        catch (OAuthReconnectRequiredException exception)
        {
            return Failure(exception.Message);
        }
        catch (OAuthConfigurationException exception)
        {
            return Failure(exception.Message);
        }
        catch (HttpRequestException)
        {
            return Failure($"{registration!.DisplayName} sign-in could not reach the provider. Check the connection and try again.");
        }
        catch (InvalidOperationException exception)
        {
            return Failure(SafeOperationalMessage(registration!, exception));
        }
    }

    private async Task<OAuthTokenEndpointResponse> ExchangeCodeAsync(
        OAuthProviderRegistration registration,
        string code,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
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
        string codeChallenge)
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

    private static IReadOnlyList<string> ParseScopes(string? scope, IReadOnlyList<string> fallback) =>
        (string.IsNullOrWhiteSpace(scope)
            ? fallback
            : scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static OAuthAuthorizationResult Failure(string message) =>
        new(false, null, null, null, message, []);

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

    private static string SafeOperationalMessage(
        OAuthProviderRegistration registration,
        InvalidOperationException exception) =>
        exception.Message.StartsWith("Secure sign-in", StringComparison.Ordinal)
            ? exception.Message
            : $"{registration.DisplayName} could not complete secure sign-in. No account was connected.";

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
