using System.Text;
using Tapal.App.Diagnostics;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

public static class SmokeMailboxSeeder
{
    public const string EnvironmentVariableName = "TAPAL_SMOKE_SEED_MAILBOX";
    private const string AccountId = "smoke-work";
    private const string PrimaryAddress = "ceo@example.com";
    private const string PreviewDisplayName = "Tapal synthetic preview";
    private const string InboxId = "smoke-work-inbox";
    private const string SentId = "smoke-work-sent";
    private const string DraftsId = "smoke-work-drafts";
    private const string ArchiveId = "smoke-work-archive";
    private const string TrashId = "smoke-work-trash";
    private const string JunkId = "smoke-work-junk";
    private const string ProjectId = "smoke-work-project";

    private static readonly string[] CompletedOnboardingStepIds =
    [
        "welcome",
        "account",
        "privacy",
        "agents",
        "mcp",
        "finish"
    ];

    public static async Task SeedIfRequestedAsync(
        ILocalMailStore store,
        OnboardingStateStore onboardingStateStore,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentVariableName),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        await SeedAsync(store, onboardingStateStore, cancellationToken);
    }

    public static async Task SeedHeldAccountPreviewIfRequestedAsync(
        ILocalMailStore store, OnboardingStateStore onboardingStateStore,
        AccountSetupService accountSetupService, IPlatformServices platformServices,
        TapalApplicationExtent extent, CancellationToken cancellationToken)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariableName), "1", StringComparison.Ordinal))
            return;
        if (!extent.IsMailReceivePreview || platformServices is not LocalDevelopmentPlatformServices actualPlatform)
            throw new InvalidOperationException("The synthetic account is available only in an isolated development receive preview.");
        _ = await accountSetupService.PrepareHeldSyntheticPreviewAccountAsync(store, actualPlatform, extent, cancellationToken);
        await store.UpsertFoldersAsync(
            [new MailFolder(InboxId, AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
            cancellationToken);
        await SeedMessageAsync(store, Message("smoke-preview-recipient-defaults", InboxId,
            "Preview sender defaults", "rowan@example.test",
            "This is a synthetic message. Set automatic Cc and Bcc in Settings, then review a reply or a new message. Nothing is sent from this preview.",
            isRead: false, isFlagged: false, hasAttachment: false, minutesFromNow: -5), cancellationToken);
        await CompleteOnboardingAsync(onboardingStateStore, cancellationToken);
        AppStartupTrace.Write("Synthetic held-account preview seed: completed.");
    }

    // Fixture metadata is deliberately unverified. The original account owner
    // issues its incarnation before publication; no default/revision DTO is seeded.
    internal static StoredImapSmtpAccount CreateSyntheticPreviewAccount() => new(
        AccountId, PreviewDisplayName, PrimaryAddress, "custom-imap-smtp",
        "imap.example.invalid", 993, MailTransportSecurity.SslTls,
        "smtp.example.invalid", 465, MailTransportSecurity.SslTls,
        MailAuthenticationKind.BasicPassword, PrimaryAddress,
        $"mail.synthetic-preview.{AccountId}.unavailable", 25, false,
        SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
        { HeaderBatchSize = 25, BodyDownloadLimitPerFolder = 0, DownloadBodies = false },
        Health: ProductionDefaults.NotConfiguredHealth,
        Identities: [new MailIdentity($"{AccountId}:primary", AccountId, PrimaryAddress,
            PreviewDisplayName, null)],
        Aliases: ["assistant@example.test"])
    { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };

    public static async Task SeedAsync(
        ILocalMailStore store,
        OnboardingStateStore onboardingStateStore,
        CancellationToken cancellationToken)
    {
        var existingSmokeAccount = (await store.ListAccountsAsync(cancellationToken))
            .FirstOrDefault(account => string.Equals(account.Id, AccountId, StringComparison.Ordinal));
        var smokeAccountIncarnationId = existingSmokeAccount is not null
            ? existingSmokeAccount.AccountIncarnationId
            : Guid.NewGuid().ToString("N");
        await store.UpsertAccountAsync(
            new MailAccount(AccountId, "Executive Mail", PrimaryAddress, MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = smokeAccountIncarnationId
            },
            cancellationToken);
        await store.UpsertFoldersAsync(
            [
                new MailFolder(InboxId, AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 4, 2),
                new MailFolder(SentId, AccountId, "Sent", WellKnownFolder.Sent, "Sent", 0, 0),
                new MailFolder(DraftsId, AccountId, "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                new MailFolder(ArchiveId, AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new MailFolder(TrashId, AccountId, "Trash", WellKnownFolder.Trash, "Trash", 1, 0),
                new MailFolder(JunkId, AccountId, "Junk", WellKnownFolder.Junk, "Junk", 1, 0),
                new MailFolder(ProjectId, AccountId, "Board", WellKnownFolder.Custom, "Board", 1, 0)
            ],
            cancellationToken);
        await store.UpsertLabelsAsync(
            [
                new MailLabel("smoke-label-board", AccountId, "Board", "#451911", "Board"),
                new MailLabel("smoke-label-cleanup", AccountId, "Cleanup", "#9E3A26", "Cleanup"),
                new MailLabel("smoke-label-finance", AccountId, "Finance", "#E35336", "Finance")
            ],
            cancellationToken);

        var messages = new[]
        {
            Message(
                "smoke-001",
                InboxId,
                "Board review in 20 minutes",
                "maya.chen@example.com",
                "The board deck is attached. The only decision needed before the call is whether the pricing slide stays in.",
                isRead: false,
                isFlagged: true,
                hasAttachment: true,
                minutesFromNow: 20),
            Message(
                "smoke-002",
                InboxId,
                "Vendor renewal needs approval",
                "finance@example.com",
                "The renewal is ready. Tapal should keep this visible because it affects this quarter's budget.",
                isRead: false,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -35),
            Message(
                "smoke-003",
                InboxId,
                "Weekly product newsletter",
                "newsletter@example.com",
                "A routine newsletter with an unsubscribe footer and no direct reply needed.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -90),
            Message(
                "smoke-004",
                InboxId,
                "Travel receipt",
                "receipts@example.com",
                "Receipt for the airport transfer. Useful for records, not a decision.",
                isRead: true,
                isFlagged: false,
                hasAttachment: true,
                minutesFromNow: -150),
            Message(
                "smoke-005",
                ProjectId,
                "Board follow-up list",
                "assistant@example.com",
                "Grouped follow-up actions for the board thread.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -240),
            Message(
                "smoke-006",
                JunkId,
                "Synthetic filtered promotion",
                "promotion@example.com",
                "A local Junk message for checking virtual All Mail membership. No provider action is requested.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -300),
            Message(
                "smoke-007",
                TrashId,
                "Synthetic discarded itinerary note",
                "travel@example.com",
                "A local Trash message for checking virtual All Mail membership. No deletion action is requested.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -360)
        };

        foreach (var message in messages)
            await SeedMessageAsync(store, message, cancellationToken);

        await store.SaveAttachmentAsync(
            "smoke-001",
            "board-deck.txt",
            "text/plain",
            new MemoryStream(Encoding.UTF8.GetBytes("Smoke attachment for board review.")),
            cancellationToken);
        await store.SaveAttachmentAsync(
            "smoke-004",
            "receipt.txt",
            "text/plain",
            new MemoryStream(Encoding.UTF8.GetBytes("Smoke receipt attachment.")),
            cancellationToken);
        await store.UpsertMessageLabelsAsync("smoke-001", ["smoke-label-board"], cancellationToken);
        await store.UpsertMessageLabelsAsync("smoke-002", ["smoke-label-finance"], cancellationToken);
        await store.UpsertMessageLabelsAsync("smoke-003", ["smoke-label-cleanup"], cancellationToken);
        await store.UpsertMessageLabelsAsync("smoke-004", ["smoke-label-cleanup"], cancellationToken);
        await store.UpsertMessageLabelsAsync("smoke-005", ["smoke-label-board"], cancellationToken);

        await store.UpsertContactsAsync(
            [
                new Contact("smoke-contact-maya", "Maya Chen", ["maya.chen@example.com"], "Board Office", "Prefers concise pre-read packets.", true),
                new Contact("smoke-contact-finance", "Finance Desk", ["finance@example.com"], "Finance", "Receipts and approval threads."),
                new Contact("smoke-contact-assistant", "Executive Assistant", ["assistant@example.com"], "Executive Office", "Scheduling and follow-up context.")
            ],
            cancellationToken);
        await store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "smoke-event-board-review",
                    "tapal-smoke-board-review",
                    "Board review",
                    DateTimeOffset.UtcNow.AddMinutes(20),
                    DateTimeOffset.UtcNow.AddMinutes(65),
                    "Video",
                    "maya.chen@example.com",
                    [PrimaryAddress, "maya.chen@example.com"])
            ],
            cancellationToken);

        await CompleteOnboardingAsync(onboardingStateStore, cancellationToken);

        AppStartupTrace.Write("Smoke mailbox seed: completed.");
    }

    private static async Task SeedMessageAsync(ILocalMailStore store, MailMessage message, CancellationToken cancellationToken)
    {
        await store.UpsertMessageAsync(message, null, cancellationToken);
        using var rawMime = new MemoryStream(Encoding.UTF8.GetBytes(
            $"From: {message.Summary.From}\r\nTo: {string.Join(", ", message.Summary.To)}\r\nSubject: {message.Summary.Subject}\r\nDate: {message.Summary.Date:R}\r\n\r\n{message.PlainTextBody}"));
        await store.SaveRawMimeAsync(message.Summary.Id, rawMime, cancellationToken);
    }

    private static async Task CompleteOnboardingAsync(OnboardingStateStore onboardingStateStore, CancellationToken cancellationToken)
    {
        await onboardingStateStore.SaveAsync(
            new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "completed",
                CompletedOnboardingStepIds,
                [],
                DateTimeOffset.UtcNow,
                PersistedPrivacyChoices.Defaults),
            cancellationToken);

        var configDirectory = onboardingStateStore.ConfigDirectory;
        if (!string.IsNullOrWhiteSpace(configDirectory))
        {
            TapalOnboardingGateService.MarkCompletedInConfigDirectory(configDirectory);
        }
    }

    private static MailMessage Message(
        string id,
        string folderId,
        string subject,
        string from,
        string body,
        bool isRead,
        bool isFlagged,
        bool hasAttachment,
        int minutesFromNow)
    {
        return new MailMessage(
            Summary: new MailMessageSummary(
                Id: id,
                AccountId: AccountId,
                FolderId: folderId,
                From: from,
                To: [PrimaryAddress],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: DateTimeOffset.UtcNow.AddMinutes(minutesFromNow),
                IsRead: isRead,
                IsFlagged: isFlagged,
                HasAttachments: hasAttachment,
                ThreadId: $"thread-{id}",
                ProviderMessageId: $"provider-{id}"),
            PlainTextBody: body,
            HtmlBody: $"<p>{body}</p>",
            Parts: [new MimePart("text/plain", null, body.Length, $"parts/{id}.txt")],
            Attachments: [],
            IsBodyTruncated: false);
    }
}
