// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;

namespace Tapal.Core.Contracts;

public enum ImapHistoryTargetActivation { LocalOriginal, InertImported }
public enum ImapHistoryPhase { Preparing, Ready, Paused, Held, ExhaustedAsObserved }

public sealed record ImapHistorySource(string ProfileEpoch, string AccountId,
    string AccountIncarnationId, string LocalFolderId, string FolderProviderPath,
    string WriterGeneration);

public sealed record ImapHistorySession(string SessionId, ImapHistorySource Source,
    ImapHistoryTargetActivation TargetActivation, long Revision, ImapHistoryPhase Phase,
    uint? UidValidity, uint? HighWaterExclusive, uint ScannedThroughUid,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

// This is a submitted product request identity, not a cursor or retry permit.
public sealed record ImapHistoryRequestIdentity(string SessionId, string? PageId, long ExpectedRevision);
// These witnesses are a transient echo of the actual committed page, never a
// provider cursor, stored archive mapping, or permission to repeat the write.
public sealed record ImapHistoryAppliedRow(uint ObservedUid, string MessageId,
    string LocalIncarnationToken);
public sealed record ImapHistoryAppliedPage(string LocalAccountGeneration,
    IReadOnlyList<ImapHistoryAppliedRow> Rows);
public sealed record ImapHistoryWriteResult(ImapHistoryRequestIdentity Request,
    ImapHistorySession Session, int Observed, int Applied, int NotApplied, long UnresolvedDeclines)
{
    public ImapHistoryAppliedPage? AppliedPage { get; init; }
}

public enum ImapHistoryIntervalKind { PageHeader, Decline }
public sealed record ImapHistoryIntervalRecord(string SessionId, string PageId,
    ImapHistoryIntervalKind RowKind, uint ObservedUid, long ExpectedRevision,
    uint UidValidity, uint HighWaterExclusive, uint AfterUid, uint ThroughUid,
    string? ObservedUids, int? ObservedCount, int? AppliedCount, int? NotAppliedCount,
    string? IncomingSummaryId, string? DeclineReason, string? CandidateMessageId,
    int? ParentKind, uint? ParentUid, string? ResolutionPageId, int? ResolutionKind,
    uint? ResolutionUid, DateTimeOffset ObservedAt);

public static class ImapHistoryInput
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public const int MaximumSessions = 64, MaximumPages = 4096, MaximumDeclines = 8192;
    public const int MaximumMetadataBytes = 64 * 1024 * 1024;
    public const int MaximumUidSpan = 256;
    public static void Hex(string value, int length = 32)
    {
        if (value is null || value.Length != length || value.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            length == 32 && (!Guid.TryParseExact(value, "N", out var id) || id == Guid.Empty))
            throw new ArgumentException("An original historical-header identity is invalid.");
    }
    public static void Text(string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf('\0') >= 0 || Utf8.GetByteCount(value) > 4096)
            throw new ArgumentException("A historical-header source field is missing or exceeds its bound.");
    }
    public static void Source(ImapHistorySource source)
    {
        ArgumentNullException.ThrowIfNull(source); Hex(source.ProfileEpoch); Text(source.AccountId);
        Hex(source.AccountIncarnationId); Text(source.LocalFolderId); Text(source.FolderProviderPath); Hex(source.WriterGeneration);
    }
    public static void Session(ImapHistorySession session)
    {
        ArgumentNullException.ThrowIfNull(session); Hex(session.SessionId); Source(session.Source);
        if (!Enum.IsDefined(session.TargetActivation) || !Enum.IsDefined(session.Phase) ||
            session.Revision is < 1 or > long.MaxValue - 1 || session.ScannedThroughUid == uint.MaxValue ||
            session.CreatedAt.Offset != TimeSpan.Zero || session.UpdatedAt.Offset != TimeSpan.Zero || session.UpdatedAt < session.CreatedAt)
            throw new InvalidDataException("A historical-header session is not a closed original state.");
        if (session.UidValidity is null && session.HighWaterExclusive is null)
        {
            if (session.ScannedThroughUid != 0 || session.Phase is not (ImapHistoryPhase.Preparing or ImapHistoryPhase.Paused or ImapHistoryPhase.Held))
                throw new InvalidDataException("An unobserved historical-header session has no remote cursor.");
        }
        else if (session.UidValidity is not > 0 || session.HighWaterExclusive is not > 0 ||
            session.ScannedThroughUid >= session.HighWaterExclusive || session.Phase == ImapHistoryPhase.Preparing ||
            session.Phase == ImapHistoryPhase.ExhaustedAsObserved && session.ScannedThroughUid != session.HighWaterExclusive - 1)
            throw new InvalidDataException("The historical-header UID epoch or inspected interval is invalid.");
    }
    public static string Uids(IReadOnlyList<uint> uids, uint after, uint through)
    {
        if (uids.Count > MaximumUidSpan) throw new ArgumentException("A historical-header page exceeds 256 UIDs.");
        uint prior = after;
        foreach (var uid in uids)
        { if (uid <= prior || uid > through) throw new ArgumentException("Historical-header UIDs must be exact, unique and increasing."); prior = uid; }
        return "," + string.Join(",", uids.Select(uid => uid.ToString(CultureInfo.InvariantCulture))) + (uids.Count == 0 ? "" : ",");
    }
}
