// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// Product facts only. The shared envelope/adapter owns authenticated record
// identity, revision and exact comparison. These facts grant no replay or retire.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedWorkPayload(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] JournalUnfinishedEditor Editor,
    [property: JsonRequired] JournalUnfinishedSaveFacts? LastExplicitSave,
    [property: JsonRequired] bool WriteUncertain,
    [property: JsonRequired] bool WriteUncertaintyBelongsToLastExplicitSave);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedEditor(
    [property: JsonRequired] JournalUnfinishedOrigin Origin,
    [property: JsonRequired] string Title,
    [property: JsonRequired] string Body,
    [property: JsonRequired] string RawLocalDate,
    [property: JsonRequired] bool WasDirty,
    [property: JsonRequired] bool OriginalNeedsReview)
{
    [JsonRequired] public JournalMailReference? InitialMailSource { get; init; }
}

// A copied historical claim, never a JournalEntrySnapshot or mutation capability.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedOrigin(
    [property: JsonRequired] string DatabaseEpoch,
    [property: JsonRequired] string? CreationOperationId,
    [property: JsonRequired] JournalEntryVersion? OriginalEntry);

internal enum JournalUnfinishedEffectFailure
{
    None = 0,
    KnownCleanupFailure = 1,
    CommitOutcomeUncertain = 2,
    OtherOriginalEffectFailure = 3
}

// Lossless for these declared submission/return/version/fault-presence facts,
// not archival serialization of the full returned entry/links or Exception.
// No normal-return bit, disposition or version authenticates a current ACK.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedSaveFacts(
    [property: JsonRequired] JournalUnfinishedEditor SubmittedEditor,
    [property: JsonRequired] JournalEntryDraft SubmittedDraft,
    [property: JsonRequired] bool EffectReturnedNormally,
    [property: JsonRequired] bool ReturnedResultWasPresent,
    [property: JsonRequired] JournalMutationDisposition? ReturnedDisposition,
    [property: JsonRequired] JournalEntryVersion? ReturnedEntryVersion,
    [property: JsonRequired] JournalUnfinishedEffectFailure FailureKind,
    [property: JsonRequired] bool CommitOutcomeUncertain,
    [property: JsonRequired] bool ReturnedWithCleanupFailure);

internal static class JournalUnfinishedWorkContract
{
    internal const int CurrentSchemaVersion = 3;
    internal const int MaximumRawCivilDateCharacters = 10;
    // Prospective inventory labels only; no file, key or configured owner exists.
    internal const string FileName = "journal-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.journal-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.JournalUnfinishedWork.v1";

