using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class LocalFileHandoffPolicyTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "tapal-file-handoff-tests",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_blank_paths(string path)
    {
        var result = LocalFileHandoffPolicy.Inspect(path);

        Assert.False(result.Succeeded);
        Assert.Contains("required", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rejects_missing_files()
    {
        var result = LocalFileHandoffPolicy.Inspect(Path.Combine(root, "missing.txt"));

        Assert.False(result.Succeeded);
        Assert.Contains("no longer exists", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_path_errors_do_not_echo_the_supplied_value()
    {
        const string marker = "private-account-secret";
        var result = LocalFileHandoffPolicy.Inspect($"{marker}\0.txt");

        Assert.False(result.Succeeded);
        Assert.Equal("The local file path is invalid.", result.Error);
        Assert.DoesNotContain(marker, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accepts_a_regular_file_as_an_absolute_path()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "safe.txt");
        await File.WriteAllTextAsync(path, "inspected");

        var result = LocalFileHandoffPolicy.Inspect(path);

        Assert.True(result.Succeeded);
        Assert.Equal(Path.GetFullPath(path), result.FullPath);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task Rejects_symbolic_links()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "target.txt");
        var link = Path.Combine(root, "link.txt");
        await File.WriteAllTextAsync(target, "inspected");
        File.CreateSymbolicLink(link, target);

        var result = LocalFileHandoffPolicy.Inspect(link);

        Assert.False(result.Succeeded);
        Assert.Contains("symbolic link", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
