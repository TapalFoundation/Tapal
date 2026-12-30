using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Mime;

namespace Tapal.App.Services;

/// <summary>
/// Point-in-time observation of one selected original. This is not current
/// selection authority or a browser-route receipt; callers must recheck both.
/// </summary>
internal sealed record SelectedMessageMimeSecurityReceipt(
    string AccountId,
    string MessageId,
    string LocalIncarnationToken,
    string RawPointerWitness,
    string RawSha256,
    MimeBodySecurityObservation Observation)
{
    internal MimeReplyHeaderObservation ReplyHeaders { get; init; } = MimeReplyHeaderObservation.Unknown;
    internal string? ClientOperationId { get; init; }
    internal long RawBytes { get; init; }
    // Only the explicit strong header mode sets these. Separate snapshots are
    // point-in-time observations, never current selection or effect authority.
    internal SelectedOriginalMessageSource? OriginalSource { get; init; }
    internal string? OriginalContentWitness { get; init; }
    internal string? OriginalDatabaseEpoch { get; init; }
    internal MimeUnsubscribeHeaderObservation? UnsubscribeHeaders { get; init; }
    internal OriginalCleaningProtectionHeaderObservation? CleaningProtectionHeaders { get; init; }
    internal int CleaningProtectionChargedCharacters { get; init; }
}

internal static class SelectedMessageMimeSecurityReader
{
    private const int MaximumRawBytes = AccountBoundMailExportLimits.MaximumArtifactBytes;

    // Cofund BOTH independent per-call metadata policies, even if their data
    // becomes unreachable:16MiB encoded payload/8Mi UTF16 characters total.
    // Raw sink/parser copies, decoded bytes and parser text remain separate.
    // These finite destination policies are not allocator/heap reservations.


    internal static Task<SelectedMessageMimeSecurityReceipt?> ObserveAsync(IMailQueryService source,
        string accountId, string messageId, string localIncarnationToken, string rawPointerWitness,
        CancellationToken cancellationToken) => ObserveCoreAsync(source, accountId, messageId,
            localIncarnationToken, rawPointerWitness, cancellationToken, replyHeaders: false, MaximumRawBytes);

    internal static Task<SelectedMessageMimeSecurityReceipt?> ObserveReplyHeadersAsync(IMailQueryService source,
        string accountId, string messageId, string localIncarnationToken, string rawPointerWitness,
        CancellationToken cancellationToken, int maximumRawBytes = MaximumRawBytes) => ObserveCoreAsync(source, accountId, messageId,
            localIncarnationToken, rawPointerWitness, cancellationToken, replyHeaders: true, maximumRawBytes);

    /// <summary>
    /// Observe exact original source/content/raw/epoch through the actual bounded
    /// APIs. Unsupported sources hold; no old strong/weak/default fallback.
    /// The caller must independently own selection, account and later consent.
    /// </summary>
    internal static Task<SelectedMessageMimeSecurityReceipt?> ObserveUnsubscribeHeadersAsync(
        IMailQueryService source, SelectedOriginalMessageSource originalSource,
        string contentWitness, string rawPointerWitness, string expectedDatabaseEpoch,
        CancellationToken cancellationToken) => CopySharedReceiptAsync(
            SelectedOriginalMimeSecurityReader.ObserveUnsubscribeHeadersAsync(source,
                originalSource, contentWitness, rawPointerWitness, expectedDatabaseEpoch, cancellationToken));

    private static async Task<SelectedMessageMimeSecurityReceipt?> CopySharedReceiptAsync(
        Task<SelectedOriginalMimeSecurityReceipt?> actualTask) =>
        CopySharedReceipt(await actualTask.ConfigureAwait(false));

    /// <summary>
    /// The caller retains this entire original read/parse Task off the actor.
    /// Every row has its own original input policy; retained header destinations
    /// additionally share this finite cumulative no-refund output counter.
    /// Raw sink/parser/decoded/text envelopes are sequential, not 256 live copies.
    /// </summary>
    internal static Task<OriginalMailingListCleaningReview> ReadOriginalMailingListCleaningReviewAsync(
        IMailQueryService source,OriginalMailingListCleaningScope scope,CancellationToken cancellationToken) =>
        SelectedOriginalMimeSecurityReader.ReadOriginalMailingListCleaningReviewAsync(source,scope,cancellationToken);

    internal static Task<OriginalMailingListCleaningReview> ReadPublishedOriginalMailingListCleaningReviewAsync(
        IMailQueryService source, OriginalMailingListCleaningScope scope, CancellationToken token) =>
        SelectedOriginalMimeSecurityReader.ReadPublishedOriginalMailingListCleaningReviewAsync(source, scope, token);

    internal static Task<OriginalMailingListFrozenPageReview> ReviewOriginalMailingListFrozenPageAsync(
        IMailQueryService source,OriginalMailingListFrozenPage page,CancellationToken token) =>
        SelectedOriginalMimeSecurityReader.ReviewOriginalMailingListFrozenPageAsync(source,page,token);

    private static async Task<SelectedMessageMimeSecurityReceipt?> ObserveCoreAsync(
        IMailQueryService source,
        string accountId,
        string messageId,
        string localIncarnationToken,
        string rawPointerWitness,
        CancellationToken cancellationToken, bool replyHeaders, int maximumRawBytes,
        SelectedOriginalMessageBoundedReadRequest? headerRequest = null,
        bool cleaningProtection = false, int remainingCleaningHeaderCharacters = 0)
    {
        var actual = await SelectedOriginalMimeSecurityReader.ObserveCoreAsync(source,
            accountId, messageId, localIncarnationToken, rawPointerWitness, cancellationToken,
            replyHeaders, maximumRawBytes, headerRequest, cleaningProtection,
            remainingCleaningHeaderCharacters).ConfigureAwait(false);
        return CopySharedReceipt(actual);
    }

    private static SelectedMessageMimeSecurityReceipt? CopySharedReceipt(SelectedOriginalMimeSecurityReceipt? actual)
    {
        if (actual is null) return null;
        return new SelectedMessageMimeSecurityReceipt(actual.AccountId, actual.MessageId,
            actual.LocalIncarnationToken, actual.RawPointerWitness, actual.RawSha256, actual.Observation)
        {
            ReplyHeaders = actual.ReplyHeaders, ClientOperationId = actual.ClientOperationId,
            RawBytes = actual.RawBytes, OriginalSource = actual.OriginalSource,
            OriginalContentWitness = actual.OriginalContentWitness, OriginalDatabaseEpoch = actual.OriginalDatabaseEpoch,
            UnsubscribeHeaders = actual.UnsubscribeHeaders, CleaningProtectionHeaders = actual.CleaningProtectionHeaders,
            CleaningProtectionChargedCharacters = actual.CleaningProtectionChargedCharacters
        };
    }
}
