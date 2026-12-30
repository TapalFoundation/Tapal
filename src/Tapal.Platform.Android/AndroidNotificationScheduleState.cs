using System.Text.Json;
using Android.App;
using Android.Content;
using Tapal.Platform;

namespace Tapal.Platform.Android;

internal static partial class AndroidNotificationInfrastructure
{
    private const string GenerationRegistryKey = "scheduled-generations-v2";
    private const int MaximumScheduledIdentifiers = 256;
    private const int MaximumKnownGenerations = 8;
    private static readonly SemaphoreSlim ScheduleGate = new(1, 1);
    // A durable owner alone does not prove that this process restored an OS alarm.
    // This cache is deliberately rebuilt by each process's schedule/restore pass.
    private static readonly Dictionary<string, string> installedGenerations = new(StringComparer.Ordinal);
    // Commit(false)/throw may have changed SharedPreferences' process cache. No
    // receiver or writer may trust it again before a real process restart.
    private static bool registryCommitUncertain;

    private sealed class ScheduleRegistry
    {
        public int Version { get; set; } = 2;
        public Dictionary<string, ScheduleEntry> Entries { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class ScheduleEntry
    {
        public string? ActiveGeneration { get; set; }
        public long ActiveDueAtMilliseconds { get; set; }
        public bool LegacyRetired { get; set; }
        public string? LastPublishedGeneration { get; set; }
        public List<string> KnownGenerations { get; set; } = [];
    }

    internal static async Task<NotificationDeliveryResult> ScheduleManagedAsync(
        Context context,
        string identifier,
        ScheduledNotificationRequest request,
        NotificationAuthorizationStatus authorization,
        CancellationToken cancellationToken)
    {
        await ScheduleGate.WaitAsync(cancellationToken);
        try
        {
            if (registryCommitUncertain)
                return Uncertain(authorization, "Android's reminder registry needs a process restart.",
                    request.AttemptId);

            if (request.AttemptId is not null &&
                (!IsSafeGeneration(request.AttemptId) ||
                 !NativeNotificationContract.IsSafeScheduledIdentifier(identifier) ||
                 !string.Equals(request.Notification.ActionId, identifier, StringComparison.Ordinal)))
                return NotificationDeliveryResult.NotDelivered(authorization,
                    "The scheduled notification attempt or identifier is invalid.");

            var registry = ReadRegistry(context);
            // The v1 identifier set is part of the native-owner inventory. A
            // damaged set must stop admission before another OS alarm exists.
            _ = ReadLegacyIdentifiers(context);
            if (!registry.Entries.TryGetValue(identifier, out var entry))
            {
                if (registry.Entries.Count >= MaximumScheduledIdentifiers)
                    return NotificationDeliveryResult.NotDelivered(authorization,
                        "Android's bounded reminder registry is full.");
                entry = new ScheduleEntry();
                registry.Entries.Add(identifier, entry);
            }

            using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
            if (!await CleanupRetiredAsync(context, identifier, entry, secrets))
                return Uncertain(authorization, "Android could not inspect an earlier reminder generation.",
                    request.AttemptId);
            var generation = request.AttemptId ?? Guid.NewGuid().ToString("N");
            if (entry.KnownGenerations.Contains(generation, StringComparer.Ordinal) ||
                string.Equals(entry.LastPublishedGeneration, generation, StringComparison.Ordinal))
                return Uncertain(authorization,
                    "Android already knows this reminder attempt; it cannot be resubmitted.", generation);
            if (entry.KnownGenerations.Count >= MaximumKnownGenerations)
                return NotificationDeliveryResult.NotDelivered(authorization,
                    "Android's bounded reminder generations need recovery before scheduling again.");

            string encoded;
            try { encoded = NativeNotificationContract.EncodeScheduledRecord(request); }
            catch (ArgumentException)
            {
                return NotificationDeliveryResult.NotDelivered(authorization,
                    "The reminder payload is invalid or too large.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            entry.KnownGenerations.Add(generation);
            if (!TryCommitRegistry(context, registry))
                return Uncertain(authorization, "Android could not confirm a staged reminder.", generation);

            try
            {
                await secrets.SaveAsync(
                    ScheduledSecretName(identifier, generation),
                    encoded,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The staged generation is inert. No alarm has been created.
                throw;
            }
            catch
            {
                return Uncertain(authorization, "Android could not confirm the encrypted reminder payload.", generation);
            }

            // Cancellation is deliberately no longer observed after entering the
            // OS/registry publication boundary. Resolve to a typed result instead.
            try
            {
                if (!ScheduleAlarm(context, identifier, generation, request))
                    return NotificationDeliveryResult.NotDelivered(authorization,
                        "Android did not provide its reminder scheduler.");
            }
            catch
            {
                // Even if Android installed the alarm before throwing, this
                // generation is staged and its receiver will reject it.
                return NotificationDeliveryResult.NotDelivered(authorization,
                    "Android could not confirm the new alarm; the staged generation is inactive.");
            }

            var previous = entry.ActiveGeneration;
            entry.ActiveGeneration = generation;
            entry.ActiveDueAtMilliseconds = request.DeliverAtUtc.ToUnixTimeMilliseconds();
            entry.LegacyRetired = true;
            if (!TryCommitRegistry(context, registry))
                return Uncertain(authorization, "Android could not confirm reminder activation.", generation);
            installedGenerations[identifier] = generation;

            // Once activation is durable, cleanup cannot revoke acceptance.
            if (previous is not null)
                await CleanupRetiredBestEffortAsync(context, identifier, entry, secrets, registry);
            try { await DeactivateLegacyIdentifierAsync(context, identifier, secrets); }
            catch { /* The v2 active record fences the legacy receiver. */ }
            if (registryCommitUncertain)
                return Uncertain(authorization,
                    "Android accepted the generation but later cleanup became uncertain.", generation);
            return NotificationDeliveryResult.Scheduled(authorization, generation);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return Uncertain(authorization, "Android could not inspect the reminder registry.",
                request.AttemptId);
        }
        finally { ScheduleGate.Release(); }
    }

    internal static async Task<NotificationDeliveryResult> CancelManagedAsync(
        Context context,
        string identifierPrefix,
        NotificationAuthorizationStatus authorization,
        CancellationToken cancellationToken)
    {
        await ScheduleGate.WaitAsync(cancellationToken);
        try
        {
            if (registryCommitUncertain)
                return Uncertain(authorization, "Android's reminder registry needs a process restart.");
            var registry = ReadRegistry(context);
            var matching = registry.Entries
                .Where(pair => pair.Key.StartsWith(identifierPrefix, StringComparison.Ordinal))
                .ToArray();
            var legacy = ReadLegacyIdentifiers(context)
                .Where(identifier => identifier.StartsWith(identifierPrefix, StringComparison.Ordinal))
                .ToArray();
            cancellationToken.ThrowIfCancellationRequested();

            // A due one-shot alarm may have been consumed while notification
            // permission was unavailable. Neither its active registry owner nor
            // the caller's native-owned due snapshot proves publication. Do not
            // retire any owner in this prefix until that due attempt settles.
            var nowMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (matching.Any(pair => pair.Value.ActiveGeneration is not null &&
                pair.Value.ActiveDueAtMilliseconds <= nowMilliseconds))
                return Uncertain(authorization,
                    "A due Android reminder still has unresolved native ownership.");

            using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
            foreach (var identifier in legacy)
            {
                var encoded = await secrets.ReadAsync(ScheduledSecretName(identifier), cancellationToken);
                if (!NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var request) ||
                    request is null ||
                    !string.Equals(request.Notification.ActionId, identifier, StringComparison.Ordinal) ||
                    request.DeliverAtUtc.ToUnixTimeMilliseconds() <= nowMilliseconds)
                    return Uncertain(authorization,
                        "A due or unreadable legacy Android reminder still has unresolved native ownership.");
            }

            // Invalidate every receiver before touching Android's alarm service.
            foreach (var pair in matching)
            {
                pair.Value.ActiveGeneration = null;
                pair.Value.ActiveDueAtMilliseconds = 0;
            }
            if (matching.Length > 0 && !TryCommitRegistry(context, registry))
                return Uncertain(authorization, "Android could not confirm reminder deactivation.");
            foreach (var pair in matching)
                installedGenerations.Remove(pair.Key);
            if (legacy.Length > 0 && !TryCommitLegacyRemoval(context, legacy))
                return Uncertain(authorization, "Android could not confirm legacy reminder deactivation.");

            var cleaned = true;
            foreach (var pair in matching)
            {
                if (!await CleanupRetiredAsync(context, pair.Key, pair.Value, secrets))
                    cleaned = false;
                if (pair.Value.KnownGenerations.Count == 0)
                    registry.Entries.Remove(pair.Key);
            }
            foreach (var identifier in legacy)
            {
                if (!CancelLegacyAlarm(context, identifier)) cleaned = false;
                try { await secrets.DeleteAsync(ScheduledSecretName(identifier), CancellationToken.None); }
                catch { cleaned = false; }
            }
            if (matching.Length > 0 && !TryCommitRegistry(context, registry)) cleaned = false;
            return cleaned
                ? NotificationDeliveryResult.Delivered(authorization)
                : Uncertain(authorization,
                    "Reminder ownership was deactivated, but Android could not confirm native cleanup.");
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return Uncertain(authorization, "Android could not confirm reminder cancellation.");
        }
        finally { ScheduleGate.Release(); }
    }

    internal static async Task<NotificationScheduleStatus> ProbeManagedAsync(
        Context context,
        string identifier,
        string? generation,
        CancellationToken cancellationToken)
    {
        await ScheduleGate.WaitAsync(cancellationToken);
        try
        {
            if (registryCommitUncertain)
                return new(NotificationScheduleOutcome.Indeterminate, identifier, generation);
            var registry = ReadRegistry(context);
            if (!registry.Entries.TryGetValue(identifier, out var entry))
                // A missing registry entry does not prove that this exact attempt
                // was rejected before Android admitted it. It may have delivered,
                // been removed by another process, or predate this registry.
                return new(NotificationScheduleOutcome.Indeterminate, identifier, generation);

            if (entry.LastPublishedGeneration is not null &&
                generation is not null && string.Equals(
                    generation, entry.LastPublishedGeneration, StringComparison.Ordinal))
                return new(NotificationScheduleOutcome.Completed,
                    identifier, entry.LastPublishedGeneration);
            if (entry.ActiveGeneration is null ||
                (generation is not null && !string.Equals(
                    generation, entry.ActiveGeneration, StringComparison.Ordinal)))
                return generation is null && entry.LastPublishedGeneration is not null
                    ? new(NotificationScheduleOutcome.Completed,
                        identifier, entry.LastPublishedGeneration)
                    // A different/currently inactive generation is not terminal
                    // evidence about the requested attempt across processes.
                    : new(NotificationScheduleOutcome.Indeterminate, identifier, generation);

            using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
            var request = await ReadActiveRequestAsync(secrets, identifier, entry, cancellationToken);
            if (request is null)
                return new(NotificationScheduleOutcome.Indeterminate, identifier, entry.ActiveGeneration);
            return installedGenerations.TryGetValue(identifier, out var installed) &&
                   string.Equals(installed, entry.ActiveGeneration, StringComparison.Ordinal)
                ? new(NotificationScheduleOutcome.Accepted, identifier, entry.ActiveGeneration)
                : new(NotificationScheduleOutcome.Indeterminate, identifier, entry.ActiveGeneration);
        }
        catch
        {
            return new(NotificationScheduleOutcome.Indeterminate, identifier, generation);
        }
        finally { ScheduleGate.Release(); }
    }

    internal static async Task PublishScheduledAsync(Context context, Intent intent)
    {
        await ScheduleGate.WaitAsync();
        try
        {
            if (registryCommitUncertain) return;
            var registry = ReadRegistry(context);
            if (!TryReadScheduledNotification(intent, out var identifier, out var generation))
            {
                await PublishLegacyIfOwnedAsync(context, intent, registry);
                return;
            }
            if (!registry.Entries.TryGetValue(identifier, out var entry) ||
                !string.Equals(entry.ActiveGeneration, generation, StringComparison.Ordinal))
                return;
            // This one-shot alarm was consumed. Only a successful rearm below can
            // establish current-process OS acceptance again.
            installedGenerations.Remove(identifier);

            using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
            var request = await ReadActiveRequestAsync(secrets, identifier, entry, CancellationToken.None);
            if (request is null) return;
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < entry.ActiveDueAtMilliseconds)
            {
                try
                {
                    if (ScheduleAlarm(context, identifier, generation, request))
                        installedGenerations[identifier] = generation;
                }
                catch { /* The committed owner remains available for restore. */ }
                return;
            }
            if (!Publish(context, request.Notification)) return;
            // Remove only the generation just published while holding the same
            // gate as replacements and cancellation. A failed Commit poisons the
            // process; reboot reconciliation decides the durable owner.
            entry.ActiveGeneration = null;
            entry.ActiveDueAtMilliseconds = 0;
            entry.LastPublishedGeneration = generation;
            if (TryCommitRegistry(context, registry))
                await CleanupRetiredBestEffortAsync(context, identifier, entry, secrets, registry);
        }
        finally { ScheduleGate.Release(); }
    }

    internal static async Task RestoreScheduledNotificationsAsync(
        Context context, CancellationToken cancellationToken)
    {
        await ScheduleGate.WaitAsync(cancellationToken);
        try
        {
            if (registryCommitUncertain) return;
            var registry = ReadRegistry(context);
            var legacyIdentifiers = ReadLegacyIdentifiers(context);
            using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
            foreach (var pair in registry.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await CleanupRetiredBestEffortAsync(context, pair.Key, pair.Value, secrets, registry);
                if (registryCommitUncertain) return;
                if (pair.Value.ActiveGeneration is null) continue;
                ScheduledNotificationRequest? request;
                try
                {
                    request = await ReadActiveRequestAsync(
                        secrets, pair.Key, pair.Value, cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch { continue; /* Retain committed ownership for a later retry. */ }
                if (request is null) continue;
                try
                {
                    if (ScheduleAlarm(context, pair.Key, pair.Value.ActiveGeneration, request))
                        installedGenerations[pair.Key] = pair.Value.ActiveGeneration;
                    else
                        installedGenerations.Remove(pair.Key);
                }
                catch
                {
                    installedGenerations.Remove(pair.Key);
                    // Retain committed ownership for a later retry.
                }
            }
            foreach (var identifier in legacyIdentifiers)
            {
                if (registry.Entries.TryGetValue(identifier, out var newer) &&
                    newer.LegacyRetired) continue;
                try
                {
                    var encoded = await secrets.ReadAsync(
                        ScheduledSecretName(identifier), cancellationToken);
                    if (NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var request) &&
                        request is not null &&
                        string.Equals(request.Notification.ActionId, identifier, StringComparison.Ordinal))
                        ScheduleLegacyAlarm(context, identifier, request);
                }
                catch { /* Legacy ownership is retained for later recovery. */ }
            }
        }
        finally { ScheduleGate.Release(); }
    }

    internal static async Task RecoverDueScheduledNotificationsAsync(
        Context context, CancellationToken cancellationToken)
    {
        await ScheduleGate.WaitAsync(cancellationToken);
        try
        {
            if (registryCommitUncertain || !CanPostNotifications(context)) return;
            var registry = ReadRegistry(context);
            var legacyIdentifiers = ReadLegacyIdentifiers(context);
            var nowMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
            foreach (var pair in registry.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var generation = pair.Value.ActiveGeneration;
                if (generation is null || pair.Value.ActiveDueAtMilliseconds > nowMilliseconds ||
                    (installedGenerations.TryGetValue(pair.Key, out var installed) &&
                     string.Equals(installed, generation, StringComparison.Ordinal))) continue;
                ScheduledNotificationRequest? request;
                try { request = await ReadActiveRequestAsync(
                    secrets, pair.Key, pair.Value, cancellationToken); }
                catch (OperationCanceledException) { throw; }
                catch { continue; /* Preserve the owner for a later recovery pass. */ }
                if (request is null) continue;
                try
                {
                    if (ScheduleAlarm(context, pair.Key, generation, request))
                        installedGenerations[pair.Key] = generation;
                }
                catch { /* Preserve the owner for a later recovery pass. */ }
            }

            foreach (var identifier in legacyIdentifiers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (registry.Entries.TryGetValue(identifier, out var newer) &&
                    newer.LegacyRetired) continue;
                try
                {
                    var encoded = await secrets.ReadAsync(
                        ScheduledSecretName(identifier), cancellationToken);
                    if (NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var request) &&
                        request is not null &&
                        string.Equals(request.Notification.ActionId, identifier, StringComparison.Ordinal) &&
                        request.DeliverAtUtc.ToUnixTimeMilliseconds() <= nowMilliseconds)
                        ScheduleLegacyAlarm(context, identifier, request);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* Preserve legacy ownership for a later recovery pass. */ }
            }
        }
        finally { ScheduleGate.Release(); }
    }

    private static async Task<ScheduledNotificationRequest?> ReadActiveRequestAsync(
        AndroidKeyStoreSecretStore secrets, string identifier, ScheduleEntry entry,
        CancellationToken cancellationToken)
    {
        if (entry.ActiveGeneration is null) return null;
        var encoded = await secrets.ReadAsync(
            ScheduledSecretName(identifier, entry.ActiveGeneration), cancellationToken);
        return NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var request) &&
            request is not null &&
            string.Equals(request.Notification.ActionId, identifier, StringComparison.Ordinal) &&
            (request.AttemptId is null ||
             string.Equals(request.AttemptId, entry.ActiveGeneration, StringComparison.Ordinal)) &&
            request.DeliverAtUtc.ToUnixTimeMilliseconds() == entry.ActiveDueAtMilliseconds
            ? request : null;
    }

    private static async Task<bool> CleanupRetiredAsync(
        Context context, string identifier, ScheduleEntry entry, AndroidKeyStoreSecretStore secrets)
    {
        foreach (var generation in entry.KnownGenerations.ToArray())
        {
            if (string.Equals(generation, entry.ActiveGeneration, StringComparison.Ordinal)) continue;
            if (!CancelAlarm(context, identifier, generation)) return false;
            try { await secrets.DeleteAsync(ScheduledSecretName(identifier, generation), CancellationToken.None); }
            catch { return false; }
            entry.KnownGenerations.Remove(generation);
        }
        return true;
    }

    private static async Task CleanupRetiredBestEffortAsync(
        Context context, string identifier, ScheduleEntry entry,
        AndroidKeyStoreSecretStore secrets, ScheduleRegistry registry)
    {
        try
        {
            var before = entry.KnownGenerations.Count;
            if (await CleanupRetiredAsync(context, identifier, entry, secrets) &&
                entry.KnownGenerations.Count != before)
                TryCommitRegistry(context, registry);
        }
        catch { /* Retired generations remain inert and are retried on restore. */ }
    }

    private static bool CancelAlarm(Context context, string identifier, string generation)
    {
        var manager = context.GetSystemService(Context.AlarmService) as AlarmManager;
        if (manager is null) return false;
        using var pending = CreateScheduledPendingIntent(context, identifier, generation,
            PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);
        if (pending is null) return true;
        manager.Cancel(pending);
        pending.Cancel();
        return true;
    }

    private static ScheduleRegistry ReadRegistry(Context context)
    {
        var serialized = Preferences(context).GetString(GenerationRegistryKey, null);
        if (serialized is null) return new ScheduleRegistry();
        if (serialized.Length > 1_048_576)
            throw new InvalidOperationException("Android's reminder registry exceeds its bound.");
        var registry = JsonSerializer.Deserialize<ScheduleRegistry>(serialized) ??
            throw new InvalidOperationException("Android's reminder registry is unreadable.");
        if (registry.Version != 2 || registry.Entries is null ||
            registry.Entries.Count > MaximumScheduledIdentifiers ||
            registry.Entries.Any(pair => !IsSafeIdentifier(pair.Key) ||
                pair.Value is null || pair.Value.KnownGenerations is null ||
                pair.Value.KnownGenerations.Count > MaximumKnownGenerations ||
                pair.Value.KnownGenerations.Any(value => value is null || !IsSafeGeneration(value)) ||
                (pair.Value.ActiveGeneration is not null &&
                 (!IsSafeGeneration(pair.Value.ActiveGeneration) ||
                  !pair.Value.KnownGenerations.Contains(pair.Value.ActiveGeneration, StringComparer.Ordinal))) ||
                (pair.Value.LastPublishedGeneration is not null &&
                 !IsSafeGeneration(pair.Value.LastPublishedGeneration))))
            throw new InvalidOperationException("Android's reminder registry is damaged.");
        return registry;
    }

    private static bool TryCommitRegistry(Context context, ScheduleRegistry registry)
    {
        try
        {
            using var editor = Preferences(context).Edit() ??
                throw new InvalidOperationException("Android could not edit its reminder registry.");
            editor.PutString(GenerationRegistryKey, JsonSerializer.Serialize(registry));
            if (editor.Commit()) return true;
        }
        catch { /* A throwing Commit can still alter the in-process cache. */ }
        registryCommitUncertain = true;
        return false;
    }

    private static ISharedPreferences Preferences(Context context)
    {
        // ScheduleGate and SharedPreferences are process-local. All scheduled
        // owner reads and mutations, including receiver recovery and legacy
        // migration, must use the same primary-process authority.
        var application = global::Android.App.Application.Context;
        if (application is null || context.IsDeviceProtectedStorage ||
            application.IsDeviceProtectedStorage ||
            context.ApplicationInfo?.Uid != global::Android.OS.Process.MyUid() ||
            application.ApplicationInfo?.Uid != global::Android.OS.Process.MyUid() ||
            string.IsNullOrEmpty(context.PackageName) ||
            !string.Equals(context.PackageName, application.PackageName,
                StringComparison.Ordinal) ||
            !string.Equals(global::Android.App.Application.ProcessName,
                context.PackageName, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Android's reminder registry requires the primary credential-protected process.");

        return context.GetSharedPreferences(PreferencesName, FileCreationMode.Private) ??
            throw new InvalidOperationException("Android could not open its reminder registry.");
    }

    private static string ScheduledSecretName(string identifier, string generation) =>
        $"{ScheduledSecretPrefix}{identifier}:{generation}";

    private static string ScheduledSecretName(string identifier) =>
        $"{ScheduledSecretPrefix}{identifier}";

    private static bool IsSafeGeneration(string value) =>
        value.Length == 32 && value.All(character =>
            char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    private static bool IsSafeIdentifier(string value) =>
        value.Length is > 0 and <= NativeNotificationContract.MaximumIdentifierLength &&
        value.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '_' or '-');

    private static NotificationDeliveryResult Uncertain(
        NotificationAuthorizationStatus authorization, string detail, string? generation = null) =>
        NotificationDeliveryResult.Indeterminate(authorization, detail, generation);

    // Version-one installs are read through their encrypted payload and durable
    // identifier registry. The copied title/body/route in old intents are ignored.
    private static HashSet<string> ReadLegacyIdentifiers(Context context)
    {
        var serialized = Preferences(context).GetString(ScheduledIdentifiersKey, string.Empty) ?? string.Empty;
        if (serialized.Length > 65_536)
            throw new InvalidOperationException("Android's legacy reminder registry exceeds its bound.");
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        if (serialized.Length == 0) return identifiers;
        var lines = serialized.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            // A single terminal newline can be produced by older writers. An
            // empty or invalid interior row may hide a native alarm owner.
            if (index == lines.Length - 1 && lines[index].Length == 0) continue;
            var identifier = lines[index].Trim();
            if (!IsSafeIdentifier(identifier))
                throw new InvalidOperationException("Android's legacy reminder registry is damaged.");
            identifiers.Add(identifier);
        }
        return identifiers;
    }

    private static bool TryCommitLegacyRemoval(Context context, IEnumerable<string> removed)
    {
        var identifiers = ReadLegacyIdentifiers(context);
        identifiers.ExceptWith(removed);
        try
        {
            using var editor = Preferences(context).Edit() ??
                throw new InvalidOperationException("Android could not edit legacy reminders.");
            editor.PutString(ScheduledIdentifiersKey,
                string.Join('\n', identifiers.Order(StringComparer.Ordinal)));
            if (editor.Commit()) return true;
        }
        catch { }
        registryCommitUncertain = true;
        return false;
    }

    private static async Task DeactivateLegacyIdentifierAsync(
        Context context, string identifier, AndroidKeyStoreSecretStore secrets)
    {
        if (!ReadLegacyIdentifiers(context).Contains(identifier)) return;
        if (!TryCommitLegacyRemoval(context, [identifier])) return;
        try { CancelLegacyAlarm(context, identifier); }
        catch { /* The v2 tombstone makes the old alarm inert. */ }
        await secrets.DeleteAsync(ScheduledSecretName(identifier), CancellationToken.None);
    }

    private static bool CancelLegacyAlarm(Context context, string identifier)
    {
        var manager = context.GetSystemService(Context.AlarmService) as AlarmManager;
        if (manager is null) return false;
        using var intent = new Intent(context, typeof(AndroidNotificationPublisher));
        intent.SetAction(PublishAction);
        intent.SetData(global::Android.Net.Uri.Parse(
            $"tapal-notification://scheduled/{Uri.EscapeDataString(identifier)}"));
        using var pending = PendingIntent.GetBroadcast(context, RequestCode(identifier), intent,
            PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);
        if (pending is null) return true;
        manager.Cancel(pending);
        pending.Cancel();
        return true;
    }

    private static bool ScheduleLegacyAlarm(
        Context context, string identifier, ScheduledNotificationRequest request)
    {
        var manager = context.GetSystemService(Context.AlarmService) as AlarmManager;
        if (manager is null) return false;
        using var intent = new Intent(context, typeof(AndroidNotificationPublisher));
        intent.SetAction(PublishAction);
        intent.SetData(global::Android.Net.Uri.Parse(
            $"tapal-notification://scheduled/{Uri.EscapeDataString(identifier)}"));
        intent.PutExtra(IdentifierExtra, identifier);
        using var pending = PendingIntent.GetBroadcast(context, RequestCode(identifier), intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        if (pending is null) return false;
        manager.SetAndAllowWhileIdle(AlarmType.RtcWakeup,
            Math.Max(DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds(),
                request.DeliverAtUtc.ToUnixTimeMilliseconds()), pending);
        return true;
    }

    private static async Task PublishLegacyIfOwnedAsync(
        Context context, Intent intent, ScheduleRegistry registry)
    {
        if (!string.Equals(intent.Action, PublishAction, StringComparison.Ordinal)) return;
        var identifier = intent.GetStringExtra(IdentifierExtra)?.Trim() ?? string.Empty;
        if (!IsSafeIdentifier(identifier) ||
            !string.Equals(intent.DataString,
                $"tapal-notification://scheduled/{Uri.EscapeDataString(identifier)}",
                StringComparison.Ordinal) ||
            !ReadLegacyIdentifiers(context).Contains(identifier) ||
            (registry.Entries.TryGetValue(identifier, out var newer) &&
             newer.LegacyRetired)) return;
        using var secrets = new AndroidKeyStoreSecretStore(context.ApplicationContext ?? context);
        var encoded = await secrets.ReadAsync(ScheduledSecretName(identifier), CancellationToken.None);
        if (!NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var request) ||
            request is null ||
            !string.Equals(request.Notification.ActionId, identifier, StringComparison.Ordinal) ||
            DateTimeOffset.UtcNow < request.DeliverAtUtc ||
            !Publish(context, request.Notification)) return;
        if (TryCommitLegacyRemoval(context, [identifier]))
        {
            try { await secrets.DeleteAsync(ScheduledSecretName(identifier), CancellationToken.None); }
            catch { }
        }
    }
}
