using System.Runtime.ExceptionServices;
using System.Text.Json;
using Tapal.Data.Store;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum MailReminderKind
{
    Snooze,
    FollowUp
}

public sealed record MailReminder(
    string Id,
    string MessageId,
    string AccountId,
    string Subject,
    string Sender,
    MailReminderKind Kind,
    DateTimeOffset DueAtUtc,
    DateTimeOffset CreatedAtUtc,
    bool IsCompleted,
    string Note,
    DateTimeOffset? NotifiedAtUtc = null,
    DateTimeOffset? NativeScheduledAtUtc = null,
    DateTimeOffset? NativeScheduledForUtc = null,
    string? Version = null,
    string? AccountIncarnationId = null,
    string? MessageLocalIncarnationToken = null);

public enum ExactMailReminderSaveDisposition
{
    Committed,
    HeldSource,
    HeldExistingSource
}

public sealed record ExactMailReminderSaveResult(
    ExactMailReminderSaveDisposition Disposition,
    MailReminder? Reminder);

public enum ExactMailReminderCompletionDisposition
{
    Completed,
    HeldSource,
    HeldExistingSource,
    Absent,
    Ambiguous
}

public sealed record ExactMailReminderCompletionResult(
    ExactMailReminderCompletionDisposition Disposition,
    MailReminder? Reminder);

public sealed record MailReminderSnapshot(
    string Id,
    string? Version,
    DateTimeOffset DueAtUtc,
    DateTimeOffset CreatedAtUtc)
{
    public static MailReminderSnapshot Capture(MailReminder reminder) =>
        new(reminder.Id, reminder.Version, reminder.DueAtUtc.ToUniversalTime(),
            reminder.CreatedAtUtc.ToUniversalTime());

    public bool Matches(MailReminder reminder) =>
        string.Equals(Id, reminder.Id, StringComparison.Ordinal) &&
        string.Equals(Version, reminder.Version, StringComparison.Ordinal) &&
        DueAtUtc == reminder.DueAtUtc.ToUniversalTime() &&
        CreatedAtUtc == reminder.CreatedAtUtc.ToUniversalTime();
}

