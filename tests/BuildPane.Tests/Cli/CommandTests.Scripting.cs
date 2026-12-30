using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed partial class CommandTests
{
    [Fact]
    public async Task Every_command_has_no_input_and_is_documented()
    {
        using var setup = new Setup();
        Dictionary<string, HashSet<string>> commands = await CommandsAsync(setup);
        Assert.Equal(29, commands.Count);
        Assert.All(commands, command => Assert.Contains("--no-input", command.Value));

        string page = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "docs", "cli.md"), TestContext.Current.CancellationToken);
        var documented = Regex.Matches(page[page.IndexOf("## Commands", StringComparison.Ordinal)..], @"^\| `([a-z ]+)` \| (\w+) \|", RegexOptions.Multiline).ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value != "No");
        Assert.Equal(commands.Keys.Order(), documented.Keys.Order());
        Assert.All(commands, command => Assert.True(command.Value.Contains("--json") == documented[command.Key], command.Key));
        foreach (string code in typeof(ErrorCodes).GetFields().Select(field => (string)field.GetRawConstantValue()!)) Assert.Contains($"| `{code}` |", page);
    }

    [Fact]
    public async Task The_agent_guide_names_only_what_exists()
    {
        using var setup = new Setup();
        Dictionary<string, HashSet<string>> commands = await CommandsAsync(setup);
        int start = setup.Console.Output.Length;
        Assert.Equal(0, await RunAsync(setup, "--skill"));
        string guide = setup.Console.Output[start..];
        Assert.StartsWith("---\nname: buildpane\n", guide);
        Assert.Contains("# BuildPane " + ApplicationVersion.Value, guide);

        MatchCollection used = Regex.Matches(guide, @"buildpane ((?:[a-z]+ ?)+)([^\n#`]*)");
        int seen = 0;
        foreach (Match match in used)
        {
            string words = match.Groups[1].Value.Trim();
            string? command = commands.Keys.Where(name => words == name || words.StartsWith(name + " ", StringComparison.Ordinal)).MaxBy(name => name.Length);
            if (command is null) { Assert.DoesNotContain("--", match.Value); continue; }
            seen++;
            foreach (Match option in Regex.Matches(match.Groups[2].Value, "--[a-z-]+")) Assert.True(option.Value == "--help" || commands[command].Contains(option.Value), match.Value);
        }
        Assert.InRange(seen, 15, 100);
        foreach (Match option in Regex.Matches(guide, "`(--[a-z-]+)`")) Assert.Contains(commands.Values, options => options.Contains(option.Groups[1].Value));
    }

    [Theory]
    [InlineData("--repo", "init")]
    [InlineData("--repo", "runner", "add", "--name", "x")]
    [InlineData("--repo", "init", "--name", "x")]
    [InlineData("--directory", "init", "--repo", "me/api", "--name", "x", "--directory", "/with space")]
    [InlineData("--allow-public", "init", "--repo", "me/public")]
    [InlineData("--allow-public", "runner", "add", "--repo", "me/public")]
    [InlineData("--allow-public", "runner", "add", "--repo", "me/public", "--count", "2")]
    [InlineData("--yes", "runner", "cancel", "configured")]
    public async Task No_input_fails_and_names_the_option_even_in_a_terminal(string option, params string[] arguments)
    {
        using var setup = new Setup(inputRedirected: false);
        // Without input to read, a question would throw.
        setup.Console.Interactive();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Bridge.Source.Current = setup.Bridge.Source.Current with { Runners = [new() { RunnerId = "configured", Name = "c", Target = "o/r", Status = RunnerStatus.Busy, ChangedAt = DateTimeOffset.UtcNow,
            CurrentJob = new() { Id = Guid.NewGuid(), RunnerId = "configured", JobName = "build", StartedAt = DateTimeOffset.UtcNow } }] };
        Assert.Equal(1, await RunAsync(setup, [.. arguments, "--no-input"]));
        Assert.Contains(option, setup.Errors.ToString());
        if (arguments[0] == "runner")
        {
            Assert.Equal(1, await RunAsync(setup, [.. arguments, "--no-input", "--json"]));
            Assert.Equal(ErrorCodes.InputRequired, Error(setup).GetProperty("code").GetString());
        }
        Assert.Empty(setup.Manager.Requests);
        Assert.Null(setup.Bridge.Source.Command);
    }

    [Fact]
    public async Task No_input_takes_the_defaults_of_optional_questions()
    {
        using var setup = new Setup(inputRedirected: false);
        setup.Console.Interactive();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        Assert.Equal(0, await RunAsync(setup, "init", "--repo", "me/api", "--no-input"));
        Assert.Equal("api", Assert.Single(setup.Manager.Requests).Name);
        Assert.False(setup.Startup.Enabled);
        Assert.Equal(0, await RunAsync(setup, "runner", "add", "--repo", "me/web", "--no-input"));
        Assert.Equal(0, await RunAsync(setup, "runner", "add", "--repo", "me/web", "--count", "2", "--no-input"));
    }

    [Fact]
    public async Task Runner_commands_answer_in_json()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        JsonElement added = await JsonAsync(setup, 0, "runner", "add", "--repo", "me/api", "--labels", "gpu", "--json");
        JsonElement one = added.GetProperty("added")[0];
        Assert.Equal(("api", "me/api", "1.0", "gpu"), (one.GetProperty("name").GetString(), one.GetProperty("target").GetString(), one.GetProperty("version").GetString(), one.GetProperty("runsOn")[3].GetString()));
        Assert.Equal(0, added.GetProperty("failed").GetArrayLength());

        Assert.Equal("removed", (await JsonAsync(setup, 0, "runner", "remove", "configured", "--json")).GetProperty("status").GetString());
        Assert.Equal("1.0", (await JsonAsync(setup, 0, "runner", "update", "configured", "--json")).GetProperty("version").GetString());
        Assert.Equal("paused", (await JsonAsync(setup, 0, "runner", "pause", "configured", "--json")).GetProperty("status").GetString());
        Assert.Equal("resumed", (await JsonAsync(setup, 0, "runner", "resume", "configured", "--json")).GetProperty("status").GetString());
        Assert.Equal("no_job", (await JsonAsync(setup, 0, "runner", "cancel", "configured", "--json")).GetProperty("status").GetString());
        // Everything else on standard error is still one object per line.
        Assert.All(setup.Errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), line => JsonDocument.Parse(line).Dispose());
    }

    [Fact]
    public async Task Partly_added_runners_are_reported_on_both_streams()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Manager.Failing = request => request.Target == "me/bad" ? new RegistrationTokenRequiredException("No access.") : null;
        JsonElement result = await JsonAsync(setup, 1, "runner", "add", "--repo", "me/api", "--repo", "me/bad", "--repo", "me/public", "--json");
        Assert.Equal(1, result.GetProperty("added").GetArrayLength());
        Assert.Equal([("me/public", ErrorCodes.InputRequired), ("me/bad", ErrorCodes.GitHub)], result.GetProperty("failed").EnumerateArray().Select(item => (item.GetProperty("target").GetString()!, item.GetProperty("code").GetString()!)));
        Assert.Equal(ErrorCodes.Partial, Error(setup).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(ErrorCodes.NotFound, "runner", "pause", "nobody")]
    [InlineData(ErrorCodes.InvalidArgument, "history", "--limit", "0")]
    [InlineData(ErrorCodes.InvalidArgument, "logs")]
    [InlineData(ErrorCodes.InvalidArgument, "rerun", "x")]
    [InlineData(ErrorCodes.InputRequired, "runner", "add", "--repo", "me/public")]
    public async Task Failures_are_json_with_a_code(string code, params string[] arguments)
    {
        using var setup = new Setup();
        Assert.Equal(1, await RunAsync(setup, [.. arguments, "--json"]));
        Assert.Equal("", setup.Console.Output);
        Assert.Equal(code, Error(setup).GetProperty("code").GetString());
        Assert.NotEmpty(Error(setup).GetProperty("message").GetString()!);
    }

    [Fact]
    public void Failures_escape_control_characters()
    {
        string line = CommandOutput.FailureJson(ErrorCodes.Failed, "a \"quoted\"\n\e[31m path C:\\x");
        using JsonDocument json = JsonDocument.Parse(line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain(json.RootElement.GetProperty("error").GetProperty("message").GetString()!, character => character == '\e');
    }

    private static async Task<JsonElement> JsonAsync(Setup setup, int exitCode, params string[] arguments)
    {
        int start = setup.Console.Output.Length;
        Assert.Equal(exitCode, await RunAsync(setup, arguments));
        using JsonDocument json = JsonDocument.Parse(setup.Console.Output[start..]);
        return json.RootElement.Clone();
    }

    private static JsonElement Error(Setup setup)
    {
        using JsonDocument json = JsonDocument.Parse(setup.Errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
        return json.RootElement.GetProperty("error").Clone();
    }

    /// <summary>Every command with its long options, from the description that the command line library generates.</summary>
    private static async Task<Dictionary<string, HashSet<string>>> CommandsAsync(Setup setup)
    {
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["cli", "xmldoc"], TestContext.Current.CancellationToken)).ExitCode);
        string xml = setup.Console.Output[start..];
        var found = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        Read(XDocument.Parse(xml[xml.IndexOf('<', StringComparison.Ordinal)..]).Root!, "");
        return found;

        void Read(XElement parent, string prefix)
        {
            foreach (XElement command in parent.Elements("Command"))
            {
                string name = (string)command.Attribute("Name")!;
                // The default command is listed without a name of its own.
                if ((bool?)command.Attribute("IsDefault") == true || name.StartsWith("__", StringComparison.Ordinal)) continue;
                if ((bool?)command.Attribute("IsBranch") == true) Read(command, prefix + name + " ");
                else found[prefix + name] = [.. command.Descendants("Option").SelectMany(option => ((string?)option.Attribute("Long") ?? "").Split(',')).Where(option => option.Length > 0).Select(option => "--" + option)];
            }
        }
    }

    private static string RepositoryRoot()
    {
        string? folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(Path.Combine(folder, "BuildPane.slnx"))) folder = Path.GetDirectoryName(folder);
        return folder ?? throw new InvalidOperationException("Repository not found.");
    }
}
