using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record AccountHealthNotificationCandidate(
    string AccountId,
    SyncHealthState State);

public sealed record AccountHealthObservationResult(
    bool Persisted,
    IReadOnlyList<AccountHealthNotificationCandidate> Pending);

public sealed record AccountHealthNotificationState(
    string AccountFingerprint,
    SyncHealthState LastObservedState,
    SyncHealthState? PendingState,
    SyncHealthState? DeliveredState,
    DateTimeOffset UpdatedAtUtc);

public sealed record AccountHealthNotificationStateDocument(
    int SchemaVersion,
    IReadOnlyList<AccountHealthNotificationState> States);

public sealed class AccountHealthNotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxAccounts = 256;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public AccountHealthNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "account-health-notifications.json");
    }

    public async Task<AccountHealthObservationResult> ObserveAsync(
        IReadOnlyDictionary<string, SyncHealth> accountHealth,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountHealth);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = (await ListCoreAsync(cancellationToken))
                .GroupBy(state => state.AccountFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var pending = new List<AccountHealthNotificationCandidate>();
            var changed = states.Count > MaxAccounts;
            foreach (var (accountId, health) in accountHealth)
            {
                if (string.IsNullOrWhiteSpace(accountId))
                {
                    continue;
                }

                var fingerprint = Fingerprint(accountId);
                states.TryGetValue(fingerprint, out var existing);
                var deliveredState = existing?.DeliveredState;
                SyncHealthState? pendingState;
                if (IsActionable(health.State))
                {
                    pendingState = existing?.PendingState == health.State || deliveredState != health.State
                        ? health.State
                        : null;
                }
                else
                {
                    pendingState = null;
                    if (IsRecovered(health.State))
                    {
                        deliveredState = null;
                    }
                }

                var stateChanged = existing is null ||
                                   existing.LastObservedState != health.State ||
                                   existing.PendingState != pendingState ||
                                   existing.DeliveredState != deliveredState;
                changed |= stateChanged;
                states[fingerprint] = new AccountHealthNotificationState(
                    fingerprint,
                    health.State,
                    pendingState,
                    deliveredState,
                    stateChanged
                        ? observedAtUtc.ToUniversalTime()
                        : existing!.UpdatedAtUtc);
                if (pendingState is not null)
                {
                    pending.Add(new AccountHealthNotificationCandidate(accountId, health.State));
                }
            }

            var retainedStates = states.Values
                .OrderByDescending(state => state.UpdatedAtUtc)
                .ThenBy(state => state.AccountFingerprint, StringComparer.Ordinal)
                .Take(MaxAccounts)
                .ToArray();
            var retainedFingerprints = retainedStates
                .Select(state => state.AccountFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var persisted = !changed || await TryWriteAsync(retainedStates, cancellationToken);
            return new AccountHealthObservationResult(
                persisted,
                persisted
                    ? pending
                        .Where(candidate => retainedFingerprints.Contains(Fingerprint(candidate.AccountId)))
                        .ToArray()
                    : []);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<AccountHealthNotificationCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
    {
        if (delivered.Count == 0)
        {
            return true;
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = (await ListCoreAsync(cancellationToken))
                .GroupBy(state => state.AccountFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var matched = 0;
            foreach (var candidate in delivered)
            {
                var fingerprint = Fingerprint(candidate.AccountId);
                if (states.TryGetValue(fingerprint, out var existing) &&
                    existing.PendingState == candidate.State)
                {
                    matched++;
                    states[fingerprint] = existing with
                    {
                        PendingState = null,
                        DeliveredState = candidate.State,
                        UpdatedAtUtc = deliveredAtUtc.ToUniversalTime()
                    };
                }
            }

            if (matched != delivered.Count)
            {
                return false;
            }

            return await TryWriteAsync(
                states.Values
                    .OrderByDescending(state => state.UpdatedAtUtc)
                    .ThenBy(state => state.AccountFingerprint, StringComparer.Ordinal)
                    .Take(MaxAccounts)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<AccountHealthNotificationState>> ListAsync(
        CancellationToken cancellationToken) =>
        (await ListCoreAsync(cancellationToken))
            .OrderByDescending(state => state.UpdatedAtUtc)
            .ToArray();

    public static bool IsActionable(SyncHealthState state) =>
        state is SyncHealthState.AuthExpired or
            SyncHealthState.Faulted or
            SyncHealthState.ManualActionRequired or
            SyncHealthState.NeedsAppPassword or
            SyncHealthState.ServerRejected;

    private static bool IsRecovered(SyncHealthState state) =>
        state is SyncHealthState.Ready or SyncHealthState.Connected;

    private async Task<IReadOnlyList<AccountHealthNotificationState>> ListCoreAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            var document = AppJsonSerializer.Deserialize<AccountHealthNotificationStateDocument>(text, JsonOptions);
            return document?.SchemaVersion == CurrentSchemaVersion
                ? document.States
                : [];
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return [];
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<AccountHealthNotificationState> states,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new AccountHealthNotificationStateDocument(CurrentSchemaVersion, states);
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

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
