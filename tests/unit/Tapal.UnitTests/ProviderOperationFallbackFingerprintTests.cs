using System.Text;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class ProviderOperationFallbackFingerprintTests
{
    [Fact]
    public void Exact_fallback_fingerprint_matches_normalized_envelope_body_bcc_and_attachment()
    {
        var attemptedAt = DateTimeOffset.Parse("2026-07-11T10:00:00Z");
        var request = Request();
        var operation = new QueuedMailOperation(
            "send-fallback-fingerprint",
            MessageOperationKind.Send,
            "acct-1",
            null,
            attemptedAt.AddMinutes(-1),
            ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Send, request),
            AttemptCount: 0,
            LastAttemptAt: attemptedAt);

        Assert.True(ProviderOperationFallbackFingerprint.TryCreate(operation, out var criteria));
        Assert.True(ProviderOperationFallbackFingerprint.Matches(
            criteria,
            MatchingMime(),
            attemptedAt.AddMinutes(1)));
        Assert.Equal("sender@example.com", criteria.SearchFrom);
        Assert.Equal("Quarterly review", criteria.SearchSubject);
        Assert.DoesNotContain("sender", criteria.Fingerprint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(64, criteria.Fingerprint.Length);
    }

    [Fact]
    public void Fallback_fingerprint_rejects_body_bcc_attachment_and_time_differences()
    {
        var attemptedAt = DateTimeOffset.Parse("2026-07-11T10:00:00Z");
        var operation = new QueuedMailOperation(
            "send-fallback-rejections",
            MessageOperationKind.Send,
            "acct-1",
            null,
            attemptedAt,
            ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Send, Request()),
            AttemptCount: 0,
            LastAttemptAt: attemptedAt);
        Assert.True(ProviderOperationFallbackFingerprint.TryCreate(operation, out var criteria));

        Assert.False(ProviderOperationFallbackFingerprint.Matches(
            criteria,
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(MatchingMime()).Replace("Line two", "Different body", StringComparison.Ordinal)),
            attemptedAt));
        Assert.False(ProviderOperationFallbackFingerprint.Matches(
            criteria,
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(MatchingMime()).Replace("Bcc: hidden@example.com\r\n", string.Empty, StringComparison.Ordinal)),
            attemptedAt));
        Assert.False(ProviderOperationFallbackFingerprint.Matches(
            criteria,
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(MatchingMime()).Replace("ZmlsZQ==", "b3RoZXI=", StringComparison.Ordinal)),
            attemptedAt));
        Assert.False(ProviderOperationFallbackFingerprint.Matches(
            criteria,
            MatchingMime(),
            attemptedAt.AddHours(1)));
    }

    [Fact]
    public void Fallback_result_requires_one_exact_match_and_a_complete_search()
    {
        Assert.True(new ProviderOperationFallbackMatchResult(1, true).HasUniqueExactMatch);
        Assert.False(new ProviderOperationFallbackMatchResult(0, true).HasUniqueExactMatch);
        Assert.False(new ProviderOperationFallbackMatchResult(2, true).HasUniqueExactMatch);
        Assert.False(new ProviderOperationFallbackMatchResult(1, false).HasUniqueExactMatch);
    }

    private static SendMailRequest Request() =>
        new(
            "Sender <sender@example.com>",
            ["second@example.com", "first@example.com"],
            ["copy@example.com"],
            ["hidden@example.com"],
            "Quarterly  review",
            "Line one\nLine two",
            null,
            [new RemoteAttachment("Report.txt", "text/plain", Encoding.UTF8.GetBytes("file"))]);

    private static byte[] MatchingMime() =>
        Encoding.UTF8.GetBytes(
            "From: sender@example.com\r\n" +
            "To: first@example.com, second@example.com\r\n" +
            "Cc: copy@example.com\r\n" +
            "Bcc: hidden@example.com\r\n" +
            "Subject: Quarterly review\r\n" +
            "Date: Sat, 11 Jul 2026 10:01:00 +0000\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"fallback-boundary\"\r\n\r\n" +
            "--fallback-boundary\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Content-Transfer-Encoding: 8bit\r\n\r\n" +
            "Line one\r\nLine two\r\n" +
            "--fallback-boundary\r\n" +
            "Content-Type: text/plain; name=\"Report.txt\"\r\n" +
            "Content-Disposition: attachment; filename=\"Report.txt\"\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\n" +
            "ZmlsZQ==\r\n" +
            "--fallback-boundary--\r\n");
}
