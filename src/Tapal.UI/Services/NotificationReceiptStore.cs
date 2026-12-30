using Tapal.Data.Store;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum NotificationReceiptStatus
{
    Scheduled,
    Delivered,
    Suppressed,
    PermissionRequired,
    DeliveryFailed,
    Uncertain
}

public enum NotificationReceiptReasonCode
{
    ExplicitRequest,
    Critical,
    AccountPolicy,
    SenderPolicy,
    SavedPolicy,
    CategoryDisabled,
    FocusMode,
    QuietHours,
    PermissionNotDetermined,
    PermissionDenied,
    PlatformUnavailable,
    NativeScheduled,
    CapacityLimit,
    NativeRejected,
    NativeUncertain,
    DedupeCommitUncertain,
    NativeDisplayUncertain,
    AccountScopeUnverified
}

public sealed record NotificationReceiptDraft(
    string EventKey,
    NotificationPolicyCategory Category,
    NotificationReceiptStatus Status,
    NotificationReceiptReasonCode ReasonCode,
    string PrivacyMode,
    string Route,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool IsUserInitiated,
    DateTimeOffset OccurredAtUtc,
    string? ScheduleIdentifier = null,
    string? ScheduleGeneration = null);

public sealed record NotificationReceipt(
    string Id,
    string EventFingerprint,
    NotificationPolicyCategory Category,
    NotificationReceiptStatus Status,
    NotificationReceiptReasonCode ReasonCode,
    string Reason,
    string PrivacyMode,
    string Route,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool IsUserInitiated,
    DateTimeOffset OccurredAtUtc,
    string? ScheduleIdentifier = null,
    string? ScheduleGeneration = null);

public sealed record NotificationReceiptDocument(
    int SchemaVersion,
    IReadOnlyList<NotificationReceipt> Receipts);

