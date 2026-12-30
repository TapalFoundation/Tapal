namespace Tapal.App.Services;

/// <summary>
/// A deliberately local, in-memory preview of a cleanup decision. It has no
/// mail-store, provider, command-queue, or network dependency, so its Apply and
/// Undo operations cannot change a real mailbox or the seeded sample mailbox.
/// </summary>
public sealed class SampleCleanupWalkthrough
{
    public const string AccountId = SampleMailboxSeeder.AccountId;

    private static readonly string[] NewsletterMessageIds = ["sample-004", "sample-007"];
    private static readonly string[] ProtectedMessageIds = ["sample-003"];
    private static readonly string[] SkippedMessageIds = ["sample-005"];

    public static IReadOnlyList<string> RequiredMessageIds { get; } =
        Array.AsReadOnly(NewsletterMessageIds
            .Concat(ProtectedMessageIds)
            .Concat(SkippedMessageIds)
            .ToArray());

    private readonly string[] frozenNewsletterIds = [.. NewsletterMessageIds];
    private readonly string[] frozenProtectedIds = [.. ProtectedMessageIds];
    private readonly string[] frozenSkippedIds = [.. SkippedMessageIds];
    private string[]? approvedNewsletterIds;

    public SampleCleanupWalkthroughStage Stage { get; private set; } = SampleCleanupWalkthroughStage.Grouped;

    public int EligibleCount => frozenNewsletterIds.Length;
    public int ProtectedCount => frozenProtectedIds.Length;
    public int SkippedCount => frozenSkippedIds.Length;
    public int AffectedAccountCount => 1;

    public string GroupSummary =>
        "Weekly product newsletter and Monthly product newsletter share newsletter@example.com. Tapal groups only these synthetic messages locally.";

    public string ProtectionSummary =>
        "The sample sign-in alert is protected because a security warning needs review; the receipt is skipped because it is a record, not newsletter clutter.";

    public string PreviewSummary =>
        $"Sample Mail only: {EligibleCount} eligible newsletters, {ProtectedCount} protected security alert, " +
        $"{SkippedCount} skipped receipt, {AffectedAccountCount} synthetic account. " +
        "Unsubscribe, future routing, and cleanup of current messages are separate decisions. " +
        "This walkthrough simulates only cleanup of the two current sample newsletters.";

    public string ReceiptSummary =>
        Stage switch
        {
            SampleCleanupWalkthroughStage.Applied =>
                $"Simulation receipt: archive applied to {EligibleCount} sample newsletters in this preview only; " +
                $"{ProtectedCount} protected and {SkippedCount} skipped. No mail, settings, provider, or network state changed. Undo is available.",
            SampleCleanupWalkthroughStage.Undone =>
                "Simulation undone. Both sample newsletters are back in the preview; no mail or account state changed.",
            _ => string.Empty
        };

    public void ReviewProtection()
    {
        if (Stage == SampleCleanupWalkthroughStage.Grouped)
            Stage = SampleCleanupWalkthroughStage.Protected;
    }

    public void Preview()
    {
        if (Stage != SampleCleanupWalkthroughStage.Protected)
            return;

        // Freeze exactly the synthetic account and message membership that the
        // later simulated apply may consume. No live Cleaning scan is consulted.
        approvedNewsletterIds = [.. frozenNewsletterIds];
        Stage = SampleCleanupWalkthroughStage.Preview;
    }

    public bool Apply()
    {
        if (Stage != SampleCleanupWalkthroughStage.Preview ||
            approvedNewsletterIds is null ||
            !approvedNewsletterIds.SequenceEqual(frozenNewsletterIds, StringComparer.Ordinal) ||
            !string.Equals(AccountId, SampleMailboxSeeder.AccountId, StringComparison.Ordinal))
            return false;

        Stage = SampleCleanupWalkthroughStage.Applied;
        return true;
    }

    public bool Undo()
    {
        if (Stage != SampleCleanupWalkthroughStage.Applied)
            return false;

        Stage = SampleCleanupWalkthroughStage.Undone;
        return true;
    }

    public void Replay()
    {
        approvedNewsletterIds = null;
        Stage = SampleCleanupWalkthroughStage.Grouped;
    }
}

public enum SampleCleanupWalkthroughStage
{
    Grouped,
    Protected,
    Preview,
    Applied,
    Undone
}
