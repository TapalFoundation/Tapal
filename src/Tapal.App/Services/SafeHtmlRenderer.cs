using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Tapal.App.Services;

public enum MessageLinkSafetyLevel
{
    Normal,
    Review,
    Blocked
}

public sealed record SafeMessageLink(
    string DisplayText,
    string Destination,
    string DestinationHost,
    MessageLinkSafetyLevel SafetyLevel,
    string SafetyLabel,
    string Explanation,
    bool CanOpen)
{
    public string AccessibilityLabel =>
        $"{DisplayText}. Destination {DestinationHost}. {SafetyLabel}.";

    public string AccessibilityHelpText =>
        $"Review the full destination before opening. {Explanation}";
}

public sealed record RemoteMessageImageSource(
    string Source,
    string Host,
    string AlternativeText,
    bool IsLikelyTracker,
    bool CanLoad,
    string SafetyReason)
{
    public string AccessibilityLabel =>
        $"Remote image from {Host}. {(IsLikelyTracker ? "Suspected tracker." : SafetyReason)}";
}

public static partial class SafeHtmlRenderer
{
    private const int MaximumExtractedLinks = 50;
    private const int MaximumExtractedRemoteImages = 20;
    private const int MaximumDestinationLength = 2_048;

    public static string ToSafeDisplayText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var sanitized = DangerousBlocks().Replace(html, string.Empty);
        sanitized = EventOrLocalResourceAttributes().Replace(sanitized, string.Empty);
        sanitized = LineBreakTags().Replace(sanitized, "\n");
        sanitized = ParagraphTags().Replace(sanitized, "\n\n");
        sanitized = AnyTag().Replace(sanitized, string.Empty);
        sanitized = WebUtility.HtmlDecode(sanitized);
        sanitized = ExcessBlankLines().Replace(sanitized, "\n\n");
        return sanitized.Trim();
    }

    public static IReadOnlyList<SafeMessageLink> ExtractLinks(
        string? html,
        string? plainText,
        string? senderAddress)
    {
        var links = new List<SafeMessageLink>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(html))
        {
            foreach (Match anchor in AnchorTags().Matches(html))
            {
                if (links.Count >= MaximumExtractedLinks)
                {
                    break;
                }

                var href = ExtractHref(anchor.Groups["attributes"].Value);
                if (string.IsNullOrWhiteSpace(href))
                {
                    continue;
                }

                var displayText = ToSafeDisplayText(anchor.Groups["content"].Value);
                AddLink(links, destinations, href, displayText, senderAddress);
            }
        }

        if (links.Count < MaximumExtractedLinks && !string.IsNullOrWhiteSpace(plainText))
        {
            foreach (Match match in PlainTextWebLinks().Matches(plainText))
            {
                if (links.Count >= MaximumExtractedLinks)
                {
                    break;
                }

                var destination = TrimTrailingSentencePunctuation(match.Value);
                AddLink(links, destinations, destination, destination, senderAddress);
            }
        }

        return links;
    }

    public static IReadOnlyList<RemoteMessageImageSource> ExtractRemoteImages(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return [];
        }

        var images = new List<RemoteMessageImageSource>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match image in ImageTags().Matches(html))
        {
            if (images.Count >= MaximumExtractedRemoteImages)
            {
                break;
            }

            var attributes = image.Groups["attributes"].Value;
            var source = ExtractAttribute(attributes, "src");
            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            source = WebUtility.HtmlDecode(source).Trim();
            if (!sources.Add(source) ||
                source.Length > MaximumDestinationLength ||
                source.Any(char.IsControl) ||
                !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
            var alternativeText = WebUtility.HtmlDecode(ExtractAttribute(attributes, "alt") ?? "Remote image").Trim();
            if (alternativeText.Length > 200)
            {
                alternativeText = alternativeText[..200];
            }

            var width = ParseDimension(ExtractAttribute(attributes, "width"));
            var height = ParseDimension(ExtractAttribute(attributes, "height"));
            var isLikelyTracker = width is > 0 and <= 2 && height is > 0 and <= 2;
            var canLoad = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                          string.IsNullOrWhiteSpace(uri.UserInfo) &&
                          (uri.IsDefaultPort || uri.Port == 443) &&
                          !uri.IsLoopback &&
                          !IsPrivateNetworkHost(host) &&
                          host.Contains('.', StringComparison.Ordinal) &&
                          !isLikelyTracker;
            var safetyReason = isLikelyTracker
                ? "A tracking-pixel-sized image remains blocked."
                : !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    ? "Tapal does not load remote images over unencrypted HTTP."
                    : !canLoad
                        ? "Tapal blocks this image address because it is local, private, credentialed, or uses an unusual port."
                        : "Blocked until you choose to load remote images for this message or sender.";
            images.Add(new RemoteMessageImageSource(
                uri.AbsoluteUri,
                host,
                string.IsNullOrWhiteSpace(alternativeText) ? "Remote image" : alternativeText,
                isLikelyTracker,
                canLoad,
                safetyReason));
        }

        return images;
    }

    public static SafeMessageLink AnalyzeLink(
        string destination,
        string? displayText,
        string? senderAddress)
    {
        destination = WebUtility.HtmlDecode(destination).Trim();
        displayText = string.IsNullOrWhiteSpace(displayText)
            ? destination
            : WebUtility.HtmlDecode(displayText).Trim();

        if (destination.Length == 0 ||
            destination.Length > MaximumDestinationLength ||
            destination.Any(char.IsControl) ||
            !Uri.TryCreate(destination, UriKind.Absolute, out var uri))
        {
            return BlockedLink(
                displayText,
                destination,
                "Invalid destination",
                "Tapal cannot verify this destination as an absolute web address.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return BlockedLink(
                displayText,
                destination,
                uri.Scheme,
                $"Tapal blocks {uri.Scheme} links from messages. Only reviewed HTTP and HTTPS destinations can open externally.");
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host))
        {
            return BlockedLink(
                displayText,
                destination,
                "Missing host",
                "This web address does not identify a destination host.");
        }

        if (uri.IsLoopback || IsPrivateNetworkHost(host))
        {
            return BlockedLink(
                displayText,
                destination,
                host,
                "Tapal blocks links to this device or a private network because messages must not reach local services.");
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            return BlockedLink(
                displayText,
                destination,
                host,
                "The address hides user information before the host, a pattern that can disguise the real destination.");
        }

        var reasons = new List<string>();
        var displayedHost = TryReadDisplayedHost(displayText);
        if (!string.IsNullOrWhiteSpace(displayedHost) && !HostsRelate(displayedHost, host))
        {
            reasons.Add($"The visible address names {displayedHost}, but the link opens {host}.");
        }

        if (host.Contains("xn--", StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("The host uses internationalized-domain encoding; check its spelling carefully.");
        }

        if (IPAddress.TryParse(host, out _))
        {
            reasons.Add("The destination uses a numeric IP address instead of a named site.");
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("The connection is not encrypted because this address uses HTTP.");
        }

        if (!uri.IsDefaultPort)
        {
            reasons.Add($"The destination uses the uncommon network port {uri.Port}.");
        }

        var senderHost = TryReadSenderHost(senderAddress);
        if (!string.IsNullOrWhiteSpace(senderHost) && !HostsRelate(senderHost, host))
        {
            reasons.Add($"The message sender uses {senderHost}, while this link uses {host}; third-party services can be legitimate, so verify the destination.");
        }

        var safetyLevel = reasons.Count == 0
            ? MessageLinkSafetyLevel.Normal
            : MessageLinkSafetyLevel.Review;
        var explanation = reasons.Count == 0
            ? "Tapal found no concrete destination mismatch, local-network target, or unusual web-address signal. Confirm the full address before opening."
            : string.Join(" ", reasons);

        return new SafeMessageLink(
            displayText,
            uri.AbsoluteUri,
            host,
            safetyLevel,
            safetyLevel == MessageLinkSafetyLevel.Normal ? "No obvious warning" : "Review carefully",
            explanation,
            CanOpen: true);
    }

    private static void AddLink(
        ICollection<SafeMessageLink> links,
        ISet<string> destinations,
        string destination,
        string? displayText,
        string? senderAddress)
    {
        var decodedDestination = WebUtility.HtmlDecode(destination).Trim();
        if (!destinations.Add(decodedDestination))
        {
            return;
        }

        links.Add(AnalyzeLink(decodedDestination, displayText, senderAddress));
    }

    private static string? ExtractHref(string attributes)
    {
        var match = HrefAttribute().Match(attributes);
        if (!match.Success)
        {
            return null;
        }

        return match.Groups["double"].Success
            ? match.Groups["double"].Value
            : match.Groups["single"].Success
                ? match.Groups["single"].Value
                : match.Groups["bare"].Value;
    }

    private static string? ExtractAttribute(string attributes, string name)
    {
        foreach (Match match in HtmlAttribute().Matches(attributes))
        {
            if (!string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return match.Groups["double"].Success
                ? match.Groups["double"].Value
                : match.Groups["single"].Success
                    ? match.Groups["single"].Value
                    : match.Groups["bare"].Value;
        }

        return null;
    }

    private static int ParseDimension(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var normalized = value.Trim().TrimEnd('p', 'x');
        return int.TryParse(normalized, out var dimension) && dimension > 0
            ? dimension
            : 0;
    }

    private static SafeMessageLink BlockedLink(
        string displayText,
        string destination,
        string destinationHost,
        string explanation) =>
        new(
            displayText,
            destination,
            destinationHost,
            MessageLinkSafetyLevel.Blocked,
            "Blocked",
            explanation,
            CanOpen: false);

    private static string? TryReadDisplayedHost(string displayText)
    {
        var candidate = displayText.Trim();
        if (candidate.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            candidate = $"https://{candidate}";
        }

        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
               (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            ? uri.IdnHost.TrimEnd('.').ToLowerInvariant()
            : null;
    }

    private static string? TryReadSenderHost(string? senderAddress)
    {
        if (string.IsNullOrWhiteSpace(senderAddress))
        {
            return null;
        }

        var end = senderAddress.LastIndexOf('>');
        var start = senderAddress.LastIndexOf('<');
        var candidate = start >= 0 && end > start
            ? senderAddress[(start + 1)..end]
            : senderAddress;
        var separator = candidate.LastIndexOf('@');
        return separator >= 0 && separator < candidate.Length - 1
            ? candidate[(separator + 1)..].Trim().TrimEnd('.').ToLowerInvariant()
            : null;
    }

    private static bool HostsRelate(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ||
        left.EndsWith($".{right}", StringComparison.OrdinalIgnoreCase) ||
        right.EndsWith($".{left}", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrivateNetworkHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] is 10 or 127 ||
                   bytes[0] == 169 && bytes[1] == 254 ||
                   bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                   bytes[0] == 192 && bytes[1] == 168 ||
                   bytes[0] == 0;
        }

        return address.Equals(IPAddress.IPv6Loopback) ||
               address.IsIPv6LinkLocal ||
               address.IsIPv6SiteLocal ||
               bytes[0] is 0xFC or 0xFD;
    }

    private static string TrimTrailingSentencePunctuation(string destination) =>
        destination.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}');

    [GeneratedRegex("<\\s*(script|style|iframe|object|embed|link|meta)[^>]*>.*?<\\s*/\\s*\\1\\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DangerousBlocks();

    [GeneratedRegex("<\\s*a\\b(?<attributes>[^>]*)>(?<content>.*?)<\\s*/\\s*a\\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorTags();

    [GeneratedRegex("<\\s*img\\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImageTags();

    [GeneratedRegex("\\bhref\\s*=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<bare>[^\\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex HrefAttribute();

    [GeneratedRegex("(?<name>[a-zA-Z_:][-a-zA-Z0-9_:.]*)\\s*=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<bare>[^\\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAttribute();

    [GeneratedRegex("https?://[^\\s<>\"']+", RegexOptions.IgnoreCase)]
    private static partial Regex PlainTextWebLinks();

    [GeneratedRegex("\\s(?:on\\w+|src|href)\\s*=\\s*(\"[^\"]*\"|'[^']*'|[^\\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EventOrLocalResourceAttributes();

    [GeneratedRegex("<\\s*br\\s*/?\\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakTags();

    [GeneratedRegex("<\\s*/?\\s*(p|div|section|article|tr|li|h[1-6])[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphTags();

    [GeneratedRegex("<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex AnyTag();

    [GeneratedRegex("\\n{3,}")]
    private static partial Regex ExcessBlankLines();
}
