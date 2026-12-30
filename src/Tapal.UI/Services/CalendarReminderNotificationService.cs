using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record CalendarReminderNotificationDelivery(
    string Key,
    DateTimeOffset DeliveredAtUtc);

/// <summary>A durable claim, not evidence that the native notification was shown.</summary>
public sealed record CalendarReminderNotificationAttempt(
    string Key,
    string AttemptId,
    DateTimeOffset StartedAtUtc);

public sealed record CalendarReminderNotificationDocument(
    int SchemaVersion,
    IReadOnlyList<CalendarReminderNotificationDelivery> Deliveries,
    IReadOnlyList<CalendarReminderNotificationAttempt>? Attempts = null);

public sealed class CalendarReminderNotificationService
{
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore privateStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly string path;
    private const int MaximumDeliveries = 2_000;
    private const int MaximumAttempts = 2_000;
    private const int MaximumKeyCharacters = 65_600;
    // A normal full v2 journal is well below this. Oversized historical legacy
    // keys are held intact for review instead of allocating an unbounded file.
    private const int MaximumFileBytes = 16 * 1024 * 1024;

    public CalendarReminderNotificationService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "calendar-reminder-notifications.json");
        privateStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.calendar-reminder-notifications.key.v1",
            "tapal.calendar-reminder-notifications.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlySet<string>> ListDeliveredKeysAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListDeliveredKeysAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlySet<string>> ListDeliveredKeysAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        return (await LoadHistoryAsync(cancellationToken)).DeliveredKeys;
    }

    public Task<CalendarReminderDeliveryHistory> LoadHistoryAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadHistoryAsyncProfileDocumentCore2(cancellationToken), cancellationToken);

    private async Task<CalendarReminderDeliveryHistory> LoadHistoryAsyncProfileDocumentCore2(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                var document = await LoadDocumentAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return History(document);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally { mutationGate.Release(); }
    }

    /// <summary>
    /// Return a detached snapshot of retained claims without rewriting the journal.
    /// The document lease may create its adjacent lock file and parent directory.
    /// Claim age alone never authorizes clearing or retrying one:
    /// a native submission may have succeeded before its outcome became unknown.
    /// </summary>
    public Task<IReadOnlyList<CalendarReminderNotificationAttempt>> ListUnresolvedAttemptsAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListUnresolvedAttemptsAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CalendarReminderNotificationAttempt>> ListUnresolvedAttemptsAsyncProfileDocumentCore3(
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                var document = await LoadDocumentAsync(cancellationToken, skipLegacyMigration: true);
                cancellationToken.ThrowIfCancellationRequested();
                return Array.AsReadOnly((document?.Attempts ?? []).ToArray());
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally { mutationGate.Release(); }
    }

    /// <summary>
    /// Persist ownership before native submission. A null result means that retained
    /// delivery, legacy history, or another unresolved attempt holds this identity.
    /// An admitted claim is never timed out or silently retried after restart.
    /// </summary>
    public Task<string?> TryBeginDeliveryV2Async(
        CalendarReminderIdentity identity, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TryBeginDeliveryV2AsyncProfileDocumentCore4(identity, cancellationToken), cancellationToken);

    private async Task<string?> TryBeginDeliveryV2AsyncProfileDocumentCore4(
        CalendarReminderIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                var document = await LoadDocumentAsync(cancellationToken);
                if (History(document).GetState(identity) != CalendarReminderDeliveryState.New) return null;
                var attempts = document?.Attempts?.ToList() ?? [];
                var deliveries = document?.Deliveries ?? [];
                if (attempts.Count >= MaximumAttempts || deliveries.Count + attempts.Count >= MaximumDeliveries)
                    throw new InvalidDataException("Calendar delivery history is full; notifications are held for review.");
                var attemptId = Guid.NewGuid().ToString("N");
                attempts.Add(new(identity.Key, attemptId, DateTimeOffset.UtcNow));
                await WriteAsync(deliveries, attempts, cancellationToken);
                return attemptId;
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally { mutationGate.Release(); }
    }

    /// <summary>
    /// Accepted means native admission was acknowledged. Rejected is reserved for
    /// a definite pre-admission refusal. Indeterminate deliberately retains the
    /// claim: native absence cannot prove that no alert reached the user.
    /// </summary>
    public Task ResolveDeliveryV2Async(
        string key, string attemptId, NotificationScheduleOutcome outcome,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResolveDeliveryV2AsyncProfileDocumentCore5(key, attemptId, outcome, cancellationToken), cancellationToken);

    private async Task ResolveDeliveryV2AsyncProfileDocumentCore5(
        string key, string attemptId, NotificationScheduleOutcome outcome,
        CancellationToken cancellationToken)
    {
        if (!CalendarReminderIdentity.IsV2Key(key) || !Guid.TryParseExact(attemptId, "N", out _))
            throw new ArgumentException("The calendar delivery attempt identity is invalid.");
        if (outcome == NotificationScheduleOutcome.Indeterminate) return;
        if (outcome is not (NotificationScheduleOutcome.Accepted or NotificationScheduleOutcome.Rejected))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                var document = await LoadDocumentAsync(cancellationToken) ??
                    throw new InvalidDataException("The calendar delivery claim is missing; notification history is held.");
                var attempts = document.Attempts?.ToList() ?? [];
                if (attempts.Count(attempt => string.Equals(attempt.Key, key, StringComparison.Ordinal) &&
                    string.Equals(attempt.AttemptId, attemptId, StringComparison.Ordinal)) != 1)
                    throw new InvalidDataException("The calendar delivery claim changed; notification history is held.");
                attempts.RemoveAll(attempt => string.Equals(attempt.AttemptId, attemptId, StringComparison.Ordinal));
                var deliveries = document.Deliveries.ToList();
                if (outcome == NotificationScheduleOutcome.Accepted)
                {
                    if (deliveries.Count + attempts.Count >= MaximumDeliveries)
                        throw new InvalidDataException("Calendar delivery history is full; the claim remains held.");
                    deliveries.Add(new(key, DateTimeOffset.UtcNow));
                }
                await WriteAsync(deliveries, attempts, cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally { mutationGate.Release(); }
    }

    /// <summary>Compatibility entry point. New reminder producers should use the v2-only method.</summary>
    public Task MarkDeliveredAsync(
        IEnumerable<string> keys,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredAsyncProfileDocumentCore6(keys, cancellationToken), cancellationToken);

    private Task MarkDeliveredAsyncProfileDocumentCore6(
        IEnumerable<string> keys,
        CancellationToken cancellationToken) => MarkCapturedAsync(CaptureKeys(keys, false, cancellationToken), cancellationToken);

    /// <summary>Record only keys whose native delivery the caller has already acknowledged.</summary>
    public Task MarkDeliveredV2Async(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredV2AsyncProfileDocumentCore7(keys, cancellationToken), cancellationToken);

    private Task MarkDeliveredV2AsyncProfileDocumentCore7(IReadOnlyList<string> keys, CancellationToken cancellationToken) =>
        MarkCapturedAsync(CaptureKeys(keys, true, cancellationToken), cancellationToken);

    private async Task MarkCapturedAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                var now = DateTimeOffset.UtcNow;
                var document = await LoadDocumentAsync(cancellationToken);
                var existing = (document?.Deliveries ?? [])
                    .GroupBy(delivery => delivery.Key, StringComparer.Ordinal)
                    .Select(group => group.OrderByDescending(delivery => delivery.DeliveredAtUtc).First())
                    .ToDictionary(delivery => delivery.Key, StringComparer.Ordinal);
                if (keys.Count == 0) return;

                foreach (var key in keys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (document?.Attempts?.Any(attempt => string.Equals(attempt.Key, key, StringComparison.Ordinal)) == true)
                        throw new InvalidDataException("An unresolved calendar delivery claim cannot be marked without its attempt identity.");
                    existing[key] = new CalendarReminderNotificationDelivery(key, now);
                }

                if (existing.Count + (document?.Attempts?.Count ?? 0) > MaximumDeliveries)
                    throw new InvalidDataException("Calendar delivery history is full; notifications are held for review.");

                await WriteAsync(
                    existing.Values.OrderByDescending(delivery => delivery.DeliveredAtUtc).ToArray(),
                    document?.Attempts ?? [],
                    cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<CalendarReminderNotificationDocument?> LoadDocumentAsync(
        CancellationToken cancellationToken, bool skipLegacyMigration = false)
    {
        // Do not treat an existing empty file or a directory as absent history.
        // The caller retains the cross-process document lease through any mutation.
        var existed = false;
        try
        {
            var attributes = File.GetAttributes(path);
            existed = true;
            if ((attributes & FileAttributes.Directory) != 0)
                throw new InvalidDataException("The reminder delivery history is not a file and was left unchanged.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        // The normal load encrypts valid legacy plaintext in place. Review must
        // validate that document without publishing a replacement journal.
        Func<CalendarReminderNotificationDocument, CancellationToken, Task>? legacyMigration = null;
        if (skipLegacyMigration) legacyMigration = static (_, _) => Task.CompletedTask;
        var document = await privateStore.LoadAsync<CalendarReminderNotificationDocument>(
            AppJsonSerializer.TypeInfo<CalendarReminderNotificationDocument>(JsonOptions),
            IsValidDocument,
            legacyMigration: legacyMigration,
            cancellationToken: cancellationToken,
            maximumFileBytes: MaximumFileBytes);
        if (existed && document is null)
            throw new InvalidDataException("The reminder delivery history is empty or changed during reading and was left unchanged.");
        return document;
    }

    private static CalendarReminderDeliveryHistory History(CalendarReminderNotificationDocument? document) =>
        new(document?.Deliveries.Select(delivery => delivery.Key) ?? [],
            document?.Attempts?.Select(attempt => attempt.Key));

    private async Task WriteAsync(
        IReadOnlyList<CalendarReminderNotificationDelivery> deliveries,
        IReadOnlyList<CalendarReminderNotificationAttempt> attempts,
        CancellationToken cancellationToken)
    {
        var document = new CalendarReminderNotificationDocument(CurrentSchemaVersion, deliveries, attempts);
        await privateStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<CalendarReminderNotificationDocument>(JsonOptions),
            cancellationToken,
            maximumFileBytes: MaximumFileBytes);
    }

    private static bool IsValidDocument(CalendarReminderNotificationDocument document) =>
        (document.SchemaVersion is 1 or CurrentSchemaVersion) &&
        document.Deliveries is not null &&
        document.Deliveries.Count <= MaximumDeliveries &&
        document.Deliveries.All(delivery => delivery is not null && IsValidKey(delivery.Key)) &&
        (document.SchemaVersion != 1 || document.Attempts is null or { Count: 0 }) &&
        (document.SchemaVersion != CurrentSchemaVersion || document.Attempts is not null) &&
        (document.Attempts?.Count ?? 0) <= MaximumAttempts &&
        document.Deliveries.Count + (document.Attempts?.Count ?? 0) <= MaximumDeliveries &&
        (document.Attempts?.All(attempt => attempt is not null &&
            CalendarReminderIdentity.IsV2Key(attempt.Key) &&
            Guid.TryParseExact(attempt.AttemptId, "N", out _) &&
            attempt.StartedAtUtc != default) ?? true) &&
        (document.Attempts?.Select(attempt => attempt.Key).Distinct(StringComparer.Ordinal).Count() ?? 0) ==
            (document.Attempts?.Count ?? 0) &&
        (document.Attempts?.Select(attempt => attempt.AttemptId).Distinct(StringComparer.Ordinal).Count() ?? 0) ==
            (document.Attempts?.Count ?? 0) &&
        !document.Deliveries.Select(delivery => delivery.Key).Intersect(
            document.Attempts?.Select(attempt => attempt.Key) ?? [], StringComparer.Ordinal).Any();

    private static bool IsValidKey(string? key) => key is not null && key.Length <= MaximumKeyCharacters &&
        !string.IsNullOrWhiteSpace(key);

    private static IReadOnlyList<string> CaptureKeys(IEnumerable<string> keys, bool requireV2, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var captured = new HashSet<string>(StringComparer.Ordinal);
        var examined = 0;
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            if (++examined > MaximumDeliveries)
                throw new ArgumentException("The reminder delivery batch exceeds its limit.", nameof(keys));
            // Preserve the old entry point's ignored-empty-key behavior, while
            // keeping new producer writes strict and bounding even ignored input.
            if (!requireV2 && (key is null || key.Length <= MaximumKeyCharacters && string.IsNullOrWhiteSpace(key))) continue;
            if (!IsValidKey(key) || requireV2 && !CalendarReminderIdentity.IsV2Key(key))
                throw new ArgumentException("The reminder delivery identity is invalid.", nameof(keys));
            captured.Add(key);
        }
        token.ThrowIfCancellationRequested();
        return Array.AsReadOnly(captured.ToArray());
    }
}
