using System.Text;
using Tapal.App.Diagnostics;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public static class SampleMailboxSeeder
{
    public const string AccountId = LegacySampleMailboxIdentity.AccountId;

    private const string InboxId = "sample-executive-inbox";
    private const string SentId = "sample-executive-sent";
    private const string DraftsId = "sample-executive-drafts";
    private const string ArchiveId = "sample-executive-archive";
    private const string TrashId = "sample-executive-trash";
    private const string JunkId = "sample-executive-junk";
    private const string BoardId = "sample-executive-board";

    public static async Task SeedAsync(
        ILocalMailStore store,
        CancellationToken cancellationToken)
    {
        await store.UpsertAccountAsync(
            new MailAccount(AccountId, "Sample Mail", "you@sample.tapal", MailProviderKind.Maildir, true),
            cancellationToken);
        await store.UpsertFoldersAsync(
            [
                new MailFolder(InboxId, AccountId, "Inbox", WellKnownFolder.Inbox, "Inbox", 5, 3),
                new MailFolder(SentId, AccountId, "Sent", WellKnownFolder.Sent, "Sent", 0, 0),
                new MailFolder(DraftsId, AccountId, "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                new MailFolder(ArchiveId, AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new MailFolder(TrashId, AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new MailFolder(JunkId, AccountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                new MailFolder(BoardId, AccountId, "Board", WellKnownFolder.Custom, "Board", 2, 0)
            ],
            cancellationToken);
        await store.UpsertLabelsAsync(
            [
                new MailLabel("sample-label-board", AccountId, "Board", "#451911", "Board"),
                new MailLabel("sample-label-cleanup", AccountId, "Cleanup", "#9E3A26", "Cleanup"),
                new MailLabel("sample-label-finance", AccountId, "Finance", "#E35336", "Finance"),
                new MailLabel("sample-label-security", AccountId, "Security", "#7B261B", "Security")
            ],
            cancellationToken);

        foreach (var message in new[]
        {
            Message(
                "sample-001",
                InboxId,
                "Board review in 20 minutes",
                "maya.chen@example.com",
                "The board deck is attached. The only decision needed before the call is whether the pricing slide stays in.",
                isRead: false,
                isFlagged: true,
                hasAttachment: true,
                minutesFromNow: 20),
            Message(
                "sample-002",
                InboxId,
                "Vendor renewal needs approval",
                "finance@example.com",
                "The renewal is ready. Tapal should keep this visible because it affects this quarter's budget.",
                isRead: false,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -35),
            Message(
                "sample-003",
                InboxId,
                "Security alert: new sign-in",
                "security@example.com",
                "A new sign-in was detected. Keep this visible until the account owner confirms it.",
                isRead: false,
                isFlagged: true,
                hasAttachment: false,
                minutesFromNow: -55),
            Message(
                "sample-004",
                InboxId,
                "Weekly product newsletter",
                "newsletter@example.com",
                "A routine newsletter with an unsubscribe footer and no direct reply needed.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -90),
            Message(
                "sample-005",
                InboxId,
                "Travel receipt",
                "receipts@example.com",
                "Receipt for the airport transfer. Useful for records, not a decision.",
                isRead: true,
                isFlagged: false,
                hasAttachment: true,
                minutesFromNow: -150),
            Message(
                "sample-006",
                BoardId,
                "Board follow-up list",
                "assistant@example.com",
                "Grouped follow-up actions for the board thread.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -240),
            Message(
                "sample-007",
                BoardId,
                "Monthly product newsletter",
                "newsletter@example.com",
                "A second routine newsletter from the same sender. It can be grouped without touching the security alert.",
                isRead: true,
                isFlagged: false,
                hasAttachment: false,
                minutesFromNow: -300)
        })
        {
            await store.UpsertMessageAsync(message, null, cancellationToken);
            await store.SaveRawMimeAsync(
                message.Summary.Id,
                new MemoryStream(Encoding.UTF8.GetBytes(
                    $"From: {message.Summary.From}\r\nTo: {string.Join(", ", message.Summary.To)}\r\nSubject: {message.Summary.Subject}\r\nDate: {message.Summary.Date:R}\r\n\r\n{message.PlainTextBody}")),
                cancellationToken);
        }

        await store.SaveAttachmentAsync(
            "sample-001",
            "board-deck.txt",
            "text/plain",
            new MemoryStream(Encoding.UTF8.GetBytes("Sample attachment for board review.")),
            cancellationToken);
        await store.SaveAttachmentAsync(
            "sample-005",
            "receipt.txt",
            "text/plain",
            new MemoryStream(Encoding.UTF8.GetBytes("Sample receipt attachment.")),
            cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-001", ["sample-label-board"], cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-002", ["sample-label-finance"], cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-003", ["sample-label-security"], cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-004", ["sample-label-cleanup"], cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-005", ["sample-label-cleanup"], cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-006", ["sample-label-board"], cancellationToken);
        await store.UpsertMessageLabelsAsync("sample-007", ["sample-label-cleanup"], cancellationToken);

        await store.UpsertContactsAsync(
            [
                new Contact("sample-contact-maya", "Maya Chen", ["maya.chen@example.com"], "Board Office", "Prefers concise pre-read packets.", true),
                new Contact("sample-contact-finance", "Finance Desk", ["finance@example.com"], "Finance", "Receipts and approval threads."),
                new Contact("sample-contact-assistant", "Executive Assistant", ["assistant@example.com"], "Executive Office", "Scheduling and follow-up context."),
                new Contact("sample-contact-security", "Security Desk", ["security@example.com"], "Security", "Account alerts and sign-in review.")
            ],
            cancellationToken);
        await store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "sample-event-board-review",
                    "tapal-sample-board-review",
                    "Board review",
                    DateTimeOffset.UtcNow.AddMinutes(20),
                    DateTimeOffset.UtcNow.AddMinutes(65),
                    "Video",
                    "maya.chen@example.com",
                    ["you@sample.tapal", "maya.chen@example.com"])
            ],
            cancellationToken);

        AppStartupTrace.Write("Sample mailbox seed: completed.");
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
                To: ["you@sample.tapal"],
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
