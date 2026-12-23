using System.Text.Json;

namespace BuildPane.Tests.Integration;

public sealed class WorkerFixtureTests
{
    [Theory]
    [InlineData("linux-cancelled", "44444444-4444-4444-4444-444444444444")]
    [InlineData("linux-failure", "33333333-3333-3333-3333-333333333333")]
    [InlineData("windows-reconnect", "55555555-5555-5555-5555-555555555555")]
    [InlineData("windows-success", "11111111-1111-1111-1111-111111111111")]
    public void Worker_job_message_matches_runner_json_layout(string fixture, string id)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "worker", fixture + ".log.txt");
        string[] lines = File.ReadAllLines(path);
        int start = Array.FindIndex(lines, line => line.EndsWith(" Job message:", StringComparison.Ordinal));
        Assert.True(start >= 0);
        Assert.Equal(" {", lines[start + 1]);
        int end = Array.FindIndex(lines, start + 2, line => line == "}");
        Assert.True(end > start + 1);
        Assert.DoesNotContain(" }", lines[(start + 2)..end]);
        var block = lines[(start + 1)..(end + 1)];
        foreach (string line in block[1..^1])
        {
            if (line.StartsWith("    ", StringComparison.Ordinal)) Assert.StartsWith("    \"", line);
            else Assert.True(line.StartsWith("  \"", StringComparison.Ordinal) || line == "  }");
        }
        if (fixture != "linux-cancelled") Assert.Equal("  }", block[^2]);
        using var document = JsonDocument.Parse(string.Join('\n', block));
        Assert.Equal(id, document.RootElement.GetProperty("jobId").GetString());
        if (fixture == "linux-failure") Assert.Contains("not a step", document.RootElement.GetProperty("variables").GetProperty("fake").GetString());
    }
}
