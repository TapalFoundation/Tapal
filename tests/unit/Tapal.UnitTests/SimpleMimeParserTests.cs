using System.Text;
using Tapal.Core.Mime;

namespace Tapal.UnitTests;

public sealed class SimpleMimeParserTests
{
    [Theory]
    [InlineData("utf-8", "caf=C3=A9 =F0=9F=93=A8", "café 📨")]
    [InlineData("iso-8859-1", "caf=E9", "café")]
    [InlineData("windows-1252", "price_=80", "price_€")]
    public void Quoted_printable_text_decodes_bytes_using_declared_charset(string charset, string body, string expected)
    {
        var parsed = Parse($"Content-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n{body}");
        Assert.Equal(expected, parsed.PlainTextBody);
    }

    [Fact]
    public void Base64_text_honors_non_utf8_charset()
    {
        var parsed = Parse("Content-Type: text/plain; charset=iso-8859-1\r\nContent-Transfer-Encoding: base64\r\n\r\nY2Fm6Q==");
        Assert.Equal("café", parsed.PlainTextBody);
    }

    [Fact]
    public void Encoded_headers_decode_q_b_charsets_and_adjacent_folded_words()
    {
        var parsed = Parse("Subject: =?UTF-8?Q?caf=C3=A9_?=\r\n\t=?ISO-8859-1?B?6Q==?=\r\nFrom: =?UTF-8?Q?Ren=C3=A9?= <rene@example.test>\r\n\r\nBody");
        Assert.Equal("café é", parsed.Subject);
        Assert.Equal("René <rene@example.test>", parsed.From);
    }

    [Fact]
    public void Quoted_printable_attachments_preserve_arbitrary_bytes_and_soft_line_breaks()
    {
        var parsed = Parse(Mixed("text/plain\r\n\r\nVisible body", "application/octet-stream\r\nContent-Disposition: attachment; filename=bytes.bin\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n=00=FF=80=\r\n=3D"));
        Assert.Equal(new byte[] { 0, 255, 128, 61 }, Assert.Single(parsed.Attachments).Content);
    }

    [Fact]
    public void Nested_alternative_body_is_selected_independently_of_text_attachment_order()
    {
        var parsed = Parse(Mixed(
            "text/plain\r\nContent-Disposition: attachment; filename=notes.txt\r\n\r\nNot the body",
            "multipart/alternative; boundary=inner\r\n\r\n--inner\r\nContent-Type: text/plain\r\n\r\nVisible plain\r\n--inner\r\nContent-Type: text/html\r\n\r\n<p>Visible HTML</p>\r\n--inner--"));
        Assert.Equal("Visible plain", parsed.PlainTextBody);
        Assert.Equal("<p>Visible HTML</p>", parsed.HtmlBody);
        Assert.Equal("Not the body", Encoding.UTF8.GetString(Assert.Single(parsed.Attachments).Content));
    }

    [Fact]
    public void Nested_related_html_uses_plain_fallback_and_retains_inline_resource()
    {
        var parsed = Parse(Mixed("multipart/related; boundary=related\r\n\r\n--related\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>HTML &amp; body</p><img src=\"cid:logo\">\r\n--related\r\nContent-Type: image/png; name=logo.png\r\nContent-Disposition: inline; filename=logo.png\r\nContent-ID: <logo>\r\nContent-Transfer-Encoding: base64\r\n\r\nAP+A\r\n--related--"));
        Assert.Equal("HTML & body", parsed.PlainTextBody);
        Assert.Contains("cid:logo", parsed.HtmlBody);
        var image = Assert.Single(parsed.Attachments);
        Assert.Equal("logo.png", image.FileName);
        Assert.Equal(new byte[] { 0, 255, 128 }, image.Content);
    }

    [Fact]
    public void Boundary_tokens_inside_content_are_not_delimiters_and_attachment_newlines_are_preserved()
    {
        var parsed = Parse(Mixed("text/plain\r\n\r\nBefore --outer after\r\n--outer-extra\r\nStill body", "text/plain\r\nContent-Disposition: attachment; filename=lines.txt\r\n\r\nline\r\n\r\n"));
        Assert.Equal("Before --outer after\r\n--outer-extra\r\nStill body", parsed.PlainTextBody);
        Assert.Equal("line\r\n\r\n", Encoding.UTF8.GetString(Assert.Single(parsed.Attachments).Content));
    }

    [Fact]
    public void Quoted_boundary_parameters_and_extended_filename_charsets_are_decoded()
    {
        var parsed = Parse("Content-Type: multipart/mixed; boundary = \"a;b\"\r\n\r\n--a;b\r\nContent-Type: text/plain\r\n\r\nBody\r\n--a;b\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename*=iso-8859-1'en'caf%E9.txt\r\n\r\nAttachment\r\n--a;b--\r\nIgnored epilogue");
        Assert.Equal("Body", parsed.PlainTextBody);
        Assert.Equal("café.txt", Assert.Single(parsed.Attachments).FileName);
    }

