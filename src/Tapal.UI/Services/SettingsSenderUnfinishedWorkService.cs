// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// These are copied App facts, never live account/policy/writer/secret authority.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsSenderUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string? SettingsSection,
    [property: JsonRequired] SettingsIdentitySelectedAccount? SelectedAccount,
    [property: JsonRequired] SettingsSenderSelectedRow? SelectedSender,
    [property: JsonRequired] SettingsSenderSelectedRow? SelectedInterruption,
    [property: JsonRequired] int SenderKind,
    [property: JsonRequired] string? SenderEmail,
    [property: JsonRequired] string? SenderNote,
    [property: JsonRequired] string? InterruptionMode,
    [property: JsonRequired] string? InterruptionEmail,
    [property: JsonRequired] string? InterruptionNote,
    [property: JsonRequired] bool VacationEnabled,
    [property: JsonRequired] string? VacationSubject,
    [property: JsonRequired] string? VacationBody,
    [property: JsonRequired] string? VacationStart,
    [property: JsonRequired] string? VacationEnd,
    [property: JsonRequired] SenderPreferenceService.ReadSnapshot? OriginalRead,
    [property: JsonRequired] SenderPreferenceService.ReadSnapshot? LatestAuthenticatedRead,
    [property: JsonRequired] SettingsSenderSubmissionKind SubmissionKind)
{
    // Omitted for old1/2 output; unknown/new fields never become an action grant.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphVacationUnfinishedRaw? Graph { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GraphVacationUnfinishedRaw(
    [property: JsonRequired] string? InternalText,
    [property: JsonRequired] string? ExternalText,
    [property: JsonRequired] bool ReplaceInternal,
    [property: JsonRequired] bool ReplaceExternal,
    [property: JsonRequired] GraphExternalReplyAudience? Audience,
    [property: JsonRequired] string? StartUtc,
    [property: JsonRequired] string? EndUtc);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsSenderSelectedRow(
    [property: JsonRequired] string Email,
    [property: JsonRequired] string DisplayName,
    [property: JsonRequired] string KindOrMode,
    [property: JsonRequired] string Note,
    [property: JsonRequired] DateTimeOffset CreatedAtUtc);

internal enum SettingsSenderSubmissionKind
{ None, SaveSender, SaveInterruption, SaveVacation, ResetVacation, ReadGmailVacation, ApplyGmailVacation, DisableGmailVacation, ReadGraphVacation, ApplyGraphVacation, DisableGraphVacation }

internal static class SettingsSenderUnfinishedWorkContract
{
    internal const string FileName = "settings-sender-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.settings-sender-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.SettingsSenderUnfinishedWork.v1";
    internal const int MaximumPayloadUtf8Bytes = 4 * 1024 * 1024;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaximumTextCharacters = 262_144;
    private const int MaximumItems = 4_096;
    private const int MaximumSubmissions = 32;

