using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Mime;

namespace Tapal.Mime;

/// <summary>
/// Point-in-time observation of one selected original. This is not current
/// selection authority or a browser-route receipt; callers must recheck both.
/// </summary>
public sealed record SelectedOriginalMimeSecurityReceipt(
    string AccountId,
    string MessageId,
    string LocalIncarnationToken,
    string RawPointerWitness,
    string RawSha256,
    MimeBodySecurityObservation Observation)
{
    public MimeReplyHeaderObservation ReplyHeaders { get; init; } = MimeReplyHeaderObservation.Unknown;
    public string? ClientOperationId { get; init; }
    public long RawBytes { get; init; }
    // Only the explicit strong header mode sets these. Separate snapshots are
    // point-in-time observations, never current selection or effect authority.
    public SelectedOriginalMessageSource? OriginalSource { get; init; }
    public string? OriginalContentWitness { get; init; }
    public string? OriginalDatabaseEpoch { get; init; }
    public MimeUnsubscribeHeaderObservation? UnsubscribeHeaders { get; init; }
    public OriginalCleaningProtectionHeaderObservation? CleaningProtectionHeaders { get; init; }
    public int CleaningProtectionChargedCharacters { get; init; }
}

public static class SelectedOriginalMimeSecurityReader
{
    private const int MaximumRawBytes = SelectedOriginalMessageReadLimits.MaximumRawMimeObservationBytes;
    private static readonly MimeImportLimits Limits = new(
        MaximumRawBytes, 64, 4096, MaximumRawBytes, MaximumRawBytes, 4 * 1024 * 1024);

    // Cofund BOTH independent per-call metadata policies, even if their data
    // becomes unreachable:16MiB encoded payload/8Mi UTF16 characters total.
    // Raw sink/parser copies, decoded bytes and parser text remain separate.
    // These finite destination policies are not allocator/heap reservations.
    private static readonly SelectedOriginalMessageReadLimits HeaderMetadataLimits =
        SelectedOriginalMessageReadLimits.Default;

    public static Task<SelectedOriginalMimeSecurityReceipt?> ObserveAsync(IMailQueryService source,
        string accountId, string messageId, string localIncarnationToken, string rawPointerWitness,
        CancellationToken cancellationToken) => ObserveCoreAsync(source, accountId, messageId,
            localIncarnationToken, rawPointerWitness, cancellationToken, replyHeaders: false, MaximumRawBytes);

    public static Task<SelectedOriginalMimeSecurityReceipt?> ObserveReplyHeadersAsync(IMailQueryService source,
        string accountId, string messageId, string localIncarnationToken, string rawPointerWitness,
        CancellationToken cancellationToken, int maximumRawBytes = MaximumRawBytes) => ObserveCoreAsync(source, accountId, messageId,
            localIncarnationToken, rawPointerWitness, cancellationToken, replyHeaders: true, maximumRawBytes);

