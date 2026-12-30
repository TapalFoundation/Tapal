// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// Product data only. The shared recovery envelope must own profile binding,
// record identity, revision, Active/Retired state and conditional write tokens.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedWorkPayload(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] TaskUnfinishedEditor Editor,
    [property: JsonRequired] TaskUnfinishedSaveAttempt? PriorSaveAttempt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedEditor(
    [property: JsonRequired] TaskUnfinishedOrigin Origin,
    [property: JsonRequired] bool WasOpen,
    [property: JsonRequired] string RawTitle,
    [property: JsonRequired] string RawNotes,
    [property: JsonRequired] string RawDue,
    [property: JsonRequired] string RawReminder,
    [property: JsonRequired] int RawStatus,
    [property: JsonRequired] int RawPriority,
    [property: JsonRequired] string? RawListId,
    [property: JsonRequired] LocalTaskList? ObservedSelectedList,
    [property: JsonRequired] TaskUnfinishedMailSource Source,
    [property: JsonRequired] bool WasDirty,
    [property: JsonRequired] bool EditorNeedsReview,
    [property: JsonRequired] bool ListNeedsReview,
    [property: JsonRequired] bool FeedbackHasNotificationDebt);

// New editors legitimately have no operation until the original explicit Save
// assigns it. An existing task retains its full historical row, including any
// unknown lifetime claims. None of these strings grants mutation/navigation.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedOrigin(
    [property: JsonRequired] LocalTaskItem? ExistingTask,
    [property: JsonRequired] string? EditorCreationOperationId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedMailSource(
    [property: JsonRequired] string? AccountId,
    [property: JsonRequired] string? AccountIncarnationId,
    [property: JsonRequired] string? MessageId,
    [property: JsonRequired] string? MessageLocalIncarnationToken,
    [property: JsonRequired] string? Subject,
    [property: JsonRequired] string? Sender);

internal enum TaskUnfinishedSavePhase
{
    PreparedForExplicitSave = 1,
    InvocationOutcomeUnconfirmed = 2,
    Acknowledged = 3,
    AcknowledgedCleanupAttention = 4
}

internal enum TaskUnfinishedAcknowledgementKind
{
    OriginalStoreReturnedTask = 1,
    OriginalEarlierCreateObserved = 2
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedAcknowledgement(
    [property: JsonRequired] TaskUnfinishedAcknowledgementKind Kind,
    [property: JsonRequired] LocalTaskItem Task);

// Preserve the exception's actual report separately. ReportedCommitted=true
// is not a returned or re-observed full Task acknowledgement.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedCreationOutcomeReport(
    [property: JsonRequired] string TaskId,
    [property: JsonRequired] string CreationOperationId,
    [property: JsonRequired] bool ReportedCommitted);

// The current editor may be newer than this submitted editor. Never replace an
// unresolved old attempt with a later Save, or overwrite newer input with its
// acknowledgement. The future original owner must hold/re-observe explicitly.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskUnfinishedSaveAttempt(
    [property: JsonRequired] TaskUnfinishedEditor EditorAtSubmission,
    [property: JsonRequired] LocalTaskDraft SubmittedDraft,
    [property: JsonRequired] TaskUnfinishedSavePhase Phase,
    [property: JsonRequired] TaskUnfinishedAcknowledgement? Acknowledgement,
    [property: JsonRequired] TaskUnfinishedCreationOutcomeReport? CreationOutcomeReport);

internal static class TaskUnfinishedWorkContract
{
    internal const int CurrentSchemaVersion = 1;
    internal const string FileName = "task-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.task-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.TaskUnfinishedWork.v1";

