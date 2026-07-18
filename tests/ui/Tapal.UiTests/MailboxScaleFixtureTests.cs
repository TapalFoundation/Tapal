using System.Diagnostics;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UiTests;

public sealed class MailboxScaleFixtureTests
{
    private const int TargetMailboxSize = 250_000;

    [Fact]
    public void Apple_mail_message_list_projects_250k_fixture_page_without_materializing_every_row()
    {
        const int pageSize = 100;
        var stopwatch = Stopwatch.StartNew();

        var page = new PageResult<MailMessageSummary>(
            Enumerable.Range(0, pageSize).Select(index => CreateSummary(index)).ToArray(),
            Offset: 0,
            Limit: pageSize,
            Total: TargetMailboxSize,
            HasMore: true);
        var rows = page.Items.Select(summary => new MessageRowViewModel(summary)).ToArray();

        stopwatch.Stop();

        Assert.Equal(TargetMailboxSize, page.Total);
        Assert.Equal(pageSize, rows.Length);
        Assert.True(page.HasMore);
        Assert.True(
            stopwatch.ElapsedMilliseconds < 350,
            $"First visible page projection took {stopwatch.ElapsedMilliseconds} ms.");
    }

    private static MailMessageSummary CreateSummary(int index) =>
        new(
            Id: $"scale-message-{index:D6}",
            AccountId: "scale-account",
            FolderId: "scale-inbox",
            From: $"Sender {index}",
            To: ["reader@example.com"],
            Cc: [],
            Subject: $"Scale fixture subject {index}",
            BodyPreview: "Synthetic preview used for mailbox virtualization and row projection tests.",
            Date: DateTimeOffset.UtcNow.AddMinutes(-index),
            IsRead: index % 3 == 0,
            IsFlagged: index % 17 == 0,
            HasAttachments: index % 11 == 0,
            ThreadId: $"thread-{index / 3:D6}");
}
