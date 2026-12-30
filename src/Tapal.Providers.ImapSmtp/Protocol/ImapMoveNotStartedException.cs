namespace Tapal.Providers.ImapSmtp.Protocol;

/// <summary>
/// The gateway failed before invoking any message-mutating move command.
/// Never use this for a failure from MOVE or its COPY/STORE/EXPUNGE fallback.
/// </summary>
public sealed class ImapMoveNotStartedException : Exception
{
    public ImapMoveNotStartedException(Exception cause)
        : base("The IMAP move was not submitted to the mail server.", cause)
    {
        ArgumentNullException.ThrowIfNull(cause);
    }
}
