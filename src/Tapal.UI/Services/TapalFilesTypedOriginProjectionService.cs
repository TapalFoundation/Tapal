// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum FilesRecordOriginKind
{
    MailMessage = 0,
    CalendarEvent = 1,
    LocalTask = 2,
    LocalNote = 3
}

public sealed record FilesTypedAttachmentCandidate(
    string ContentIdentitySha256,
    string FileName,
    long SizeBytes,
    FilesRecordOriginKind OriginKind,
    string AccountId,
    string SourceRecordId,
    string SourceIncarnationToken,
    bool IsBlockedUnsafe,
    bool IsGenuinePimRecord);

public sealed record FilesTypedOriginRow(
    string ContentIdentitySha256,
    string FileName,
    long SizeBytes,
    FilesRecordOriginKind OriginKind,
    string AccountId,
    string SourceRecordId,
    string SourceIncarnationToken,
    bool IsBlockedUnsafe,
    string SafeSourceReturnToken,
    bool CanLinkToTaskOrEvent);

public sealed record FilesTypedOriginProjection(
    bool IsMailOnlyMode,
    IReadOnlyList<FilesTypedOriginRow> Rows,
    int RejectedUnverifiedPimCount,
    string TruthfulScopeBanner);

/// <summary>
/// Extends Files workspace origins to Calendar events, Tasks, and Notes ONLY when genuine local
/// typed PIM attachment records exist; never infers PIM membership from a mail <c>.ics</c> filename
/// or MIME part, and preserves mail-only results, blocked-file gates, and deduplication.
/// </summary>
public sealed class TapalFilesTypedOriginProjectionService
{
    public bool RejectInferredPimFromMailAttachment(
        FilesRecordOriginKind claimedOrigin,
        bool isGenuinePimRecord,
        string? fileName)
    {
        if (claimedOrigin == FilesRecordOriginKind.MailMessage)
        {
            return false;
        }

        // Reject any claimed Calendar/Task/Note origin synthesized only from a mail filename (.ics) without a real PIM store record.
        return !isGenuinePimRecord ||
               (fileName is not null && fileName.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) && !isGenuinePimRecord);
    }

    public FilesTypedOriginProjection BuildProjection(IReadOnlyList<FilesTypedAttachmentCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var rows = new List<FilesTypedOriginRow>();
        var dedupe = new HashSet<string>(StringComparer.Ordinal);
        var rejectedFakePim = 0;

        foreach (var candidate in candidates)
        {
            if (candidate is null
                || string.IsNullOrWhiteSpace(candidate.ContentIdentitySha256)
                || string.IsNullOrWhiteSpace(candidate.AccountId)
                || string.IsNullOrWhiteSpace(candidate.SourceRecordId)
                || string.IsNullOrWhiteSpace(candidate.SourceIncarnationToken))
            {
                continue;
            }

            if (RejectInferredPimFromMailAttachment(candidate.OriginKind, candidate.IsGenuinePimRecord, candidate.FileName))
            {
                rejectedFakePim++;
                continue;
            }

            var key = $"{candidate.OriginKind}|{candidate.AccountId}|{candidate.SourceRecordId}|{candidate.ContentIdentitySha256}";
            if (!dedupe.Add(key))
            {
                continue;
            }

            rows.Add(new FilesTypedOriginRow(
                candidate.ContentIdentitySha256,
                candidate.FileName,
                candidate.SizeBytes,
                candidate.OriginKind,
                candidate.AccountId,
                candidate.SourceRecordId,
                candidate.SourceIncarnationToken,
                candidate.IsBlockedUnsafe,
                SafeSourceReturnToken: $"{candidate.OriginKind}:{candidate.AccountId}:{candidate.SourceRecordId}:{candidate.SourceIncarnationToken}",
                CanLinkToTaskOrEvent: !candidate.IsBlockedUnsafe));
        }

        var hasRealPim = rows.Any(static r => r.OriginKind != FilesRecordOriginKind.MailMessage);
        var banner = hasRealPim
            ? "Showing verified attachments across Mail and genuine local Calendar/Task/Note records."
            : "Showing Mail attachments only (no local Calendar, Task, or Note attachment records present).";

        return new FilesTypedOriginProjection(
            IsMailOnlyMode: !hasRealPim,
            Rows: rows,
            RejectedUnverifiedPimCount: rejectedFakePim,
            TruthfulScopeBanner: banner);
    }
}
