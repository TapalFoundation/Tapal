using Tapal.App.Services;

namespace Tapal.UiTests;

public sealed class SmokeWorkspaceSequenceRunnerTests
{
    [Fact]
    public void Parse_normalizes_and_preserves_repeated_routes()
    {
        var routes = SmokeWorkspaceSequenceRunner.Parse(
            " Mail,clean,SETTINGS,mail,calendar,contacts,tasks,files,assistant,composer,commands,shortcuts ");

        Assert.Equal(
            ["mail", "clean", "settings", "mail", "calendar", "contacts", "tasks", "files", "assistant", "composer", "commands", "shortcuts"],
            routes);
    }

    [Fact]
    public void Parse_rejects_unknown_routes()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            SmokeWorkspaceSequenceRunner.Parse("mail,unknown"));

        Assert.Contains("Unsupported smoke workspace route 'unknown'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_rejects_unbounded_sequences()
    {
        var sequence = string.Join(',', Enumerable.Repeat("mail", SmokeWorkspaceSequenceRunner.MaxStepCount + 1));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            SmokeWorkspaceSequenceRunner.Parse(sequence));

        Assert.Contains("at most 64 steps", exception.Message, StringComparison.Ordinal);
    }
}