    // Recovery capacity, not claimed editor/domain limits: original raw Task
    // setters are unbounded. Oversized or malformed input remains in its editor
    // and postpones update; it is never trimmed into a successful checkpoint.
    internal const int MaximumRawTitleCharacters = 65_536;
    internal const int MaximumRawNotesCharacters = 262_144;
    internal const int MaximumRawDateCharacters = 4_096;
    internal const int MaximumOtherTextCharacters = 65_536;
    internal const int MaximumCapturedTextUtf8Bytes = 512 * 1024;
    internal const int MaximumPayloadUtf8Bytes = 1024 * 1024;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Encoded payload AND outer envelope limits must also be measured by the
    // real adapter. This pure copy is neither a durable write nor its receipt.
    internal static TaskUnfinishedWorkPayload Capture(TaskUnfinishedWorkPayload source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion != CurrentSchemaVersion)
            throw Invalid("The unfinished Task schema is unsupported. Preserve the existing document.");
        var budget = new CaptureBudget();
        var editor = CaptureEditor(source.Editor, budget);
        var attempt = source.PriorSaveAttempt is { } prior ? CaptureAttempt(prior, budget) : null;
        return source with { Editor = editor, PriorSaveAttempt = attempt };
    }

    private static TaskUnfinishedEditor CaptureEditor(TaskUnfinishedEditor source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        budget.Text(source.RawTitle, MaximumRawTitleCharacters);
        budget.Text(source.RawNotes, MaximumRawNotesCharacters);
        budget.Text(source.RawDue, MaximumRawDateCharacters);
        budget.Text(source.RawReminder, MaximumRawDateCharacters);
        budget.Optional(source.RawListId);
        ArgumentNullException.ThrowIfNull(source.Source);
        budget.Optional(source.Source.AccountId);
        budget.Optional(source.Source.AccountIncarnationId);
        budget.Optional(source.Source.MessageId);
        budget.Optional(source.Source.MessageLocalIncarnationToken);
        budget.Optional(source.Source.Subject);
        budget.Optional(source.Source.Sender);
        // Raw enums, raw list selection and invalid date spelling are kept as
        // input. A live original owner decides what can actually be saved.
        return source with
        {
            Origin = CaptureOrigin(source.Origin, budget),
            ObservedSelectedList = CaptureList(source.ObservedSelectedList, budget),
            Source = source.Source with { }
        };
    }

    private static TaskUnfinishedOrigin CaptureOrigin(TaskUnfinishedOrigin source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        budget.Optional(source.EditorCreationOperationId);
        return source with { ExistingTask = CaptureItem(source.ExistingTask, budget) };
    }

    private static TaskUnfinishedSaveAttempt CaptureAttempt(TaskUnfinishedSaveAttempt source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(source.Phase)) throw Invalid("The unfinished Task Save phase is unsupported.");
        var editor = CaptureEditor(source.EditorAtSubmission, budget);
        ArgumentNullException.ThrowIfNull(source.SubmittedDraft);
        var draft = source.SubmittedDraft;
        budget.Optional(draft.Id);
        budget.Text(draft.Title, MaximumRawTitleCharacters);
        budget.Text(draft.Notes, MaximumRawNotesCharacters);
        budget.Optional(draft.SourceMessageId); budget.Optional(draft.SourceAccountId);
        budget.Optional(draft.SourceMessageSubject); budget.Optional(draft.SourceSender);
        budget.Optional(draft.SourceAccountIncarnationId);
        budget.Optional(draft.SourceMessageLocalIncarnationToken);
        budget.Optional(draft.CreationOperationId);
        var assignment = draft.ListAssignment;
        if (assignment is not null) budget.Optional(assignment.ListId);
        draft = draft with { ListAssignment = assignment is null ? null : assignment with
            { Expected = CaptureList(assignment.Expected, budget) } };
        if (draft.Title != editor.RawTitle || draft.Notes != editor.RawNotes ||
            (int)draft.Status != editor.RawStatus || draft.Priority is null ||
            (int)draft.Priority.Value != editor.RawPriority ||
            draft.SourceAccountId != editor.Source.AccountId ||
            draft.SourceAccountIncarnationId != editor.Source.AccountIncarnationId ||
            draft.SourceMessageId != editor.Source.MessageId ||
            draft.SourceMessageLocalIncarnationToken != editor.Source.MessageLocalIncarnationToken ||
            draft.SourceMessageSubject != editor.Source.Subject || draft.SourceSender != editor.Source.Sender)
            throw Invalid("The submitted Task must retain its exact captured editor input and source claims.");
        if (assignment is not null && (assignment.ListId != editor.RawListId ||
                assignment.Expected != editor.ObservedSelectedList) ||
            assignment is null && editor.Origin.ExistingTask?.ListId != editor.RawListId)
            throw Invalid("The submitted Task must retain its original list assignment and omission semantics.");
        // Reuse the original creation grammar without minting or normalizing
        // stored editor input. Existing edits retain their exact original ID.
        var creation = LocalTaskCreationIdentity.Normalize(draft);
        if (editor.Origin.ExistingTask is { } expected)
        {
            if (draft.Id != expected.Id || creation is not null || editor.Origin.EditorCreationOperationId is not null)
                throw Invalid("The submitted edit must retain its exact original Task.");
        }
        else if (creation is null || creation != editor.Origin.EditorCreationOperationId)
            throw Invalid("The submitted new Task must retain its original explicit-Save operation.");

        TaskUnfinishedAcknowledgement? acknowledged = null;
        if (source.Acknowledgement is { } actual)
        {
            if (!Enum.IsDefined(actual.Kind) || actual.Task is null)
                throw Invalid("The unfinished Task acknowledgement is unsupported.");
            var item = CaptureItem(actual.Task, budget)!;
            if (creation is not null)
            {
                if (!LocalTaskCreationIdentity.Matches(item, creation))
                    throw Invalid("The acknowledged Task does not match the original creation operation.");
            }
            else
            {
                var original = editor.Origin.ExistingTask!;
                if (item.Id != original.Id || actual.Kind != TaskUnfinishedAcknowledgementKind.OriginalStoreReturnedTask ||
                    LocalTaskReferenceIdentity.TryCapture(original) is { } claim && !LocalTaskReferenceIdentity.Matches(claim, item))
                    throw Invalid("The acknowledged edit does not match its original Task lifetime.");
            }
            acknowledged = actual with { Task = item };
        }
        var confirmed = source.Phase is TaskUnfinishedSavePhase.Acknowledged or TaskUnfinishedSavePhase.AcknowledgedCleanupAttention;
        if (confirmed != (acknowledged is not null))
            throw Invalid("Keep actual acknowledgement and unknown Save outcome distinct.");
        TaskUnfinishedCreationOutcomeReport? report = null;
        if (source.CreationOutcomeReport is { } actualReport)
        {
            budget.Text(actualReport.TaskId, MaximumOtherTextCharacters);
            budget.Text(actualReport.CreationOperationId, MaximumOtherTextCharacters);
            if (creation is null || actualReport.CreationOperationId != creation ||
                actualReport.TaskId != LocalTaskCreationIdentity.TaskId(creation) ||
                source.Phase == TaskUnfinishedSavePhase.PreparedForExplicitSave)
                throw Invalid("Retain only the actual submitted creation's outcome report.");
            report = actualReport with { };
        }
        return source with { EditorAtSubmission = editor, SubmittedDraft = draft,
            Acknowledgement = acknowledged, CreationOutcomeReport = report };
    }

    private static LocalTaskList? CaptureList(LocalTaskList? source, CaptureBudget budget)
    {
        if (source is null) return null;
        budget.Text(source.Id, MaximumOtherTextCharacters);
        budget.Text(source.Name, MaximumOtherTextCharacters);
        budget.Optional(source.StoreIncarnationId);
        return source with { }; // Preserve revision and exact nullable store claim.
    }

    private static LocalTaskItem? CaptureItem(LocalTaskItem? source, CaptureBudget budget)
    {
        if (source is null) return null;
        budget.Text(source.Id, MaximumOtherTextCharacters);
        budget.Text(source.Title, MaximumRawTitleCharacters);
        budget.Text(source.Notes, MaximumRawNotesCharacters);
        budget.Optional(source.SourceMessageId); budget.Optional(source.SourceAccountId);
        budget.Optional(source.SourceMessageSubject); budget.Optional(source.SourceSender);
        budget.Optional(source.WritebackProviderAccountId); budget.Optional(source.ReminderVersion);
        budget.Optional(source.CreationOperationId); budget.Optional(source.ListId);
        budget.Optional(source.TaskStoreIncarnationId);
        budget.Optional(source.SourceAccountIncarnationId);
        budget.Optional(source.SourceMessageLocalIncarnationToken);
        return source with { }; // All original incarnation, reminder and timestamp fields are copied.
    }

    private sealed class CaptureBudget
    {
        private int remaining = MaximumCapturedTextUtf8Bytes;
        internal void Optional(string? value) { if (value is not null) Text(value, MaximumOtherTextCharacters); }
        internal void Text(string value, int maximum)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length > maximum) throw Invalid("The unfinished Task input exceeds recovery capacity. Keep the original editor.");
            int bytes;
            try { bytes = StrictUtf8.GetByteCount(value); }
            catch (EncoderFallbackException error)
            { throw new InvalidDataException("The unfinished Task input contains malformed Unicode. Keep its original text.", error); }
            if (bytes > remaining) throw Invalid("The unfinished Task input exceeds recovery capacity. Postpone update.");
            remaining -= bytes;
        }
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