public sealed class NotificationReceiptStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxReceipts = 2_000;
    internal const string ReplyWatchRoute = "reply-watch";
    internal const string ReplyWatchIdentifierPrefix = "tapal.reply-watch.";
    internal const string ReplyDeadlineRoute = "reply-deadline";
    internal const string ReplyDeadlineIdentifierPrefix = "tapal.reply-deadline.";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(50);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly string lockPath;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public NotificationReceiptStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "notification-receipts.json");
        lockPath = path + ".lock";
    }

    public Task<bool> RecordAsync(
        NotificationReceiptDraft draft,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RecordAsyncProfileDocumentCore1(draft, cancellationToken), cancellationToken);

    private async Task<bool> RecordAsyncProfileDocumentCore1(
        NotificationReceiptDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.EventKey);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            // The receipt is an ownership ledger. Hold one process-wide lock
            // across the read, retention decision, and atomic replacement so
            // another Tapal process cannot erase a native-attempt marker.
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var receipt = CreateReceipt(draft);
                IReadOnlyList<NotificationReceipt> existing;
                try
                {
                    existing = await ListRecentCoreAsync(cancellationToken);
                }
                catch (InvalidDataException)
                {
                    // A damaged existing document is not an empty history. Keep its
                    // bytes for recovery and report that this receipt was not saved.
                    return false;
                }

                var candidates = existing
                    .Where(existing => !string.Equals(existing.Id, receipt.Id, StringComparison.Ordinal))
                    .Append(receipt)
                    .ToArray();
                // A device attempt cannot be made forgettable merely because the
                // wall clock moved backwards. Keep every unsettled mail or task
                // attempt and the new receipt regardless of OccurredAtUtc. At capacity, fail
                // admission rather than evict ownership evidence.
                var settledAttempts = candidates
                    .Where(candidate =>
                        (candidate.Status is NotificationReceiptStatus.Scheduled or
                            NotificationReceiptStatus.DeliveryFailed) &&
                        candidate.ScheduleIdentifier is not null &&
                        candidate.ScheduleGeneration is not null)
                    .Select(candidate => (candidate.Category, candidate.Route,
                        candidate.ScheduleIdentifier!, candidate.ScheduleGeneration!))
                    .ToHashSet();
                var protectedIds = candidates
                    .Where(candidate => IsUnsettledNativeAttempt(candidate, settledAttempts))
                    .Select(candidate => candidate.Id)
                    .ToHashSet(StringComparer.Ordinal);
                protectedIds.Add(receipt.Id);
                var protectedReceipts = candidates
                    .Where(candidate => protectedIds.Contains(candidate.Id))
                    .ToArray();
                if (protectedReceipts.Length > MaxReceipts)
                    return false;

                var receipts = protectedReceipts
                    .Concat(candidates
                        .Where(candidate => !protectedIds.Contains(candidate.Id))
                        .OrderByDescending(candidate => candidate.OccurredAtUtc)
                        .Take(MaxReceipts - protectedReceipts.Length))
                    .OrderByDescending(candidate => candidate.OccurredAtUtc)
                    .ToArray();
                return await TryWriteAsync(receipts, cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            TimeoutException or PlatformNotSupportedException or System.Security.SecurityException)
        {
            // A failed lock is failed admission. Reminder schedulers must not
            // hand a new attempt to the OS without its retained preflight.
            return false;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<ProfileDocumentPhysicalScope<FileStream>> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ||
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new PlatformNotSupportedException("Private notification receipt locking is unavailable.");

        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1, FileOptions.Asynchronous | FileOptions.WriteThrough),
                    beforePhysicalRetirement: ProfileMutationDomain.CaptureCurrentLowerPhysicalRetirementGuard());
                var stream = streamOwner.Actual;
                try
                {
                    var attributes = File.GetAttributes(lockPath);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new IOException("Private notification receipt lock is unavailable.");
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                            ? FlockAppleMobile(stream.SafeFileHandle, 2 | 4)
                            : FlockUnix(stream.SafeFileHandle, 2 | 4);
                        if (result != 0)
                            throw new IOException("Could not lock private notification receipts.",
                                Marshal.GetLastPInvokeError());
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return streamOwner;
                }
                catch (Exception body)
                {
                    await streamOwner.CloseFailedAcquisitionAsync(body);
                    throw;
                }
            }
            catch (IOException exception) when (IsLockContention(exception) && stopwatch.Elapsed < LockTimeout)
            {
                await Task.Delay(LockRetryDelay, cancellationToken);
            }
        }
    }

    private static bool IsLockContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                ? code == 35 : code == 11;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockUnix(SafeFileHandle file, int operation);

    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockAppleMobile(SafeFileHandle file, int operation);

    private static bool IsUnsettledNativeAttempt(
        NotificationReceipt receipt,
        IReadOnlySet<(NotificationPolicyCategory Category, string Route,
            string Identifier, string Generation)> settledAttempts) =>
        IsProtectedReplyWatchAttempt(receipt) || IsProtectedReplyDeadlineAttempt(receipt) ||
        receipt.Status == NotificationReceiptStatus.Uncertain &&
        receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
        ((receipt.Category == NotificationPolicyCategory.FollowUp &&
          string.Equals(receipt.Route, "mail", StringComparison.Ordinal)) ||
         (receipt.Category == NotificationPolicyCategory.TaskReminder &&
          string.Equals(receipt.Route, "tasks", StringComparison.Ordinal))) &&
        (receipt.ScheduleIdentifier is null || receipt.ScheduleGeneration is null ||
         !settledAttempts.Contains((receipt.Category, receipt.Route,
             receipt.ScheduleIdentifier, receipt.ScheduleGeneration)));

    // A returned immediate Show result has no native generation probe. Keep its
    // exact preflight and result until the matching watch history is explicitly
    // removed, even if unrelated receipts reach the ordinary retention limit.
    // At that limit RecordAsync refuses a new native attempt before Show.
    private static bool IsProtectedReplyWatchAttempt(NotificationReceipt receipt) =>
        receipt.Category == NotificationPolicyCategory.FollowUp &&
        string.Equals(receipt.Route, ReplyWatchRoute, StringComparison.Ordinal) &&
        IsReplyWatchIdentifier(receipt.ScheduleIdentifier) &&
        receipt.ScheduleGeneration is { Length: 32 } generation &&
        generation.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        (receipt.Status == NotificationReceiptStatus.Uncertain &&
             receipt.ReasonCode == NotificationReceiptReasonCode.NativeDisplayUncertain ||
         receipt.Status is NotificationReceiptStatus.Delivered or NotificationReceiptStatus.DeliveryFailed);

    // Future device ownership stays retained until the exact generation has
    // been proved inactive and explicitly retired. A changed/deleted watch or
    // unrelated receipt volume cannot erase a pending native cancellation.
    private static bool IsProtectedReplyDeadlineAttempt(NotificationReceipt receipt) =>
        // An unrecognized row in this dedicated route is a review hold, not
        // permission for unrelated receipt churn to erase possible native
        // ownership before the deadline reconciler can classify it.
        string.Equals(receipt.Route, ReplyDeadlineRoute, StringComparison.Ordinal);

    internal static bool IsReplyDeadlineIdentifier(string? identifier)
    {
        if (identifier is not { Length: 118 } value ||
            !value.StartsWith(ReplyDeadlineIdentifierPrefix, StringComparison.Ordinal)) return false;
        var pair = value.AsSpan(ReplyDeadlineIdentifierPrefix.Length);
        return pair.Length == 97 && pair[32] == '.' &&
            pair[..32].IndexOfAnyExcept("0123456789abcdef") < 0 &&
            pair[33..].IndexOfAnyExcept("0123456789abcdef") < 0;
    }

    internal static string ReplyDeadlineIdentifier(MailReplyWatch watch, DateTimeOffset deliverAtUtc,
        NotificationPreferences preferences, StoredImapSmtpAccount account, TimeZoneInfo zone)
    {
        if (!MailReplyWatchInput.GuidN(watch.Id) || !MailReplyWatchInput.GuidN(watch.Version))
            throw new ArgumentException("The exact deadline watch identity is invalid.", nameof(watch));
        // The full SHA-256 binds a native generation to the watch version,
        // effective delivery time and current policy/account projection. The
        // visible watch ID permits exact old-version cancellation after edits.
        var claim = watch.Source.Claim;
        var sound = NotificationPreferenceService.EffectiveSound(preferences, account);
        var identity = new StringBuilder("reply-deadline-v1|");
        static void Part(StringBuilder builder, string? value)
        {
            if (value is null) { builder.Append("-1:"); return; }
            builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }
        Part(identity, watch.Version);
        Part(identity, claim.AccountId);
        Part(identity, claim.AccountIncarnationId);
        Part(identity, claim.MessageId);
        Part(identity, claim.MessageLocalIncarnationToken);
        Part(identity, (watch.DeadlineAtUtc?.ToUniversalTime().Ticks)?.ToString(CultureInfo.InvariantCulture));
        Part(identity, deliverAtUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        Part(identity, preferences.NotifyFollowUps ? "1" : "0");
        Part(identity, preferences.FocusMode);
        Part(identity, preferences.PrivacyMode);
        Part(identity, preferences.QuietHoursEnabled ? "1" : "0");
        Part(identity, preferences.QuietHoursStart);
        Part(identity, preferences.QuietHoursEnd);
        Part(identity, account.AccountId);
        Part(identity, account.AccountIncarnationId);
        Part(identity, account.NotificationMode);
        Part(identity, account.FocusNotificationMode);
        Part(identity, ((byte)sound.Mode).ToString(CultureInfo.InvariantCulture));
        Part(identity, sound.AssetName);
        Part(identity, zone.Id);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())));
        return ReplyDeadlineIdentifierPrefix + watch.Id + "." + fingerprint;
    }

    private static bool IsReceiptGeneration(string? value) => MailReplyWatchInput.GuidN(value);

    private static bool IsReplyWatchIdentifier(string? identifier) =>
        identifier is { Length: 82 } value &&
        value.StartsWith(ReplyWatchIdentifierPrefix, StringComparison.Ordinal) &&
        value.AsSpan(ReplyWatchIdentifierPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static void RequireReplyWatchEventKey(string eventKey)
    {
        if (eventKey is not { Length: 64 } ||
            eventKey.AsSpan().IndexOfAnyExcept("0123456789abcdef") >= 0)
            throw new ArgumentException("The exact reply-alert event is invalid.", nameof(eventKey));
    }

    internal static string ReplyWatchEventFingerprint(string eventKey)
    {
        RequireReplyWatchEventKey(eventKey);
        return Fingerprint(eventKey);
    }

    internal static string ReplyWatchIdentifier(string eventKey)
    {
        RequireReplyWatchEventKey(eventKey);
        return ReplyWatchIdentifierPrefix + eventKey;
    }

    // Caller holds the same Mail route used for native handoff and has already
    // read back deletion of the exact terminal watch. No receipt is retired in
    // advance of that document result, and failure leaves capacity held.
    internal Task<bool> RetireReplyWatchAttemptAsync(string eventKey, string watchVersion,
        CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => RetireNativeAttemptCoreAsync(ReplyWatchRoute, ReplyWatchIdentifier(eventKey),
                watchVersion, cancellationToken), cancellationToken);

    // The caller owns the same Mail route, an exact bound native inactive
    // observation, and any terminal Doc24 readback before this retirement.
    internal Task<bool> RetireReplyDeadlineAttemptAsync(string identifier, string generation,
        CancellationToken cancellationToken)
    {
        if (!IsReplyDeadlineIdentifier(identifier) || !IsReceiptGeneration(generation))
            throw new ArgumentException("The exact deadline attempt is invalid.");
        return ProfileDocumentMutationOwnership.RunAsync(this,
            () => RetireNativeAttemptCoreAsync(ReplyDeadlineRoute, identifier, generation,
                cancellationToken), cancellationToken);
    }

    private async Task<bool> RetireNativeAttemptCoreAsync(string route, string identifier, string generation,
        CancellationToken cancellationToken)
    {
        if (!IsReceiptGeneration(generation))
            throw new ArgumentException("The exact notification generation is invalid.", nameof(generation));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var receipts = await ListRecentCoreAsync(cancellationToken);
                bool Matches(NotificationReceipt item) =>
                    item.Category == NotificationPolicyCategory.FollowUp &&
                    string.Equals(item.Route, route, StringComparison.Ordinal) &&
                    string.Equals(item.ScheduleIdentifier, identifier, StringComparison.Ordinal) &&
                    string.Equals(item.ScheduleGeneration, generation, StringComparison.Ordinal);
                if (!receipts.Any(Matches)) return true;
                if (!await TryWriteAsync(receipts.Where(item => !Matches(item)).ToArray(), cancellationToken))
                    return false;
                return !(await ListRecentCoreAsync(cancellationToken)).Any(Matches);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            TimeoutException or PlatformNotSupportedException or System.Security.SecurityException or InvalidDataException)
        { return false; }
        finally { mutationGate.Release(); }
    }

    public Task<IReadOnlyList<NotificationReceipt>> ListRecentAsync(
        int limit,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListRecentAsyncProfileDocumentCore2(limit, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<NotificationReceipt>> ListRecentAsyncProfileDocumentCore2(
        int limit,
        CancellationToken cancellationToken)
    {
        var receipts = await ListRecentCoreAsync(cancellationToken);
        return receipts
            .OrderByDescending(receipt => receipt.OccurredAtUtc)
            .Take(Math.Clamp(limit, 1, MaxReceipts))
            .ToArray();
    }

    public static NotificationReceiptReasonCode FromPolicyReason(
        NotificationPolicyReasonCode reasonCode) =>
        reasonCode switch
        {
            NotificationPolicyReasonCode.ExplicitRequest => NotificationReceiptReasonCode.ExplicitRequest,
            NotificationPolicyReasonCode.Critical => NotificationReceiptReasonCode.Critical,
            NotificationPolicyReasonCode.AccountPolicy => NotificationReceiptReasonCode.AccountPolicy,
            NotificationPolicyReasonCode.CategoryDisabled => NotificationReceiptReasonCode.CategoryDisabled,
            NotificationPolicyReasonCode.FocusMode => NotificationReceiptReasonCode.FocusMode,
            NotificationPolicyReasonCode.QuietHours => NotificationReceiptReasonCode.QuietHours,
            _ => NotificationReceiptReasonCode.SavedPolicy
        };

    // A review of historical reply-alert evidence must distinguish a valid
    // empty receipt document from a missing one. Both remain inside the same
    // original parser and profile-document owner; this grants no native effect.
    internal Task<(bool Present, IReadOnlyList<NotificationReceipt> Receipts)> ReadReplyWatchRecordSnapshotAsync(
        CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => ReadRecentCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<NotificationReceipt>> ListRecentCoreAsync(
        CancellationToken cancellationToken) =>
        (await ReadRecentCoreAsync(cancellationToken)).Receipts;

    private async Task<(bool Present, IReadOnlyList<NotificationReceipt> Receipts)> ReadRecentCoreAsync(
        CancellationToken cancellationToken)
    {
        var text = await NotificationStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        if (text is null) return (false, Array.Empty<NotificationReceipt>());
        try
        {
            // Positional record deserialization supplies defaults for omitted
            // members. In particular, an absent status could become Scheduled
            // and hide a previously uncertain native delivery on reconciliation.
            using var parsedOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(text));
            var parsed = parsedOwner.Actual;
            try
            {
                if (parsed.RootElement.ValueKind != JsonValueKind.Object ||
                    !parsed.RootElement.TryGetProperty("receipts", out var receiptElements) ||
                    receiptElements.ValueKind != JsonValueKind.Array ||
                    receiptElements.GetArrayLength() > MaxReceipts ||
                    receiptElements.EnumerateArray().Any(receipt => !HasRequiredReceiptFields(receipt)))
                    throw NotificationStateFileReader.Unavailable();

                var document = AppJsonSerializer.Deserialize<NotificationReceiptDocument>(text, JsonOptions);
                if (document is not { SchemaVersion: CurrentSchemaVersion, Receipts: not null } ||
                    document.Receipts.Count > MaxReceipts ||
                    document.Receipts.Any(receipt =>
                        receipt is null ||
                        string.IsNullOrWhiteSpace(receipt.Id) ||
                        string.IsNullOrWhiteSpace(receipt.EventFingerprint) ||
                        string.IsNullOrWhiteSpace(receipt.Reason) ||
                        string.IsNullOrWhiteSpace(receipt.PrivacyMode) ||
                        string.IsNullOrWhiteSpace(receipt.Route) ||
                        !Enum.IsDefined(receipt.Category) ||
                        !Enum.IsDefined(receipt.Status) ||
                        !Enum.IsDefined(receipt.ReasonCode) ||
                        !Enum.IsDefined(receipt.AuthorizationStatus)))
                    throw NotificationStateFileReader.Unavailable();

                return (true, document.Receipts);
            }
            catch (Exception documentBodyFailure)
            {
                parsedOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw NotificationStateFileReader.Unavailable();
        }
    }

    private static bool HasRequiredReceiptFields(JsonElement receipt)
    {
        if (receipt.ValueKind != JsonValueKind.Object) return false;
        return IsString("id") &&
               IsString("eventFingerprint") &&
               IsString("category") &&
               IsString("status") &&
               IsString("reasonCode") &&
               IsString("reason") &&
               IsString("privacyMode") &&
               IsString("route") &&
               IsString("authorizationStatus") &&
               IsBoolean("isUserInitiated") &&
               IsString("occurredAtUtc");

        bool IsString(string name) =>
            receipt.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String;

        bool IsBoolean(string name) =>
            receipt.TryGetProperty(name, out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<NotificationReceipt> receipts,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = new NotificationReceiptDocument(CurrentSchemaVersion, receipts);
            // The owner-only writer already flushes and atomically replaces its
            // destination. Avoid a second temporary file and rename here.
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                path,
                AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
                cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static NotificationReceipt CreateReceipt(NotificationReceiptDraft draft)
    {
        var eventFingerprint = Fingerprint(draft.EventKey);
        var privacyMode = NotificationPreferenceService.NormalizePrivacyMode(draft.PrivacyMode);
        var route = NormalizeRoute(draft.Route);
        var scheduleIdentifier = NormalizeScheduleIdentifier(draft.ScheduleIdentifier);
        var scheduleGeneration = NormalizeScheduleGeneration(draft.ScheduleGeneration);
        var identity =
            $"{eventFingerprint}|{draft.Category}|{draft.Status}|{draft.ReasonCode}|{privacyMode}|{route}|{draft.AuthorizationStatus}|{draft.IsUserInitiated}";
        if (scheduleIdentifier is not null)
            identity += $"|{scheduleIdentifier}|{scheduleGeneration}";
        var id = Fingerprint(identity);
        return new NotificationReceipt(
            id,
            eventFingerprint,
            draft.Category,
            draft.Status,
            draft.ReasonCode,
            route == ReplyWatchRoute && draft.ReasonCode == NotificationReceiptReasonCode.NativeDisplayUncertain
                ? "A reply alert may or may not have reached the device. Tapal will not automatically retry this native attempt."
                : DescribeReason(draft.ReasonCode),
            privacyMode,
            route,
            draft.AuthorizationStatus,
            draft.IsUserInitiated,
            draft.OccurredAtUtc.ToUniversalTime(),
            scheduleIdentifier,
            scheduleGeneration);
    }

    private static string DescribeReason(NotificationReceiptReasonCode reasonCode) =>
        reasonCode switch
        {
            NotificationReceiptReasonCode.ExplicitRequest => "The user explicitly requested this notification.",
            NotificationReceiptReasonCode.Critical => "A critical integrity event remained eligible.",
            NotificationReceiptReasonCode.AccountPolicy => "The account notification mode held this notification.",
            NotificationReceiptReasonCode.AccountScopeUnverified => "The full account scope of this cleanup outcome could not be verified for a native alert.",
            NotificationReceiptReasonCode.SenderPolicy => "The saved sender interruption kept this new-mail alert in Tapal.",
            NotificationReceiptReasonCode.SavedPolicy => "The saved notification policy allowed delivery.",
            NotificationReceiptReasonCode.CategoryDisabled => "The notification category is disabled.",
            NotificationReceiptReasonCode.FocusMode => "The saved Focus mode held this notification.",
            NotificationReceiptReasonCode.QuietHours => "Quiet hours held this notification.",
            NotificationReceiptReasonCode.PermissionNotDetermined => "Device notification permission has not been requested.",
            NotificationReceiptReasonCode.PermissionDenied => "Device notification permission is denied.",
            NotificationReceiptReasonCode.PlatformUnavailable => "Native notification delivery is unavailable.",
            NotificationReceiptReasonCode.NativeScheduled => "The operating system accepted this future notification schedule.",
            NotificationReceiptReasonCode.CapacityLimit => "The bounded native schedule kept this reminder in Tapal.",
            NotificationReceiptReasonCode.NativeUncertain => "The device could not confirm whether this reminder generation became active; Tapal will reconcile it later.",
            NotificationReceiptReasonCode.DedupeCommitUncertain => "The device accepted a notification, but Tapal could not confirm its private delivered-state record; a later alert may repeat.",
            NotificationReceiptReasonCode.NativeDisplayUncertain => "The device could not confirm whether the notification request was accepted; a later alert may repeat.",
            _ => "The operating system did not accept the notification request."
        };

    private static string NormalizeRoute(string route)
    {
        var normalized = route.Trim().ToLowerInvariant();
        return normalized switch
        {
            "calendar" => "calendar",
            "mail" => "mail",
            ReplyWatchRoute => ReplyWatchRoute,
            ReplyDeadlineRoute => ReplyDeadlineRoute,
            "tasks" => "tasks",
            "accounts" => "accounts",
            "outbox" => "outbox",
            "clean" => "clean",
            "settings" => "settings",
            _ => "app"
        };
    }

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    private static string? NormalizeScheduleIdentifier(string? identifier) =>
        !string.IsNullOrWhiteSpace(identifier) &&
        identifier.Length <= NativeNotificationContract.MaximumIdentifierLength &&
        identifier.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '_' or '-')
            ? identifier : null;

    private static string? NormalizeScheduleGeneration(string? generation) =>
        generation is { Length: 32 } &&
        generation.All(character => char.IsAsciiDigit(character) ||
            character is >= 'a' and <= 'f')
            ? generation : null;
}
