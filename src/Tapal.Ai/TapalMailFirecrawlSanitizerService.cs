// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;

namespace Tapal.Ai;

/// <summary>
/// Sanitized HTML newsletter or HTML email attachment output produced strictly offline
/// without remote network egress via Framework's <see cref="IFirecrawlEngine"/>.
/// </summary>
public sealed record TapalSanitizedHtmlDocument(
    string SourceUri,
    string LogicalTitle,
    string Markdown,
    string PlainText,
    IReadOnlyList<string> ExtractedLinks,
    string ContentSha256Hex,
    bool AirGapEnforced,
    bool StrippedActiveScriptsOrTrackers,
    bool IsNativeBackendActive);

/// <summary>
/// Result of ingesting untrusted HTML content into <see cref="TapalMailboxMemKernelService"/>
/// strictly within <see cref="MemKernelTrustRing.Assistant"/> (<c>[A]</c>).
/// </summary>
public sealed record TapalFirecrawlMemKernelIngestOutcome(
    bool Succeeded,
    int AcceptedFacts,
    int RejectedByTrustRing,
    string? DiagnosticCode,
    string MarkdownPreview,
    bool IsNativeBackendActive,
    string? ErrorMessage);

/// <summary>
/// Tapal offline HTML newsletter and HTML attachment sanitization service backed by Ava's
/// clean-room Rust <see cref="IFirecrawlEngine"/> (<c>ava_firecrawl_*</c>) when loaded or a
/// deterministic offline managed fallback when native binaries are absent.
/// </summary>
public sealed partial class TapalMailFirecrawlSanitizerService
{
    public const int DefaultMaxHtmlBytes = 512 * 1024;
    public const int MaxTitleLength = 256;

    public TapalMailFirecrawlSanitizerService(IFirecrawlEngine engine, bool isNativeBackendActive = false)
    {
        ArgumentNullException.ThrowIfNull(engine);
        Engine = engine;
        IsNativeBackendActive = isNativeBackendActive && engine.IsNativeBackendActive;
    }

    public IFirecrawlEngine Engine { get; }

    public bool IsNativeBackendActive { get; }

    /// <summary>
    /// Creates an offline managed fallback service that enforces identical SSRF, air-gap, script/tracker
    /// stripping, and MemKernel trust-ring boundaries without opening native shared libraries.
    /// </summary>
    public static TapalMailFirecrawlSanitizerService CreateManagedOfflineFallback() =>
        new(new TapalManagedOfflineFirecrawlEngine(), isNativeBackendActive: false);

    /// <summary>
    /// Verifies the staged Ava Wave 30+ native manifest and resolves the four <c>ava_firecrawl_*</c>
    /// C-ABI exports into a live native <see cref="AvaFirecrawlEngine"/>.
    /// </summary>
    public static bool TryOpenStagedNative(
        string? baseDirectory,
        [NotNullWhen(true)] out TapalMailFirecrawlSanitizerService? service,
        out string? errorMessage)
    {
        service = null;
        if (!AvaNativeManifest.TryReadStaged(baseDirectory, rid: null, out var manifest, out _, out errorMessage))
            return false;

        if (!manifest.FirecrawlV1)
        {
            errorMessage = "Staged Ava native handoff manifest does not advertise firecrawl_abi_exported / FirecrawlV1.";
            return false;
        }

        if (!AvaNativeLibraryApi.TryLoadDefault(out var api, out errorMessage, baseDirectory))
            return false;

        if (!api.HasFirecrawlExports || !AvaFirecrawlEngine.TryCreate(api, out var engine, out errorMessage))
        {
            api.TryReleaseUnenteredLibrary();
            return false;
        }

        service = new TapalMailFirecrawlSanitizerService(engine, isNativeBackendActive: true);
        errorMessage = null;
        return true;
    }

    public Task<TapalSanitizedHtmlDocument> SanitizeNewsletterHtmlAsync(
        string rawHtml,
        string? logicalTitle = null,
        string? declaredOriginUri = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rawHtml);
        if (string.IsNullOrWhiteSpace(rawHtml))
            throw new ArgumentException("Newsletter HTML payload must not be empty or whitespace.", nameof(rawHtml));

