using System.Text;
using Tapal.App.Diagnostics;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public static class SmokeMailboxSeeder
{
    public const string EnvironmentVariableName = "TAPAL_SMOKE_SEED_MAILBOX";
    private const string AccountId = "smoke-work";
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

    public static async Task SeedAsync(
        ILocalMailStore store,
        OnboardingStateStore onboardingStateStore,
        CancellationToken cancellationToken)
    {
        await store.UpsertAccountAsync(
            new MailAccount(AccountId, "Executive Mail", "ceo@example.com", MailProviderKind.ImapSmtp, true),
            cancellationToken);
        await store.UpsertFoldersAsync(
            [
                new MailFolder(InboxId, AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 5, 2),
                new MailFolder(SentId, AccountId, "Sent", WellKnownFolder.Sent, "Sent", 1, 0),
                new MailFolder(DraftsId, AccountId, "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                new MailFolder(ArchiveId, AccountId, "Archive", WellKnownFolder.Archive, "Archive", 3, 0),
                new MailFolder(TrashId, AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new MailFolder(JunkId, AccountId, "Junk", WellKnownFolder.Junk, "Junk", 1, 0),
                new MailFolder(ProjectId, AccountId, "Board", WellKnownFolder.Custom, "Board", 2, 0)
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
                minutesFromNow: -240)
        };

        foreach (var message in messages)
        {
            await store.UpsertMessageAsync(message, $"raw/{message.Summary.Id}.eml", cancellationToken);
            await store.SaveRawMimeAsync(
                message.Summary.Id,
                new MemoryStream(Encoding.UTF8.GetBytes(
                    $"From: {message.Summary.From}\r\nTo: {string.Join(", ", message.Summary.To)}\r\nSubject: {message.Summary.Subject}\r\nDate: {message.Summary.Date:R}\r\n\r\n{message.PlainTextBody}")),
                cancellationToken);
        }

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
                    ["ceo@example.com", "maya.chen@example.com"])
            ],
            cancellationToken);

        await onboardingStateStore.SaveAsync(
            new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "completed",
                CompletedOnboardingStepIds,
                [],
                DateTimeOffset.UtcNow,
                PersistedPrivacyChoices.Defaults),
            cancellationToken);

        AppStartupTrace.Write("Smoke mailbox seed: completed.");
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
                To: ["ceo@example.com"],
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
