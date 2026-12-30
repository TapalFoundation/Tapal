// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;

namespace Tapal.App.Services;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailReminderDefaultsRawInput(
    [property: JsonRequired] string? SnoozeDelayDays,
    [property: JsonRequired] string? FollowUpDelayDays,
    [property: JsonRequired] string? FollowUpNote);

internal enum MailReminderDefaultsRawField { SnoozeDelayDays, FollowUpDelayDays, FollowUpNote }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailReminderDefaultsRawIngress(
    [property: JsonRequired] long HistoricalOrdinal,
    [property: JsonRequired] MailReminderDefaultsRawField Field,
    [property: JsonRequired] string? RequestedValue,
    [property: JsonRequired] MailReminderDefaultsRawInput BackingBefore,
    [property: JsonRequired] MailReminderDefaultsRawInput BackingAfter,
    [property: JsonRequired] bool FieldStored,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

internal enum MailReminderDefaultsConfigurationKind
{
    Unobserved = 0,
    PreferencesReturned = 1,
    HeldForReview = 2,
    SyntheticFallback = 3
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailReminderDefaultsConfigurationObservation(
    [property: JsonRequired] MailReminderDefaultsConfigurationKind Kind,
    [property: JsonRequired] MailReminderPreferences? Preferences);

internal enum MailReminderDefaultsActionKind { Save = 0, Reset = 1, Load = 2 }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailReminderDefaultsParsedSaveRequest(
    [property: JsonRequired] int SnoozeDelayDays,
    [property: JsonRequired] int FollowUpDelayDays,
    [property: JsonRequired] string? SubmittedNote);

// Portable descriptions never recreate the real receiver, full/lower Tasks,
// participant, writer, key, exception or original cleanup authority.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailReminderDefaultsActionObservation(
    [property: JsonRequired] long HistoricalOrdinal,
    [property: JsonRequired] MailReminderDefaultsActionKind Kind,
    [property: JsonRequired] MailReminderDefaultsRawInput RequestedRaw,
    [property: JsonRequired] MailReminderDefaultsRawInput? BodyBackingRaw,
    [property: JsonRequired] MailReminderDefaultsParsedSaveRequest? ParsedSave,
    [property: JsonRequired] bool BodyEntered,
    [property: JsonRequired] bool RefusedBeforeProducer,
    [property: JsonRequired] bool ProducerInvocationEntered,
    [property: JsonRequired] bool DomainReturnObserved,
    [property: JsonRequired] MailReminderPreferences? ReturnedPreferences,
    [property: JsonRequired] bool FullReturnObserved,
    [property: JsonRequired] bool FailedUnknown,
    [property: JsonRequired] bool OuterManagedRetirementRequired,
    [property: JsonRequired] bool OuterManagedRetirementObserved,
    [property: JsonRequired] bool NestedSaveInvocationEntered,
    [property: JsonRequired] bool NestedSaveReturnObserved,
    [property: JsonRequired] MailReminderPreferences? NestedSaveReturnedPreferences,
    [property: JsonRequired] bool NestedManagedRetirementRequired,
    [property: JsonRequired] bool NestedManagedRetirementObserved);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailReminderDefaultsUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string? SettingsSection,
    [property: JsonRequired] MailReminderDefaultsRawInput Raw,
    [property: JsonRequired] long HistoricalRawIntent,
    [property: JsonRequired] long HistoricalSnoozeAssignment,
    [property: JsonRequired] long HistoricalFollowUpAssignment,
    [property: JsonRequired] long HistoricalNoteAssignment,
    [property: JsonRequired] IReadOnlyList<MailReminderDefaultsRawIngress> RawIngress,
    [property: JsonRequired] MailReminderDefaultsConfigurationObservation OriginalConfiguration,
    [property: JsonRequired] MailReminderDefaultsConfigurationObservation LatestConfiguration,
    [property: JsonRequired] IReadOnlyList<MailReminderDefaultsActionObservation> Actions);