    /// <summary>
    /// Observe exact original source/content/raw/epoch through the actual bounded
    /// APIs. Unsupported sources hold; no old strong/weak/default fallback.
    /// The caller must independently own selection, account and later consent.
    /// </summary>
    public static Task<SelectedOriginalMimeSecurityReceipt?> ObserveUnsubscribeHeadersAsync(
        IMailQueryService source, SelectedOriginalMessageSource originalSource,
        string contentWitness, string rawPointerWitness, string expectedDatabaseEpoch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originalSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentWitness);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDatabaseEpoch);
        var request = new SelectedOriginalMessageBoundedReadRequest(originalSource,
            contentWitness, rawPointerWitness, expectedDatabaseEpoch, HeaderMetadataLimits);
        return ObserveCoreAsync(source, originalSource.AccountId, originalSource.MessageId,
            originalSource.MessageLocalIncarnationToken, rawPointerWitness, cancellationToken,
            replyHeaders: false, MaximumRawBytes, request);
    }

    /// <summary>One bounded parser-issued current protection observation. Data
    /// must still recheck source/content/raw/epoch and its genuine operation.</summary>
    public static Task<SelectedOriginalMimeSecurityReceipt?> ObserveProtectionHeadersAsync(
        IMailQueryService source, SelectedOriginalMessageSource original, string contentWitness,
        string rawPointerWitness, string databaseEpoch, CancellationToken token) =>
        ObserveCoreAsync(source, original.AccountId, original.MessageId, original.MessageLocalIncarnationToken,
            rawPointerWitness, token, false, MaximumRawBytes,
            new(original, contentWitness, rawPointerWitness, databaseEpoch, HeaderMetadataLimits),
            cleaningProtection: true,
            remainingCleaningHeaderCharacters: checked((int)OriginalMailingListCleaningLimits.MaximumRetainedHeaderCharacters));

    /// <summary>
    /// The caller retains this entire original read/parse Task off the actor.
    /// Every row has its own original input policy; retained header destinations
    /// additionally share this finite cumulative no-refund output counter.
    /// Raw sink/parser/decoded/text envelopes are sequential, not 256 live copies.
    /// </summary>
    public static async Task<OriginalMailingListCleaningReview> ReadOriginalMailingListCleaningReviewAsync(
        IMailQueryService source, OriginalMailingListCleaningScope scope, CancellationToken cancellationToken)
    {
        var cohort = await source.ReadOriginalMailingListCleaningCohortAsync(scope, cancellationToken);
        if (cohort.Disposition != OriginalMailingListCleaningDisposition.Complete) return new(cohort, []);
        if (cohort.Rows.Count != cohort.WholeMatchCount || cohort.Rows.Count > OriginalMailingListCleaningLimits.MaximumCompleteRows ||
            cohort.DatabaseEpoch is null || cohort.Scope != scope)
            throw new InvalidDataException("The original complete cleaning observation is inconsistent.");
        return new(cohort,await ReviewOriginalCleaningRowsAsync(source,cohort.Rows,cohort.DatabaseEpoch,
            published:false,initialHeaderCharacters:0,cancellationToken,null).ConfigureAwait(false));
    }

    /// <summary>Explicit published-input review. No raw fallback; the original
    /// strong command still selects its original bounded input operation.</summary>
    public static async Task<OriginalMailingListCleaningReview> ReadPublishedOriginalMailingListCleaningReviewAsync(
        IMailQueryService source,OriginalMailingListCleaningScope scope,CancellationToken token)
    {
        var cohort=await source.ReadOriginalMailingListCleaningPublishedCohortAsync(scope,token);
        if(cohort.Disposition!=OriginalMailingListCleaningDisposition.Complete)return new(cohort,[]);
        if(cohort.Rows.Count!=cohort.WholeMatchCount || cohort.Rows.Count>OriginalMailingListCleaningLimits.MaximumCompleteRows ||
            cohort.DatabaseEpoch is null || cohort.Scope!=scope || cohort.PublishedHeaderChargedCharacters<0 ||
            cohort.PublishedHeaderChargedCharacters>OriginalMailingListCleaningLimits.MaximumRetainedHeaderCharacters)
            throw new InvalidDataException("The original published cleaning cohort is inconsistent.");
        return new(cohort,await ReviewOriginalCleaningRowsAsync(source,cohort.Rows,cohort.DatabaseEpoch,
            published:true,cohort.PublishedHeaderChargedCharacters,token,null).ConfigureAwait(false));
    }

    public static async Task<OriginalMailingListFrozenPageReview> ReviewOriginalMailingListFrozenPageAsync(
        IMailQueryService source,OriginalMailingListFrozenPage page,CancellationToken token)
    {
        if(page.Cohort.Phase==MailCleaningCohortPhase.ImportedInert || page.Members.Count is <1 or >OriginalMailingListCleaningLimits.MaximumCompleteRows ||
            page.CurrentRows.Count!=page.Members.Count || page.CurrentRows.Where((row,index)=>row.Ordinal!=page.FirstOrdinal+index).Any() ||
            page.PublishedHeaderChargedCharacters<0 || page.PublishedHeaderChargedCharacters>OriginalMailingListCleaningLimits.MaximumRetainedHeaderCharacters)
            throw new InvalidDataException("The bounded frozen Cleaning page is inconsistent.");
        var materialized=page.CurrentRows.Where(row=>row.Disposition==MailCleaningFrozenRowDisposition.Complete && row.Row is not null)
            .Select(row=>row.Row!).ToArray();
        var capacity=page.CurrentRows.Any(row=>row.Disposition==MailCleaningFrozenRowDisposition.CapacityHeld);
        var observed=await ReviewOriginalCleaningRowsAsync(source,materialized,page.Cohort.SourceDatabaseEpoch,
            page.Cohort.UsesPublishedHeaders,page.PublishedHeaderChargedCharacters,token,()=>capacity=true).ConfigureAwait(false);
        var members=new List<OriginalMailingListFrozenReviewedMember>(page.Members.Count);var at=0;
        foreach(var input in page.CurrentRows)
        {
            OriginalMailingListCleaningReviewedRow? row=null;
            if(input.Disposition==MailCleaningFrozenRowDisposition.Complete && input.Row is not null)row=observed[at++];
            var classification=input.Disposition==MailCleaningFrozenRowDisposition.ChangedMissing?MailCleaningMemberReview.ChangedMissing:
                row is null || !row.ProtectionKnown?MailCleaningMemberReview.Unknown:
                row.IsProtected?MailCleaningMemberReview.Protected:MailCleaningMemberReview.Eligible;
            members.Add(new(input.Ordinal,classification,row));
        }
        return new(page,page.Cohort.UsesPublishedHeaders,Array.AsReadOnly(members.ToArray()))
            {RequiresSmallerPage=capacity && page.Members.Count>1};
    }

    // ONE original row/security/risk algorithm shared by old whole cohorts and
    // the explicit frozen-page caller. Every actual raw/parser Task is joined.
    private static async Task<IReadOnlyList<OriginalMailingListCleaningReviewedRow>> ReviewOriginalCleaningRowsAsync(
        IMailQueryService source,IReadOnlyList<OriginalMailingListCleaningRow> originals,string epoch,
        bool published,long initialHeaderCharacters,CancellationToken token,Action? capacityObserved)
    {
        var remaining=checked((int)(OriginalMailingListCleaningLimits.MaximumRetainedHeaderCharacters-initialHeaderCharacters));
        var rows=new List<OriginalMailingListCleaningReviewedRow>(originals.Count);
        foreach(var row in originals)
        {
            token.ThrowIfCancellationRequested();OriginalCleaningProtectionHeaderObservation? headers;
            if(published)
            {
                headers=row.PublishedProtectionHeaders;
                if(headers is null || !headers.MatchesBoundedRaw(row.RawMimeSha256))
                {rows.Add(new(row,null,[]));continue;}
            }
            else
            {
                var request=new SelectedOriginalMessageBoundedReadRequest(row.Source,row.ContentWitness,
                    row.RawPointerWitness,epoch,HeaderMetadataLimits);
                var receipt=await ObserveCoreAsync(source,row.Source.AccountId,row.Source.MessageId,
                    row.Source.MessageLocalIncarnationToken,row.RawPointerWitness,token,replyHeaders:false,
                    MaximumRawBytes,request,cleaningProtection:true,remainingCleaningHeaderCharacters:remaining);
                if(receipt is not null)
                {
                    if(receipt.CleaningProtectionChargedCharacters<0 || receipt.CleaningProtectionChargedCharacters>remaining)
                        throw new InvalidDataException("The original header destination observation is inconsistent.");
                    remaining-=receipt.CleaningProtectionChargedCharacters;
                }
                headers=receipt?.CleaningProtectionHeaders;
                if(headers is null || receipt!.OriginalSource!=row.Source || receipt.OriginalContentWitness!=row.ContentWitness ||
                    receipt.OriginalDatabaseEpoch!=epoch || receipt.RawPointerWitness!=row.RawPointerWitness ||
                    receipt.RawSha256!=row.RawMimeSha256 || headers.RawSha256!=row.RawMimeSha256)
                {rows.Add(new(row,null,[]));continue;}
            }
            var cost=checked((long)row.Summary.From.Length+row.Summary.Subject.Length+row.Summary.BodyPreview.Length+
                headers.ListId.Length+headers.ListUnsubscribe.Length+4+512);
            if(cost>remaining){capacityObserved?.Invoke();rows.Add(new(row,null,[]));continue;}
            remaining-=(int)cost;
            rows.Add(new(row,headers,OriginalCleaningProtectionPolicy.RiskFlags(row.Summary,headers)));
        }
        return Array.AsReadOnly(rows.ToArray());
    }

    public static async Task<SelectedOriginalMimeSecurityReceipt?> ObserveCoreAsync(
        IMailQueryService source,
        string accountId,
        string messageId,
        string localIncarnationToken,
        string rawPointerWitness,
        CancellationToken cancellationToken, bool replyHeaders, int maximumRawBytes,
        SelectedOriginalMessageBoundedReadRequest? headerRequest = null,
        bool cleaningProtection = false, int remainingCleaningHeaderCharacters = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(localIncarnationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPointerWitness);
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumRawBytes is <= 0 or > MaximumRawBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumRawBytes));
        var limits = maximumRawBytes == MaximumRawBytes ? Limits : Limits with
        {
            MaximumRawBytes = maximumRawBytes,
            MaximumDecodedAttachmentBytes = maximumRawBytes,
            MaximumAggregateDecodedBytes = maximumRawBytes
        };

        // The store checks the exact account, row incarnation and captured
        // pointer before streaming. This private sink applies the parser's
        // narrower 64 MiB ceiling before any larger recovery stream can fill it.
        using var raw = new ZeroingBoundedRawMimeStream(maximumRawBytes);
        try
        {
            if (headerRequest is not null)
            {
                // This actual content owner alone checks ContentWitness. Keep
                // every returned witness and projected identity exact before
                // proceeding. Its full Task includes original physical cleanup.
                var content = await source.ReadOriginalSelectedMessageBoundedAsync(
                    headerRequest, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (content.Status != SelectedOriginalMessageBoundedReadStatus.Complete ||
                    content.Message is not { HasUsableProjection: true } message ||
                    !string.Equals(content.ObservedDatabaseEpoch, headerRequest.ExpectedDatabaseEpoch, StringComparison.Ordinal) ||
                    !string.Equals(content.ContentWitness, headerRequest.ContentWitness, StringComparison.Ordinal) ||
                    !string.Equals(content.RawPointerWitness, rawPointerWitness, StringComparison.Ordinal) ||
                    !string.Equals(message.Summary.AccountId, accountId, StringComparison.Ordinal) ||
                    !string.Equals(message.Summary.Id, messageId, StringComparison.Ordinal) ||
                    !string.Equals(message.Summary.LocalIncarnationToken, localIncarnationToken, StringComparison.Ordinal))
                    return null;
                // Independent RAW metadata counter/snapshot. This API checks
                // source/epoch/raw pointer, NOT ContentWitness. No shared credit,
                // atomic two-snapshot claim or GC refund follows the first read.
                var streamed = await source.StreamOriginalSelectedRawMimeBoundedAsync(
                    new(headerRequest.Source, headerRequest.ExpectedDatabaseEpoch,
                        rawPointerWitness, HeaderMetadataLimits), raw, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (streamed.Status != SelectedOriginalRawMimeBoundedStreamStatus.Complete ||
                    streamed.BytesWritten <= 0 || streamed.BytesWritten != raw.Length)
                    return null;
            }
            else
            {
                var streamed = await source.StreamSelectedOriginalRawMimeAsync(
                    accountId, messageId, localIncarnationToken, rawPointerWitness,
                    raw, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (streamed.Status != SelectedOriginalRawMimeStreamStatus.Complete ||
                    streamed.BytesWritten <= 0 || streamed.BytesWritten != raw.Length)
                    return null;
            }

            // ByteMimeParser takes its own bounded copy before its first await.
            // Never reconstruct the original from the reader's UTF-8 display string.
            var rawSha256 = Convert.ToHexStringLower(SHA256.HashData(raw.Written.Span));
            using var parsed = cleaningProtection
                ? await ByteMimeParser.ParseWithCleaningProtectionAsync(raw.Written, limits, remainingCleaningHeaderCharacters, cancellationToken)
                : headerRequest is not null
                ? await ByteMimeParser.ParseWithUnsubscribeHeadersAsync(raw.Written, limits, cancellationToken)
                : replyHeaders
                    ? await ByteMimeParser.ParseWithReplyHeadersAsync(raw.Written, limits, cancellationToken)
                    : await ByteMimeParser.ParseAsync(raw.Written, limits, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (headerRequest is not null && (!parsed.HasCompleteProjection ||
                !cleaningProtection && parsed.Projection.UnsubscribeHeaders is null)) return null;
            return new SelectedOriginalMimeSecurityReceipt(accountId, messageId,
                localIncarnationToken, rawPointerWitness, rawSha256,
                parsed.BodySecurityObservation)
            {
                ReplyHeaders = parsed.Projection.ReplyHeaders,
                ClientOperationId = parsed.Projection.ClientOperationId,
                RawBytes = raw.Length,
                OriginalSource = headerRequest?.Source,
                OriginalContentWitness = headerRequest?.ContentWitness,
                OriginalDatabaseEpoch = headerRequest?.ExpectedDatabaseEpoch,
                UnsubscribeHeaders = headerRequest is null ? null : parsed.Projection.UnsubscribeHeaders,
                CleaningProtectionHeaders = cleaningProtection ? parsed.Projection.CleaningProtectionHeaders : null,
                CleaningProtectionChargedCharacters = cleaningProtection ? parsed.Projection.CleaningProtectionChargedCharacters : 0
            };
        }
        catch (Exception exception) when (headerRequest is null && exception is not OperationCanceledException and
            not OutOfMemoryException)
        {
            // Missing, oversized, malformed, unauthenticated or changed source
            // is a hold. No raw bytes or provider details reach presentation.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>
    /// Memory grows only with authenticated streamed bytes. Every superseded
    /// backing array and the final buffer are cleared, including on exceptions.
    /// </summary>
    private sealed class ZeroingBoundedRawMimeStream(int maximumBytes) : Stream
    {
        private byte[]? buffer = [];
        private int length;

        public ReadOnlyMemory<byte> Written =>
            (buffer ?? throw new ObjectDisposedException(nameof(ZeroingBoundedRawMimeStream)))
                .AsMemory(0, length);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => buffer is not null;
        public override long Length => length;
        public override long Position
        {
            get => length;
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> source)
        {
            var current = buffer ?? throw new ObjectDisposedException(nameof(ZeroingBoundedRawMimeStream));
            if (source.Length > maximumBytes - length)
                throw new InvalidDataException("The selected MIME exceeds the observation limit.");
            var required = checked(length + source.Length);
            if (required > current.Length)
            {
                var capacity = Math.Min(maximumBytes,
                    Math.Max(required, current.Length == 0 ? 64 * 1024 : current.Length * 2));
                var next = new byte[capacity];
                current.AsSpan(0, length).CopyTo(next);
                CryptographicOperations.ZeroMemory(current);
                current = buffer = next;
            }
            source.CopyTo(current.AsSpan(length));
            length = required;
        }

        public override void Write(byte[] source, int offset, int count) =>
            Write(source.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(source.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] source, int offset, int count,
            CancellationToken cancellationToken) =>
            WriteAsync(source.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            cancellationToken.IsCancellationRequested
                ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
        public override int Read(byte[] destination, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (buffer is { } current)
            {
                buffer = null;
                CryptographicOperations.ZeroMemory(current);
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>The one original parser path as an explicit composition capability,
/// usable below UI without a Mime-to-Data dependency.</summary>
public sealed class SelectedOriginalFutureProtectionObserver : ISelectedOriginalFutureProtectionObserver
{
    public async Task<OriginalCleaningProtectionHeaderObservation?> ObserveAsync(IMailQueryService source,
        SelectedOriginalMessageSource original, string contentWitness, string rawPointerWitness,
        string databaseEpoch, CancellationToken token)
    {
        var actual = await SelectedOriginalMimeSecurityReader.ObserveProtectionHeadersAsync(source,
            original, contentWitness, rawPointerWitness, databaseEpoch, token).ConfigureAwait(false);
        return actual is not null && actual.OriginalSource == original &&
            actual.OriginalContentWitness == contentWitness && actual.RawPointerWitness == rawPointerWitness &&
            actual.OriginalDatabaseEpoch == databaseEpoch && actual.CleaningProtectionHeaders?.RawSha256 == actual.RawSha256
            ? actual.CleaningProtectionHeaders : null;
    }
}
