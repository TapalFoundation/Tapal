using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store;

public enum LocalStoreFailureKind
{
    DiskFull,
    Corrupt,
    ReadOnly,
    Busy,
    Unavailable,
    DowngradeRequired,
    MigrationFailedRestored
}

public sealed class LocalStoreFailureException : IOException
{
    public LocalStoreFailureException(
        LocalStoreFailureKind kind,
        string message,
        string userAction,
        Exception innerException)
        : base(message, innerException)
    {
        Kind = kind;
        UserAction = userAction;
    }

    public LocalStoreFailureKind Kind { get; }

    public string UserAction { get; }

    public bool IsDowngradeRequired { get; init; }
}

public sealed record LocalStoreRecoveryResult(
    string RecoveryId,
    DateTimeOffset PreservedAt,
    int PreservedItemCount);

public static class LocalStoreFailures
{
    private const int SqliteBusy = 5;
    private const int SqliteReadOnly = 8;
    private const int SqliteIoError = 10;
    private const int SqliteCorrupt = 11;
    private const int SqliteFull = 13;
    private const int SqliteCannotOpen = 14;
    private const int SqliteNotDatabase = 26;
    private const int PosixNoSpaceLeft = 28;

    public static bool TryTranslate(
        Exception exception,
        out LocalStoreFailureException translated)
    {
        if (exception is LocalStoreFailureException existing)
        {
            translated = existing;
            return true;
        }

        if (exception is SqliteException sqlite)
        {
            return TryTranslateSqlite(sqlite, out translated);
        }

        if (exception is UnauthorizedAccessException)
        {
            translated = Create(LocalStoreFailureKind.ReadOnly, exception);
            return true;
        }

        if (exception is IOException ioException)
        {
            var nativeCode = ioException.HResult & 0xFFFF;
            var message = ioException.Message;
            var kind = nativeCode == PosixNoSpaceLeft ||
                       message.Contains("no space left", StringComparison.OrdinalIgnoreCase) ||
                       message.Contains("disk full", StringComparison.OrdinalIgnoreCase)
                ? LocalStoreFailureKind.DiskFull
                : LocalStoreFailureKind.Unavailable;
            translated = Create(kind, exception);
            return true;
        }

        translated = null!;
        return false;
    }

    public static LocalStoreFailureException Corrupt(Exception innerException) =>
        Create(LocalStoreFailureKind.Corrupt, innerException);

    private static bool TryTranslateSqlite(
        SqliteException exception,
        out LocalStoreFailureException translated)
    {
        var kind = exception.SqliteErrorCode switch
        {
            SqliteFull => LocalStoreFailureKind.DiskFull,
            SqliteCorrupt or SqliteNotDatabase => LocalStoreFailureKind.Corrupt,
            SqliteReadOnly => LocalStoreFailureKind.ReadOnly,
            SqliteBusy => LocalStoreFailureKind.Busy,
            SqliteIoError or SqliteCannotOpen => LocalStoreFailureKind.Unavailable,
            _ => (LocalStoreFailureKind?)null
        };
        if (kind is null)
        {
            translated = null!;
            return false;
        }

        translated = Create(kind.Value, exception);
        return true;
    }

    private static LocalStoreFailureException Create(
        LocalStoreFailureKind kind,
        Exception innerException)
    {
        var (message, action) = kind switch
        {
            LocalStoreFailureKind.DiskFull => (
                "Tapal could not save mail because this device does not have enough free storage.",
                "Free storage on this device, then retry. Tapal did not discard the existing local mailbox."),
            LocalStoreFailureKind.Corrupt => (
                "Tapal stopped because the local mailbox cache appears damaged. Provider mail was not changed.",
                "Open Support to preserve recovery evidence, then rebuild the local cache or restore a known-good backup."),
            LocalStoreFailureKind.ReadOnly => (
                "Tapal cannot write to its local mailbox storage.",
                "Check storage permissions and whether the disk is writable, then reopen Tapal."),
            LocalStoreFailureKind.Busy => (
                "Tapal's local mailbox is temporarily busy in another operation.",
                "Wait for the current Tapal operation to finish, then retry."),
            LocalStoreFailureKind.DowngradeRequired => (
                "This local database was saved by a newer version of Tapal.",
                "Install the latest version of Tapal to open your saved data without losing any items."),
            LocalStoreFailureKind.MigrationFailedRestored => (
                "A database update could not finish cleanly, so Tapal automatically restored your pre-update snapshot with zero data loss.",
                "Try opening Tapal again or review technical details."),
            _ => (
                "Tapal could not access its local mailbox storage.",
                "Check that the disk is connected and writable, then reopen Tapal or use Support for recovery.")
        };
        return new LocalStoreFailureException(kind, message, action, innerException);
    }
}
