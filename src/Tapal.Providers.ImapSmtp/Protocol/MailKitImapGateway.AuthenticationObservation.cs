using System.Net.Sockets;
using MailKit.Net.Imap;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitImapGateway : IImapAuthenticationObservationGateway
{
    private static readonly TimeSpan AuthenticationObservationTimeout = TimeSpan.FromSeconds(20);

    public async Task<ImapAuthenticationObservation> ObserveConfiguredAuthenticationAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        var endpoint = settings.Imap;
        if (endpoint is null)
            return Unresolved(ImapAuthenticationObservationOutcome.Unsupported,
                ImapAuthenticationObservationIssue.MissingEndpoint);
        if (!IsBounded(settings.AccountId, 256) || !IsBounded(endpoint.Host, 255) ||
            endpoint.Port is < 1 or > 65535 ||
            endpoint.Security is not (MailTransportSecurity.Auto or MailTransportSecurity.None or
                MailTransportSecurity.StartTls or MailTransportSecurity.SslTls) ||
            settings.Credential is null || !IsBounded(settings.Credential.UserName, 1024) ||
            settings.Credential.Kind is not (MailAuthenticationKind.BasicPassword or
                MailAuthenticationKind.AppPassword or MailAuthenticationKind.OAuth2Bearer))
            return Unresolved(ImapAuthenticationObservationOutcome.Unsupported,
                ImapAuthenticationObservationIssue.InvalidSettings);
        if (string.IsNullOrEmpty(secret) || secret.Length > 16 * 1024)
            return Unresolved(ImapAuthenticationObservationOutcome.Uncertain,
                ImapAuthenticationObservationIssue.MissingCredential);
        if (!MailKitSecurityMapper.IsCredentialTransportSecure(endpoint.Security))
            return Unresolved(ImapAuthenticationObservationOutcome.Unsupported,
                ImapAuthenticationObservationIssue.InsecureTransport);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AuthenticationObservationTimeout);
        using var client = CreateImapClient(endpoint);
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port,
                MailKitSecurityMapper.ToMailKit(endpoint.Security), timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            // Retain a post-connect check even for explicit TLS modes.
            if (!client.IsSecure || !client.IsEncrypted)
            {
                await client.DisconnectAsync(true, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                return Unresolved(ImapAuthenticationObservationOutcome.Unsupported,
                    ImapAuthenticationObservationIssue.InsecureTransport);
            }

            await AuthenticateAsync(client, settings, secret, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (!client.IsAuthenticated)
                return Unresolved(ImapAuthenticationObservationOutcome.Uncertain,
                    ImapAuthenticationObservationIssue.AuthenticationUnavailable);

            await client.DisconnectAsync(true, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return new ImapAuthenticationObservation(
                ImapAuthenticationObservationOutcome.Authenticated,
                ImapAuthenticationObservationIssue.None,
                settings.AccountId,
                endpoint,
                settings.Credential.UserName);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unresolved(ImapAuthenticationObservationOutcome.Uncertain,
                ImapAuthenticationObservationIssue.TimedOut);
        }
        catch (Exception exception) when (exception is MailKit.Security.AuthenticationException or
            MailKit.Security.SaslException)
        {
            return Unresolved(ImapAuthenticationObservationOutcome.Uncertain,
                ImapAuthenticationObservationIssue.AuthenticationUnavailable);
        }
        catch (Exception exception) when (exception is IOException or SocketException or
            System.Security.Authentication.AuthenticationException or MailKit.ProtocolException or
            MailKit.CommandException or MailKit.ServiceNotConnectedException or
            MailKit.ServiceNotAuthenticatedException or TimeoutException)
        {
            return Unresolved(ImapAuthenticationObservationOutcome.Uncertain,
                ImapAuthenticationObservationIssue.TransportFailure);
        }
    }

    private static ImapAuthenticationObservation Unresolved(
        ImapAuthenticationObservationOutcome outcome,
        ImapAuthenticationObservationIssue issue) => new(outcome, issue, null, null, null);

    private static bool IsBounded(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength &&
        !value.Any(char.IsControl);
}
