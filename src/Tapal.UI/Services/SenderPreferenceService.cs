using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum SenderPreferenceKind
{
    Blocked,
    Safe
}

public static class NotificationSenderPolicy
{
    public const string UseGlobal = "Use Global";
    public const string AlwaysAlert = "Always Alert";
    public const string Quiet = "Quiet";

    public static string Normalize(string? mode) =>
        mode?.Trim() switch
        {
            AlwaysAlert => AlwaysAlert,
            Quiet => Quiet,
            _ => UseGlobal
        };

    public static string Description(string? mode) =>
        Normalize(mode) switch
        {
            AlwaysAlert => "New unread Inbox mail from this sender may use the Priority people notification path.",
            Quiet => "New unread Inbox mail from this sender stays in Tapal without a sender alert.",
            _ => "New mail from this sender follows VIP, account, Focus, category, privacy, and quiet-hours policy."
        };
}

public sealed record SenderPreference(
    string EmailAddress,
    string DisplayName,
    SenderPreferenceKind Kind,
    DateTimeOffset CreatedAtUtc,
    string Note);

public sealed record SenderNotificationPreference(
    string EmailAddress,
    string DisplayName,
    string Mode,
    DateTimeOffset CreatedAtUtc,
    string Note);

public sealed record VacationReplySettings(
    bool IsEnabled,
    string Subject,
    string Body,
    DateTimeOffset? StartsAtUtc,
    DateTimeOffset? EndsAtUtc,
    bool DraftOnly);

public sealed record SenderPreferenceDocument(
    int SchemaVersion,
    IReadOnlyList<SenderPreference> Preferences,
    VacationReplySettings VacationReply,
    IReadOnlyList<SenderNotificationPreference>? NotificationPreferences = null,
    IReadOnlyList<string>? RemoteContentTrustedSenders = null);

public sealed class SenderPreferenceService
{
    public const int CurrentSchemaVersion = 3;

    // Only the original pre-Mutate predicates below can create this retained
    // owner-bound refusal. Text and a later UI/cleanup error confer no such fact.
    private sealed class UnsubmittedInputFailure(SenderPreferenceService originalOwner, string message) : InvalidOperationException(message)
    {
        internal SenderPreferenceService OriginalOwner { get; } = originalOwner;
    }
    internal bool IsUnsubmittedInputFailure(Exception actual) => actual is UnsubmittedInputFailure failure &&
        ReferenceEquals(failure.OriginalOwner, this);