        var effectiveUri = string.IsNullOrWhiteSpace(declaredOriginUri)
            ? "inline://document"
            : declaredOriginUri.Trim();
        var effectiveTitle = NormalizeTitle(logicalTitle, fallback: "Newsletter");
        return ScrapeInlineHtmlCoreAsync("tapal-newsletter", effectiveUri, effectiveTitle, rawHtml, ct);
    }

    public Task<TapalSanitizedHtmlDocument> SanitizeHtmlAttachmentAsync(
        string rawHtml,
        string attachmentFileName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rawHtml);
        if (string.IsNullOrWhiteSpace(rawHtml))
            throw new ArgumentException("HTML attachment payload must not be empty or whitespace.", nameof(rawHtml));

        ValidateSafeSingleSegmentFileName(attachmentFileName);
        var effectiveTitle = NormalizeTitle(attachmentFileName, fallback: "Attachment.html");
        return ScrapeInlineHtmlCoreAsync("tapal-attachment", "inline://document", effectiveTitle, rawHtml, ct);
    }

    /// <summary>
    /// Confirms that remote HTTP(S) egress or SSRF targets are refused fail-closed when air-gapped.
    /// Returns <see langword="true"/> when the engine threw an expected SSRF <see cref="ArgumentException"/>
    /// or <see cref="InvalidOperationException"/> (<c>air_gap_refusal</c>).
    /// </summary>
    public async Task<(bool Refused, string RefusalCode)> ValidateOfflineUrlRefusalAsync(
        string candidateUri,
        bool requestRemoteEgress = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidateUri);
        ct.ThrowIfCancellationRequested();

        if (!FirecrawlSsrfPolicy.TryValidateTargetUri(candidateUri, allowLoopbackFixtures: false, out var ssrfReason))
            return (true, ssrfReason ?? "ssrf_blocked");

        var request = new FirecrawlScrapeRequest(
            RequestId: CreateRequestId("tapal-refusal"),
            SourceUri: candidateUri.Trim(),
            InlineUtf8: requestRemoteEgress ? "<p>egress probe</p>" : null,
            MimeHint: "text/html",
            Formats: [FirecrawlOutputFormat.Markdown],
            AllowRemoteEgress: requestRemoteEgress,
            AllowLoopbackFixtures: false);

        try
        {
            _ = await Engine.ScrapeAsync(request, ct).ConfigureAwait(false);
            return (false, "unexpected_allow");
        }
        catch (InvalidOperationException ex)
        {
            return (true, ex.Message.Contains("air_gap_refusal", StringComparison.OrdinalIgnoreCase)
                ? "air_gap_refusal"
                : ex.Message);
        }
        catch (ArgumentException ex)
        {
            return (true, ex.Message);
        }
    }

    /// <summary>
    /// Extracts untrusted HTML directly into <paramref name="memKernelService"/> strictly at
    /// <see cref="MemKernelTrustRing.Assistant"/> (<c>[A]</c>) so prompt injections inside email
    /// bodies cannot overwrite <c>[U]</c> policies/rules or <c>[T]</c> verified facts.
    /// </summary>
    public async Task<TapalFirecrawlMemKernelIngestOutcome> ExtractUntrustedHtmlToMemKernelAsync(
        TapalMailboxMemKernelService memKernelService,
        string rawHtml,
        string sourceId,
        string? logicalTitle = null,
        string? declaredOriginUri = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(memKernelService);
        ArgumentNullException.ThrowIfNull(rawHtml);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ct.ThrowIfCancellationRequested();

        if (Encoding.UTF8.GetByteCount(rawHtml) > DefaultMaxHtmlBytes)
            throw new ArgumentOutOfRangeException(nameof(rawHtml), $"HTML exceeds {DefaultMaxHtmlBytes} UTF-8 bytes.");

        var effectiveUri = string.IsNullOrWhiteSpace(declaredOriginUri)
            ? "inline://document"
            : declaredOriginUri.Trim();
        var request = new FirecrawlScrapeRequest(
            RequestId: CreateRequestId("tapal-mk-extract"),
            SourceUri: effectiveUri,
            InlineUtf8: rawHtml,
            MimeHint: "text/html",
            Formats: [FirecrawlOutputFormat.Markdown, FirecrawlOutputFormat.Links],
            AllowRemoteEgress: false,
            AllowLoopbackFixtures: false,
            OnlyMainContent: true,
            MaxPageBytes: DefaultMaxHtmlBytes);

        // External email/attachment HTML is strictly untrusted and never permitted above [A].
        var ingestOptions = new FirecrawlMemKernelIngestOptions(
            Namespace: memKernelService.Config.Namespace ?? TapalMailboxMemKernelService.DefaultNamespace,
            Zone: MemKernelZone.WorkingContext,
            TrustRing: MemKernelTrustRing.Assistant,
            MaxChunkBytes: 2048);

        var result = await Engine.ExtractToMemKernelAsync(
            memKernelService.Store,
            request,
            ingestOptions,
            ct).ConfigureAwait(false);

        var markdown = result.Document.Markdown ?? string.Empty;
        var preview = markdown.Length <= 512 ? markdown : markdown[..512];
        return new TapalFirecrawlMemKernelIngestOutcome(
            Succeeded: result.MemKernelIngest.Succeeded,
            AcceptedFacts: result.MemKernelIngest.AcceptedFacts,
            RejectedByTrustRing: result.MemKernelIngest.RejectedByTrustRing,
            DiagnosticCode: result.MemKernelIngest.DiagnosticCode,
            MarkdownPreview: preview,
            IsNativeBackendActive: IsNativeBackendActive,
            ErrorMessage: null);
    }

    private async Task<TapalSanitizedHtmlDocument> ScrapeInlineHtmlCoreAsync(
        string requestPrefix,
        string effectiveUri,
        string fallbackTitle,
        string rawHtml,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var byteCount = Encoding.UTF8.GetByteCount(rawHtml);
        if (byteCount > DefaultMaxHtmlBytes)
            throw new ArgumentOutOfRangeException(nameof(rawHtml), $"HTML payload exceeds {DefaultMaxHtmlBytes} UTF-8 bytes.");

        var request = new FirecrawlScrapeRequest(
            RequestId: CreateRequestId(requestPrefix),
            SourceUri: effectiveUri,
            InlineUtf8: rawHtml,
            MimeHint: "text/html",
            Formats: [FirecrawlOutputFormat.Markdown, FirecrawlOutputFormat.CleanHtml, FirecrawlOutputFormat.Links],
            AllowRemoteEgress: false,
            AllowLoopbackFixtures: false,
            OnlyMainContent: true,
            MaxPageBytes: DefaultMaxHtmlBytes);

        var doc = await Engine.ScrapeAsync(request, ct).ConfigureAwait(false);
        var markdown = ScrubResidualActiveHtml(doc.Markdown ?? string.Empty);
        var plainText = BuildPlainTextFromMarkdown(markdown);
        var links = doc.SafeLinks
            .Where(IsSafeExtractedLink)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var resolvedTitle = !string.IsNullOrWhiteSpace(doc.Metadata.Title)
            ? NormalizeTitle(doc.Metadata.Title, fallbackTitle)
            : (!string.IsNullOrWhiteSpace(doc.Title) ? NormalizeTitle(doc.Title, fallbackTitle) : fallbackTitle);

        var shaHex = string.IsNullOrWhiteSpace(doc.ContentSha256)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(markdown))).ToLowerInvariant()
            : doc.ContentSha256;

        var hadActiveVectors = ContainsActiveScriptOrTrackingMarker(rawHtml);
        return new TapalSanitizedHtmlDocument(
            SourceUri: doc.SourceUri,
            LogicalTitle: resolvedTitle,
            Markdown: markdown,
            PlainText: plainText,
            ExtractedLinks: Array.AsReadOnly(links),
            ContentSha256Hex: shaHex,
            AirGapEnforced: true,
            StrippedActiveScriptsOrTrackers: hadActiveVectors && !ContainsActiveScriptOrTrackingMarker(markdown),
            IsNativeBackendActive: IsNativeBackendActive);
    }

    private static void ValidateSafeSingleSegmentFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Attachment filename must not be empty.", nameof(fileName));
        var trimmed = fileName.Trim();
        if (trimmed.Length > MaxTitleLength ||
            trimmed is "." or ".." ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains('\0') ||
            trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Attachment filename must be a safe single path segment.", nameof(fileName));
        }
    }

    private static string NormalizeTitle(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        var clean = Regex.Replace(raw, @"[\r\n\t\p{C}]+", " ").Trim();
        if (clean.Length == 0)
            return fallback;
        return clean.Length <= MaxTitleLength ? clean : clean[..MaxTitleLength];
    }

    private static string CreateRequestId(string prefix) =>
        $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(48, prefix.Length + 33)];

    private static bool ContainsActiveScriptOrTrackingMarker(string text) =>
        text.Contains("<script", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("onerror=", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("onload=", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("width=\"1\"", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("height=\"1\"", StringComparison.OrdinalIgnoreCase);

    private static string ScrubResidualActiveHtml(string markdown)
    {
        var scrubbed = ScriptBlockRegex().Replace(markdown, string.Empty);
        scrubbed = Regex.Replace(scrubbed, @"javascript:", "blocked:", RegexOptions.IgnoreCase);
        return scrubbed.Trim();
    }

    private static string BuildPlainTextFromMarkdown(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;

        var noLinks = MarkdownLinkRegex().Replace(markdown, "$1 ($2)");
        var noHeadingMarkers = HeadingPrefixRegex().Replace(noLinks, string.Empty);
        var normalizedLines = noHeadingMarkers
            .Split('\n', StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0);
        return string.Join(Environment.NewLine, normalizedLines);
    }

    private static bool IsSafeExtractedLink(string? link) =>
        !string.IsNullOrWhiteSpace(link) &&
        Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"<script\b[^>]*>[\s\S]*?</script>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptBlockRegex();

    [GeneratedRegex(@"<style\b[^>]*>[\s\S]*?</style>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StyleBlockRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^)\s]+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"^#{1,6}\s+", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex HeadingPrefixRegex();

    private sealed class TapalManagedOfflineFirecrawlEngine : IFirecrawlEngine
    {
        public bool IsNativeBackendActive => false;

        public Task<FirecrawlPageDocument> ScrapeAsync(FirecrawlScrapeRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            ct.ThrowIfCancellationRequested();

            var raw = request.InlineUtf8 ?? request.ArchiveBundle!.Pages[0].Body;
            return Task.FromResult(SanitizeManagedDocument(request.SourceUri, raw));
        }

        public Task<FirecrawlCrawlOutcome> CrawlAsync(FirecrawlCrawlRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            ct.ThrowIfCancellationRequested();

            var pages = request.ArchiveBundle.Pages
                .Take(request.MaxPages)
                .Select(p => SanitizeManagedDocument(p.Uri, p.Body))
                .ToImmutableArray();
            return Task.FromResult(new FirecrawlCrawlOutcome(
                Pages: pages,
                SkippedTargets: ImmutableArray<FirecrawlSkippedTarget>.Empty,
                Warnings: ImmutableArray<string>.Empty,
                ElapsedMs: 1));
        }

        public Task<FirecrawlMapOutcome> MapAsync(FirecrawlMapRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            ct.ThrowIfCancellationRequested();

            var links = request.ArchiveBundle.Pages
                .Select(p => p.Uri)
                .Where(u => string.IsNullOrWhiteSpace(request.Search) ||
                            u.Contains(request.Search, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(request.Limit)
                .ToImmutableArray();
            return Task.FromResult(new FirecrawlMapOutcome(
                BaseUrl: request.RootUri,
                Links: links,
                Warnings: ImmutableArray<string>.Empty,
                ElapsedMs: 1));
        }

        public async Task<FirecrawlMemKernelExtractResult> ExtractToMemKernelAsync(
            IMemKernelStore memKernelStore,
            FirecrawlScrapeRequest request,
            FirecrawlMemKernelIngestOptions? ingestOptions = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(memKernelStore);
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            var effective = ingestOptions ?? new FirecrawlMemKernelIngestOptions();
            effective.Validate();
            ct.ThrowIfCancellationRequested();

            var page = SanitizeManagedDocument(request.SourceUri, request.InlineUtf8 ?? request.ArchiveBundle!.Pages[0].Body);
            var lines = (page.Markdown ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(32);
            var ingest = await memKernelStore.IngestSubagentReportAsync(
                $"firecrawl:{request.SourceUri}",
                string.Join('\n', lines),
                effective.TrustRing,
                ct).ConfigureAwait(false);

            return new FirecrawlMemKernelExtractResult(page, ingest);
        }

        private static FirecrawlPageDocument SanitizeManagedDocument(string sourceUri, string rawHtml)
        {
            var titleMatch = Regex.Match(rawHtml, @"<title[^>]*>([\s\S]*?)</title>", RegexOptions.IgnoreCase);
            var title = titleMatch.Success ? WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim() : null;

            var cleaned = ScriptBlockRegex().Replace(rawHtml, string.Empty);
            cleaned = StyleBlockRegex().Replace(cleaned, string.Empty);
            cleaned = Regex.Replace(cleaned, @"<!--[\s\S]*?-->", string.Empty);
            // Strip 1x1 tracking pixel images.
            cleaned = Regex.Replace(
                cleaned,
                @"<img\b[^>]*(?:width\s*=\s*[""']?1[""']?|height\s*=\s*[""']?1[""']?)[^>]*>",
                string.Empty,
                RegexOptions.IgnoreCase);

            var links = ImmutableArray.CreateBuilder<string>();
            foreach (Match m in Regex.Matches(cleaned, @"href\s*=\s*[""'](https?://[^""'\s]+)[""']", RegexOptions.IgnoreCase))
            {
                var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (!links.Contains(href))
                    links.Add(href);
            }

            var md = Regex.Replace(cleaned, @"<h1[^>]*>([\s\S]*?)</h1>", m => $"\n# {StripTags(m.Groups[1].Value)}\n", RegexOptions.IgnoreCase);
            md = Regex.Replace(md, @"<h2[^>]*>([\s\S]*?)</h2>", m => $"\n## {StripTags(m.Groups[1].Value)}\n", RegexOptions.IgnoreCase);
            md = Regex.Replace(md, @"<a\b[^>]*href\s*=\s*[""'](https?://[^""'\s]+)[""'][^>]*>([\s\S]*?)</a>",
                m => $"[{StripTags(m.Groups[2].Value)}]({WebUtility.HtmlDecode(m.Groups[1].Value).Trim()})",
                RegexOptions.IgnoreCase);
            md = Regex.Replace(md, @"</(?:p|div|li|tr|blockquote|section|article)>|<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            md = string.Join('\n', md.Split('\n').Select(line => StripTags(line)).Where(line => line.Length > 0));
            md = Regex.Replace(md, @"\r\n?", "\n");
            md = Regex.Replace(md, @"\n{3,}", "\n\n").Trim();

            var bytes = Encoding.UTF8.GetBytes(rawHtml);
            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(md))).ToLowerInvariant();
            return new FirecrawlPageDocument(
                SourceUri: sourceUri,
                CanonicalUrl: sourceUri,
                Metadata: new FirecrawlMetadata(
                    SourceUrl: sourceUri,
                    StatusCode: 200,
                    ContentType: "text/html",
                    Title: title),
                ContentSha256: sha,
                ByteLength: bytes.Length,
                Truncated: false,
                SourceKind: FirecrawlSourceKind.LocalHtml,
                Title: title,
                Markdown: md,
                CleanHtml: cleaned.Trim(),
                Links: links.ToImmutable());
        }

        private static string StripTags(string html)
        {
            var withoutTags = Regex.Replace(html, @"<[^>]+>", " ");
            var decoded = WebUtility.HtmlDecode(withoutTags);
            return Regex.Replace(decoded, @"[ \t]{2,}", " ").Trim();
        }
    }
}
