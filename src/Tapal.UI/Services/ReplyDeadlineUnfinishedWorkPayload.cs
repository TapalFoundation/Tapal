// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;

namespace Tapal.App.Services;

// Historical facts are deliberately separate from the edited raw value. A
// returned write never grants a new action, native schedule, or source read.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReplyDeadlineNativeAttemptFact(
    [property: JsonRequired] string Identifier,
    [property: JsonRequired] string Generation,
    [property: JsonRequired] bool ProbeReturned,
    [property: JsonRequired] bool ProbeAccepted,
    [property: JsonRequired] bool NativeReturned,
    [property: JsonRequired] bool NativeAccepted,
    [property: JsonRequired] bool? CancelReturned,
    [property: JsonRequired] bool PostCancelProbeReturned,
    [property: JsonRequired] bool ReceiptConfirmed);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReplyDeadlineNativeOutcomeFact(
    [property: JsonRequired] bool ReconciliationEntered,
    [property: JsonRequired] bool ReconciliationReturned,
    [property: JsonRequired] bool Reconciled,
    [property: JsonRequired] int? WaitingCount,
    [property: JsonRequired] int? ScheduledCount,
    [property: JsonRequired] int? HeldCount,
    [property: JsonRequired] IReadOnlyList<ReplyDeadlineNativeAttemptFact> Attempts);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReplyDeadlineSubmittedObservation(
    [property: JsonRequired] DateTimeOffset RequestedDeadlineAtUtc,
    [property: JsonRequired] bool BodyEntered,
    [property: JsonRequired] bool WriteReturned,
    [property: JsonRequired] bool KnownWritten,
    [property: JsonRequired] bool ReadbackReturned,
    [property: JsonRequired] bool CleanupHeld,
    [property: JsonRequired] ReplyDeadlineNativeOutcomeFact? Native);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReplyDeadlineUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string DateText,
    [property: JsonRequired] long? TimeTicks,
    [property: JsonRequired] MailReplyWatch? OriginalWatch,
    [property: JsonRequired] string ZoneId,
    [property: JsonRequired] string CultureName,
    [property: JsonRequired] string ShortDatePattern,
    [property: JsonRequired] string DateSeparator,
    [property: JsonRequired] string CalendarType,
    [property: JsonRequired] int TwoDigitYearMax,
    [property: JsonRequired] ReplyDeadlineSubmittedObservation? Submitted);