    private Task<T> RunMutationAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement) => settlement is null
        ? ProfileDocumentMutationOwnership.RunAsync(this, actualProducer, cancellationToken)
        : ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, actualProducer, cancellationToken, settlement);

    private Task RunMutationAsync(Func<Task> actualProducer, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement) => settlement is null
        ? ProfileDocumentMutationOwnership.RunAsync(this, actualProducer, cancellationToken)
        : ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, actualProducer, cancellationToken, settlement);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly VacationReplySettings DefaultVacationReply =
        new(
            IsEnabled: false,
            Subject: "Out of office",
            Body: "Thanks for your message. I am away right now and will reply when I return.",
            StartsAtUtc: null,
            EndsAtUtc: null,
            DraftOnly: true);

    public static PreferenceContract<VacationReplySettings> VacationReplyContract { get; } =
        new(
            "vacation-reply",
            DefaultVacationReply,
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Vacation reply settings reset");

    public static PreferenceContract<SenderPreference[]> SenderTrustContract { get; } =
        new(
            "sender-trust",
            [],
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Sender trust cleared");

    public static PreferenceContract<SenderNotificationPreference[]> SenderNotificationContract { get; } =
        new(
            "sender-notifications",
            [],
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Sender interruptions cleared");

    public static PreferenceContract<string[]> RemoteContentTrustContract { get; } =
        new(
            "remote-content-sender-trust",
            [],
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Trusted remote-image senders cleared");

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private long mutationIntentRevision;
    private long committedRevision;
    private int pendingMutationCount;

    public long MutationIntentRevision => Interlocked.Read(ref mutationIntentRevision);
    public long CommittedRevision => Interlocked.Read(ref committedRevision);
    public int PendingMutationCount => Volatile.Read(ref pendingMutationCount);

    public sealed record ReadSnapshot(
        SenderPreferenceDocument Document, long MutationIntentRevision,
        long CommittedRevision, bool MutationWasPending);

    public SenderPreferenceService(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "sender-preferences.json"),
            "tapal.sender-preferences.key.v1",
            "Tapal.SenderPreferences.v1",
            actualProfileOwner: this);
    }

    public Task<SenderPreferenceDocument> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<SenderPreferenceDocument> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try { return await LoadCoreAsync(cancellationToken); }
        finally { mutationGate.Release(); }
    }

    public Task<ReadSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadSnapshotAsyncProfileDocumentCore2(cancellationToken), cancellationToken);

    private async Task<ReadSnapshot> ReadSnapshotAsyncProfileDocumentCore2(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var intentAtRead = MutationIntentRevision;
            var committedAtRead = CommittedRevision;
            var mutationWasPending = PendingMutationCount != 0;
            var document = await LoadCoreAsync(cancellationToken);
            return new ReadSnapshot(document, intentAtRead, committedAtRead,
                mutationWasPending || PendingMutationCount != 0);
        }
        finally { mutationGate.Release(); }
    }

    private async Task<SenderPreferenceDocument> LoadCoreAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<SenderPreferenceDocument>(
            AppJsonSerializer.TypeInfo<SenderPreferenceDocument>(JsonOptions),
            candidate => candidate.SchemaVersion is 1 or 2 or CurrentSchemaVersion,
            cancellationToken);
        if (document is null)
        {
            return EmptyDocument();
        }

        var normalized = document.SchemaVersion switch
        {
            CurrentSchemaVersion => Normalize(document),
            2 => Normalize(document with
            {
                SchemaVersion = CurrentSchemaVersion,
                RemoteContentTrustedSenders = []
            }),
            1 => Normalize(document with
            {
                SchemaVersion = CurrentSchemaVersion,
                NotificationPreferences = [],
                RemoteContentTrustedSenders = []
            }),
            _ => EmptyDocument()
        };
        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            await fileStore.SaveAsync(
                normalized,
                AppJsonSerializer.TypeInfo<SenderPreferenceDocument>(JsonOptions),
                cancellationToken);
        }

        return normalized;
    }

    public Task<SenderPreference> SavePreferenceAsync(
        string emailAddress,
        string displayName,
        SenderPreferenceKind kind,
        string note,
        CancellationToken cancellationToken)
        => SavePreferenceAsync(emailAddress, displayName, kind, note, cancellationToken, null);

    internal Task<SenderPreference> SavePreferenceAsync(
        string emailAddress,
        string displayName,
        SenderPreferenceKind kind,
        string note,
        CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => RunMutationAsync(() => SavePreferenceAsyncProfileDocumentCore3(emailAddress, displayName, kind, note, cancellationToken), cancellationToken, settlement);

    private async Task<SenderPreference> SavePreferenceAsyncProfileDocumentCore3(
        string emailAddress,
        string displayName,
        SenderPreferenceKind kind,
        string note,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeEmail(emailAddress);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new UnsubmittedInputFailure(this, "A sender email address is required.");
        }

        return await MutateAsync(
            document =>
            {
                var preference = new SenderPreference(
                    normalized,
                    string.IsNullOrWhiteSpace(displayName) ? normalized : displayName.Trim(),
                    kind,
                    DateTimeOffset.UtcNow,
                    note.Trim());
                var preferences = document.Preferences
                    .Where(existing => !string.Equals(existing.EmailAddress, normalized, StringComparison.OrdinalIgnoreCase))
                    .Append(preference)
                    .OrderBy(existing => existing.Kind)
                    .ThenBy(existing => existing.EmailAddress, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (document with { Preferences = preferences }, preference);
            },
            cancellationToken);
    }

    public Task RemovePreferenceAsync(string emailAddress, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemovePreferenceAsyncProfileDocumentCore4(emailAddress, cancellationToken), cancellationToken);

    private async Task RemovePreferenceAsyncProfileDocumentCore4(string emailAddress, CancellationToken cancellationToken)
    {
        var normalized = NormalizeEmail(emailAddress);
        await MutateAsync(
            document => document with
            {
                Preferences = document.Preferences
                    .Where(existing => !string.Equals(
                        existing.EmailAddress,
                        normalized,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            },
            cancellationToken);
    }

    public Task ClearPreferencesAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearPreferencesAsyncProfileDocumentCore5(cancellationToken), cancellationToken);

    private Task ClearPreferencesAsyncProfileDocumentCore5(CancellationToken cancellationToken) =>
        MutateAsync(document => document with { Preferences = [] }, cancellationToken);

    public Task<SenderNotificationPreference> SaveNotificationPreferenceAsync(
        string emailAddress,
        string displayName,
        string mode,
        string note,
        CancellationToken cancellationToken)
        => SaveNotificationPreferenceAsync(emailAddress, displayName, mode, note, cancellationToken, null);

    internal Task<SenderNotificationPreference> SaveNotificationPreferenceAsync(
        string emailAddress,
        string displayName,
        string mode,
        string note,
        CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => RunMutationAsync(() => SaveNotificationPreferenceAsyncProfileDocumentCore6(emailAddress, displayName, mode, note, cancellationToken), cancellationToken, settlement);

    private async Task<SenderNotificationPreference> SaveNotificationPreferenceAsyncProfileDocumentCore6(
        string emailAddress,
        string displayName,
        string mode,
        string note,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = NormalizeEmail(emailAddress);
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            throw new UnsubmittedInputFailure(this, "A sender email address is required.");
        }

        var normalizedMode = NotificationSenderPolicy.Normalize(mode);
        if (normalizedMode == NotificationSenderPolicy.UseGlobal)
        {
            throw new UnsubmittedInputFailure(this, "Choose Always Alert or Quiet, or remove the saved sender interruption.");
        }

        return await MutateAsync(
            document =>
            {
                var preference = new SenderNotificationPreference(
                    normalizedEmail,
                    string.IsNullOrWhiteSpace(displayName) ? normalizedEmail : displayName.Trim(),
                    normalizedMode,
                    DateTimeOffset.UtcNow,
                    note.Trim());
                var preferences = (document.NotificationPreferences ?? [])
                    .Where(existing => !string.Equals(
                        existing.EmailAddress,
                        normalizedEmail,
                        StringComparison.OrdinalIgnoreCase))
                    .Append(preference)
                    .OrderBy(existing => existing.Mode, StringComparer.Ordinal)
                    .ThenBy(existing => existing.EmailAddress, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (document with { NotificationPreferences = preferences }, preference);
            },
            cancellationToken);
    }

    public Task RemoveNotificationPreferenceAsync(
        string emailAddress,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveNotificationPreferenceAsyncProfileDocumentCore7(emailAddress, cancellationToken), cancellationToken);

    private async Task RemoveNotificationPreferenceAsyncProfileDocumentCore7(
        string emailAddress,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = NormalizeEmail(emailAddress);
        await MutateAsync(
            document => document with
            {
                NotificationPreferences = (document.NotificationPreferences ?? [])
                    .Where(existing => !string.Equals(
                        existing.EmailAddress,
                        normalizedEmail,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            },
            cancellationToken);
    }

    public Task ClearNotificationPreferencesAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearNotificationPreferencesAsyncProfileDocumentCore8(cancellationToken), cancellationToken);

    private Task ClearNotificationPreferencesAsyncProfileDocumentCore8(CancellationToken cancellationToken) =>
        MutateAsync(document => document with { NotificationPreferences = [] }, cancellationToken);

    public Task SaveVacationReplyAsync(
        VacationReplySettings settings,
        CancellationToken cancellationToken)
        => SaveVacationReplyAsync(settings, cancellationToken, null);

    internal Task SaveVacationReplyAsync(
        VacationReplySettings settings,
        CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => RunMutationAsync(() => SaveVacationReplyAsyncProfileDocumentCore9(settings, cancellationToken), cancellationToken, settlement);

    private async Task SaveVacationReplyAsyncProfileDocumentCore9(
        VacationReplySettings settings,
        CancellationToken cancellationToken)
    {
        await MutateAsync(
            document => document with { VacationReply = settings },
            cancellationToken);
    }

    public Task<VacationReplySettings> ResetVacationReplyAsync(CancellationToken cancellationToken)
        => ResetVacationReplyAsync(cancellationToken, null);

    internal Task<VacationReplySettings> ResetVacationReplyAsync(CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => RunMutationAsync(() => ResetVacationReplyAsyncProfileDocumentCore10(cancellationToken), cancellationToken, settlement);

    private Task<VacationReplySettings> ResetVacationReplyAsyncProfileDocumentCore10(CancellationToken cancellationToken) =>
        MutateAsync(
            document =>
                (document with { VacationReply = DefaultVacationReply }, DefaultVacationReply),
            cancellationToken);

    public Task TrustRemoteContentSenderAsync(
        string emailAddress,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TrustRemoteContentSenderAsyncProfileDocumentCore11(emailAddress, cancellationToken), cancellationToken);

    private async Task TrustRemoteContentSenderAsyncProfileDocumentCore11(
        string emailAddress,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = NormalizeEmail(emailAddress);
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            throw new InvalidOperationException("A sender email address is required.");
        }

        await MutateAsync(
            document => document with
            {
                RemoteContentTrustedSenders = (document.RemoteContentTrustedSenders ?? [])
                    .Append(normalizedEmail)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            },
            cancellationToken);
    }

    public Task RemoveRemoteContentSenderTrustAsync(
        string emailAddress,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveRemoteContentSenderTrustAsyncProfileDocumentCore12(emailAddress, cancellationToken), cancellationToken);

    private async Task RemoveRemoteContentSenderTrustAsyncProfileDocumentCore12(
        string emailAddress,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = NormalizeEmail(emailAddress);
        await MutateAsync(
            document => document with
            {
                RemoteContentTrustedSenders = (document.RemoteContentTrustedSenders ?? [])
                    .Where(existing => !string.Equals(existing, normalizedEmail, StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            },
            cancellationToken);
    }

    public Task ClearRemoteContentSenderTrustAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearRemoteContentSenderTrustAsyncProfileDocumentCore13(cancellationToken), cancellationToken);

    private Task ClearRemoteContentSenderTrustAsyncProfileDocumentCore13(CancellationToken cancellationToken) =>
        MutateAsync(document => document with { RemoteContentTrustedSenders = [] }, cancellationToken);

    public static string NormalizeEmail(string value) => MailAddressIdentity.Normalize(value);

    private static SenderPreferenceDocument EmptyDocument() =>
        new(CurrentSchemaVersion, [], DefaultVacationReply, [], []);

    private static SenderPreferenceDocument Normalize(SenderPreferenceDocument document)
    {
        var preferences = (document.Preferences ?? [])
            .Select(preference => preference with
            {
                EmailAddress = NormalizeEmail(preference.EmailAddress),
                DisplayName = string.IsNullOrWhiteSpace(preference.DisplayName)
                    ? NormalizeEmail(preference.EmailAddress)
                    : preference.DisplayName.Trim(),
                Note = preference.Note?.Trim() ?? string.Empty
            })
            .Where(preference => !string.IsNullOrWhiteSpace(preference.EmailAddress))
            .GroupBy(preference => preference.EmailAddress, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(preference => preference.CreatedAtUtc).First())
            .OrderBy(preference => preference.Kind)
            .ThenBy(preference => preference.EmailAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var notificationPreferences = (document.NotificationPreferences ?? [])
            .Select(preference => preference with
            {
                EmailAddress = NormalizeEmail(preference.EmailAddress),
                DisplayName = string.IsNullOrWhiteSpace(preference.DisplayName)
                    ? NormalizeEmail(preference.EmailAddress)
                    : preference.DisplayName.Trim(),
                Mode = NotificationSenderPolicy.Normalize(preference.Mode),
                Note = preference.Note?.Trim() ?? string.Empty
            })
            .Where(preference =>
                !string.IsNullOrWhiteSpace(preference.EmailAddress) &&
                preference.Mode != NotificationSenderPolicy.UseGlobal)
            .GroupBy(preference => preference.EmailAddress, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(preference => preference.CreatedAtUtc).First())
            .OrderBy(preference => preference.Mode, StringComparer.Ordinal)
            .ThenBy(preference => preference.EmailAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var remoteContentTrustedSenders = (document.RemoteContentTrustedSenders ?? [])
            .Select(NormalizeEmail)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return document with
        {
            SchemaVersion = CurrentSchemaVersion,
            Preferences = preferences,
            VacationReply = document.VacationReply ?? DefaultVacationReply,
            NotificationPreferences = notificationPreferences,
            RemoteContentTrustedSenders = remoteContentTrustedSenders
        };
    }

    private async Task WriteAsync(
        SenderPreferenceDocument document,
        CancellationToken cancellationToken)
    {
        await fileStore.SaveAsync(
            Normalize(document),
            AppJsonSerializer.TypeInfo<SenderPreferenceDocument>(JsonOptions),
            cancellationToken);
    }

    private async Task<T> MutateAsync<T>(
        Func<SenderPreferenceDocument, (SenderPreferenceDocument Document, T Result)> mutation,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref mutationIntentRevision);
        Interlocked.Increment(ref pendingMutationCount);
        try
        {
            await mutationGate.WaitAsync(cancellationToken);
            try
            {
                var (document, result) = mutation(await LoadCoreAsync(cancellationToken));
                await WriteAsync(document, cancellationToken);
                Interlocked.Increment(ref committedRevision);
                return result;
            }
            finally { mutationGate.Release(); }
        }
        finally { Interlocked.Decrement(ref pendingMutationCount); }
    }

    private async Task MutateAsync(
        Func<SenderPreferenceDocument, SenderPreferenceDocument> mutation,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref mutationIntentRevision);
        Interlocked.Increment(ref pendingMutationCount);
        try
        {
            await mutationGate.WaitAsync(cancellationToken);
            try
            {
                await WriteAsync(mutation(await LoadCoreAsync(cancellationToken)), cancellationToken);
                Interlocked.Increment(ref committedRevision);
            }
            finally { mutationGate.Release(); }
        }
        finally { Interlocked.Decrement(ref pendingMutationCount); }
    }
}
