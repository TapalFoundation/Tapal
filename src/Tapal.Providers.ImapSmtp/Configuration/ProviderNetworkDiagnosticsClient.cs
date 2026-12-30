using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Tapal.Providers.ImapSmtp.Configuration;

public sealed record MailExchangeRecord(int Preference, string Host);

public interface IProviderNetworkDiagnosticsClient
{
    Task<IReadOnlyList<MailExchangeRecord>> LookupMailExchangesAsync(
        string domain,
        CancellationToken cancellationToken);

    Task<IPAddress[]> ResolveHostAddressesAsync(
        string host,
        CancellationToken cancellationToken);

    Task<ProviderDiagnosticItem> ProbeImapAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken);

    Task<ProviderDiagnosticItem> ProbeSmtpAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken);

    Task<ProviderDiagnosticItem> ProbeImapAuthenticationAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken);

    Task<ProviderDiagnosticItem> ProbeSmtpAuthenticationAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken);
}

public sealed class MailKitProviderNetworkDiagnosticsClient : IProviderNetworkDiagnosticsClient
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);
    private readonly DnsMailExchangeLookupClient mailExchangeLookupClient;

    public MailKitProviderNetworkDiagnosticsClient()
        : this(new DnsMailExchangeLookupClient())
    {
    }

    internal MailKitProviderNetworkDiagnosticsClient(DnsMailExchangeLookupClient mailExchangeLookupClient)
    {
        this.mailExchangeLookupClient = mailExchangeLookupClient;
    }

    public async Task<IReadOnlyList<MailExchangeRecord>> LookupMailExchangesAsync(
        string domain,
        CancellationToken cancellationToken) =>
        await WithTimeout(
            token => mailExchangeLookupClient.LookupAsync(domain, token),
            cancellationToken);

    public async Task<IPAddress[]> ResolveHostAddressesAsync(
        string host,
        CancellationToken cancellationToken) =>
        await WithTimeout(
            token => Dns.GetHostAddressesAsync(host, token),
            cancellationToken);

    public async Task<ProviderDiagnosticItem> ProbeImapAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        using var client = new ImapClient();
        try
        {
            await WithTimeout(
                token => client.ConnectAsync(
                    request.Imap.Host,
                    request.Imap.Port,
                    MailKitSecurityMapper.ToMailKit(request.Imap.Security),
                    token),
                cancellationToken);
            var capabilities = DescribeImapCapabilities(client.Capabilities);
            await WithTimeout(
                token => client.DisconnectAsync(quit: true, token),
                cancellationToken);
            return new ProviderDiagnosticItem(
                "Live IMAP capability report",
                ProviderDiagnosticSeverity.Pass,
                $"Connected to {request.Imap.Host}:{request.Imap.Port}. Capabilities: {capabilities}.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Live IMAP capability report",
                ProviderDiagnosticSeverity.Warning,
                "IMAP capability probe could not complete before authentication. Check the server and TLS settings.");
        }
    }

    public async Task<ProviderDiagnosticItem> ProbeSmtpAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        using var client = new SmtpClient();
        try
        {
            await WithTimeout(
                token => client.ConnectAsync(
                    request.Smtp.Host,
                    request.Smtp.Port,
                    MailKitSecurityMapper.ToMailKit(request.Smtp.Security),
                    token),
                cancellationToken);
            var mechanisms = client.AuthenticationMechanisms.Count == 0
                ? "no advertised auth mechanisms"
                : string.Join(", ", client.AuthenticationMechanisms.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
            await WithTimeout(
                token => client.DisconnectAsync(quit: true, token),
                cancellationToken);
            return new ProviderDiagnosticItem(
                "Live SMTP handshake",
                ProviderDiagnosticSeverity.Pass,
                $"Connected to {request.Smtp.Host}:{request.Smtp.Port}; {mechanisms}; no message was sent.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Live SMTP handshake",
                ProviderDiagnosticSeverity.Warning,
                "SMTP handshake could not complete before authentication or sending mail. Check the server and TLS settings.");
        }
    }

    public async Task<ProviderDiagnosticItem> ProbeImapAuthenticationAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        if (MissingCredentialDetail(request) is { } missingCredentialDetail)
        {
            return new ProviderDiagnosticItem(
                "Authenticated IMAP sign-in",
                ProviderDiagnosticSeverity.Warning,
                missingCredentialDetail);
        }

        using var client = new ImapClient();
        try
        {
            await WithTimeout(
                token => client.ConnectAsync(
                    request.Imap.Host,
                    request.Imap.Port,
                    MailKitSecurityMapper.ToMailKit(request.Imap.Security),
                    token),
                cancellationToken);
            MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
            await WithTimeout(
                token => AuthenticateImapAsync(client, request, token),
                cancellationToken);
            await WithTimeout(
                token => client.DisconnectAsync(quit: true, token),
                cancellationToken);

            return new ProviderDiagnosticItem(
                "Authenticated IMAP sign-in",
                ProviderDiagnosticSeverity.Pass,
                $"Authenticated to {request.Imap.Host}:{request.Imap.Port}.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Authenticated IMAP sign-in",
                ProviderDiagnosticSeverity.Warning,
                AuthFailureDetail("IMAP", request, exception));
        }
    }

    public async Task<ProviderDiagnosticItem> ProbeSmtpAuthenticationAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        if (MissingCredentialDetail(request) is { } missingCredentialDetail)
        {
            return new ProviderDiagnosticItem(
                "Authenticated SMTP sign-in",
                ProviderDiagnosticSeverity.Warning,
                missingCredentialDetail);
        }

        using var client = new SmtpClient();
        try
        {
            await WithTimeout(
                token => client.ConnectAsync(
                    request.Smtp.Host,
                    request.Smtp.Port,
                    MailKitSecurityMapper.ToMailKit(request.Smtp.Security),
                    token),
                cancellationToken);
            MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
            await WithTimeout(
                token => AuthenticateSmtpAsync(client, request, token),
                cancellationToken);
            await WithTimeout(
                token => client.DisconnectAsync(quit: true, token),
                cancellationToken);

            return new ProviderDiagnosticItem(
                "Authenticated SMTP sign-in",
                ProviderDiagnosticSeverity.Pass,
                $"Authenticated to {request.Smtp.Host}:{request.Smtp.Port}; no message was sent.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Authenticated SMTP sign-in",
                ProviderDiagnosticSeverity.Warning,
                AuthFailureDetail("SMTP", request, exception));
        }
    }

    private static async Task<T> WithTimeout<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        var result = await operation(timeout.Token).WaitAsync(timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task WithTimeout(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        await operation(timeout.Token).WaitAsync(timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
    }

    private static string DescribeImapCapabilities(ImapCapabilities capabilities)
    {
        var labels = new List<string>();
        if (capabilities.HasFlag(ImapCapabilities.Idle))
        {
            labels.Add("IDLE");
        }

        if (capabilities.HasFlag(ImapCapabilities.UidPlus))
        {
            labels.Add("UIDPLUS");
        }

        if (capabilities.HasFlag(ImapCapabilities.Move))
        {
            labels.Add("MOVE");
        }

        if (capabilities.HasFlag(ImapCapabilities.SpecialUse))
        {
            labels.Add("SPECIAL-USE");
        }

        return labels.Count == 0 ? capabilities.ToString() : string.Join(", ", labels);
    }

    private static Task AuthenticateImapAsync(
        ImapClient client,
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
        var userName = CredentialUserName(request);
        return request.AuthenticationKind == Core.Domain.MailAuthenticationKind.OAuth2Bearer
            ? client.AuthenticateAsync(new SaslMechanismOAuth2(userName, request.Secret), cancellationToken)
            : client.AuthenticateAsync(userName, request.Secret, cancellationToken);
    }

    private static Task AuthenticateSmtpAsync(
        SmtpClient client,
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
        var userName = CredentialUserName(request);
        return request.AuthenticationKind == Core.Domain.MailAuthenticationKind.OAuth2Bearer
            ? client.AuthenticateAsync(new SaslMechanismOAuth2(userName, request.Secret), cancellationToken)
            : client.AuthenticateAsync(userName, request.Secret, cancellationToken);
    }

    private static string CredentialUserName(ProviderDiagnosticsRequest request) =>
        string.IsNullOrWhiteSpace(request.CredentialUserName)
            ? request.EmailAddress.Trim()
            : request.CredentialUserName.Trim();

    private static string? MissingCredentialDetail(ProviderDiagnosticsRequest request)
    {
        if (string.IsNullOrWhiteSpace(CredentialUserName(request)))
        {
            return "Enter an email address or credential username before Tapal can verify authenticated sign-in.";
        }

        if (string.IsNullOrWhiteSpace(request.Secret))
        {
            return request.AuthenticationKind == Core.Domain.MailAuthenticationKind.OAuth2Bearer
                ? "Enter an OAuth bearer token before Tapal can verify authenticated sign-in; diagnostics never stores the token."
                : "Enter the password or app password before Tapal can verify authenticated sign-in; diagnostics never stores the secret.";
        }

        return null;
    }

    private static string AuthFailureDetail(
        string protocol,
        ProviderDiagnosticsRequest request,
        Exception exception)
    {
        var guidance = request.AuthenticationKind switch
        {
            Core.Domain.MailAuthenticationKind.OAuth2Bearer =>
                "The token may be expired, revoked, missing mail scopes, or rejected by tenant policy.",
            Core.Domain.MailAuthenticationKind.AppPassword =>
                "The app password may be wrong, revoked, or blocked by provider security settings.",
            _ =>
                "Check the password and whether this provider requires an app password or OAuth."
        };

        return exception is OperationCanceledException
            ? $"{protocol} authenticated sign-in reached its per-step time limit. {guidance}"
            : $"{protocol} authenticated sign-in could not be confirmed. {guidance}";
    }
}

internal sealed class DnsMailExchangeLookupClient
{
    private const ushort DnsClassInternet = 1;
    private const ushort DnsTypeMx = 15;

    public async Task<IReadOnlyList<MailExchangeRecord>> LookupAsync(
        string domain,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // /etc/resolv.conf is not the authoritative resolver configuration on
        // macOS, Windows, or mobile hosts. Do not present a query against that
        // file as a live system MX check on those platforms.
        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            throw new PlatformNotSupportedException(
                "Live MX lookup is unavailable on this host because Tapal has no supported system DNS resolver integration.");
        }

        // This is a direct query of nameserver entries in this file. It is not
        // proof that glibc, systemd-resolved, a container or split DNS would
        // route the same domain to the same server.
        var resolvers = GetResolvConfResolvers();
        if (resolvers.Count == 0)
        {
            throw new InvalidOperationException("No DNS nameserver was found in /etc/resolv.conf for this MX query.");
        }

        var asciiDomain = NormalizeDomain(domain);
        var queryId = (ushort)RandomNumberGenerator.GetInt32(0, ushort.MaxValue + 1);
        var query = BuildQuery(asciiDomain, queryId);
        Exception? lastException = null;

        foreach (var resolver in resolvers)
        {
            try
            {
                var response = await QueryUdpAsync(resolver, query, cancellationToken);
                return ParseResponse(response, queryId);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastException = exception;
            }
        }

        throw new InvalidOperationException("MX lookup failed against every nameserver listed in /etc/resolv.conf.", lastException);
    }

    private static IReadOnlyList<IPAddress> GetResolvConfResolvers()
    {
        const string resolvConfPath = "/etc/resolv.conf";
        if (!File.Exists(resolvConfPath))
        {
            return [];
        }

        var resolvers = new List<IPAddress>();
        foreach (var line in File.ReadLines(resolvConfPath))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("nameserver ", StringComparison.Ordinal))
            {
                continue;
            }

            var address = trimmed["nameserver ".Length..]
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            if (address is not null &&
                IPAddress.TryParse(address, out var parsed) &&
                !resolvers.Contains(parsed))
            {
                resolvers.Add(parsed);
            }
        }

        return resolvers;
    }

    private static async Task<byte[]> QueryUdpAsync(
        IPAddress resolver,
        byte[] query,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient(resolver.AddressFamily);
        udp.Connect(resolver, 53);
        await udp.SendAsync(query, cancellationToken);
        var response = await udp.ReceiveAsync(cancellationToken);
        return response.Buffer;
    }

    private static byte[] BuildQuery(string domain, ushort queryId)
    {
        using var stream = new MemoryStream(capacity: 512);
        WriteUInt16(stream, queryId);
        WriteUInt16(stream, 0x0100);
        WriteUInt16(stream, 1);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        WriteDomain(stream, domain);
        WriteUInt16(stream, DnsTypeMx);
        WriteUInt16(stream, DnsClassInternet);
        return stream.ToArray();
    }

    private static IReadOnlyList<MailExchangeRecord> ParseResponse(byte[] response, ushort queryId)
    {
        var message = response.AsSpan();
        if (message.Length < 12)
        {
            throw new InvalidOperationException("DNS response was too short.");
        }

        var responseId = BinaryPrimitives.ReadUInt16BigEndian(message[0..2]);
        if (responseId != queryId)
        {
            throw new InvalidOperationException("DNS response did not match the MX lookup request.");
        }

        var flags = BinaryPrimitives.ReadUInt16BigEndian(message[2..4]);
        var responseCode = flags & 0x000F;
        if (responseCode == 3)
        {
            return [];
        }

        if (responseCode != 0)
        {
            throw new InvalidOperationException($"DNS server returned response code {responseCode}.");
        }

        if ((flags & 0x0200) != 0)
        {
            throw new InvalidOperationException("DNS MX response was truncated.");
        }

        var questionCount = BinaryPrimitives.ReadUInt16BigEndian(message[4..6]);
        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(message[6..8]);
        var offset = 12;

        for (var i = 0; i < questionCount; i++)
        {
            _ = ReadName(message, ref offset);
            EnsureRemaining(message, offset, 4);
            offset += 4;
        }

        var records = new List<MailExchangeRecord>();
        for (var i = 0; i < answerCount; i++)
        {
            _ = ReadName(message, ref offset);
            EnsureRemaining(message, offset, 10);
            var type = BinaryPrimitives.ReadUInt16BigEndian(message[offset..(offset + 2)]);
            var dnsClass = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..(offset + 4)]);
            var dataLength = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 8)..(offset + 10)]);
            offset += 10;

            var dataOffset = offset;
            EnsureRemaining(message, dataOffset, dataLength);
            offset += dataLength;

            if (type != DnsTypeMx || dnsClass != DnsClassInternet || dataLength < 3)
            {
                continue;
            }

            var exchangeOffset = dataOffset + 2;
            var preference = BinaryPrimitives.ReadUInt16BigEndian(message[dataOffset..(dataOffset + 2)]);
            var exchange = ReadName(message, ref exchangeOffset).TrimEnd('.').ToLowerInvariant();
            records.Add(new MailExchangeRecord(preference, exchange));
        }

        return records
            .OrderBy(record => record.Preference)
            .ThenBy(record => record.Host, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string NormalizeDomain(string domain)
    {
        var trimmed = domain.Trim().Trim('.');
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Domain is required.", nameof(domain));
        }

        return new IdnMapping().GetAscii(trimmed).ToLowerInvariant();
    }

    private static void WriteDomain(Stream stream, string domain)
    {
        foreach (var label in domain.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (label.Length > 63)
            {
                throw new ArgumentException("DNS labels must be 63 octets or fewer.", nameof(domain));
            }

            var bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }

        stream.WriteByte(0);
    }

    private static void WriteUInt16(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value);
        stream.Write(bytes);
    }

    private static string ReadName(ReadOnlySpan<byte> message, ref int offset)
    {
        var labels = new List<string>();
        var position = offset;
        var jumped = false;

        for (var jumps = 0; jumps < 128; jumps++)
        {
            EnsureRemaining(message, position, 1);
            var length = message[position++];
            if ((length & 0xC0) == 0xC0)
            {
                EnsureRemaining(message, position, 1);
                var pointer = ((length & 0x3F) << 8) | message[position++];
                if (pointer >= message.Length)
                {
                    throw new InvalidOperationException("DNS name compression pointer was outside the response.");
                }

                if (!jumped)
                {
                    offset = position;
                }

                position = pointer;
                jumped = true;
                continue;
            }

            if ((length & 0xC0) != 0)
            {
                throw new InvalidOperationException("DNS response used an unsupported name label.");
            }

            if (length == 0)
            {
                if (!jumped)
                {
                    offset = position;
                }

                return string.Join(".", labels);
            }

            EnsureRemaining(message, position, length);
            labels.Add(Encoding.ASCII.GetString(message.Slice(position, length)));
            position += length;
        }

        throw new InvalidOperationException("DNS name compression contained too many jumps.");
    }

    private static void EnsureRemaining(ReadOnlySpan<byte> message, int offset, int requiredLength)
    {
        if (offset < 0 || requiredLength < 0 || offset + requiredLength > message.Length)
        {
            throw new InvalidOperationException("DNS response ended unexpectedly.");
        }
    }
}