public sealed record MailReminderDocument(
    int SchemaVersion,
    IReadOnlyList<MailReminder> Reminders)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MailReplyWatch>? ReplyWatches { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MailReplyWatchProgress>? ReplyWatchProgress { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplyWatchLastVisitedId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MailReplyWatchPendingSent>? PendingSentWatches { get; init; }
    // Schema6 fair worker cursor; null is the initial position. It is historical, not authority.
    public string? PendingSentLastVisitedOperationId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrackedSendIntent>? TrackedSendIntents { get; init; }
}

public enum MailReminderMessageCompletionState
{
    Absent,
    Ambiguous,
    Completed
}

public sealed record MailReminderMessageCompletion(
    MailReminderMessageCompletionState State,
    MailReminder? Reminder);

public sealed partial class MailReminderService
{
    public const int CurrentSchemaVersion = 9;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly string configDirectory;
    private readonly NotificationReceiptStore? notificationReceipts;
    private MailReplyWatchMutationObservation? unresolvedMailDocumentRetirement;
    private bool replyWatchProgressAdmissionHeld;
    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public MailReminderService(IPlatformServices platformServices,
        NotificationReceiptStore? notificationReceipts = null)
    {
        configDirectory = platformServices.Paths.ConfigDirectory;
        this.notificationReceipts = notificationReceipts;
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "mail-reminders.json");
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.mail-reminders.key.v1",
            "Tapal.MailReminders.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<MailReminder>> ListOpenAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListOpenAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<MailReminder>> ListOpenAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        // A whole-document read can publish a legacy-schema migration. Hold the same gate
        // used by Save/Complete so a read cannot write an older snapshot over
        // an edit made through this service instance.
        return await WithMailReminderDocumentAsync<IReadOnlyList<MailReminder>>(async document =>
        {
            var reminders = await document.ListRemindersAsync(cancellationToken);
            return reminders
                .Where(reminder => !reminder.IsCompleted)
                .OrderBy(reminder => reminder.DueAtUtc)
                .ToArray();
        }, cancellationToken);
    }

    public Task<MailReminder> SaveAsync(
        string messageId,
        string accountId,
        string subject,
        string sender,
        MailReminderKind kind,
        DateTimeOffset dueAtUtc,
        string note,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(messageId, accountId, subject, sender, kind, dueAtUtc, note, cancellationToken), cancellationToken);

    private async Task<MailReminder> SaveAsyncProfileDocumentCore2(
        string messageId,
        string accountId,
        string subject,
        string sender,
        MailReminderKind kind,
        DateTimeOffset dueAtUtc,
        string note,
        CancellationToken cancellationToken)
    {
        return await WithMailReminderDocumentAsync<MailReminder>(async document =>
        {
            var existingReminders = await document.ListRemindersAsync(cancellationToken);
            // Older IDs encode only kind and message ID. Never remove another
            // account's reminder merely because its message ID is reused.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (existingReminders.Any(existing =>
                existing is null || string.IsNullOrWhiteSpace(existing.Id) || !ids.Add(existing.Id)))
                throw new InvalidDataException("Mail reminders contain invalid or duplicate identities and were left unchanged.");
            var matching = existingReminders.Where(existing =>
                !existing.IsCompleted && existing.Kind == kind &&
                string.Equals(existing.MessageId, messageId, StringComparison.Ordinal) &&
                string.Equals(existing.AccountId, accountId, StringComparison.Ordinal)).ToArray();
            if (matching.Length > 1)
                throw new InvalidDataException("Mail reminders contain ambiguous message ownership and were left unchanged.");
            // The legacy ID-only route may not replace a reminder written for
            // an exact original account/message lifetime.
            if (matching.Length == 1 &&
                (matching[0].AccountIncarnationId is not null ||
                 matching[0].MessageLocalIncarnationToken is not null))
                throw new InvalidDataException("An exact-source reminder requires its original source admission.");
            var id = matching.Length == 1 ? matching[0].Id : NewReminderId(kind, ids);
            var reminder = new MailReminder(
                id,
                messageId,
                accountId,
                subject,
                sender,
                kind,
                dueAtUtc.ToUniversalTime(),
                DateTimeOffset.UtcNow,
                IsCompleted: false,
                note.Trim(),
                NotifiedAtUtc: null,
                NativeScheduledAtUtc: null,
                NativeScheduledForUtc: null,
                Version: Guid.NewGuid().ToString("N"));
            var reminders = existingReminders
                .Where(existing => !string.Equals(existing.Id, id, StringComparison.Ordinal))
                .Append(reminder)
                .OrderBy(existing => existing.IsCompleted)
                .ThenBy(existing => existing.DueAtUtc)
                .ToArray();

            await document.WriteRemindersAsync(reminders, cancellationToken);
            return reminder;
        }, cancellationToken);
    }

    /// <summary>
    /// Save for one original source. A point-in-time local source verification
    /// runs under this document's mutation gate before any document read or
    /// write. The document retains both lifetime tokens so a later same-ID
    /// account or message cannot silently replace this reminder. The local
    /// source and encrypted document are separate stores, so this is not a
    /// cross-store transaction or a durable lifetime lease.
    /// </summary>
    public Task<ExactMailReminderSaveResult> SaveForOriginalSourceAsync(
        MailSourceLifetimeClaim source,
        IMailSourceLifetimeVerificationService verifier,
        string subject,
        string sender,
        MailReminderKind kind,
        DateTimeOffset dueAtUtc,
        string note,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveForOriginalSourceAsyncProfileDocumentCore3(source, verifier, subject, sender, kind, dueAtUtc, note, cancellationToken), cancellationToken);

    private async Task<ExactMailReminderSaveResult> SaveForOriginalSourceAsyncProfileDocumentCore3(
        MailSourceLifetimeClaim source,
        IMailSourceLifetimeVerificationService verifier,
        string subject,
        string sender,
        MailReminderKind kind,
        DateTimeOffset dueAtUtc,
        string note,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(verifier);
        if (!CanonicalGuidN(source.AccountIncarnationId) ||
            !CanonicalGuidN(source.MessageLocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(source.AccountId) ||
            string.IsNullOrWhiteSpace(source.MessageId))
            return new(ExactMailReminderSaveDisposition.HeldSource, null);

        return await WithMailReminderDocumentAsync<ExactMailReminderSaveResult>(async document =>
        {
            MailSourceLifetimeVerificationReceipt verified;
            try
            {
                verified = await verifier.VerifyMailSourceLifetimeAsync(
                    source, cancellationToken);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Exact mail reminder source verification held: {error.GetType().Name}");
                return new(ExactMailReminderSaveDisposition.HeldSource, null);
            }
            if (verified is null ||
                verified.Status != MailSourceLifetimeVerificationStatus.Verified)
                return new(ExactMailReminderSaveDisposition.HeldSource, null);
            var existingReminders = await document.ListRemindersAsync(cancellationToken);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (existingReminders.Any(existing =>
                existing is null || string.IsNullOrWhiteSpace(existing.Id) || !ids.Add(existing.Id)))
                throw new InvalidDataException("Mail reminders contain invalid or duplicate identities and were left unchanged.");
            var matching = existingReminders.Where(existing =>
                !existing.IsCompleted && existing.Kind == kind &&
                string.Equals(existing.MessageId, source.MessageId, StringComparison.Ordinal) &&
                string.Equals(existing.AccountId, source.AccountId, StringComparison.Ordinal)).ToArray();
            if (matching.Length > 1 || matching.Length == 1 &&
                (!string.Equals(matching[0].AccountIncarnationId,
                    source.AccountIncarnationId, StringComparison.Ordinal) ||
                 !string.Equals(matching[0].MessageLocalIncarnationToken,
                    source.MessageLocalIncarnationToken, StringComparison.Ordinal)))
                return new(ExactMailReminderSaveDisposition.HeldExistingSource, null);

            var id = matching.Length == 1 ? matching[0].Id : NewReminderId(kind, ids);
            var reminder = new MailReminder(
                id, source.MessageId, source.AccountId, subject, sender, kind,
                dueAtUtc.ToUniversalTime(), DateTimeOffset.UtcNow, false,
                note.Trim(), Version: Guid.NewGuid().ToString("N"),
                AccountIncarnationId: source.AccountIncarnationId,
                MessageLocalIncarnationToken: source.MessageLocalIncarnationToken);
            var reminders = existingReminders
                .Where(existing => !string.Equals(existing.Id, id, StringComparison.Ordinal))
                .Append(reminder)
                .OrderBy(existing => existing.IsCompleted)
                .ThenBy(existing => existing.DueAtUtc)
                .ToArray();
            // The whole-document read can await private storage or migration.
            // Observe the original local lifetime again immediately before
            // starting this save; neither observation is a cross-store lease.
            try
            {
                verified = await verifier.VerifyMailSourceLifetimeAsync(
                    source, cancellationToken);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Exact mail reminder prewrite source verification held: {error.GetType().Name}");
                return new(ExactMailReminderSaveDisposition.HeldSource, null);
            }
            if (verified is null ||
                verified.Status != MailSourceLifetimeVerificationStatus.Verified)
                return new(ExactMailReminderSaveDisposition.HeldSource, null);
            await document.WriteRemindersAsync(reminders, cancellationToken);
            return new(ExactMailReminderSaveDisposition.Committed, reminder);
        }, cancellationToken);
    }

    private static bool CanonicalGuidN(string? value) =>
        value is not null && Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static string NewReminderId(MailReminderKind kind, HashSet<string> existingIds)
    {
        string id;
        do
        {
            id = $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}";
        }
        while (existingIds.Contains(id));
        return id;
    }

    /// <summary>
    /// Complete the sole open reminder for one verified original account and
    /// message lifetime. Both local-source observations occur under this
    /// service's private-document mutation gate, but the SQL source and the
    /// encrypted reminder file are not one atomic transaction or lease.
    /// </summary>
    public Task<ExactMailReminderCompletionResult> CompleteSoleOpenForOriginalSourceAsync(
        MailSourceLifetimeClaim source,
        IMailSourceLifetimeVerificationService verifier,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CompleteSoleOpenForOriginalSourceAsyncProfileDocumentCore4(source, verifier, cancellationToken), cancellationToken);

    private async Task<ExactMailReminderCompletionResult> CompleteSoleOpenForOriginalSourceAsyncProfileDocumentCore4(
        MailSourceLifetimeClaim source,
        IMailSourceLifetimeVerificationService verifier,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(verifier);
        if (!CanonicalGuidN(source.AccountIncarnationId) ||
            !CanonicalGuidN(source.MessageLocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(source.AccountId) ||
            string.IsNullOrWhiteSpace(source.MessageId))
            return new(ExactMailReminderCompletionDisposition.HeldSource, null);

        return await WithMailReminderDocumentAsync<ExactMailReminderCompletionResult>(async document =>
        {
            async Task<bool> SourceVerifiedAsync()
            {
                try
                {
                    var receipt = await verifier.VerifyMailSourceLifetimeAsync(
                        source, cancellationToken);
                    return receipt is not null &&
                        receipt.Status == MailSourceLifetimeVerificationStatus.Verified;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Exact reminder completion source held: {error.GetType().Name}");
                    return false;
                }
            }
            if (!await SourceVerifiedAsync())
                return new(ExactMailReminderCompletionDisposition.HeldSource, null);

            var reminders = await document.ListRemindersAsync(cancellationToken);
            // The whole-document read may await storage or schema migration. A
            // typed no-effect result must not borrow a recreated same-ID
            // source either; check again before classifying this snapshot.
            if (!await SourceVerifiedAsync())
                return new(ExactMailReminderCompletionDisposition.HeldSource, null);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (reminders.Any(reminder => reminder is null ||
                string.IsNullOrWhiteSpace(reminder.Id) || !ids.Add(reminder.Id)))
                return new(ExactMailReminderCompletionDisposition.Ambiguous, null);
            var matching = reminders.Where(reminder => !reminder.IsCompleted &&
                string.Equals(reminder.MessageId, source.MessageId, StringComparison.Ordinal) &&
                string.Equals(reminder.AccountId, source.AccountId, StringComparison.Ordinal)).ToArray();
            if (matching.Length == 0)
                return new(ExactMailReminderCompletionDisposition.Absent, null);
            if (matching.Length != 1)
                return new(ExactMailReminderCompletionDisposition.Ambiguous, null);
            var target = matching[0];
            if (!string.Equals(target.AccountIncarnationId,
                    source.AccountIncarnationId, StringComparison.Ordinal) ||
                !string.Equals(target.MessageLocalIncarnationToken,
                    source.MessageLocalIncarnationToken, StringComparison.Ordinal))
                return new(ExactMailReminderCompletionDisposition.HeldExistingSource, null);

            var completed = target with
            {
                IsCompleted = true,
                NativeScheduledAtUtc = null,
                NativeScheduledForUtc = null
            };
            await document.WriteRemindersAsync(reminders.Select(reminder =>
                string.Equals(reminder.Id, target.Id, StringComparison.Ordinal)
                    ? completed : reminder).ToArray(), cancellationToken);
            return new(ExactMailReminderCompletionDisposition.Completed, completed);
        }, cancellationToken);
    }

    public Task<MailReminderMessageCompletion> CompleteSoleOpenForMessageAsync(
        string messageId,
        string accountId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CompleteSoleOpenForMessageAsyncProfileDocumentCore5(messageId, accountId, cancellationToken), cancellationToken);

    private async Task<MailReminderMessageCompletion> CompleteSoleOpenForMessageAsyncProfileDocumentCore5(
        string messageId,
        string accountId,
        CancellationToken cancellationToken)
    {
        return await WithMailReminderDocumentAsync<MailReminderMessageCompletion>(async document =>
        {
            var reminders = await document.ListRemindersAsync(cancellationToken);
            // A legacy duplicate ID can make a selected-item completion reach
            // another row. Preserve the document for explicit review.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (reminders.Any(reminder =>
                reminder is null || string.IsNullOrWhiteSpace(reminder.Id) || !ids.Add(reminder.Id)))
                return new(MailReminderMessageCompletionState.Ambiguous, null);
            var matching = reminders.Where(reminder =>
                !reminder.IsCompleted &&
                string.Equals(reminder.MessageId, messageId, StringComparison.Ordinal) &&
                string.Equals(reminder.AccountId, accountId, StringComparison.Ordinal)).ToArray();
            if (matching.Length == 0)
                return new(MailReminderMessageCompletionState.Absent, null);
            if (matching.Length != 1)
                return new(MailReminderMessageCompletionState.Ambiguous, null);

            var completed = matching[0] with
            {
                IsCompleted = true,
                NativeScheduledAtUtc = null,
                NativeScheduledForUtc = null
            };
            await document.WriteRemindersAsync(reminders.Select(reminder =>
                string.Equals(reminder.Id, completed.Id, StringComparison.Ordinal)
                    ? completed
                    : reminder).ToArray(), cancellationToken);
            return new(MailReminderMessageCompletionState.Completed, completed);
        }, cancellationToken);
    }

    public Task<bool> CompleteObservedAsync(
        MailReminderSnapshot observed,
        string accountId,
        string messageId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CompleteObservedAsyncProfileDocumentCore6(observed, accountId, messageId, cancellationToken), cancellationToken);

    private async Task<bool> CompleteObservedAsyncProfileDocumentCore6(
        MailReminderSnapshot observed,
        string accountId,
        string messageId,
        CancellationToken cancellationToken)
    {
        return await WithMailReminderDocumentAsync<bool>(async document =>
        {
            var reminders = await document.ListRemindersAsync(cancellationToken);
            // A selected Settings row is an observation, not authority to
            // complete every legacy row sharing its text ID.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (reminders.Any(reminder =>
                reminder is null || string.IsNullOrWhiteSpace(reminder.Id) || !ids.Add(reminder.Id)))
                throw new InvalidDataException("Mail reminders contain invalid or duplicate identities and were left unchanged.");
            var matching = reminders.Where(reminder =>
                string.Equals(reminder.Id, observed.Id, StringComparison.Ordinal) &&
                string.Equals(reminder.AccountId, accountId, StringComparison.Ordinal) &&
                string.Equals(reminder.MessageId, messageId, StringComparison.Ordinal) &&
                !reminder.IsCompleted && observed.Matches(reminder)).ToArray();
            if (matching.Length != 1) return false;

            var completed = matching[0] with
            {
                IsCompleted = true,
                NativeScheduledAtUtc = null,
                NativeScheduledForUtc = null
            };
            await document.WriteRemindersAsync(reminders.Select(reminder =>
                string.Equals(reminder.Id, completed.Id, StringComparison.Ordinal)
                    ? completed
                    : reminder).ToArray(), cancellationToken);
            return true;
        }, cancellationToken);
    }

    // Retained for ID-based callers that already hold one reminder ID. The
    // visible Settings and Message Tools paths use stronger observed scopes.
    public Task CompleteAsync(string reminderId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CompleteAsyncProfileDocumentCore7(reminderId, cancellationToken), cancellationToken);

    private async Task CompleteAsyncProfileDocumentCore7(string reminderId, CancellationToken cancellationToken)
    {
        await WithMailReminderDocumentAsync(async document =>
        {
            var reminders = await document.ListRemindersAsync(cancellationToken);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (reminders.Any(reminder =>
                reminder is null || string.IsNullOrWhiteSpace(reminder.Id) || !ids.Add(reminder.Id)))
                throw new InvalidDataException("Mail reminders contain invalid or duplicate identities and were left unchanged.");
            var matching = reminders.Where(reminder =>
                !reminder.IsCompleted &&
                string.Equals(reminder.Id, reminderId, StringComparison.Ordinal)).ToArray();
            if (matching.Length != 1) return;

            var completed = matching[0] with
            {
                IsCompleted = true,
                NativeScheduledAtUtc = null,
                NativeScheduledForUtc = null
            };
            await document.WriteRemindersAsync(reminders.Select(reminder =>
                string.Equals(reminder.Id, completed.Id, StringComparison.Ordinal)
                    ? completed
                    : reminder).ToArray(), cancellationToken);
        }, cancellationToken);
    }

    public Task MarkNotifiedAsync(
        IReadOnlyCollection<string> reminderIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkNotifiedAsyncProfileDocumentCore8(reminderIds, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task MarkNotifiedAsyncProfileDocumentCore8(
        IReadOnlyCollection<string> reminderIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var ids = reminderIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return;
        }

        await WithMailReminderDocumentAsync(async document =>
        {
            var reminders = (await document.ListRemindersAsync(cancellationToken))
                .Select(reminder => ids.Contains(reminder.Id) && !reminder.IsCompleted
                    ? reminder with
                    {
                        NotifiedAtUtc = notifiedAtUtc.ToUniversalTime(),
                        NativeScheduledAtUtc = null,
                        NativeScheduledForUtc = null
                    }
                    : reminder)
                .ToArray();
            await document.WriteRemindersAsync(reminders, cancellationToken);
        }, cancellationToken);
    }

    public Task<int> MarkSnapshotsNotifiedAsync(
        IReadOnlyCollection<MailReminderSnapshot> snapshots,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkSnapshotsNotifiedAsyncProfileDocumentCore9(snapshots, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task<int> MarkSnapshotsNotifiedAsyncProfileDocumentCore9(
        IReadOnlyCollection<MailReminderSnapshot> snapshots,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        if (snapshots.Count == 0) return 0;

        return await WithMailReminderDocumentAsync<int>(async document =>
        {
            var observed = snapshots.ToLookup(snapshot => snapshot.Id, StringComparer.Ordinal);
            var marked = 0;
            var reminders = (await document.ListRemindersAsync(cancellationToken))
                .Select(reminder =>
                {
                    if (reminder.IsCompleted || reminder.NotifiedAtUtc is not null ||
                        !observed[reminder.Id].Any(snapshot => snapshot.Matches(reminder)))
                        return reminder;

                    marked++;
                    return reminder with
                    {
                        NotifiedAtUtc = notifiedAtUtc.ToUniversalTime(),
                        NativeScheduledAtUtc = null,
                        NativeScheduledForUtc = null
                    };
                })
                .ToArray();
            if (marked > 0) await document.WriteRemindersAsync(reminders, cancellationToken);
            return marked;
        }, cancellationToken);
    }

    public Task ReplaceNativeScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByReminderId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedReminderIds,
        CancellationToken cancellationToken,
        IReadOnlyCollection<MailReminderSnapshot>? observedSnapshots = null)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReplaceNativeScheduleStateAsyncProfileDocumentCore10(scheduledForByReminderId, acceptedAtUtc, retainedReminderIds, cancellationToken, observedSnapshots), cancellationToken);

    private async Task ReplaceNativeScheduleStateAsyncProfileDocumentCore10(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByReminderId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedReminderIds,
        CancellationToken cancellationToken,
        IReadOnlyCollection<MailReminderSnapshot>? observedSnapshots = null)
    {
        await WithMailReminderDocumentAsync(async document =>
        {
            var retainedIds = retainedReminderIds?.ToHashSet(StringComparer.Ordinal)
                ?? new HashSet<string>(StringComparer.Ordinal);
            var normalized = scheduledForByReminderId
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.ToUniversalTime(),
                    StringComparer.Ordinal);
            var observed = observedSnapshots?.ToLookup(
                snapshot => snapshot.Id, StringComparer.Ordinal);
            var reminders = (await document.ListRemindersAsync(cancellationToken))
                .Select(reminder =>
                {
                    // The scheduler's native operations ran against its earlier
                    // snapshot. An edit made in the meantime owns a new version.
                    if (observed is not null &&
                        !observed[reminder.Id].Any(snapshot => snapshot.Matches(reminder)))
                        return reminder;

                    if (reminder.IsCompleted || reminder.NotifiedAtUtc is not null)
                    {
                        return reminder with
                        {
                            NativeScheduledAtUtc = null,
                            NativeScheduledForUtc = null
                        };
                    }

                    if (normalized.TryGetValue(reminder.Id, out var scheduledForUtc))
                    {
                        return reminder with
                        {
                            NativeScheduledAtUtc = acceptedAtUtc.ToUniversalTime(),
                            NativeScheduledForUtc = scheduledForUtc
                        };
                    }

                    return retainedIds.Contains(reminder.Id)
                        ? reminder
                        : reminder with
                        {
                            NativeScheduledAtUtc = null,
                            NativeScheduledForUtc = null
                        };
                })
                .ToArray();
            await document.WriteRemindersAsync(reminders, cancellationToken);
        }, cancellationToken);
    }

    // All current cooperating writers hold this same lifecycle through their
    // lazy whole-document read, publication and retirement. Old binary writers
    // do not acquire this lock; upgrade/drain isolation remains a separate duty.
    private async Task<T> WithMailReminderDocumentAsync<T>(
        Func<MailReminderDocumentContext, Task<T>> body, CancellationToken token,
        MailReplyWatchMutationObservation? observation = null)
    {
        var actualObservation = observation ?? new MailReplyWatchMutationObservation();
        var document = new MailReminderDocumentContext(this, actualObservation); // Allocate before obtaining the gate.
        await mutationGate.WaitAsync(token);
        Exception? first = null;
        T result = default!;
        try
        {
            if (unresolvedMailDocumentRetirement is not null)
                throw new InvalidOperationException("An original mail document cleanup or reporting outcome remains held.");
            var actual = body(document);
            actualObservation.BodyTask = actual;
            result = await actual;
            actualObservation.BodyReturned = true;
            actualObservation.Result = result;
        }
        catch (Exception error)
        {
            first = error;
            try { document.Lease?.RecordBodyFailure(error); }
            catch (Exception reporting)
            { actualObservation.ReportingFailure = reporting; unresolvedMailDocumentRetirement ??= actualObservation; }
            actualObservation.BodyFailure = error;
        }
        document.CloseScope(); // Callback-free input cut before actual lease retirement.
        try
        {
            if (document.Lease is { } lease)
            {
                actualObservation.RetirementEntered = true;
                var retirement = lease.DisposeAsync().AsTask();
                actualObservation.RetirementTask = retirement;
                await retirement;
                actualObservation.RetirementReturned = true;
            }
        }
        catch (Exception cleanup)
        {
            actualObservation.RetirementFailure = cleanup;
            unresolvedMailDocumentRetirement ??= actualObservation; // Root the actual issued lease/close graph, including unbound ordinary callers.
            first ??= cleanup;
        }
        finally { mutationGate.Release(); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private Task WithMailReminderDocumentAsync(Func<MailReminderDocumentContext, Task> body,
        CancellationToken token) => WithMailReminderDocumentAsync(async document =>
        { await body(document); return true; }, token);

    private sealed class MailReminderDocumentContext(MailReminderService owner,
        MailReplyWatchMutationObservation? observation)
    {
        internal ProfileOwnedDatabaseLease? Lease;
        private MailReminderDocument? current;
        private bool scopeClosed;
        internal void CloseScope() => scopeClosed = true;
        private void RequireScope()
        { if (scopeClosed) throw new InvalidOperationException("The original mail document context is closed."); }
        private async Task EnsureLeaseAsync(CancellationToken token)
        {
            RequireScope();
            // The old exact-source cores still verify before this first read.
            if (Lease is not null) return;
            if (observation is not null) observation.LeaseAcquisitionEntered = true;
            var acquisition = ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(owner.path, owner, token);
            if (observation is not null) observation.LeaseAcquisitionTask = acquisition;
            Lease = await acquisition;
            if (observation is not null) observation.IssuedLease = Lease;
        }
        internal async Task<MailReminderDocument> ReadAsync(CancellationToken token)
        {
            RequireScope();
            if (current is not null) return current;
            await EnsureLeaseAsync(token);
            var loaded = await Lease!.RunRetainedAsync(() => owner.fileStore.LoadAsync(
                AppJsonSerializer.TypeInfo<MailReminderDocument>(JsonOptions), ValidDocument,
                legacyMigration: null, token, maximumFileBytes: null,
                rawJsonValidator: MailReplyWatchDocumentInput.Validate), token);
            if (loaded is null) return current = new(CurrentSchemaVersion, [])
                { ReplyWatches = [], ReplyWatchProgress = [], ReplyWatchLastVisitedId = "",
                    PendingSentWatches = [], PendingSentLastVisitedOperationId = null, TrackedSendIntents = [] };
            if (loaded.SchemaVersion == CurrentSchemaVersion) return current = loaded;
            var reminders = loaded.SchemaVersion == 1
                ? loaded.Reminders.Select(reminder => reminder with
                    { NativeScheduledAtUtc = null, NativeScheduledForUtc = null }).ToArray()
                : loaded.Reminders.ToArray();
            // Preserve every schema5 watch, cursor and unresolved reply intent,
            // plus every schema6 pending Sent receipt and fair cursor. Only
            // earlier schemas acquire an empty pending collection.
            current = new(CurrentSchemaVersion, reminders) { ReplyWatches = loaded.ReplyWatches?.ToArray() ?? [],
                ReplyWatchProgress = loaded.SchemaVersion >= 5 ? loaded.ReplyWatchProgress?.ToArray() ?? [] : [],
                ReplyWatchLastVisitedId = loaded.SchemaVersion >= 5 ? loaded.ReplyWatchLastVisitedId ?? "" : "",
                PendingSentWatches = loaded.SchemaVersion >= 6 ? loaded.PendingSentWatches?.ToArray() ?? [] : [],
                PendingSentLastVisitedOperationId = loaded.SchemaVersion >= 6
                    ? loaded.PendingSentLastVisitedOperationId : null, TrackedSendIntents = [] };
            await PublishAsync(current, token, confirmReadback: false, MailReplyWatchPublicationPurpose.LegacyMigration);
            return current;
        }
        internal async Task<IReadOnlyList<MailReminder>> ListRemindersAsync(CancellationToken token) =>
            (await ReadAsync(token)).Reminders;
        internal async Task WriteRemindersAsync(IReadOnlyList<MailReminder> reminders, CancellationToken token)
        {
            var whole = await ReadAsync(token);
            await PublishAsync(whole with { Reminders = reminders }, token, confirmReadback: false, MailReplyWatchPublicationPurpose.Reminders);
        }
        internal async Task<bool> TryWriteWatchesAsync(IReadOnlyList<MailReplyWatch> watches, CancellationToken token)
        {
            var whole = await ReadAsync(token);
            var carried = whole.ReplyWatchProgress!.Select(progress =>
            {
                var changed = watches.FirstOrDefault(watch => watch.Id == progress.WatchId);
                // Manual edits carry cursor state, but cannot erase an unresolved prepared write.
                return changed is not null && changed.Version != progress.WatchVersion &&
                    progress.PendingReply is not { Applied: false }
                    ? progress with { WatchVersion = changed.Version, Revision = Guid.NewGuid().ToString("N"),
                        PendingReply = null, PositiveAlertIntent = null }
                    : progress;
            }).ToArray();
            // This known refusal precedes publication. All actual read/migration
            // ownership still retires through the enclosing observed operation.
            if (!FitsReplyWatchBudget(watches,carried,whole.PendingSentWatches,whole.PendingSentLastVisitedOperationId,whole.TrackedSendIntents))
            {
                owner.replyWatchProgressAdmissionHeld=true;
                return false;
            }
            await WriteReplyWatchStateAsync(watches, carried, whole.ReplyWatchLastVisitedId!, token,
                MailReplyWatchPublicationPurpose.ReplyWatches);
            return true;
        }
        internal async Task WriteReplyWatchStateAsync(IReadOnlyList<MailReplyWatch> watches,
            IReadOnlyList<MailReplyWatchProgress> progress, string lastVisited,
            CancellationToken token, MailReplyWatchPublicationPurpose purpose)
        {
            var whole = await ReadAsync(token);
            var submitted = whole with { ReplyWatches = watches, ReplyWatchProgress = progress,
                ReplyWatchLastVisitedId = lastVisited };
            if (!FitsReplyWatchBudget(watches,progress,whole.PendingSentWatches,whole.PendingSentLastVisitedOperationId,whole.TrackedSendIntents))
            {
                owner.replyWatchProgressAdmissionHeld = true;
                throw new MailReplyWatchProgressCapacityException();
            }
            if (!ValidDocument(submitted))
                throw new InvalidDataException("The original reply-watch progress is invalid. Existing data was retained.");
            await PublishAsync(submitted, token, confirmReadback: true, purpose);
            owner.replyWatchProgressAdmissionHeld = false; // Exact successful publication supersedes a prior capacity refusal.
            // Only an earlier full-watch refusal is resolved by removing
            // watches. An unrelated edit cannot clear a pending/document cap.
            if ((owner.pendingSentCapacityHold & PendingSentCapacityHold.WatchLimit) != 0 &&
                watches.Count < MailReplyWatchInput.MaximumWatches)
                owner.pendingSentCapacityHold &= ~PendingSentCapacityHold.WatchLimit;
        }
        // A known capacity refusal never begins a write. The caller already
        // holds this document's original mutation gate and lease until return.
        internal Task<bool> TryWritePendingSentStateAsync(
            IReadOnlyList<MailReplyWatchPendingSent> pending, CancellationToken token) =>
            TryWritePendingSentStateCoreAsync(pending, null, updateCursor: false, token);

        // The bounded worker advances its fair cursor in the SAME authenticated
        // whole-document publication as any pending-state transition. A marker
        // may outlive the visited record; it never authorizes a provider effect.
        internal Task<bool> TryWritePendingSentStateAsync(
            IReadOnlyList<MailReplyWatchPendingSent> pending, string? lastVisitedOperationId,
            CancellationToken token) =>
            TryWritePendingSentStateCoreAsync(pending, lastVisitedOperationId,
                updateCursor: true, token);

        private async Task<bool> TryWritePendingSentStateCoreAsync(
            IReadOnlyList<MailReplyWatchPendingSent> pending, string? suppliedCursor,
            bool updateCursor, CancellationToken token)
        {
            var whole = await ReadAsync(token);
            ArgumentNullException.ThrowIfNull(pending);
            if (pending.Count > MailReplyWatchInput.MaximumWatches) return false;
            if (!MailReplyWatchPendingSentInput.ValidSet(pending) ||
                updateCursor && !ValidPendingSentCursor(suppliedCursor))
                throw new InvalidDataException("The original pending sent-watch state is invalid. Existing data was retained.");
            var cursor = updateCursor ? suppliedCursor : whole.PendingSentLastVisitedOperationId;
            if (!FitsReplyWatchBudget(whole.ReplyWatches!, whole.ReplyWatchProgress!, pending, cursor, whole.TrackedSendIntents)) return false;
            var submitted = whole with { PendingSentWatches = pending,
                PendingSentLastVisitedOperationId = cursor };
            if (!ValidDocument(submitted))
                throw new InvalidDataException("The original pending sent-watch state is invalid. Existing data was retained.");
            await PublishAsync(submitted, token, confirmReadback: true,
                MailReplyWatchPublicationPurpose.PendingSentState);
            return true;
        }

        // Activation publishes the preallocated watch and its pending state in
        // one whole-document write/readback, with every other member retained.
        internal async Task<bool> TryWriteReplyWatchStateWithPendingAsync(
            IReadOnlyList<MailReplyWatch> watches,
            IReadOnlyList<MailReplyWatchPendingSent> pending, CancellationToken token,
            IReadOnlyList<TrackedSendIntent>? tracked = null)
        {
            var whole = await ReadAsync(token);
            var actualTracked = tracked ?? RequireTrackedSendRecords(whole);
            ArgumentNullException.ThrowIfNull(watches);
            ArgumentNullException.ThrowIfNull(pending);
            if (watches.Count > MailReplyWatchInput.MaximumWatches ||
                pending.Count > MailReplyWatchInput.MaximumWatches) return false;
            if (!MailReplyWatchPendingSentInput.ValidSet(pending) ||
                !watches.All(MailReplyWatchInput.Valid) ||
                watches.Select(watch => watch.Id).Distinct(StringComparer.Ordinal).Count() != watches.Count)
                throw new InvalidDataException("The original sent-watch activation is invalid. Existing data was retained.");
            if (!TrackedSendIntentInput.ValidSet(actualTracked) ||
                !FitsReplyWatchBudget(watches, whole.ReplyWatchProgress!, pending, whole.PendingSentLastVisitedOperationId, actualTracked)) return false;
            var submitted = whole with { ReplyWatches = watches, PendingSentWatches = pending, TrackedSendIntents = actualTracked };
            if (!ValidDocument(submitted))
                throw new InvalidDataException("The original sent-watch activation is invalid. Existing data was retained.");
            await PublishAsync(submitted, token, confirmReadback: true,
                MailReplyWatchPublicationPurpose.PendingSentActivation);
            return true;
        }

        internal async Task<bool> TryWriteTrackedSendStateAsync(IReadOnlyList<TrackedSendIntent> tracked,
            CancellationToken token, MailReplyWatchPublicationPurpose purpose = MailReplyWatchPublicationPurpose.TrackedSendPreparation,
            string? lastVisitedOperationId = null)
        {
            var whole = await ReadAsync(token);
            ArgumentNullException.ThrowIfNull(tracked);
            if (tracked.Count > TrackedSendIntentInput.MaximumRecords) return false;
            if (!TrackedSendIntentInput.ValidSet(tracked))
                throw new InvalidDataException("The original tracked-send state is invalid. Existing history was retained.");
            if (lastVisitedOperationId is not null && !ValidPendingSentCursor(lastVisitedOperationId))
                throw new InvalidDataException("The original Sent query position is invalid.");
            var cursor = lastVisitedOperationId ?? whole.PendingSentLastVisitedOperationId;
            if (!FitsReplyWatchBudget(whole.ReplyWatches!, whole.ReplyWatchProgress!, whole.PendingSentWatches,
                cursor, tracked)) return false;
            var submitted = whole with { TrackedSendIntents = tracked, PendingSentLastVisitedOperationId = cursor };
            if (!ValidDocument(submitted))
                throw new InvalidDataException("The original tracked-send state conflicts with existing history. It was retained.");
            await PublishAsync(submitted, token, confirmReadback: true, purpose);
            return true;
        }

        private async Task PublishAsync(MailReminderDocument submitted, CancellationToken token, bool confirmReadback, MailReplyWatchPublicationPurpose purpose)
        {
            RequireScope();
            var publication = new MailReplyWatchDocumentPublication(purpose);
            observation?.Publications.Add(publication);
            publication.WriteEntered = true;
            if (observation is not null) observation.WriteEntered = true;
            var write = Lease!.RunRetainedAsync(async () =>
            {
                await owner.fileStore.SaveAsync(submitted,
                    AppJsonSerializer.TypeInfo<MailReminderDocument>(JsonOptions), token);
                return true;
            }, token);
            if (observation is not null) { observation.WriteEntered = true; observation.WriteTask = write; }
            publication.WriteTask = write;
            await write;
            publication.WriteReturned = true;
            if (observation is not null) observation.WriteReturned = true;
            current = submitted;
            if (!confirmReadback) return;
            publication.ReadbackEntered = true;
            if (observation is not null) observation.ReadbackEntered = true;
            var readback = Lease.RunRetainedAsync(() => owner.fileStore.LoadAsync(
                AppJsonSerializer.TypeInfo<MailReminderDocument>(JsonOptions), ValidDocument,
                legacyMigration: null, token, maximumFileBytes: null,
                rawJsonValidator: MailReplyWatchDocumentInput.Validate), token);
            if (observation is not null) observation.ReadbackTask = readback;
            publication.ReadbackTask = readback;
            var actual = await readback;
            if (actual is null || actual.SchemaVersion != CurrentSchemaVersion ||
                !actual.Reminders.SequenceEqual(submitted.Reminders) ||
                !MailReplyWatchInput.SequenceMatches(actual.ReplyWatches!, submitted.ReplyWatches!) ||
                actual.ReplyWatchLastVisitedId != submitted.ReplyWatchLastVisitedId ||
                !actual.ReplyWatchProgress!.SequenceEqual(submitted.ReplyWatchProgress!) ||
                !actual.PendingSentWatches!.SequenceEqual(submitted.PendingSentWatches!) ||
                actual.PendingSentLastVisitedOperationId != submitted.PendingSentLastVisitedOperationId ||
                !actual.TrackedSendIntents!.SequenceEqual(submitted.TrackedSendIntents!))
                throw new InvalidDataException("The reply-watch write returned without an exact document readback.");
            publication.ReadbackReturned = true;
            if (observation is not null) observation.ReadbackReturned = true;
        }
    }

    // ReadAsync validates current documents and normalizes supported legacy state.
    // Missing collections here are an invariant failure, never an empty history.
    private static IReadOnlyList<MailReplyWatch> RequireReplyWatchRecords(
        MailReminderDocument document) => document.ReplyWatches ??
        throw new InvalidDataException(
            "The normalized reply-watch document has no watch collection. Existing data was retained.");

    private static IReadOnlyList<MailReplyWatchProgress> RequireReplyWatchProgressRecords(
        MailReminderDocument document) => document.ReplyWatchProgress ??
        throw new InvalidDataException(
            "The normalized reply-watch document has no progress collection. Existing data was retained.");

    private static bool ValidDocument(MailReminderDocument value) => value.Reminders is not null &&
        (value.SchemaVersion is 1 or 2 or 3 && value.ReplyWatches is null &&
             value.ReplyWatchProgress is null && value.ReplyWatchLastVisitedId is null &&
             value.PendingSentWatches is null && value.PendingSentLastVisitedOperationId is null &&
             value.TrackedSendIntents is null ||
         value.SchemaVersion == 4 && value.ReplyWatchProgress is null &&
             value.ReplyWatchLastVisitedId is null && value.PendingSentWatches is null &&
             value.PendingSentLastVisitedOperationId is null && value.TrackedSendIntents is null &&
             ValidWatches(value.ReplyWatches) ||
         (value.SchemaVersion is 5 or 6 or 7 or 8 or CurrentSchemaVersion) &&
             (value.SchemaVersion == 5 ? value.PendingSentWatches is null &&
                 value.PendingSentLastVisitedOperationId is null :
                 MailReplyWatchPendingSentInput.ValidSet(value.PendingSentWatches) &&
                 (value.SchemaVersion != 6 || value.PendingSentWatches!.All(
                     pending => pending.State != MailReplyWatchPendingSentState.Stopped)) &&
                 ValidPendingSentCursor(value.PendingSentLastVisitedOperationId)) &&
             (value.SchemaVersion < 9 ? value.TrackedSendIntents is null :
                 TrackedSendIntentInput.ValidSet(value.TrackedSendIntents) &&
                 value.TrackedSendIntents!.All(tracked => value.PendingSentWatches!.All(legacy =>
                     legacy.OperationId != tracked.OperationId && legacy.WatchId != tracked.WatchId))) &&
             ValidWatches(value.ReplyWatches) &&
             value.ReplyWatchProgress is { Count: <= MailReplyWatchInput.MaximumWatches } progress &&
             value.ReplyWatchLastVisitedId is { } visited &&
             (visited.Length == 0 || MailReplyWatchInput.GuidN(visited)) &&
             progress.Select(item => item.WatchId).Distinct(StringComparer.Ordinal).Count() == progress.Count &&
             progress.All(item => (value.SchemaVersion >= 8 || item.PositiveAlertIntent is null) &&
                 value.ReplyWatches!.SingleOrDefault(watch => watch.Id == item.WatchId) is { } watch &&
                 MailReplyWatchProgressInput.Valid(item, watch)) &&
             FitsReplyWatchBudget(value.ReplyWatches!, progress, value.PendingSentWatches,
                 value.PendingSentLastVisitedOperationId, value.TrackedSendIntents));

    private static bool ValidPendingSentCursor(string? cursor) => cursor is null ||
        cursor.Length == 37 && cursor.StartsWith("send-", StringComparison.Ordinal) &&
        MailReplyWatchInput.GuidN(cursor[5..]);

    private static bool ValidWatches(IReadOnlyList<MailReplyWatch>? watches) =>
        watches is { Count: <= MailReplyWatchInput.MaximumWatches } && watches.All(MailReplyWatchInput.Valid) &&
        watches.Select(watch => watch.Id).Distinct(StringComparer.Ordinal).Count() == watches.Count && FitsReplyWatchBudget(watches);

    internal const int MaximumReplyWatchWireBytes = 24 * 1024 * 1024;
    // A conservative escaped-JSON budget BEFORE publication; raw admission uses
    // the same ceiling. No writer may create watches its next read would refuse.
    private static bool FitsReplyWatchBudget(IReadOnlyList<MailReplyWatch> watches,
        IReadOnlyList<MailReplyWatchProgress>? progress = null,
        IReadOnlyList<MailReplyWatchPendingSent>? pendingSent = null,
        string? pendingSentLastVisitedOperationId = null,
        IReadOnlyList<TrackedSendIntent>? trackedSendIntents = null)
    {
        if ((long)(pendingSent?.Count ?? 0) + (trackedSendIntents?.Count ?? 0) > TrackedSendIntentInput.MaximumRecords) return false;
        long charge = 2;
        long Text(string value) => checked(4L + 6L * System.Text.Encoding.UTF8.GetByteCount(value));
        long Claim(MailSourceLifetimeClaim claim) => Text(claim.AccountId) + Text(claim.AccountIncarnationId) +
            Text(claim.MessageId) + Text(claim.MessageLocalIncarnationToken);
        foreach (var watch in watches)
        {
            var source = watch.Source;
            charge = checked(charge + 16384 + Text(watch.Id) + Text(watch.Version) + Text(watch.AccountName) +
                Text(watch.Subject) + Claim(source.Claim) + Text(source.RawPointerWitness) + Text(source.RawSha256) +
                Text(source.InternetMessageId) + Text(source.SenderAddress));
            foreach (var address in source.To.Concat(source.Cc).Concat(source.Bcc)) charge = checked(charge + Text(address));
            if (watch.Reply is { } reply) charge = checked(charge + Claim(reply.Claim) + Text(reply.RawPointerWitness) +
                Text(reply.RawSha256) + Text(reply.InternetMessageId));
            if (charge > MaximumReplyWatchWireBytes) return false;
        }
        foreach (var item in progress ?? [])
        {
            charge = checked(charge + 8192 + Text(item.WatchId) + Text(item.WatchVersion) + Text(item.Revision));
            // The existing 8192-byte progress overhead covers the schema8
            // nullable member. Only a nonnull event adds a new value charge.
            if (item.PositiveAlertIntent is { } alert)
                charge = checked(charge + 256 + Text(alert.EventKey));
            if (item.PendingReply is { } pending)
                charge = checked(charge + Text(pending.ExpectedVersion) + Text(pending.ProposedVersion) +
                    Claim(pending.Reply.Claim) + Text(pending.Reply.RawPointerWitness) +
                    Text(pending.Reply.RawSha256) + Text(pending.Reply.InternetMessageId));
            if (charge > MaximumReplyWatchWireBytes) return false;
        }
        foreach (var pending in pendingSent ?? [])
        {
            var identity = pending.CreationIdentity;
            charge = checked(charge + 8192 + Text(pending.OperationId) + Text(pending.Version) +
                Text(pending.WatchId) + Text(identity.AccountId) + Text(identity.AccountIncarnationId) +
                Text(identity.PrimaryAddress));
            foreach (var optional in new[] { identity.PrincipalIssuer, identity.PrincipalSubject,
                identity.PrincipalTenantId, identity.ImapWriterGeneration, identity.ImapAuthorityDigest,
                pending.GmailResponseMessageId })
                if (optional is not null) charge = checked(charge + Text(optional));
            if (charge > MaximumReplyWatchWireBytes) return false;
        }
        foreach (var tracked in trackedSendIntents ?? [])
        {
            var identity = tracked.CreationIdentity;
            charge = checked(charge + 8192 + Text(tracked.OperationId) + Text(tracked.CorrelationId) +
                Text(tracked.CriticalRevision) + Text(tracked.WatchRevision) + Text(tracked.WatchId) +
                Text(tracked.RequestSha256) + Text(identity.AccountId) + Text(identity.AccountIncarnationId) +
                Text(identity.PrimaryAddress));
            foreach (var optional in new[] { identity.PrincipalIssuer, identity.PrincipalSubject,
                identity.PrincipalTenantId, tracked.GmailResponseMessageId,
                tracked.Graph?.CreateGeneration, tracked.Graph?.SendGeneration,
                tracked.Graph?.ImmutableId, tracked.Graph?.ClaimLeaseOwner })
                if (optional is not null) charge = checked(charge + Text(optional));
            if (charge > MaximumReplyWatchWireBytes) return false;
        }
        if (pendingSentLastVisitedOperationId is not null)
            charge = checked(charge + Text(pendingSentLastVisitedOperationId));
        return charge <= MaximumReplyWatchWireBytes;
    }

    private static async Task<bool> AdmitOriginalAsync(Func<Task<bool>> actualAdmission,
        MailReplyWatchMutationObservation observation)
    {
        var task = actualAdmission();
        observation.AdmissionTasks.Add(task);
        return await task;
    }

    public Task<IReadOnlyList<MailReplyWatch>> ListReplyWatchesAsync(CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
            (IReadOnlyList<MailReplyWatch>)(await document.ReadAsync(token)).ReplyWatches!.ToArray(), token), token);

    internal Task<MailReplyWatchWriteResult> AddReplyWatchAsync(MailReplyWatchSource source,
        string accountName, string subject, MailReplyWatchMode mode, DateTimeOffset? deadline,
        IMailSourceLifetimeVerificationService verifier, Func<Task<bool>> originalAdmission,
        MailReplyWatchMutationObservation observation, CancellationToken token) =>
        UnderReplyWatchMailRouteAsync(() => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => WithMailReminderDocumentAsync(async document =>
        {
            if (!MailReplyWatchInput.Source(source) || !await AdmitOriginalAsync(originalAdmission, observation)) return new MailReplyWatchWriteResult(false, null);
            var whole = await document.ReadAsync(token);
            if (!await AdmitOriginalAsync(originalAdmission, observation) || whole.ReplyWatches!.Count >= MailReplyWatchInput.MaximumWatches ||
                whole.ReplyWatches.Any(watch => watch.State == MailReplyWatchState.Waiting && watch.Source.Claim == source.Claim))
                return new(false, null);
            var verified = await verifier.VerifyMailSourceLifetimeAsync(source.Claim, token);
            if (!await AdmitOriginalAsync(originalAdmission, observation) || verified.Status != MailSourceLifetimeVerificationStatus.Verified) return new(false, null);
            var now = DateTimeOffset.UtcNow;
            var watch = new MailReplyWatch(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
                mode, MailReplyWatchState.Waiting, deadline?.ToUniversalTime(), now, now, accountName, subject, source, null);
            if (!MailReplyWatchInput.Valid(watch)) return new(false, null);
            var updated = whole.ReplyWatches.Append(watch).ToArray();
            if (!FitsReplyWatchBudget(updated)) return new(false, null);
            if (!await document.TryWriteWatchesAsync(updated, token))
                return new(false,null) { CapacityHeld=true };
            return new(true, watch);
        }, token, observation), token, observation.ProfileSettlement), token);

    internal Task<MailReplyWatchWriteResult> ChangeReplyWatchAsync(MailReplyWatch observed,
        MailReplyWatchState state, DateTimeOffset? deadline, MailReplyObservation? reply,
        IMailSourceLifetimeVerificationService? verifier, Func<Task<bool>> originalAdmission,
        MailReplyWatchMutationObservation observation, CancellationToken token) =>
        UnderReplyWatchMailRouteAsync(() => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => WithMailReminderDocumentAsync(async document =>
        {
            if (!MailReplyWatchInput.Valid(observed) || !await AdmitOriginalAsync(originalAdmission, observation)) return new MailReplyWatchWriteResult(false, null);
            var whole = await document.ReadAsync(token);
            var replyWatches = RequireReplyWatchRecords(whole);
            var matches = replyWatches.Where(watch => watch.Id == observed.Id && watch.Version == observed.Version).Take(2).ToArray();
            if (!await AdmitOriginalAsync(originalAdmission, observation) || matches.Length != 1 || matches[0].State != MailReplyWatchState.Waiting) return new(false, null);
            if (reply is not null)
            {
                if (verifier is null) return new(false, null);
                var sent = await verifier.VerifyMailSourceLifetimeAsync(observed.Source.Claim, token);
                var received = await verifier.VerifyMailSourceLifetimeAsync(reply.Claim, token);
                if (!await AdmitOriginalAsync(originalAdmission, observation) || sent.Status != MailSourceLifetimeVerificationStatus.Verified ||
                    received.Status != MailSourceLifetimeVerificationStatus.Verified) return new(false, null);
            }
            var changed = CreateChangedReplyWatch(matches[0],state,deadline,reply,
                Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow);
            if (!MailReplyWatchInput.Valid(changed)) return new(false, null);
            var updated = replyWatches.Select(watch => watch.Id == observed.Id ? changed : watch).ToArray();
            if (!FitsReplyWatchBudget(updated)) return new(false, null);
            if (!await document.TryWriteWatchesAsync(updated, token))
                return new(false,null) { CapacityHeld=true };
            return new(true, changed);
        }, token, observation), token, observation.ProfileSettlement), token);
}