    // Current raw editor + submitted raw editor + typed submitted draft are
    // independently retained. Actual encoded bytes (and outer wire) are bounded.
    internal const int MaximumPayloadUtf8Bytes = 2 * 1024 * 1024;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static JournalUnfinishedWorkPayload Capture(JournalUnfinishedWorkPayload source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion is not (2 or CurrentSchemaVersion))
            throw Invalid("The Journal unfinished-work schema is unsupported. Preserve the existing document.");
        if (source.SchemaVersion == 2 && (source.Editor?.InitialMailSource is not null ||
            source.LastExplicitSave?.SubmittedEditor?.InitialMailSource is not null))
            throw Invalid("The old Journal payload cannot describe an initial Mail source. Preserve the existing document.");
        var editor = CaptureEditor(source.Editor);
        var save = source.LastExplicitSave is { } original ? CaptureSaveFacts(original) : null;
        if (save is not null && save.SubmittedEditor.Origin.DatabaseEpoch != editor.Origin.DatabaseEpoch)
            throw Invalid("Keep the older profile's Save facts held; do not publish them into another profile.");
        if (source.WriteUncertaintyBelongsToLastExplicitSave &&
            (!source.WriteUncertain || save is null || save.SubmittedEditor.Origin != editor.Origin ||
             save.FailureKind is not (JournalUnfinishedEffectFailure.KnownCleanupFailure or JournalUnfinishedEffectFailure.CommitOutcomeUncertain)))
            throw Invalid("The current uncertainty has no exact matching explicit-Save association.");
        return source with { Editor = editor, LastExplicitSave = save };
    }

    internal static bool IsValid(JournalUnfinishedWorkPayload source)
    {
        try { _ = Capture(source); return true; }
        catch (ArgumentException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    private static JournalUnfinishedEditor CaptureEditor(JournalUnfinishedEditor? source)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Unlike the saved-entry parser, recovery permits empty/unfinished raw
        // fields, whitespace and JSON-representable controls without trimming.
        Text(source.Title, LocalJournalInput.MaximumTitleCharacters);
        Text(source.Body, LocalJournalInput.MaximumBodyCharacters);
        Text(source.RawLocalDate, MaximumRawCivilDateCharacters);
        var origin = CaptureOrigin(source.Origin);
        var mail = source.InitialMailSource is null ? null : (JournalMailReference)LocalJournalInput.Capture(source.InitialMailSource);
        if (mail is not null && (origin.CreationOperationId is null || mail.DatabaseEpoch != origin.DatabaseEpoch))
            throw Invalid("An initial Mail source must remain attached to its original new-note profile.");
        return source with { Origin = origin, InitialMailSource = mail };
    }

    private static JournalUnfinishedOrigin CaptureOrigin(JournalUnfinishedOrigin source)
    {
        ArgumentNullException.ThrowIfNull(source);
        LocalJournalInput.Hex(source.DatabaseEpoch);
        if ((source.CreationOperationId is null) == (source.OriginalEntry is null))
            throw Invalid("Retain exactly one original new-entry operation or saved-entry version.");
        if (source.CreationOperationId is { } creation) LocalJournalInput.Hex(creation);
        var entry = source.OriginalEntry is { } original ? CaptureVersion(original) : null;
        if (entry is not null && entry.DatabaseEpoch != source.DatabaseEpoch)
            throw Invalid("The original Journal entry belongs to another profile.");
        return source with { OriginalEntry = entry };
    }

    private static JournalUnfinishedSaveFacts CaptureSaveFacts(JournalUnfinishedSaveFacts source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var editor = CaptureEditor(source.SubmittedEditor);
        // A real original Save supplied this typed draft. Raw input remains
        // separate; invalid current (newer) date text is never parsed here.
        var submitted = LocalJournalInput.Capture(source.SubmittedDraft);
        if (submitted.Title != editor.Title || submitted.Body != editor.Body ||
            submitted.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != editor.RawLocalDate)
            throw Invalid("The typed submission is not the exact captured explicit-Save input.");
        if (source.ReturnedResultWasPresent != source.ReturnedDisposition.HasValue ||
            !source.ReturnedResultWasPresent && source.ReturnedEntryVersion is not null)
            throw Invalid("Returned result presence and its declared facts disagree.");
        if (source.ReturnedDisposition is { } disposition && disposition is not
            (JournalMutationDisposition.Acknowledged or JournalMutationDisposition.OriginalChanged or
             JournalMutationDisposition.SourceUnavailable or JournalMutationDisposition.CreationConflict))
            throw Invalid("The original Save returned an unsupported disposition; retain its live result.");
        var returned = source.ReturnedEntryVersion is { } version ? CaptureVersion(version) : null;
        if (returned is not null && returned.DatabaseEpoch != editor.Origin.DatabaseEpoch)
            throw Invalid("The returned version belongs to another profile; retain the live result for review.");
        if (source.FailureKind is not (JournalUnfinishedEffectFailure.None or JournalUnfinishedEffectFailure.KnownCleanupFailure or
            JournalUnfinishedEffectFailure.CommitOutcomeUncertain or JournalUnfinishedEffectFailure.OtherOriginalEffectFailure))
            throw Invalid("The original effect failure kind is unsupported.");
        if (source.ReturnedWithCleanupFailure != (source.FailureKind == JournalUnfinishedEffectFailure.KnownCleanupFailure) ||
            source.CommitOutcomeUncertain != (source.FailureKind == JournalUnfinishedEffectFailure.CommitOutcomeUncertain))
            throw Invalid("The captured original fault and uncertainty facts disagree.");
        if (source.EffectReturnedNormally && source.FailureKind != JournalUnfinishedEffectFailure.None ||
            !source.EffectReturnedNormally && source.FailureKind == JournalUnfinishedEffectFailure.None && source.ReturnedResultWasPresent ||
            source.FailureKind is JournalUnfinishedEffectFailure.CommitOutcomeUncertain or JournalUnfinishedEffectFailure.OtherOriginalEffectFailure && source.ReturnedResultWasPresent)
            throw Invalid("The original effect return and failure facts disagree.");
        // A normal null return is represented as true/false, not as a pending
        // call or ACK. A malformed known-cleanup null result is also just facts.
        // Even an Acknowledged version must be re-read by the original store on
        // Resume before an exact checkpoint may ever be retired.
        return source with { SubmittedEditor = editor, SubmittedDraft = submitted, ReturnedEntryVersion = returned };
    }

    private static JournalEntryVersion CaptureVersion(JournalEntryVersion source)
    {
        LocalJournalInput.Hex(source.DatabaseEpoch);
        LocalJournalInput.Identity(source.EntryId);
        LocalJournalInput.Hex(source.Incarnation);
        // Historical read-only evidence can retain an exhausted revision. The
        // original mutation validator separately refuses to change that row.
        if (source.Revision < 0) throw Invalid("The original Journal revision is invalid.");
        return source with { };
    }

    private static void Text(string value, int maximum)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > maximum) throw Invalid("The unfinished Journal field exceeds its original editor bound.");
        try { _ = StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException error)
        {
            // Hold unsupported input in the original editor; never serialize
            // replacement characters and advertise a lossless checkpoint.
            throw new InvalidDataException("The unfinished Journal field contains malformed Unicode. Keep the original text.", error);
        }
    }

    private static InvalidDataException Invalid(string message) => new(message);
}

