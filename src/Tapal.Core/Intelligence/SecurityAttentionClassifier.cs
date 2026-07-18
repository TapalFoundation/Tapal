using Tapal.Core.Domain;

namespace Tapal.Core.Intelligence;

public static class SecurityAttentionClassifier
{
    public static IReadOnlyList<string> SubjectSignals { get; } =
    [
        "security alert",
        "new sign-in",
        "new login",
        "unrecognized sign-in",
        "unrecognized login",
        "suspicious activity",
        "fraud alert",
        "password changed",
        "password reset",
        "verification code",
        "two-factor",
        "2fa code",
        "mfa code",
        "account recovery",
        "account locked"
    ];

    public static bool IsCandidate(MailMessageSummary message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return IsCandidateSubject(message.Subject);
    }

    public static bool IsCandidateSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return false;
        }

        return SubjectSignals.Any(signal => subject.Contains(signal, StringComparison.OrdinalIgnoreCase));
    }
}