    internal static FormRecoveryPayload<SettingsSenderUnfinishedInput> Capture(
        FormRecoveryPayload<SettingsSenderUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.HistoricalInputVersion <= 0 || source.HistoricalSubmissionVersion < 0 ||
            source.Submissions is null || source.Submissions.Count > MaximumSubmissions)
            throw Invalid();
        // Every valid Graph field/purpose is tagged3. Scan the already-bounded
        // full history BEFORE existing capture factories, not just current intent.
        var minimumSchema = source.ImmutableRawInput?.SchemaVersion == 3 ? 3 : 1;
        for (var i = 0; i < source.Submissions.Count; i++)
            if (source.Submissions[i]?.ImmutableInput?.SchemaVersion == 3) minimumSchema = 3;
        var current = CaptureInput(source.ImmutableRawInput, minimumSchema);
        var submissions = new FormSubmittedInput<SettingsSenderUnfinishedInput>[source.Submissions.Count];
        for (var i = 0; i < submissions.Length; i++)
        {
            var item = source.Submissions[i] ?? throw Invalid();
            // Recovered descriptions may belong to different historical sessions.
            // Their counters never become local counters or comparable authority.
            if (item.HistoricalActionOrdinal <= 0 || item.HistoricalInputVersion <= 0 ||
                !Enum.IsDefined(item.Description)) throw Invalid();
            var input = CaptureInput(item.ImmutableInput);
            if (input.SubmissionKind == SettingsSenderSubmissionKind.None || !SameAccount(current.SelectedAccount, input.SelectedAccount))
                throw Invalid();
            submissions[i] = new(input, item.HistoricalInputVersion, item.HistoricalActionOrdinal, item.Description);
        }
        return new(current, source.HistoricalInputVersion, source.HistoricalSubmissionVersion, Array.AsReadOnly(submissions));
    }

    internal static SettingsSenderUnfinishedInput CaptureInput(SettingsSenderUnfinishedInput source, int minimumSchema = 1)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (minimumSchema is not (1 or 3) || source.SchemaVersion is not (1 or 2 or 3) || !Enum.IsDefined(source.SubmissionKind) ||
            source.SchemaVersion == 1 && (int)source.SubmissionKind > (int)SettingsSenderSubmissionKind.ResetVacation ||
            source.SchemaVersion < 3 && ((int)source.SubmissionKind > (int)SettingsSenderSubmissionKind.DisableGmailVacation || source.Graph is not null) ||
            source.SchemaVersion == 3 && source.Graph is null &&
                (int)source.SubmissionKind > (int)SettingsSenderSubmissionKind.DisableGmailVacation) throw Invalid();
        if (source.Graph is { } graph)
        {
            foreach (var text in new[] { graph.InternalText, graph.ExternalText, graph.StartUtc, graph.EndUtc }) CheckText(text);
            if (graph.Audience is { } audience && !Enum.IsDefined(audience)) throw Invalid();
        }
        if ((source.SubmissionKind is SettingsSenderSubmissionKind.ReadGraphVacation or SettingsSenderSubmissionKind.ApplyGraphVacation or
                SettingsSenderSubmissionKind.DisableGraphVacation) &&
            (source.SelectedAccount is not { IsUnified: false, IsLocalArchive: false, Provider: "MicrosoftGraph" } graphAccount ||
             string.IsNullOrWhiteSpace(graphAccount.AccountId) || string.IsNullOrWhiteSpace(graphAccount.AccountIncarnationId))) throw Invalid();
        foreach (var text in new[] { source.SettingsSection, source.SenderEmail, source.SenderNote,
            source.InterruptionMode, source.InterruptionEmail, source.InterruptionNote, source.VacationSubject,
            source.VacationBody, source.VacationStart, source.VacationEnd }) CheckText(text);
        var account = source.SelectedAccount;
        if (account is not null)
            foreach (var text in new[] { account.AccountId, account.AccountIncarnationId, account.Name,
                account.Provider, account.Address }) CheckText(text);
        return source with { SchemaVersion = Math.Max(source.SchemaVersion, minimumSchema), SelectedSender = CaptureRow(source.SelectedSender, true),
            SelectedInterruption = CaptureRow(source.SelectedInterruption, false),
            OriginalRead = CaptureRead(source.OriginalRead), LatestAuthenticatedRead = CaptureRead(source.LatestAuthenticatedRead) };
    }

    internal static bool SameAccount(SettingsIdentitySelectedAccount? left, SettingsIdentitySelectedAccount? right) =>
        left is null || right is null ? left is null && right is null : left == right;

    private static SettingsSenderSelectedRow? CaptureRow(SettingsSenderSelectedRow? row, bool sender)
    {
        if (row is null) return null;
        foreach (var text in new[] { row.Email, row.DisplayName, row.KindOrMode, row.Note }) CheckText(text);
        if (sender ? !Enum.TryParse<SenderPreferenceKind>(row.KindOrMode, out var kind) || kind.ToString() != row.KindOrMode :
            NotificationSenderPolicy.Normalize(row.KindOrMode) != row.KindOrMode) throw Invalid();
        return row;
    }

    private static SenderPreferenceService.ReadSnapshot? CaptureRead(SenderPreferenceService.ReadSnapshot? read)
    {
        if (read is null) return null;
        var document = read.Document ?? throw Invalid();
        if (document.SchemaVersion is < 1 or > SenderPreferenceService.CurrentSchemaVersion ||
            read.MutationIntentRevision < 0 || read.CommittedRevision < 0 || document.Preferences is null ||
            document.Preferences.Count > MaximumItems || document.NotificationPreferences?.Count > MaximumItems ||
            document.RemoteContentTrustedSenders?.Count > MaximumItems || document.VacationReply is null) throw Invalid();
        var preferences = document.Preferences.Select(item =>
        {
            if (item is null || !Enum.IsDefined(item.Kind)) throw Invalid();
            foreach (var text in new[] { item.EmailAddress, item.DisplayName, item.Note }) CheckText(text);
            return item;
        }).ToArray();
        var interruptions = document.NotificationPreferences?.Select(item =>
        {
            if (item is null) throw Invalid();
            foreach (var text in new[] { item.EmailAddress, item.DisplayName, item.Mode, item.Note }) CheckText(text);
            return item;
        }).ToArray();
        var trusted = document.RemoteContentTrustedSenders?.Select(text => { CheckText(text); return text; }).ToArray();
        CheckText(document.VacationReply.Subject); CheckText(document.VacationReply.Body);
        return read with { Document = document with { Preferences = Array.AsReadOnly(preferences),
            NotificationPreferences = interruptions is null ? null : Array.AsReadOnly(interruptions),
            RemoteContentTrustedSenders = trusted is null ? null : Array.AsReadOnly(trusted) } };
    }

    // No normalization: recovery retains invalid raw text. The outer original
    // codec separately bounds the COMPLETE encoded input and submission graph.
    private static void CheckText(string? text)
    {
        if (text is null) return;
        if (text.Length > MaximumTextCharacters) throw Invalid();
        try { _ = StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("Keep the original sender input; its text is unsupported.", error); }
    }
    private static InvalidDataException Invalid() => new("Keep the original sender input and document; this recovery format or capacity is unsupported.");
}

