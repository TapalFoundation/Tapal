// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;

namespace Tapal.App.Services;

// Tapal's immutable domain projection. The public common session owns raw
// snapshot/submission memory and conditional reservations; these facts supply
// neither a live producer, a mutation acknowledgement nor permission to retry.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UndoSendWindowUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] UndoSendWindowRawInput CurrentInput,
    [property: JsonRequired] IReadOnlyList<UndoSendWindowSubmittedChange> OriginalChanges);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UndoSendWindowRawInput(
    [property: JsonRequired] string? RawSeconds,
    [property: JsonRequired] long RawIntentRevision,
    [property: JsonRequired] UndoSendWindowConfigurationObservation OriginalConfiguration,
    [property: JsonRequired] UndoSendWindowConfigurationObservation LatestConfiguration,
    [property: JsonRequired] string? RequestedRawSeconds,
    [property: JsonRequired] long? RequestedRawIntentRevision);

internal enum UndoSendWindowConfigurationObservationKind
{
    Unobserved = 0,
    PreferencesReturned = 1,
    HeldForReview = 2
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UndoSendWindowConfigurationObservation(
    [property: JsonRequired] UndoSendWindowConfigurationObservationKind Kind,
    [property: JsonRequired] UndoSendWindowPreferences? Preferences);

internal enum UndoSendWindowSubmittedOperation { Apply = 0, Reset = 1 }
internal enum UndoSendWindowChangeObservationKind
{
    NotInvoked = 0,
    OutcomeUnknown = 1,
    RefusedBeforeInvocation = 2,
    PreferencesReturned = 3,
    ResetReturned = 4
}

// This is copied original managed observation only. It carries no live/native
// retirement authority and cannot settle an unknown old action after restart.
internal enum UndoSendWindowManagedRetirementObservationKind
{
    NotEntered = 0,
    Unconfirmed = 1,
    ManagedWriterRetirementObserved = 2
}

// Every admitted original action is retained in order. The change sequence is copied
// historical data after restart; it authenticates no Task, action or result.
// The original receiver separately retains its parsed request, actual Tasks,
// observed returns and error graph. None of those live resources is serialized.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UndoSendWindowSubmittedChange(
    [property: JsonRequired] long HistoricalChangeSequence,
    [property: JsonRequired] UndoSendWindowSubmittedOperation Operation,
    [property: JsonRequired] UndoSendWindowRawInput InputAtSubmission,
    [property: JsonRequired] int? RequestedSeconds,
    [property: JsonRequired] UndoSendWindowChangeObservationKind Observation,
    [property: JsonRequired] UndoSendWindowManagedRetirementObservationKind ManagedRetirement,
    [property: JsonRequired] UndoSendWindowPreferences? ReturnedPreferences,
    [property: JsonRequired] string? RetainedPreviousPath);

