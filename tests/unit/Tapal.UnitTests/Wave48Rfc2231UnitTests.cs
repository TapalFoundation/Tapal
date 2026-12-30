// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Mime;
using Xunit;

namespace Tapal.UnitTests;

public sealed class Wave48Rfc2231UnitTests
{
    // Requirement L1715: ValidateAndDecodeRfc2231FileNameHeaders decodes folded multiline headers,
    // strips language tags, handles utf-8/iso-8859-1/windows-1252/us-ascii and split multi-byte UTF-8 sequences,
    // and ignores plain non-RFC-2231 filename/name attributes cleanly.
    [Fact]
    public void ValidateAndDecodeRfc2231FileNameHeaders_decodes_folded_multibyte_and_charsets_L1715()
    {
        var decodedSplitUtf8 = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
            contentDispositionHeader:
                "attachment;\r\n" +
                "\tfilename*0*=utf-8'en-US'budget-%E2%82;\r\n" +
                " filename*1*=%AC-report;\r\n" +
                " filename*2=\"-2026.pdf\"",
            contentTypeHeader: "application/pdf; name=\"fallback.pdf\"");

        Assert.Equal("budget-\u20AC-report-2026.pdf", decodedSplitUtf8);

        var decodedLatin1 = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
            contentDispositionHeader: "attachment; filename*0*=iso-8859-1'fr'r%E9sum%E9; filename*1=.txt",
            contentTypeHeader: null);
        Assert.Equal("résumé.txt", decodedLatin1);

        var decodedWin1252 = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
            contentDispositionHeader: null,
            contentTypeHeader: "text/plain; name*=windows-1252''quote-%93hi%94.txt");
        Assert.Equal("quote-\u201Chi\u201D.txt", decodedWin1252);

        var decodedAscii = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
            contentDispositionHeader: "attachment; filename*=us-ascii'en'readme%20v1.txt",
            contentTypeHeader: null);
        Assert.Equal("readme v1.txt", decodedAscii);

        var basicOnly = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
            contentDispositionHeader: "attachment; filename=\"plain-ascii.txt\"",
            contentTypeHeader: "text/plain; name=\"plain-ascii.txt\"");
        Assert.Null(basicOnly);

        var basicFallback = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
            contentDispositionHeader: "attachment; filename=\"safe-basic.txt\"",
            contentTypeHeader: "text/plain; name*0*=utf-8''ignored; name*2=ignored");
        Assert.Null(basicFallback);
    }

    // Requirement L1715: Malformed, gapped, duplicate, orphan, unsupported-charset, bad-percent,
    // and control-character RFC 2231 headers fail closed with redacted FormatException diagnostics
    // across both Content-Disposition and Content-Type.
    [Theory]
    [InlineData("attachment; filename*=iso-2022-jp''SecretToken.txt", null)]
    [InlineData("attachment; filename*=ebcdic-cp-us''SecretToken.txt", null)]
    [InlineData("attachment; filename*=utf-8'SecretToken.txt", null)]
    [InlineData("attachment; filename*=utf-8''%ZZSecretToken.txt", null)]
    [InlineData("attachment; filename*0*=utf-8''Secret; filename*2=Token.txt", null)]
    [InlineData("attachment; filename*0=Secret; filename*0=Token.txt", null)]
    [InlineData("attachment; filename*1=SecretToken.txt", null)]
    [InlineData("attachment; filename*=utf-8''Secret%0AToken.txt", null)]
    [InlineData("attachment; filename*=utf-8''Secret%00Token.txt", null)]
    [InlineData("attachment", "text/plain;\r\n name*0*=utf-8''Secret;\r\n name*2=Token.txt")]
    [InlineData("attachment; filename=\"safe-basic.txt\"", "text/plain; name*=iso-2022-jp''SecretToken.txt")]
    public void ValidateAndDecodeRfc2231FileNameHeaders_rejects_malformed_and_redacts_L1715(
        string? contentDispositionHeader,
        string? contentTypeHeader)
    {
        var ex = Assert.Throws<FormatException>(() =>
            SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
                contentDispositionHeader,
                contentTypeHeader));

        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.DoesNotContain("SecretToken", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("safe-basic.txt", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
