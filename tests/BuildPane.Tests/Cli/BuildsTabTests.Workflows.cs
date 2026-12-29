using System.Text.Json;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed partial class BuildsTabTests
{
    private static readonly GitHubRepository Web = GitHubRepository.TryParse("octo/web", out var web) ? web : throw new InvalidOperationException();
    private static readonly ManualWorkflow Release = new(5, "Release", ".github/workflows/release.yml",
    [
        new("version", WorkflowInputType.Text) { Required = true, Description = "What to release" },
        new("channel", WorkflowInputType.Choice) { Default = "beta", Options = ["stable", "beta"] },
        new("dry-run", WorkflowInputType.Boolean),
        new("count", WorkflowInputType.Number),
    ]);
    private static readonly StartableWorkflows Startable = new(Api, "main", ["main", "dev"], [new(4, "Nightly", ".github/workflows/nightly.yml", []), Release]);

    private static void Enter(DashboardViewState view, string text)
    {
        Press(view, ConsoleKey.Enter);
        while (view.Builds.Start.Input is { Length: > 0 }) Press(view, ConsoleKey.Backspace);
        foreach (char letter in text) Press(view, letter);
        Press(view, ConsoleKey.Enter);
    }

    private static DashboardViewState AtForm()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded() with { Repositories = [Api] });
        Press(view, 'w');
        StartRequest request = Assert.Single(view.Builds.Start.TakeRequests());
        Assert.Equal((Api, null), (request.Repository, request.Workflow));
        Assert.Contains("Asking GitHub for workflows", Frame(view, 100, 30));
        Assert.True(view.Builds.Start.Accept(request, Startable, null, null));
        Assert.Contains("Nightly", Frame(view, 100, 30));
        Press(view, ConsoleKey.DownArrow);
        Press(view, ConsoleKey.Enter);
        return view;
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(140, 40)]
    public void A_workflow_is_filled_in_confirmed_and_started(int width, int height)
    {
        DashboardViewState view = AtForm();
        WorkflowStartViewState start = view.Builds.Start;
        string frame = Frame(view, width, height);
        Assert.Contains("Start a workflow in octo/api", frame);
        Assert.Contains("version*", frame);
        Assert.Contains("beta", frame);
        Press(view, ConsoleKey.DownArrow);
        Assert.Contains("What to release  (text, required)", Frame(view, width, height));

        // The required input is missing.
        Press(view, ConsoleKey.PageDown);
        Press(view, ConsoleKey.Enter);
        Assert.Equal(StartStep.Form, start.Step);
        Assert.Contains("'version' needs a value", Frame(view, width, height));
        Assert.Equal("version", start.SelectedInput!.Name);

        // Letters are text while typing, also those that are keys.
        Enter(view, "q1 ?xw");
        Assert.Equal("q1 ?xw", start.Value(Release.Inputs[0]));
        Press(view, ConsoleKey.DownArrow);
        Press(view, ConsoleKey.RightArrow);
        Assert.Equal("stable", start.Value(Release.Inputs[1]));
        Press(view, ConsoleKey.DownArrow);
        Press(view, ' ');
        Assert.Equal("true", start.Value(Release.Inputs[2]));
        Press(view, ConsoleKey.DownArrow);
        Enter(view, "many");
        Assert.Contains("must be a number", Frame(view, width, height));
        Enter(view, "");
        Press(view, ConsoleKey.DownArrow);
        Press(view, ConsoleKey.Enter);

        frame = Frame(view, width, height);
        foreach (string text in new[] { "Start this workflow?", "octo/api", "Release (release.yml)", "main", "q1 ?xw", "stable", "true" }) Assert.Contains(text, frame);
        Press(view, ConsoleKey.Enter);
        Press(view, 'x');
        Assert.Empty(start.TakeRequests());
        Press(view, 'y');
        Press(view, 'y');
        StartRequest request = Assert.Single(start.TakeRequests());
        Assert.Equal(("main", 5L), (request.Branch, request.Workflow!.Id));
        Assert.Equal(new Dictionary<string, string> { ["version"] = "q1 ?xw", ["channel"] = "stable", ["dry-run"] = "true" }, request.Inputs);

        Assert.True(start.Accept(request, null, null, "Refused."));
        Assert.Contains("Refused.", Frame(view, width, height));
        Assert.Equal("q1 ?xw", start.Value(Release.Inputs[0]));
        Press(view, ConsoleKey.Enter);
        // Typed ahead, before the question was drawn.
        Press(view, 'y');
        Assert.Empty(start.TakeRequests());
        Frame(view, width, height);
        Press(view, 'y');
        Assert.True(start.Accept(Assert.Single(start.TakeRequests()), null, null, null));
        Assert.False(start.IsOpen);
    }

    [Fact]
    public void The_question_needs_room_and_does_not_wait_on_a_hidden_tab()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded() with { Repositories = [Api] });
        Press(view, 'w');
        view.Builds.Start.Accept(view.Builds.Start.TakeRequests()[0], Startable, null, null);
        Press(view, ConsoleKey.Enter);
        Press(view, ConsoleKey.DownArrow);
        Press(view, ConsoleKey.Enter);
        Assert.Equal(StartStep.Confirm, view.Builds.Start.Step);
        Frame(view, 40, 3);
        Press(view, 'y');
        Assert.Empty(view.Builds.Start.TakeRequests());
        Frame(view, 80, 24);
        Press(view, '1');
        Assert.Equal(DashboardTab.Overview, view.Tab);
        Press(view, '3');
        Assert.Equal(StartStep.Form, view.Builds.Start.Step);
        Press(view, '?');
        Press(view, ConsoleKey.Enter);
        Assert.Equal(StartStep.Form, view.Builds.Start.Step);
        Press(view, ConsoleKey.Escape);
        Assert.False(view.HelpOpen);
        for (int step = 0; step < 2; step++) Press(view, ConsoleKey.Escape);
        Assert.False(view.Builds.Start.IsOpen);
        Assert.Equal(DashboardTab.Builds, view.Tab);
    }

    [Fact]
    public void Log_that_is_gone_still_tells_about_the_browser()
    {
        var log = new JobLogViewState();
        log.Open(new JobExecution { Id = Guid.NewGuid(), RunnerId = "one", JobName = "test", StartedAt = Now });
        log.Say("Opened in the browser.");
        Assert.Equal("Reading the log...", log.Message);
        log = new();
        JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "one", StartedAt = Now, JobName = "test" };
        log.Open(job);
        log.Set(job.Id, null, "The log has expired.");
        log.Say("Opened in the browser.");
        Assert.Equal("Opened in the browser.", log.Message);
    }

    [Fact]
    public void A_long_summary_has_to_be_read_to_the_end()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded() with { Repositories = [Api] });
        Press(view, 'w');
        WorkflowStartViewState start = view.Builds.Start;
        ManualWorkflow many = new(6, "Many", ".github/workflows/many.yml", [.. Enumerable.Range(1, 25).Select(number => new WorkflowInput($"input{number}", WorkflowInputType.Text) { Default = number == 20 ? new string('v', 150) + "END" : $"value{number}" })]);
        start.Accept(start.TakeRequests()[0], Startable with { Workflows = [many] }, null, null);
        Press(view, ConsoleKey.Enter);
        for (int page = 0; page < 5; page++) Press(view, ConsoleKey.PageDown);
        Press(view, ConsoleKey.Enter);
        string all = Frame(view, 80, 24);
        Assert.Contains("First read it all", all);
        Press(view, 'y');
        Assert.Empty(start.TakeRequests());
        // Several keys arrive between two frames while one is held, and may not skip lines.
        for (int frame = 0; frame < 9 && !start.Seen; frame++)
        {
            for (int page = 0; page < 9; page++) Press(view, ConsoleKey.PageDown);
            all += Frame(view, 80, 24);
        }
        Assert.Contains("[Y] Yes", all);
        all += Frame(view, 80, 24);
        for (int number = 1; number <= 25; number++) if (number != 20) Assert.Contains($"value{number}", all);
        Assert.Contains("END", all);
        Press(view, 'y');
        Assert.Single(start.TakeRequests());
    }

    [Fact]
    public void An_answer_that_arrives_while_typing_keeps_the_text_with_its_input()
    {
        foreach (bool gone in new[] { false, true })
        {
            DashboardViewState view = AtForm();
            WorkflowStartViewState start = view.Builds.Start;
            Press(view, ConsoleKey.RightArrow);
            Press(view, ConsoleKey.DownArrow);
            Press(view, ConsoleKey.Enter);
            Press(view, 'a');
            WorkflowInput other = new("other", WorkflowInputType.Text);
            Assert.True(start.Accept(Assert.Single(start.TakeRequests()), null, Release with { Inputs = gone ? [other] : [other, Release.Inputs[0]] }, null));
            Assert.Equal(!gone, start.Input is not null);
            if (gone)
            {
                Assert.Contains("no input 'version'", Frame(view, 100, 30));
                // The rest of the text is no command.
                Press(view, 'h');
                Assert.Equal(DashboardTab.Builds, view.Tab);
                Press(view, ConsoleKey.Enter);
                Assert.False(start.Discarding);
                Assert.Equal(StartStep.Form, start.Step);
            }
            else
            {
                Press(view, 'b');
                Press(view, ConsoleKey.Enter);
                Assert.Equal("ab", start.Value(Release.Inputs[0]));
            }
            Assert.Equal("", start.Value(other));
        }
    }

    [Fact]
    public async Task Command_shows_a_default_with_brackets_as_it_is()
    {
        var client = new Workflows { Available = Startable with { Workflows = [new(7, "Odd", ".github/workflows/odd.yml", [new("pattern", WorkflowInputType.Text) { Default = "[a-z]+ [red]x" }])] } };
        var (exit, output, _) = await WorkflowAsync(client, console => { console.Input.PushTextWithEnter(""); console.Input.PushTextWithEnter("y"); }, "run", "odd.yml");
        Assert.Equal(0, exit);
        Assert.Contains("pattern [[a-z]+ [red]x]:", output);
        Assert.Equal("[a-z]+ [red]x", Assert.Single(client.Started).Inputs["pattern"]);
    }

    [Fact]
    public void Another_branch_brings_its_own_inputs()
    {
        DashboardViewState view = AtForm();
        WorkflowStartViewState start = view.Builds.Start;
        Press(view, ConsoleKey.DownArrow);
        Enter(view, "1.0");
        Press(view, ConsoleKey.UpArrow);
        Press(view, ConsoleKey.RightArrow);
        Assert.Equal("dev", start.Branch);
        Assert.Empty(start.TakeRequests());
        Press(view, ConsoleKey.DownArrow);
        StartRequest first = Assert.Single(start.TakeRequests());
        Assert.Contains("Reading the workflow on dev", Frame(view, 100, 30));
        Press(view, ConsoleKey.UpArrow);
        Enter(view, "feature/x");
        StartRequest second = Assert.Single(start.TakeRequests());
        Assert.Equal(("feature/x", null), (second.Branch, second.Inputs));
        Assert.False(start.Accept(first, null, Release with { Inputs = [] }, null));
        Assert.True(start.Accept(second, null, Release with { Inputs = [Release.Inputs[0], new("new", WorkflowInputType.Text)] }, null));
        Assert.Equal("1.0", start.Value(Release.Inputs[0]));
        Assert.Contains("new", Frame(view, 100, 30));

        // Without the workflow on that branch there is nothing to start.
        Enter(view, "gone");
        Assert.True(start.Accept(Assert.Single(start.TakeRequests()), null, null, null));
        Assert.Contains("can't be started on gone", Frame(view, 100, 30));
        Press(view, ConsoleKey.PageDown);
        Press(view, ConsoleKey.Enter);
        Assert.Equal(StartStep.Form, start.Step);
    }

    [Fact]
    public void Several_repositories_are_offered_and_problems_are_shown()
    {
        DashboardViewState view = View();
        Press(view, 'w');
        Assert.False(view.Builds.Start.IsOpen);
        view.Builds.Update(Loaded() with { Repositories = [Web, Api] });
        Press(view, 'w');
        Assert.Equal(1, view.Builds.Start.Selected);
        Press(view, ConsoleKey.UpArrow);
        Assert.Contains("octo/web", Frame(view, 80, 24));
        Press(view, ConsoleKey.Enter);
        StartRequest request = Assert.Single(view.Builds.Start.TakeRequests());
        Assert.Equal(Web, request.Repository);
        view.Builds.Start.Accept(request, null, null, "No access.");
        Assert.Contains("No access.", Frame(view, 80, 24));
        Press(view, ConsoleKey.Enter);
        Press(view, ConsoleKey.Escape);
        Press(view, ConsoleKey.Enter);
        view.Builds.Start.Accept(view.Builds.Start.TakeRequests()[0], Startable with { Workflows = [] }, null, null);
        Assert.Contains("No workflow has a manual trigger", Frame(view, 100, 24));
    }

    [Fact]
    public async Task Dashboard_starts_a_workflow()
    {
        var client = new Builds();
        var workflows = new Workflows();
        var time = new FakeTimeProvider(Now);
        var monitor = new BuildsMonitor(client, _ => Task.FromResult(new BuildTargets([Api], [])), time);
        var keys = new Keys();
        var console = new TestConsole().Width(100).Height(30);
        var app = new DashboardApp(console, new Source(), keys, time, builds: new(monitor, client, new BrowserLauncher(new Processes(), name => name == "xdg-open"), workflows));
        Task<string?> running = app.RunAsync(TestContext.Current.CancellationToken);
        keys.Add('3');
        await Until(time, () => console.Output.Contains("CI #11", StringComparison.Ordinal));
        keys.Add('w');
        await Until(time, () => console.Output.Contains("Nightly", StringComparison.Ordinal));
        keys.Add(ConsoleKey.Enter);
        keys.Add(ConsoleKey.DownArrow);
        keys.Add(ConsoleKey.Enter);
        await Until(time, () => console.Output.Contains("Start this workflow?", StringComparison.Ordinal));
        keys.Add('y');
        await Until(time, () => console.Output.Contains("Started Nightly on main.", StringComparison.Ordinal));
        Assert.Equal(4, Assert.Single(workflows.Started).Workflow.Id);
        keys.Add('q');
        await Until(time, () => running.IsCompleted);
        await running;
    }

    [Fact]
    public async Task Command_starts_a_workflow_with_its_inputs()
    {
        var client = new Workflows();
        var (exit, output, error) = await WorkflowAsync(client, "run", "release.yml", "--input", "version=1=2", "--branch", "dev", "--yes", "--json");
        Assert.Equal((0, ""), (exit, error));
        var started = Assert.Single(client.Started);
        Assert.Equal("dev", started.Branch);
        Assert.Equal(new Dictionary<string, string> { ["version"] = "1=2" }, started.Inputs);
        using JsonDocument json = JsonDocument.Parse(output);
        Assert.Equal("https://github.com/octo/api/actions/runs/99", json.RootElement.GetProperty("url").GetString());
        Assert.Equal(99, json.RootElement.GetProperty("runId").GetInt64());

        (exit, output, _) = await WorkflowAsync(client, "list", "--json");
        Assert.Equal(0, exit);
        using JsonDocument list = JsonDocument.Parse(output);
        Assert.Equal(2, list.RootElement.GetArrayLength());
        Assert.Equal("Choice", list.RootElement[1].GetProperty("inputs")[1].GetProperty("type").GetString());
        (_, output, _) = await WorkflowAsync(client, "list");
        Assert.Contains("version (required)", output);
    }

    [Theory]
    [InlineData("needs a value. Pass --input version=<value>", "run", "Release", "--yes")]
    [InlineData("Pass --yes to start Release (release.yml) on main in octo/api", "run", "Release", "--input", "version=1")]
    [InlineData("must be one of: stable, beta", "run", "Release", "--input", "version=1", "--input", "channel=x", "--yes")]
    [InlineData("has no input 'other'", "run", "Release", "--input", "other=1", "--yes")]
    [InlineData("--input must be name=value", "run", "Release", "--input", "version", "--yes")]
    [InlineData("has no workflow 'ci.yml' with a manual trigger", "run", "ci.yml", "--yes")]
    [InlineData("cannot be started on 'gone'", "run", "Release", "--branch", "gone", "--yes")]
    [InlineData("--repository must be", "run", "Release", "--repository", "nope")]
    public async Task Command_explains_what_is_missing(string expected, params string[] args)
    {
        var client = new Workflows();
        var (exit, _, error) = await WorkflowAsync(client, args);
        Assert.Equal(1, exit);
        Assert.Contains(expected, error);
        Assert.Empty(client.Started);
    }

    [Fact]
    public async Task Command_asks_for_inputs_and_for_a_yes()
    {
        var client = new Workflows();
        var (exit, output, _) = await WorkflowAsync(client, console =>
        {
            // The workflow, a required text that is left empty first, a choice, a yes, no number, and the final question.
            foreach (string line in ",1.0,stable,y,,y".Split(',')) console.Input.PushTextWithEnter(line);
        }, "run", "release.yml");
        Assert.Equal(0, exit);
        Assert.Contains("One of: stable, beta", output);
        Assert.Contains("count: (empty)", output);
        Assert.Contains("https://github.com/octo/api/actions/runs/99", output);
        Assert.Equal(new Dictionary<string, string> { ["version"] = "1.0", ["channel"] = "stable", ["dry-run"] = "true" }, Assert.Single(client.Started).Inputs);

        client = new();
        (exit, output, _) = await WorkflowAsync(client, console => console.Input.PushTextWithEnter("n"), "run", "nightly.yml");
        Assert.Equal(0, exit);
        Assert.Contains("Nothing was started.", output);
        Assert.Empty(client.Started);
    }

    private static Task<(int Exit, string Output, string Error)> WorkflowAsync(Workflows client, params string[] args) => WorkflowAsync(client, null, args);

    private static async Task<(int Exit, string Output, string Error)> WorkflowAsync(Workflows client, Action<TestConsole>? input, params string[] args)
    {
        var console = new TestConsole().Width(160);
        if (input is not null) { console.Interactive(); input(console); }
        using var error = new StringWriter();
        var services = new ServiceCollection();
        services.AddSingleton(new CommandOutput(console, error, inputRedirected: input is null)).AddSingleton<IWorkflowsClient>(client).AddSingleton<IConfigStore>(new Config())
            .AddSingleton<IRunHistoryStore>(new History()).AddSingleton<IAnsiConsole>(console);
        var app = new CommandApp(new TypeRegistrar(services));
        app.Configure(CommandConfiguration.Configure);
        return (await app.RunAsync(["workflow", .. args], TestContext.Current.CancellationToken), console.Output, error.ToString());
    }

    private sealed class Workflows : IWorkflowsClient
    {
        internal List<(ManualWorkflow Workflow, string Branch, IReadOnlyDictionary<string, string> Inputs)> Started { get; } = [];
        public Task<StartableWorkflows> GetStartableAsync(GitHubRepository repository, CancellationToken cancellationToken = default) => Task.FromResult(Available);
        internal StartableWorkflows Available { get; init; } = Startable;
        public Task<ManualWorkflow?> GetOnBranchAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, CancellationToken cancellationToken = default) =>
            Task.FromResult(branch == "gone" ? null : workflow);
        public Task<long?> StartAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, IReadOnlyDictionary<string, string> inputs, CancellationToken cancellationToken = default)
        {
            Started.Add((workflow, branch, inputs));
            return Task.FromResult<long?>(99);
        }
    }
}