internal static class UndoSendWindowUnfinishedWorkContract
{
    internal const int CurrentSchemaVersion = 1;
    internal const string FileName = "undo-send-window-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.undo-send-window-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.UndoSendWindowUnfinishedWork.v1";
    internal const int MaximumRawCharacters = 65_536;
    internal const int MaximumRetainedPathCharacters = 65_536;
    internal const int MaximumSubmittedCaptures = 256;
    internal const int MaximumCapturedTextUtf8Bytes = 512 * 1024;
    internal const int MaximumPayloadUtf8Bytes = 1024 * 1024;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Capture only complete explicit App memory projections. The codec never
    // visits live action receivers or infers a return from a later matching read.
    internal static FormRecoveryPayload<UndoSendWindowUnfinishedInput> Capture(
        FormRecoveryPayload<UndoSendWindowUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.HistoricalInputVersion <= 0 || source.HistoricalSubmissionVersion < 0 ||
            source.Submissions.Count > MaximumSubmittedCaptures)
            throw Invalid("The Undo Send capture history exceeds supported recovery capacity. Keep the original input.");
        var remaining = MaximumCapturedTextUtf8Bytes;
        var input = CaptureInput(source.ImmutableRawInput, ref remaining);
        // Common Resume retains historical descriptions and starts fresh local
        // counters. Ordinals need not be globally increasing across sessions.
        var submissions = new FormSubmittedInput<UndoSendWindowUnfinishedInput>[source.Submissions.Count];
        for (var index = 0; index < submissions.Length; index++)
        {
            var original = source.Submissions[index] ?? throw Invalid("A retained Undo Send submission is missing.");
            if (original.HistoricalInputVersion <= 0 || original.HistoricalActionOrdinal <= 0 ||
                !Enum.IsDefined(original.Description))
                throw Invalid("The retained Undo Send submission history is unsupported. Preserve the existing document.");
            submissions[index] = new(CaptureInput(original.ImmutableInput, ref remaining),
                original.HistoricalInputVersion, original.HistoricalActionOrdinal, original.Description);
        }
        return new(input, source.HistoricalInputVersion, source.HistoricalSubmissionVersion,
            Array.AsReadOnly(submissions));
    }

    private static UndoSendWindowUnfinishedInput CaptureInput(UndoSendWindowUnfinishedInput source, ref int remaining)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion != CurrentSchemaVersion || source.OriginalChanges is null ||
            source.OriginalChanges.Count > MaximumSubmittedCaptures)
            throw Invalid("The unfinished Undo Send schema or original action history is unsupported. Preserve it unchanged.");
        var raw = CaptureRaw(source.CurrentInput, ref remaining);
        var changes = new UndoSendWindowSubmittedChange[source.OriginalChanges.Count];
        long priorOrdinal = 0;
        for (var index = 0; index < changes.Length; index++)
        {
            var original = source.OriginalChanges[index] ?? throw Invalid("An original Undo Send action is missing.");
            if (original.HistoricalChangeSequence <= priorOrdinal)
                throw Invalid("Every original Undo Send action must remain distinct and ordered.");
            changes[index] = CaptureChange(original, ref remaining);
            priorOrdinal = original.HistoricalChangeSequence;
        }
        return source with { CurrentInput = raw, OriginalChanges = Array.AsReadOnly(changes) };
    }

    private static UndoSendWindowRawInput CaptureRaw(UndoSendWindowRawInput source, ref int remaining)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.RawIntentRevision < 0)
            throw Invalid("The historical Undo Send raw revision is unsupported. Keep its original spelling.");
        Bound(source.RawSeconds, MaximumRawCharacters, ref remaining);
        Bound(source.RequestedRawSeconds, MaximumRawCharacters, ref remaining);
        if (source.RequestedRawIntentRevision is { } requested && (requested < 0 || requested > source.RawIntentRevision) ||
            source.RequestedRawIntentRevision is null && source.RequestedRawSeconds is not null)
            throw Invalid("Keep the requested raw spelling and its original ingress separate from the actual stored field.");
        ArgumentNullException.ThrowIfNull(source.OriginalConfiguration);
        var baseline = source.OriginalConfiguration;
        if (!Enum.IsDefined(baseline.Kind) ||
            (baseline.Kind == UndoSendWindowConfigurationObservationKind.PreferencesReturned) != (baseline.Preferences is not null))
            throw Invalid("Keep original returned Undo Send preferences distinct from unobserved or held configuration.");
        var preferences = baseline.Preferences is { } actual ? CapturePreferences(actual) : null;
        ArgumentNullException.ThrowIfNull(source.LatestConfiguration);
        var latest = source.LatestConfiguration;
        if (!Enum.IsDefined(latest.Kind) ||
            (latest.Kind == UndoSendWindowConfigurationObservationKind.PreferencesReturned) != (latest.Preferences is not null))
            throw Invalid("Keep the actual latest read/return separate from the original saved baseline.");
        return source with { OriginalConfiguration = baseline with { Preferences = preferences },
            LatestConfiguration = latest with { Preferences = latest.Preferences is { } returned ? CapturePreferences(returned) : null } };
    }

    private static UndoSendWindowSubmittedChange CaptureChange(UndoSendWindowSubmittedChange source, ref int remaining)
    {
        if (!Enum.IsDefined(source.Operation) || !Enum.IsDefined(source.Observation) || !Enum.IsDefined(source.ManagedRetirement))
            throw Invalid("The retained Undo Send action is unsupported. Preserve its original facts.");
        var beforeEntry = source.Observation is UndoSendWindowChangeObservationKind.NotInvoked or
            UndoSendWindowChangeObservationKind.RefusedBeforeInvocation;
        if (beforeEntry != (source.ManagedRetirement == UndoSendWindowManagedRetirementObservationKind.NotEntered) ||
            source.Observation == UndoSendWindowChangeObservationKind.RefusedBeforeInvocation &&
            source.Operation != UndoSendWindowSubmittedOperation.Apply)
            throw Invalid("Keep original managed cleanup uncertainty distinct from a returned setting or before-entry refusal.");
        var input = CaptureRaw(source.InputAtSubmission, ref remaining);
        if (source.Operation == UndoSendWindowSubmittedOperation.Reset && source.RequestedSeconds is not null)
            throw Invalid("The original Reset has no submitted seconds argument.");
        if (source.Operation == UndoSendWindowSubmittedOperation.Apply &&
            (source.RequestedSeconds is { } requested ? !UndoSendWindowPreferenceService.IsAllowed(requested) :
                source.Observation is not (UndoSendWindowChangeObservationKind.NotInvoked or UndoSendWindowChangeObservationKind.RefusedBeforeInvocation)))
            throw Invalid("An invoked Apply must retain its original supported seconds argument.");
        var returned = source.ReturnedPreferences is { } actual ? CapturePreferences(actual) : null;
        var hasReturned = source.Observation is UndoSendWindowChangeObservationKind.PreferencesReturned or UndoSendWindowChangeObservationKind.ResetReturned;
        if (hasReturned != (returned is not null) ||
            (source.Observation == UndoSendWindowChangeObservationKind.PreferencesReturned &&
                (source.Operation != UndoSendWindowSubmittedOperation.Apply || returned!.Seconds != source.RequestedSeconds)) ||
            (source.Observation == UndoSendWindowChangeObservationKind.ResetReturned &&
                (source.Operation != UndoSendWindowSubmittedOperation.Reset || returned!.Seconds != UndoSendWindowPreferenceService.DefaultSeconds)) ||
            (source.RetainedPreviousPath is not null && source.Observation != UndoSendWindowChangeObservationKind.ResetReturned))
            throw Invalid("Keep genuine Apply/Reset returns and repair paths distinct from unknown or uninvoked actions.");
        Bound(source.RetainedPreviousPath, MaximumRetainedPathCharacters, ref remaining);
        return source with { InputAtSubmission = input, ReturnedPreferences = returned };
    }

    private static UndoSendWindowPreferences CapturePreferences(UndoSendWindowPreferences source)
    {
        if (source.SchemaVersion != UndoSendWindowPreferenceService.CurrentSchemaVersion ||
            !UndoSendWindowPreferenceService.IsAllowed(source.Seconds))
            throw Invalid("The observed Undo Send preference is unsupported. Preserve its original observation.");
        return source with { };
    }

    private static void Bound(string? value, int maximumCharacters, ref int remaining)
    {
        if (value is null) return;
        if (value.Length > maximumCharacters)
            throw Invalid("The unfinished Undo Send text exceeds recovery capacity. Keep the complete original input.");
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException error)
        { throw new InvalidDataException("The unfinished Undo Send text contains malformed Unicode. Keep its original text.", error); }
        if (bytes > remaining)
            throw Invalid("The complete Undo Send recovery history exceeds capacity. Postpone update without truncating it.");
        remaining -= bytes;
    }
    private static InvalidDataException Invalid(string message) => new(message);
}

