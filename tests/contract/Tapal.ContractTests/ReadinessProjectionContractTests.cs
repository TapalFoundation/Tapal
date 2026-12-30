using System.Text.Json;

namespace Tapal.ContractTests;

public sealed class ReadinessProjectionContractTests
{
    [Fact]
    public void Readiness_projection_points_to_single_private_checklist_and_defines_all_twelve_trains()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(ReadinessStatusPath()));
        var root = document.RootElement;

        Assert.Equal(4, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("workspace-private-goal-checklist", root.GetProperty("authority").GetString());
        Assert.Equal("public-readiness-metadata-only", root.GetProperty("projectionRole").GetString());
        Assert.Equal("Requirements/Execution/tapal-ongoing-goal-checklist.md", root.GetProperty("sourceOfTruth").GetString());

        var trains = root.GetProperty("trains").EnumerateArray().ToArray();
        Assert.Equal(12, trains.Length);
        var trainIds = trains.Select(train => train.GetProperty("id").GetInt32()).OrderBy(id => id).ToArray();
        Assert.Equal(Enumerable.Range(0, 12).ToArray(), trainIds);

        foreach (var train in trains)
        {
            Assert.False(string.IsNullOrWhiteSpace(train.GetProperty("name").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(train.GetProperty("owner").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(train.GetProperty("verificationCommand").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(train.GetProperty("releaseGate").GetString()));
        }

        var train3 = Assert.Single(trains, train => train.GetProperty("id").GetInt32() == 3);
        Assert.Equal("blocked", train3.GetProperty("status").GetString());
        var train11 = Assert.Single(trains, train => train.GetProperty("id").GetInt32() == 11);
        Assert.Equal("blocked", train11.GetProperty("status").GetString());
    }

    private static string ReadinessStatusPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "docs", "production-readiness-status.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("Could not locate docs/production-readiness-status.json.");
    }
}