    [Theory]
    [InlineData("Content-Type: multipart/mixed\r\n\r\nNot a MIME body")]
    [InlineData("Content-Type: multipart/mixed; boundary=missing\r\n\r\nPreamble only")]
    public void Invalid_multipart_preserves_existing_literal_body_fallback(string message)
    {
        var parsed = Parse(message);
        Assert.Equal(message.Split("\r\n\r\n", 2)[1], parsed.PlainTextBody);
        Assert.Null(parsed.HtmlBody);
        Assert.Empty(parsed.Attachments);
    }

    [Fact]
    public void Truncated_multipart_retains_last_complete_part_without_closing_delimiter()
    {
        var parsed = Parse("Content-Type: multipart/mixed; boundary=b\n\nPreamble\n--b\nContent-Type: text/plain\n\nRecovered body");
        Assert.Equal("Recovered body", parsed.PlainTextBody);
    }

    [Fact]
    public void Malformed_transfer_and_unknown_charset_do_not_throw_or_drop_literal_text()
    {
        var parsed = Parse("Subject: =?UTF-8?B?invalid!?=\r\nContent-Type: text/plain; charset=not-a-charset\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nraw=GG caf=C3=A9=\r\n continued");
        Assert.Equal("=?UTF-8?B?invalid!?=", parsed.Subject);
        Assert.Equal("raw=GG café continued", parsed.PlainTextBody);
        Assert.Equal("invalid!", Parse("Content-Transfer-Encoding: base64\r\n\r\ninvalid!").PlainTextBody);
    }

    // L1452: quoted/unquoted/mixed sections, split-byte UTF-8, charset/language tags, and reordering.
    [Fact]
    public void Rfc2231_continuations_decode_mixed_split_multibyte_charsets_languages_and_reordered_sections()
    {
        // Mixed encoded section 0 + encoded split-byte section 1 + regular quoted section 2.
        // 3-byte € (%E2%82%AC) and 4-byte 📨 (%F0%9F%93%A8) span sections with arbitrary reordering.
        var splitUtf8Reordered = Mixed(
            "application/octet-stream\r\n" +
            "Content-Disposition: attachment;\r\n" +
            " filename*2=\" 2026 \\\"v1\\\".bin\";\r\n" +
            " filename*0*=utf-8'en-US'%E2%82%AC%20%F0%9F;\r\n" +
            " filename*1*=%93%A8-report\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\nAQID\r\n");
        var parsedSplit = Parse(splitUtf8Reordered);
        var splitAttachment = Assert.Single(parsedSplit.Attachments);
        Assert.Equal("€ 📨-report 2026 \"v1\".bin", splitAttachment.FileName);

        // Interrupting a split multibyte UTF-8 sequence with an ASCII regular section fails closed cleanly.
        var brokenSplitAcrossRegular = Mixed(
            "application/pdf\r\n" +
            "Content-Disposition: attachment;\r\n" +
            " filename*0*=utf-8'en-US'%F0%9F;\r\n" +
            " filename*1=\"-cut.pdf\"\r\n\r\nAQID\r\n");
        var brokenError = Assert.Throws<FormatException>(() => Parse(brokenSplitAcrossRegular));
        Assert.Equal("Unsupported MIME filename continuation.", brokenError.Message);

        // Initial regular unquoted + regular quoted section followed by ASCII percent-encoded section.
        var initialRegularAscii = Mixed(
            "text/plain\r\n" +
            "Content-Disposition: attachment; filename*0=quarter-; filename*1=\"4 \\\"final\\\"\"; filename*2*=%20notes.txt\r\n\r\nhi\r\n");
        Assert.Equal("quarter-4 \"final\" notes.txt", Assert.Single(Parse(initialRegularAscii).Attachments).FileName);

        // ISO-8859-1, Windows-1252, and US-ASCII continuation decoding with valid 63-char language tags.
        var sixtyThreeCharLang = "en-" + new string('x', 60);
        var latin1 = Mixed(
            $"application/pdf; name*0*=iso-8859-1'{sixtyThreeCharLang}'caf%E9; name*1=-plan.pdf\r\n\r\ndata\r\n");
        Assert.Equal("café-plan.pdf", Assert.Single(Parse(latin1).Attachments).FileName);

        var win1252 = Mixed(
            "application/pdf\r\nContent-Disposition: attachment; filename*0*=windows-1252'de-DE'price-%80; filename*1*=%20list.pdf\r\n\r\ndata\r\n");
        Assert.Equal("price-€ list.pdf", Assert.Single(Parse(win1252).Attachments).FileName);

        var usAscii = Mixed(
            "text/plain\r\nContent-Disposition: attachment; filename*0*=us-ascii''ascii; filename*1*=%2Ddoc.txt\r\n\r\nhi\r\n");
        Assert.Equal("ascii-doc.txt", Assert.Single(Parse(usAscii).Attachments).FileName);

        // Quoted bare disposition filename takes precedence over malformed Content-Type name*0*.
        var bareFilenameOverridesMalformedTypeName = Mixed(
            "application/octet-stream; name*0*=utf-8''a; name*2*=b\r\n" +
            "Content-Disposition: attachment; filename=\"safe-basic.txt\"\r\n\r\nhi\r\n");
        Assert.Equal("safe-basic.txt", Assert.Single(Parse(bareFilenameOverridesMalformedTypeName).Attachments).FileName);
    }

