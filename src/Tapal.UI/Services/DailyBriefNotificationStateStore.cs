using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record DailyBriefNotificationCandidate(
    string LocalDate,
    long UnreadCount,
    long PriorityUnreadCount,
    long OperationAttentionCount,
    int DueReminderCount);

public sealed record DailyBriefObservationResult(
    bool Persisted,
    bool BaselineCreated,
    DailyBriefNotificationCandidate? Pending);

public sealed record DailyBriefNotificationState(
    string LocalDate,
    long UnreadCount,
    long PriorityUnreadCount,
    long OperationAttentionCount,
    int DueReminderCount,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset UpdatedAtUtc);

public sealed record DailyBriefNotificationStateDocument(
    int SchemaVersion,
    bool IsInitialized,
    IReadOnlyList<DailyBriefNotificationState> States);

public sealed class DailyBriefNotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxStates = 31;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public DailyBriefNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "daily-brief-notifications.json");
    }

    public Task<DailyBriefObservationResult> ObserveAsync(
        DailyBriefNotificationCandidate candidate,
        bool suppressNewCandidate,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveAsyncProfileDocumentCore1(candidate, suppressNewCandidate, observedAtUtc, cancellationToken), cancellationToken);

    private async Task<DailyBriefObservationResult> ObserveAsyncProfileDocumentCore1(
        DailyBriefNotificationCandidate candidate,
        bool suppressNewCandidate,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!DateOnly.TryParseExact(candidate.LocalDate, "yyyy-MM-dd", out _))
        {
            throw new ArgumentException("Daily Brief date must use yyyy-MM-dd.", nameof(candidate));
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var document = await ReadCoreAsync(cancellationToken);
            var baseline = document?.IsInitialized != true || suppressNewCandidate;
            var states = (document?.States ?? [])
                .GroupBy(state => state.LocalDate, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var normalized = candidate with
            {
                UnreadCount = Math.Max(0, candidate.UnreadCount),
                PriorityUnreadCount = Math.Max(0, candidate.PriorityUnreadCount),
                OperationAttentionCount = Math.Max(0, candidate.OperationAttentionCount),
                DueReminderCount = Math.Max(0, candidate.DueReminderCount)
            };
            var hasAttention = normalized.UnreadCount > 0 ||
                               normalized.OperationAttentionCount > 0 ||
                               normalized.DueReminderCount > 0;
            var changed = document?.IsInitialized != true || states.Count > MaxStates;
            DailyBriefNotificationCandidate? pending = null;

            if (!states.TryGetValue(normalized.LocalDate, out var existing))
            {
                var shouldNotify = !baseline && hasAttention;
                states[normalized.LocalDate] = ToState(
                    normalized,
                    isPending: shouldNotify,
                    isDelivered: !shouldNotify,
                    observedAtUtc);
                changed = true;
                pending = shouldNotify ? normalized : null;
            }
            else if (baseline && existing.IsPending)
            {
                states[normalized.LocalDate] = ToState(
                    normalized,
                    isPending: false,
                    isDelivered: true,
                    observedAtUtc);
                changed = true;
            }
            else if (existing.IsPending)
            {
                var updated = ToState(
                    normalized,
                    isPending: hasAttention,
                    isDelivered: !hasAttention,
                    observedAtUtc);
                states[normalized.LocalDate] = updated;
                changed = updated != existing;
                pending = hasAttention ? normalized : null;
            }

            var retained = states.Values
                .OrderByDescending(state => state.LocalDate, StringComparer.Ordinal)
                .Take(MaxStates)
                .ToArray();
            var persisted = !changed || await TryWriteAsync(retained, cancellationToken);
            return new DailyBriefObservationResult(
                persisted,
                BaselineCreated: baseline,
                persisted ? pending : null);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<bool> MarkDeliveredAsync(
        DailyBriefNotificationCandidate delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredAsyncProfileDocumentCore2(delivered, deliveredAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> MarkDeliveredAsyncProfileDocumentCore2(
        DailyBriefNotificationCandidate delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var document = await ReadCoreAsync(cancellationToken);
            if (document?.IsInitialized != true)
            {
                return false;
            }

            var states = document.States
                .GroupBy(state => state.LocalDate, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            if (!states.TryGetValue(delivered.LocalDate, out var existing) || !existing.IsPending)
            {
                return false;
            }

            states[delivered.LocalDate] = existing with
            {
                IsPending = false,
                IsDelivered = true,
                UpdatedAtUtc = deliveredAtUtc.ToUniversalTime()
            };
            return await TryWriteAsync(
                states.Values
                    .OrderByDescending(state => state.LocalDate, StringComparer.Ordinal)
                    .Take(MaxStates)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<IReadOnlyList<DailyBriefNotificationState>> ListAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DailyBriefNotificationState>> ListAsyncProfileDocumentCore3(
        CancellationToken cancellationToken) =>
        (await ReadCoreAsync(cancellationToken))?.States ?? [];

    private async Task<DailyBriefNotificationStateDocument?> ReadCoreAsync(
        CancellationToken cancellationToken)
    {
        var text = await NotificationStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        if (text is null) return null;
        try
        {
            var document = AppJsonSerializer.Deserialize<DailyBriefNotificationStateDocument>(text, JsonOptions);
            if (document is null || document.SchemaVersion != CurrentSchemaVersion || !document.IsInitialized ||
                document.States is null || document.States.Any(state => state is null ||
                    !DateOnly.TryParseExact(state.LocalDate, "yyyy-MM-dd", out _)))
                throw NotificationStateFileReader.Unavailable();
            return document;
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            throw NotificationStateFileReader.Unavailable();
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<DailyBriefNotificationState> states,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new DailyBriefNotificationStateDocument(
                CurrentSchemaVersion,
                IsInitialized: true,
                states);
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
                cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static DailyBriefNotificationState ToState(
        DailyBriefNotificationCandidate candidate,
        bool isPending,
        bool isDelivered,
        DateTimeOffset observedAtUtc) =>
        new(
            candidate.LocalDate,
            candidate.UnreadCount,
            candidate.PriorityUnreadCount,
            candidate.OperationAttentionCount,
            candidate.DueReminderCount,
            isPending,
            isDelivered,
            observedAtUtc.ToUniversalTime());
}
