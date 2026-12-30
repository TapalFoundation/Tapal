using Microsoft.Data.Sqlite;
using Tapal.App.ViewModels;

namespace Tapal.UiTests;

public sealed class AuditSqliteFailureDisplayTests
{
    [Theory]
    [InlineData("Search failed")]
    [InlineData("Message page failed")]
    public void Typed_sqlite_failure_retains_failure_target_in_visible_and_accessible_activity(string action)
    {
        var failure = new SqliteException("Synthetic local database read failed.", 26);
        var entry = new AuditLogEntryViewModel(
            DateTimeOffset.Parse("2026-09-22T12:00:00Z"), "TAPAL", action, failure.GetType().Name);

        Assert.Equal(nameof(SqliteException), entry.Target);
        Assert.Equal(nameof(SqliteException), entry.DisplayTarget);
        Assert.Equal(action, entry.DisplayAction);
        Assert.Contains(action, entry.AccessibilityLabel, StringComparison.Ordinal);
        Assert.Contains(nameof(SqliteException), entry.AccessibilityLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("Local mail index ready", entry.DisplayTarget, StringComparison.Ordinal);
        Assert.DoesNotContain("Local mail index ready", entry.AccessibilityLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void Successful_store_initialization_keeps_its_friendly_visible_and_accessible_summary()
    {
        var entry = new AuditLogEntryViewModel(
            DateTimeOffset.Parse("2026-09-22T12:00:00Z"), "TAPAL", "Store initialized", "Local SQLite mailbox");

        Assert.Equal("Local SQLite mailbox", entry.Target);
        Assert.Equal("Local mailbox opened", entry.DisplayAction);
        Assert.Equal("Local mail index ready", entry.DisplayTarget);
        Assert.Contains("Local mailbox opened", entry.AccessibilityLabel, StringComparison.Ordinal);
        Assert.Contains("Local mail index ready", entry.AccessibilityLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("SQLite", entry.AccessibilityLabel, StringComparison.OrdinalIgnoreCase);
    }
}
