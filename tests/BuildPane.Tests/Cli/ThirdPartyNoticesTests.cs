using System.Text.Json;

namespace BuildPane.Tests.Cli;

public sealed class ThirdPartyNoticesTests
{
    [Fact]
    public void Every_shipped_package_has_a_notice_and_no_other_does()
    {
        using JsonDocument dependencies = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "buildpane.deps.json")));
        string[] shipped = [.. dependencies.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "package")
            .Select(library => library.Name.Split('/')[0]).Order(StringComparer.Ordinal)];

        Assert.NotEmpty(shipped);
        Assert.Equal(shipped, NamedPackages().Order(StringComparer.Ordinal));
    }

    /// <summary>The headings between two rules of equals signs, except for the license text at the end.</summary>
    private static List<string> NamedPackages()
    {
        var names = new List<string>();
        bool heading = false;
        foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt")))
        {
            if (line.StartsWith("=====", StringComparison.Ordinal)) heading = !heading;
            else if (heading && line != "Apache License 2.0") names.Add(line);
        }
        return names;
    }
}