internal static class ReplyDeadlineUnfinishedWorkContract
{
    internal const string FileName = "reply-deadline-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.reply-deadline-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.ReplyDeadlineUnfinishedWork.v1";
    internal const int MaximumSubmissions = 32;
    internal const int MaximumPayloadUtf8Bytes = 1_048_576;
    internal const int MaximumEncryptedFileBytes = 2_097_152;
    private const int MaximumCapturedTextUtf8Bytes = 524_288;
    private const int MaximumRawCharacters = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static FormRecoveryPayload<ReplyDeadlineUnfinishedInput> Capture(
        FormRecoveryPayload<ReplyDeadlineUnfinishedInput> original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.HistoricalInputVersion <= 0 || original.HistoricalSubmissionVersion < 0 ||
            original.Submissions is null || original.Submissions.Count > MaximumSubmissions) throw Unsupported();
        var remaining = MaximumCapturedTextUtf8Bytes;
        var raw = CaptureInput(original.ImmutableRawInput, ref remaining);
        var submitted = new FormSubmittedInput<ReplyDeadlineUnfinishedInput>[original.Submissions.Count];
        long ordinal = 0;
        for (var i = 0; i < submitted.Length; ++i)
        {
            var item = original.Submissions[i];
            if (item is null || item.HistoricalActionOrdinal <= ordinal ||
                item.HistoricalInputVersion <= 0 || item.HistoricalInputVersion > original.HistoricalInputVersion ||
                !Enum.IsDefined(item.Description)) throw Unsupported();
            ordinal = item.HistoricalActionOrdinal;
            submitted[i] = new(CaptureInput(item.ImmutableInput, ref remaining),
                item.HistoricalInputVersion, item.HistoricalActionOrdinal, item.Description);
        }
        if (ordinal > original.HistoricalSubmissionVersion) throw Unsupported();
        return new(raw, original.HistoricalInputVersion, original.HistoricalSubmissionVersion,
            Array.AsReadOnly(submitted));
    }

    internal static ReplyDeadlineUnfinishedInput CaptureInput(ReplyDeadlineUnfinishedInput original)
    {
        var remaining = MaximumCapturedTextUtf8Bytes;
        return CaptureInput(original, ref remaining);
    }

    private static ReplyDeadlineUnfinishedInput CaptureInput(ReplyDeadlineUnfinishedInput original,
        ref int remaining)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.SchemaVersion != 1 || original.DateText is null ||
            original.ZoneId is null || original.CultureName is null || original.ShortDatePattern is null ||
            original.DateSeparator is null || original.CalendarType is null ||
            original.TwoDigitYearMax is < 1 or > 9999 ||
            original.OriginalWatch is not { Mode: MailReplyWatchMode.NoReplyDeadline,
                State: MailReplyWatchState.Waiting } watch || !MailReplyWatchInput.Valid(watch)) throw Unsupported();
        Count(original.DateText, ref remaining);
        Count(original.ZoneId, ref remaining);
        Count(original.CultureName, ref remaining);
        Count(original.ShortDatePattern, ref remaining);
        Count(original.DateSeparator, ref remaining);
        Count(original.CalendarType, ref remaining);
        Count(watch.AccountName, ref remaining);
        Count(watch.Subject, ref remaining);
        Count(watch.Source.Claim.AccountId, ref remaining);
        Count(watch.Source.Claim.AccountIncarnationId, ref remaining);
        Count(watch.Source.Claim.MessageId, ref remaining);
        Count(watch.Source.Claim.MessageLocalIncarnationToken, ref remaining);
        Count(watch.Source.RawPointerWitness, ref remaining);
        Count(watch.Source.RawSha256, ref remaining);
        Count(watch.Source.InternetMessageId, ref remaining);
        Count(watch.Source.SenderAddress, ref remaining);
        foreach (var address in watch.Source.To.Concat(watch.Source.Cc).Concat(watch.Source.Bcc))
            Count(address, ref remaining);
        var capturedSubmitted = original.Submitted;
        if (capturedSubmitted is { } submitted)
        {
            if (submitted.RequestedDeadlineAtUtc.Offset != TimeSpan.Zero ||
                submitted.KnownWritten && (!submitted.BodyEntered || !submitted.WriteReturned) ||
                submitted.KnownWritten && !submitted.ReadbackReturned ||
                submitted.WriteReturned && !submitted.BodyEntered ||
                submitted.ReadbackReturned && !submitted.KnownWritten) throw Unsupported();
            if (submitted.Native is { } native)
            {
                if (!submitted.KnownWritten || native.Attempts is null || native.Attempts.Count > 48 ||
                    native.ReconciliationReturned && !native.ReconciliationEntered ||
                    native.Reconciled && !native.ReconciliationReturned ||
                    native.ReconciliationReturned != native.WaitingCount.HasValue ||
                    native.ReconciliationReturned != native.ScheduledCount.HasValue ||
                    native.ReconciliationReturned != native.HeldCount.HasValue ||
                    native.WaitingCount is < 0 or > MailReplyWatchInput.MaximumWatches ||
                    native.ScheduledCount is < 0 or > 48 || native.HeldCount is < 0 or > MailReplyWatchInput.MaximumWatches)
                    throw Unsupported();
                var attempts = new ReplyDeadlineNativeAttemptFact[native.Attempts.Count];
                for (var i = 0; i < attempts.Length; ++i)
                {
                    var attempt = native.Attempts[i];
                    if (attempt is null || !NotificationReceiptStore.IsReplyDeadlineIdentifier(attempt.Identifier) ||
                        !MailReplyWatchInput.GuidN(attempt.Generation) ||
                        attempt.ProbeAccepted && !attempt.ProbeReturned ||
                        attempt.NativeAccepted && !attempt.NativeReturned) throw Unsupported();
                    Count(attempt.Identifier, ref remaining);
                    Count(attempt.Generation, ref remaining);
                    attempts[i] = attempt with { };
                }
                capturedSubmitted = submitted with { Native = native with { Attempts = Array.AsReadOnly(attempts) } };
            }
        }
        var source = watch.Source with
        {
            Claim = watch.Source.Claim with { },
            To = Array.AsReadOnly(watch.Source.To.ToArray()),
            Cc = Array.AsReadOnly(watch.Source.Cc.ToArray()),
            Bcc = Array.AsReadOnly(watch.Source.Bcc.ToArray())
        };
        return original with { OriginalWatch = watch with { Source = source },
            Submitted = capturedSubmitted is null ? null : capturedSubmitted with { } };
    }

    private static void Count(string value, ref int remaining)
    {
        if (value.Length > MaximumRawCharacters) throw Unsupported();
        try
        {
            var bytes = StrictUtf8.GetByteCount(value);
            if (bytes > remaining) throw Unsupported();
            remaining -= bytes;
        }
        catch (EncoderFallbackException error)
        {
            throw new InvalidDataException("The original deadline text cannot be encoded for recovery.", error);
        }
    }

    private static InvalidDataException Unsupported() =>
        new("Keep the original deadline editor; its recovery shape or capacity is unsupported.");
}