internal static class UndoSendWindowUnfinishedWorkDocumentCodec
{
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<UndoSendWindowUnfinishedInput>>.SchemaVersion;
    internal static bool EquivalentPayload(FormRecoveryPayload<UndoSendWindowUnfinishedInput> left,
        FormRecoveryPayload<UndoSendWindowUnfinishedInput> right) =>
        AppJsonSerializer.EncodeCapturedDocument(left, UndoSendWindowUnfinishedWorkContract.Capture,
            Options, UndoSendWindowUnfinishedWorkContract.MaximumPayloadUtf8Bytes).AsSpan().SequenceEqual(
        AppJsonSerializer.EncodeCapturedDocument(right, UndoSendWindowUnfinishedWorkContract.Capture,
            Options, UndoSendWindowUnfinishedWorkContract.MaximumPayloadUtf8Bytes));

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 24
    };
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<UndoSendWindowUnfinishedInput>> Codec { get; } = new(
        UndoSendWindowUnfinishedWorkContract.Capture,
        static payload => AppJsonSerializer.EncodeCapturedDocument(payload, UndoSendWindowUnfinishedWorkContract.Capture,
            Options, UndoSendWindowUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<UndoSendWindowUnfinishedInput>>(bytes,
            UndoSendWindowUnfinishedWorkContract.Capture, Options, UndoSendWindowUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        UndoSendWindowUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
}
