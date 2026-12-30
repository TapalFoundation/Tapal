using System.Globalization;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

/// <summary>
/// Read-only bounded UID-space observation. No result is a durable cursor until
/// a separate store transaction commits its summaries, holds and cursor together.
/// </summary>
public interface IImapUidPageGateway
{
    Task<ImapUidPage> FetchUidPageAsync(ImapSmtpAccountSettings settings, string secret,
        RemoteMailFolder folder, ImapUidPageCursor? cursor, int maximumUidSpan, CancellationToken cancellationToken);
}

/// <summary>Exact mailbox epoch/high-water and the last numeric UID interval scanned.</summary>
public sealed record ImapUidPageCursor
{
    public ImapUidPageCursor(string accountId, string folderProviderPath, uint uidValidity,
        uint highWaterExclusive, uint scannedThroughUid)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountId);
        ArgumentException.ThrowIfNullOrEmpty(folderProviderPath);
        if (uidValidity == 0 || highWaterExclusive == 0 || scannedThroughUid >= highWaterExclusive)
            throw new ArgumentOutOfRangeException(nameof(scannedThroughUid), "An IMAP scan cursor requires a valid epoch and exclusive high-water.");
        AccountId = accountId;
        FolderProviderPath = folderProviderPath;
        UidValidity = uidValidity;
        HighWaterExclusive = highWaterExclusive;
        ScannedThroughUid = scannedThroughUid;
    }

    public string AccountId { get; }
    public string FolderProviderPath { get; }
    public uint UidValidity { get; }
    public uint HighWaterExclusive { get; }
    public uint ScannedThroughUid { get; }
    public bool ReachedHighWater => ScannedThroughUid == HighWaterExclusive - 1;
}

/// <summary>
/// An immutable page over one numeric UID interval. Missing UIDs are gaps, not
/// evidence that a previously retained local message should be deleted.
/// </summary>
public sealed class ImapUidPage
{
    public const int MaximumUidSpan = 256;

    public ImapUidPage(ImapUidPageCursor nextCursor, uint requestedAfterUid,
        int requestedUidSpan, IReadOnlyList<RemoteMessageSummary> summaries)
    {
        ArgumentNullException.ThrowIfNull(nextCursor);
        ArgumentNullException.ThrowIfNull(summaries);
        if (requestedUidSpan is < 1 or > MaximumUidSpan)
            throw new ArgumentOutOfRangeException(nameof(requestedUidSpan));
        var expectedEnd = (uint)Math.Min((ulong)nextCursor.HighWaterExclusive - 1,
            (ulong)requestedAfterUid + (uint)requestedUidSpan);
        if (requestedAfterUid >= nextCursor.HighWaterExclusive ||
            nextCursor.ScannedThroughUid != expectedEnd ||
            summaries.Count > requestedUidSpan)
            throw new ArgumentException("The IMAP page does not advance one bounded UID interval.", nameof(nextCursor));

        var captured = new RemoteMessageSummary[summaries.Count];
        uint previousUid = requestedAfterUid;
        for (var index = 0; index < captured.Length; index++)
        {
            var summary = summaries[index] ?? throw new ArgumentException("An IMAP page summary is missing.", nameof(summaries));
            if (!uint.TryParse(summary.ProviderMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
                uid == 0 || uid <= previousUid || uid > nextCursor.ScannedThroughUid ||
                summary.ProviderMessageId != uid.ToString(CultureInfo.InvariantCulture) ||
                summary.UidValidity != nextCursor.UidValidity || summary.To is null || summary.Cc is null)
                throw new ArgumentException("The IMAP page has an out-of-range, duplicate or uncertain UID.", nameof(summaries));
            captured[index] = summary with
            {
                To = Array.AsReadOnly(summary.To.ToArray()),
                Cc = Array.AsReadOnly(summary.Cc.ToArray())
            };
            previousUid = uid;
        }
        if (nextCursor.ScannedThroughUid == requestedAfterUid && captured.Length != 0)
            throw new ArgumentException("An empty UID interval cannot contain summaries.", nameof(summaries));

        NextCursor = nextCursor;
        RequestedAfterUid = requestedAfterUid;
        RequestedUidSpan = requestedUidSpan;
        Summaries = Array.AsReadOnly(captured);
    }

    public ImapUidPageCursor NextCursor { get; }
    public uint RequestedAfterUid { get; }
    public int RequestedUidSpan { get; }
    public IReadOnlyList<RemoteMessageSummary> Summaries { get; }
    public bool ReachedHighWater => NextCursor.ReachedHighWater;
}