internal static class MailReminderDefaultsUnfinishedWorkContract
{
    internal const string FileName = "mail-reminder-defaults-unfinished-work.json";
    internal const string CanonicalKey = FileName;
    internal const string EncryptionKeyName = "tapal.mail-reminder-defaults-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.MailReminderDefaultsUnfinishedWork.v1";
    internal const int MaximumRawCharactersPerField = 65_536;
    internal const int MaximumHistoricalActions = 128;
    internal const int MaximumCapturedTextUtf8Bytes = 524_288;
    internal const int MaximumPayloadUtf8Bytes = 1_048_576;
    internal const int MaximumEncryptedFileBytes = 2_097_152;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static FormRecoveryPayload<MailReminderDefaultsUnfinishedInput> Capture(
        FormRecoveryPayload<MailReminderDefaultsUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Submissions is null || source.Submissions.Count > MaximumHistoricalActions) throw Unsupported();
        var remaining = MaximumCapturedTextUtf8Bytes;
        var raw = CaptureInput(source.ImmutableRawInput, ref remaining);
        var submitted = new FormSubmittedInput<MailReminderDefaultsUnfinishedInput>[source.Submissions.Count];
        for (var index = 0; index < submitted.Length; index++)
        {
            var original = source.Submissions[index];
            submitted[index] = new(CaptureInput(original.ImmutableInput, ref remaining),
                original.HistoricalInputVersion, original.HistoricalActionOrdinal, original.Description);
        }
        return new(raw, source.HistoricalInputVersion, source.HistoricalSubmissionVersion,
            Array.AsReadOnly(submitted));
    }

    internal static MailReminderDefaultsUnfinishedInput CaptureInput(MailReminderDefaultsUnfinishedInput source)
    {
        var remaining = MaximumCapturedTextUtf8Bytes;
        return CaptureInput(source, ref remaining);
    }

    private static MailReminderDefaultsUnfinishedInput CaptureInput(
        MailReminderDefaultsUnfinishedInput source, ref int remaining)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion != 1 || source.HistoricalRawIntent < 0 ||
            source.HistoricalSnoozeAssignment < 0 || source.HistoricalFollowUpAssignment < 0 ||
            source.HistoricalNoteAssignment < 0 || source.RawIngress is null || source.RawIngress.Count > 3 ||
            source.Actions is null || source.Actions.Count > MaximumHistoricalActions) throw Unsupported();
        CaptureText(source.SettingsSection, ref remaining);
        var raw = CaptureRaw(source.Raw, ref remaining);
        var ingress = new MailReminderDefaultsRawIngress[source.RawIngress.Count];
        var fields = new HashSet<MailReminderDefaultsRawField>();
        long ordinal = 0;
        for (var index = 0; index < ingress.Length; index++)
        {
            var original = source.RawIngress[index];
            if (original is null || !Enum.IsDefined(original.Field) || !fields.Add(original.Field) ||
                original.HistoricalOrdinal <= ordinal) throw Unsupported();
            ordinal = original.HistoricalOrdinal;
            CaptureText(original.RequestedValue, ref remaining);
            ingress[index] = original with
            {
                BackingBefore = CaptureRaw(original.BackingBefore, ref remaining),
                BackingAfter = CaptureRaw(original.BackingAfter, ref remaining)
            };
        }
        var actions = new MailReminderDefaultsActionObservation[source.Actions.Count];
        ordinal = 0;
        for (var index = 0; index < actions.Length; index++)
        {
            var original = source.Actions[index];
            if (original is null || original.HistoricalOrdinal <= ordinal || !Enum.IsDefined(original.Kind) ||
                original.ProducerInvocationEntered && (!original.BodyEntered || original.RefusedBeforeProducer) ||
                original.DomainReturnObserved != (original.ReturnedPreferences is not null) ||
                original.DomainReturnObserved && !original.ProducerInvocationEntered ||
                original.OuterManagedRetirementObserved && !original.OuterManagedRetirementRequired ||
                original.OuterManagedRetirementRequired && (!original.BodyEntered || original.RefusedBeforeProducer) ||
                original.NestedSaveInvocationEntered && (original.Kind != MailReminderDefaultsActionKind.Reset || !original.ProducerInvocationEntered) ||
                original.NestedSaveReturnObserved != (original.NestedSaveReturnedPreferences is not null) ||
                original.NestedSaveReturnObserved && !original.NestedSaveInvocationEntered ||
                original.NestedManagedRetirementRequired && (original.Kind != MailReminderDefaultsActionKind.Reset || !original.BodyEntered || original.RefusedBeforeProducer) ||
                original.NestedManagedRetirementRequired && !original.OuterManagedRetirementRequired ||
                original.NestedManagedRetirementObserved && !original.NestedManagedRetirementRequired ||
                original.Kind == MailReminderDefaultsActionKind.Reset && original.DomainReturnObserved &&
                    (!original.NestedSaveReturnObserved || original.ReturnedPreferences != original.NestedSaveReturnedPreferences) ||
                original.ParsedSave is not null && original.Kind != MailReminderDefaultsActionKind.Save) throw Unsupported();
            ordinal = original.HistoricalOrdinal;
            var parsed = original.ParsedSave;
            if (parsed is not null)
            {
                if (parsed.SnoozeDelayDays is < 1 or > 365 || parsed.FollowUpDelayDays is < 1 or > 365)
                    throw Unsupported();
                CaptureText(parsed.SubmittedNote, ref remaining);
                parsed = parsed with { };
            }
            actions[index] = original with
            {
                RequestedRaw = CaptureRaw(original.RequestedRaw, ref remaining),
                BodyBackingRaw = original.BodyBackingRaw is null ? null : CaptureRaw(original.BodyBackingRaw, ref remaining),
                ParsedSave = parsed,
                ReturnedPreferences = CapturePreferences(original.ReturnedPreferences, ref remaining),
                NestedSaveReturnedPreferences = CapturePreferences(original.NestedSaveReturnedPreferences, ref remaining)
            };
        }
        return source with
        {
            Raw = raw, RawIngress = Array.AsReadOnly(ingress), Actions = Array.AsReadOnly(actions),
            OriginalConfiguration = CaptureConfiguration(source.OriginalConfiguration, ref remaining),
            LatestConfiguration = CaptureConfiguration(source.LatestConfiguration, ref remaining)
        };
    }

    private static MailReminderDefaultsConfigurationObservation CaptureConfiguration(
        MailReminderDefaultsConfigurationObservation source, ref int remaining)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(source.Kind) ||
            (source.Kind is MailReminderDefaultsConfigurationKind.PreferencesReturned or MailReminderDefaultsConfigurationKind.SyntheticFallback) !=
                (source.Preferences is not null)) throw Unsupported();
        return source with { Preferences = CapturePreferences(source.Preferences, ref remaining) };
    }

    private static MailReminderPreferences? CapturePreferences(MailReminderPreferences? preferences, ref int remaining)
    {
        if (preferences is null) return null;
        var captured = MailReminderPreferenceService.CaptureReturnedPreferences(preferences);
        CaptureText(captured.FollowUpNote, ref remaining);
        return captured;
    }

    private static MailReminderDefaultsRawInput CaptureRaw(MailReminderDefaultsRawInput raw, ref int remaining)
    {
        ArgumentNullException.ThrowIfNull(raw);
        CaptureText(raw.SnoozeDelayDays, ref remaining);
        CaptureText(raw.FollowUpDelayDays, ref remaining);
        CaptureText(raw.FollowUpNote, ref remaining);
        return raw with { };
    }

    internal static MailReminderDefaultsRawInput ApplyRequestedField(
        MailReminderDefaultsRawInput raw, MailReminderDefaultsRawIngress request) => request.Field switch
    {
        MailReminderDefaultsRawField.SnoozeDelayDays => raw with { SnoozeDelayDays = request.RequestedValue },
        MailReminderDefaultsRawField.FollowUpDelayDays => raw with { FollowUpDelayDays = request.RequestedValue },
        MailReminderDefaultsRawField.FollowUpNote => raw with { FollowUpNote = request.RequestedValue },
        _ => throw Unsupported()
    };

    private static void CaptureText(string? value, ref int remaining)
    {
        if (value is null) return;
        if (value.Length > MaximumRawCharactersPerField) throw Unsupported();
        try
        {
            var bytes = StrictUtf8.GetByteCount(value);
            if (bytes > remaining) throw Unsupported();
            remaining -= bytes;
        }
        catch (EncoderFallbackException error)
        {
            throw new InvalidDataException("Keep the original reminder input; its text is unsupported.", error);
        }
    }

    private static InvalidDataException Unsupported() =>
        new("Keep the original reminder input and document; its recovery shape or capacity is unsupported.");
}