    // L1452: duplicate, gapped, missing-0, leading-zero, quoted *0*=, invalid hex, control bytes,
    // initial-regular-with-non-ASCII-encoded-octets, unsupported aliases/charsets, and invalid language tags fail closed.
    [Theory]
    [InlineData("filename*0=a; filename*0=b")]
    [InlineData("filename*0*=utf-8''a; filename*2*=b")]
    [InlineData("filename*1*=utf-8''a.txt")]
    [InlineData("filename*00*=utf-8''a.txt")]
    [InlineData("filename*0*=\"utf-8''quoted.txt\"")]
    [InlineData("filename*0*=utf-8''%GG.txt")]
    [InlineData("filename*0*=utf-8''bad%00name.txt")]
    [InlineData("filename*0*=utf-8''bad%0Aname.txt")]
    [InlineData("filename*0=\"Report \"; filename*1*=%E2%82%AC.pdf")]
    [InlineData("filename*0*=utf8''unsupported-alias.txt")]
    [InlineData("filename*0*=latin1''unsupported-alias.txt")]
    [InlineData("filename*0*=iso-2022-jp''%1B%24B.txt")]
    [InlineData("filename*0*=shift_jis''%82%A0.txt")]
    [InlineData("filename*0*=utf-8'1bad'file.txt")]
    [InlineData("filename*0*=utf-8'en-'file.txt")]
    [InlineData("filename*0*=utf-8'en--us'file.txt")]
    [InlineData("filename*0*=utf-8'en-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'file.txt")]
    [InlineData("filename*=utf-8''single.txt; filename*0*=utf-8''dual.txt")]
    public void Rfc2231_malformed_or_unsupported_continuations_fail_closed(string dispositionParameters)
    {
        var raw = Mixed($"application/octet-stream\r\nContent-Disposition: attachment; {dispositionParameters}\r\n\r\nbytes\r\n");
        var error = Assert.Throws<FormatException>(() => Parse(raw));
        Assert.Equal("Unsupported MIME filename continuation.", error.Message);
    }

    // L1613: language-display stripping, historical basic filename fallback, and private-name redaction on failure.
    [Fact]
    public void Rfc2231_language_tags_strip_from_display_basic_fallback_works_and_failures_redact_private_names()
    {
        // Language tags (en-US, de-DE, and 63-char RFC 2231 tags) validate syntax and are stripped from returned filenames.
        var sixtyThreeCharLang = "en-" + new string('x', 60);
        var withLanguageTags = Mixed(
            "application/pdf\r\n" +
            $"Content-Disposition: attachment; filename*0*=utf-8'{sixtyThreeCharLang}'quarterly-; filename*1*=report%2Epdf\r\n\r\nAQID\r\n",
            "application/pdf\r\n" +
            "Content-Disposition: attachment; filename*=utf-8'de-DE'Uebersicht.pdf\r\n\r\nAQID\r\n");
        var parsedLang = Parse(withLanguageTags);
        Assert.Equal(2, parsedLang.Attachments.Count);
        Assert.Equal("quarterly-report.pdf", parsedLang.Attachments[0].FileName);
        Assert.Equal("Uebersicht.pdf", parsedLang.Attachments[1].FileName);
        Assert.DoesNotContain("en-xxx", parsedLang.Attachments[0].FileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("de-DE", parsedLang.Attachments[1].FileName, StringComparison.OrdinalIgnoreCase);

        // Historical basic filename="..." fallback works cleanly when no RFC 2231 extended filename* parameter exists.
        var basicFallback = Mixed(
            "text/plain; name*0*=utf-8''ignored-a; name*2*=ignored-b\r\n" +
            "Content-Disposition: attachment; filename=\"legacy-basic-report.txt\"\r\n\r\nhello\r\n");
        Assert.Equal("legacy-basic-report.txt", Assert.Single(Parse(basicFallback).Attachments).FileName);

        // Failures never leak private filename tokens in exception messages.
        const string privateSensitiveToken = "secret-tax-return-2026";
        var privateFailure = Mixed(
            $"application/octet-stream\r\nContent-Disposition: attachment; filename*0*=iso-2022-jp''{privateSensitiveToken}.pdf\r\n\r\nAQID\r\n");
        var error = Assert.Throws<FormatException>(() => Parse(privateFailure));
        Assert.Equal("Unsupported MIME filename continuation.", error.Message);
        Assert.DoesNotContain(privateSensitiveToken, error.Message, StringComparison.Ordinal);
    }

    private static ParsedMimeMessage Parse(string message) => SimpleMimeParser.Parse(message, "fallback");

    private static string Mixed(params string[] parts) =>
        "Content-Type: multipart/mixed; boundary=outer\r\n\r\nPreamble\r\n" +
        string.Concat(parts.Select(part => $"--outer\r\nContent-Type: {part}\r\n")) +
        "--outer--\r\nEpilogue";
}