// One bounded product wire codec, using the original generated JSON owner.
// It performs no file/key/queue/profile operation. Only authenticated plaintext
// from the real conditional-document producer may later be passed to Decode.
// Exact old inner schema2 shapes. These are product wire readers, not another store or recovery owner.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedWorkPayloadV2(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] JournalUnfinishedEditorV2 Editor,
    [property: JsonRequired] JournalUnfinishedSaveFactsV2? LastExplicitSave,
    [property: JsonRequired] bool WriteUncertain,
    [property: JsonRequired] bool WriteUncertaintyBelongsToLastExplicitSave);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedEditorV2(
    [property: JsonRequired] JournalUnfinishedOrigin Origin,
    [property: JsonRequired] string Title,
    [property: JsonRequired] string Body,
    [property: JsonRequired] string RawLocalDate,
    [property: JsonRequired] bool WasDirty,
    [property: JsonRequired] bool OriginalNeedsReview);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record JournalUnfinishedSaveFactsV2(
    [property: JsonRequired] JournalUnfinishedEditorV2 SubmittedEditor,
    [property: JsonRequired] JournalEntryDraft SubmittedDraft,
    [property: JsonRequired] bool EffectReturnedNormally,
    [property: JsonRequired] bool ReturnedResultWasPresent,
    [property: JsonRequired] JournalMutationDisposition? ReturnedDisposition,
    [property: JsonRequired] JournalEntryVersion? ReturnedEntryVersion,
    [property: JsonRequired] JournalUnfinishedEffectFailure FailureKind,
    [property: JsonRequired] bool CommitOutcomeUncertain,
    [property: JsonRequired] bool ReturnedWithCleanupFailure);

internal static class JournalUnfinishedWorkCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16
    };

    // Exact future IOriginalConditionalDocumentBinding<T>.CaptureImmutablePayload
    // product seam. This copies/validates facts only, never issues an observation.
    internal static JournalUnfinishedWorkPayload CaptureImmutablePayload(JournalUnfinishedWorkPayload borrowedPayload) =>
        JournalUnfinishedWorkContract.Capture(borrowedPayload);

    internal static byte[] Encode(JournalUnfinishedWorkPayload source)
    {
        var captured = CaptureImmutablePayload(source);
        return captured.SchemaVersion == 2
            ? AppJsonSerializer.EncodeCapturedDocument(ToV2(captured), CaptureV2, Options,
                JournalUnfinishedWorkContract.MaximumPayloadUtf8Bytes)
            : AppJsonSerializer.EncodeCapturedDocument(captured, CaptureImmutablePayload, Options,
                JournalUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
    }

    internal static JournalUnfinishedWorkPayload Decode(ReadOnlySpan<byte> authenticatedPlaintext)
    {
        if (authenticatedPlaintext.Length > JournalUnfinishedWorkContract.MaximumPayloadUtf8Bytes)
            throw new InvalidDataException("The Journal checkpoint exceeds the supported input bound. Preserve it.");
        // Select a closed product shape over the same span. No second owned plaintext buffer is created.
        // The original generated decoder still validates/captures the entire object and its canonical wire.
        var schema = ReadJournalPayloadSchema(authenticatedPlaintext);
        return schema switch
        {
            2 => FromV2(AppJsonSerializer.DecodeCapturedDocument<JournalUnfinishedWorkPayloadV2>(authenticatedPlaintext, CaptureV2, Options,
                JournalUnfinishedWorkContract.MaximumPayloadUtf8Bytes)),
            JournalUnfinishedWorkContract.CurrentSchemaVersion => AppJsonSerializer.DecodeCapturedDocument<JournalUnfinishedWorkPayload>(authenticatedPlaintext,
                CaptureImmutablePayload, Options, JournalUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
            _ => throw new InvalidDataException("The Journal unfinished-work schema is unsupported. Preserve the document.")
        };
    }

    private static int ReadJournalPayloadSchema(ReadOnlySpan<byte> authenticatedPlaintext)
    {
        try
        {
            var selector = new Utf8JsonReader(authenticatedPlaintext, new JsonReaderOptions { MaxDepth = 16 });
            if (!selector.Read() || selector.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("The Journal checkpoint must be an object. Preserve the document.");
            while (selector.Read() && selector.TokenType != JsonTokenType.EndObject)
            {
                if (selector.TokenType != JsonTokenType.PropertyName)
                    throw new InvalidDataException("The Journal checkpoint property shape is invalid. Preserve the document.");
                var isSchema = selector.ValueTextEquals("schemaVersion");
                if (!selector.Read())
                    throw new InvalidDataException("The Journal checkpoint property is incomplete. Preserve the document.");
                if (isSchema)
                {
                    if (selector.TokenType != JsonTokenType.Number || !selector.TryGetInt32(out var schema))
                        throw new InvalidDataException("The Journal unfinished-work schema must be an integer. Preserve the document.");
                    return schema;
                }
                selector.Skip();
            }
            throw new InvalidDataException("The Journal unfinished-work schema is missing. Preserve the document.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The Journal checkpoint schema could not be read. Preserve the document.", error);
        }
    }

    private static JournalUnfinishedEditor FromV2(JournalUnfinishedEditorV2 old) =>
        new(old.Origin, old.Title, old.Body, old.RawLocalDate, old.WasDirty, old.OriginalNeedsReview) { InitialMailSource = null };
    private static JournalUnfinishedEditorV2 ToV2(JournalUnfinishedEditor current) =>
        new(current.Origin, current.Title, current.Body, current.RawLocalDate, current.WasDirty, current.OriginalNeedsReview);
    private static JournalUnfinishedWorkPayload FromV2(JournalUnfinishedWorkPayloadV2 old)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(old.Editor);
        var save = old.LastExplicitSave;
        return CaptureImmutablePayload(new(old.SchemaVersion, FromV2(old.Editor), save is null ? null :
            new(FromV2(save.SubmittedEditor), save.SubmittedDraft, save.EffectReturnedNormally, save.ReturnedResultWasPresent,
                save.ReturnedDisposition, save.ReturnedEntryVersion, save.FailureKind, save.CommitOutcomeUncertain,
                save.ReturnedWithCleanupFailure), old.WriteUncertain, old.WriteUncertaintyBelongsToLastExplicitSave));
    }
    private static JournalUnfinishedWorkPayloadV2 ToV2(JournalUnfinishedWorkPayload source)
    {
        var save = source.LastExplicitSave;
        return new(source.SchemaVersion, ToV2(source.Editor), save is null ? null :
            new(ToV2(save.SubmittedEditor), save.SubmittedDraft, save.EffectReturnedNormally, save.ReturnedResultWasPresent,
                save.ReturnedDisposition, save.ReturnedEntryVersion, save.FailureKind, save.CommitOutcomeUncertain,
                save.ReturnedWithCleanupFailure), source.WriteUncertain, source.WriteUncertaintyBelongsToLastExplicitSave);
    }
    private static JournalUnfinishedWorkPayloadV2 CaptureV2(JournalUnfinishedWorkPayloadV2 old)
    {
        if (old.SchemaVersion != 2) throw new InvalidDataException("Only the original Journal schema2 shape is supported here.");
        return ToV2(FromV2(old));
    }
}