internal static class SettingsSenderUnfinishedWorkDocumentCodec
{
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
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<SettingsSenderUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<SettingsSenderUnfinishedInput>> Codec { get; } = new(
        SettingsSenderUnfinishedWorkContract.Capture,
        static input => AppJsonSerializer.EncodeCapturedDocument(input, SettingsSenderUnfinishedWorkContract.Capture, Options,
            SettingsSenderUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<SettingsSenderUnfinishedInput>>(bytes, SettingsSenderUnfinishedWorkContract.Capture, Options,
            SettingsSenderUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        SettingsSenderUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));

    internal static bool EquivalentDocument(SenderPreferenceDocument left, SenderPreferenceDocument right)
    {
        var a = AppJsonSerializer.SerializeToUtf8Bytes(left, Options);
        try
        {
            var b = AppJsonSerializer.SerializeToUtf8Bytes(right, Options);
            try { return a.AsSpan().SequenceEqual(b); }
            finally { Array.Clear(b); }
        }
        finally { Array.Clear(a); }
    }

    internal static bool EquivalentPayload(FormRecoveryPayload<SettingsSenderUnfinishedInput> left,
        FormRecoveryPayload<SettingsSenderUnfinishedInput> right)
    {
        var a = AppJsonSerializer.EncodeCapturedDocument(left, SettingsSenderUnfinishedWorkContract.Capture, Options,
            SettingsSenderUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
        try
        {
            var b = AppJsonSerializer.EncodeCapturedDocument(right, SettingsSenderUnfinishedWorkContract.Capture, Options,
                SettingsSenderUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
            try { return a.AsSpan().SequenceEqual(b); }
            finally { Array.Clear(b); }
        }
        finally { Array.Clear(a); }
    }
}

/// <summary>App sender input; the existing encrypted conditional owner supplies all protected operations.</summary>
public sealed class SettingsSenderUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<SettingsSenderUnfinishedInput>> conditional;
    public SettingsSenderUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, SettingsSenderUnfinishedWorkContract.FileName),
            SettingsSenderUnfinishedWorkContract.EncryptionKeyName, SettingsSenderUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, SettingsSenderUnfinishedWorkDocumentCodec.Codec,
            SettingsSenderUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<SettingsSenderUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant) =>
        conditional.Configure(actualDomain, actualParticipant);
}
