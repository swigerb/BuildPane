using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed partial class BuildsTabTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);
    private static readonly GitHubRepository Api = GitHubRepository.TryParse("octo/api", out var api) ? api : throw new InvalidOperationException();

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Runs_jobs_steps_and_runners_are_shown(int width, int height)
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded());
        string frame = Frame(view, width, height);
        Assert.Contains("[3 Builds]", frame);
        Assert.Contains("CI #11", frame);
        Assert.Contains("Release #12 (attempt 2)", frame);
        Assert.Contains("octo/api", frame);
        Press(view, ConsoleKey.Enter);
        Assert.Contains("Loading jobs", Frame(view, width, height));
        view.Builds.Update(Loaded() with { JobsRunId = 1, Jobs = MixedJobs() });
        frame = Frame(view, width, height);
        Assert.Contains("local: pc", frame);
        Assert.Contains("GitHub: macos-latest", frame);
        Assert.Contains("needs self-hosted, gpu", frame);
        Assert.Contains("Compile", frame);
        Assert.Contains("Enter live output", frame);
        Press(view, ConsoleKey.DownArrow);
        frame = Frame(view, width, height);
        Assert.Contains("Hosted step", frame);
        Assert.Contains("Enter log in browser", frame);
        Assert.All(frame.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= width));
    }

    [Fact]
    public void Enter_opens_live_output_for_a_local_job_and_the_browser_for_others()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded() with { JobsRunId = 1, Jobs = MixedJobs() });
        Press(view, ConsoleKey.Enter);
        Press(view, ConsoleKey.DownArrow);
        Assert.Equal("https://github.com/octo/api/actions/runs/1/job/102", Assert.Single(Press(view, ConsoleKey.Enter).BrowserRequests).Url);
        Assert.Equal(DashboardTab.Builds, view.Tab);
        Press(view, ConsoleKey.UpArrow);
        Assert.Empty(Press(view, ConsoleKey.Enter).BrowserRequests);
        Assert.Equal(DashboardTab.Overview, view.Tab);
        Assert.Equal("pc", view.FocusedRunnerId);

        // Opened and selected as before; a runner that this dashboard does not supervise has no live output here.
        view.SelectTab(DashboardTab.Builds);
        Assert.Equal(1, view.Builds.Opened?.Id);
        Assert.Single(Press(view, ConsoleKey.Enter, Snapshot() with { Runners = [] }).BrowserRequests);
        Assert.Equal("https://github.com/octo/api/actions/runs/1", Assert.Single(Press(view, 'o').BrowserRequests).Url);
        Press(view, ConsoleKey.Escape);
        Assert.Null(view.Builds.Opened);
        Press(view, ConsoleKey.Escape);
        Assert.Equal(DashboardTab.Overview, view.Tab);
    }

    [Fact]
    public void Enter_opens_the_log_of_a_finished_job_in_the_terminal()
    {
        DashboardViewState view = View();
        WorkflowJob failed = MixedJobs()[1] with { State = BuildState.Failed, CompletedAt = Now };
        view.Builds.Update(Loaded() with { JobsRunId = 1, Jobs = [failed] });
        Press(view, ConsoleKey.Enter);
        Assert.Contains("Enter log ", Frame(view, 100, 30));
        HotkeyController keys = Press(view, ConsoleKey.Enter);
        Assert.Empty(keys.BrowserRequests);
        Assert.Equal(failed.Id, Assert.Single(keys.BuildLogRequests).Id);
        Assert.Contains("Getting the log from GitHub", Frame(view, 100, 30));
        view.Builds.Log.Set(failed.Id + 1, [new(1, Now, "another job")], null);
        Assert.Null(view.Builds.Log.Lines);
        view.Builds.Log.Set(failed.Id, [new(1, Now, "restore"), new(2, Now, "##[error]broken")], null);
        string frame = Frame(view, 100, 30);
        Assert.Contains("restore", frame);
        Assert.Contains("##[error]broken", frame);
        Assert.Equal(1, view.Builds.Log.Found);

        // Keys for the run do nothing while its log covers it.
        foreach (char key in "xcy") Assert.Empty(Press(view, key).BuildRequests);
        Assert.Null(view.Builds.Confirming);
        Assert.Equal(failed.Url, Assert.Single(Press(view, 'o').BrowserRequests).Url);
        view.Builds.SetMessage(1, "Opened in the browser.");
        Assert.Contains("Opened in the browser.", Frame(view, 100, 30));
        Press(view, 'h');
        Assert.DoesNotContain("##[error]broken", Frame(view, 100, 30));
        Press(view, '3');
        Assert.Contains("##[error]broken", Frame(view, 100, 30));
        Press(view, ConsoleKey.Escape);
        Assert.Null(view.Builds.Log.Title);
        Assert.Equal(1, view.Builds.Opened?.Id);
    }

    [Fact]
    public async Task Dashboard_tells_about_a_newer_version()
    {
        var time = new FakeTimeProvider(Now);
        var keys = new Keys();
        var console = new LiveConsole(140, 30);
        var app = new DashboardApp(console, new Source(), keys, time, updates: new Updates());
        Task<string?> running = app.RunAsync(TestContext.Current.CancellationToken);
        await Until(time, () => console.Output.Contains("[BuildPane 7.8.9]", StringComparison.Ordinal) && console.Output.Contains("BuildPane 7.8.9 is available: ", StringComparison.Ordinal));
        keys.Add('q');
        await Until(time, () => running.IsCompleted);
        await running;
    }

    private sealed class Updates : IUpdateChecker
    {
        public Task<ReleaseVersion?> FindAsync(string current, CancellationToken cancellationToken = default) => Task.FromResult(ReleaseVersion.TryParse("7.8.9", out var version) ? version : null);
        public Task<ReleaseVersion?> CheckAsync(string current, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Dashboard_loads_the_log_of_a_hosted_job_and_ends_the_download_with_the_view()
    {
        var client = new Builds { Jobs = [MixedJobs()[1] with { State = BuildState.Succeeded, CompletedAt = Now }] };
        var time = new FakeTimeProvider(Now);
        var monitor = new BuildsMonitor(client, _ => Task.FromResult(new BuildTargets([Api], [])), time);
        var keys = new Keys();
        var console = new LiveConsole(100, 30);
        var app = new DashboardApp(console, new Source(), keys, time, builds: new(monitor, client, new BrowserLauncher(new Processes(), name => name == "xdg-open")));
        Task<string?> running = app.RunAsync(TestContext.Current.CancellationToken);
        keys.Add('3');
        await Until(time, () => console.Output.Contains("CI #11", StringComparison.Ordinal));
        keys.Add(ConsoleKey.Enter);
        await Until(time, () => console.Output.Contains("Hosted step", StringComparison.Ordinal));
        keys.Add(ConsoleKey.Enter);
        await Until(time, () => client.LogRequests.Count == 1);
        keys.Add(ConsoleKey.Escape);
        await Until(time, () => client.LogRequests[0].Token.IsCancellationRequested);
        foreach ((Action<TaskCompletionSource<IReadOnlyList<JobLogLine>?>> answer, string text) in new (Action<TaskCompletionSource<IReadOnlyList<JobLogLine>?>>, string)[]
        {
            (log => log.SetResult(null), "GitHub has no log for this job, or not anymore."),
            (log => log.SetException(new BuildsException(new(BuildsErrorKind.NoAccess, "No rights here."))), "Could not get the log: No rights here."),
            (log => log.SetResult([new(1, Now, "hosted output")]), "hosted output"),
        })
        {
            int before = client.LogRequests.Count;
            keys.Add(ConsoleKey.Enter);
            await Until(time, () => client.LogRequests.Count == before + 1);
            answer(client.LogRequests[^1].Answer);
            await Until(time, () => console.Output.Contains(text, StringComparison.Ordinal));
            keys.Add(ConsoleKey.Escape);
        }
        keys.Add('q');
        await Until(time, () => running.IsCompleted);
        await running;
    }

    [Fact]
    public void Cancel_and_rerun_need_a_yes_and_stay_with_the_run_in_the_question()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded());
        Assert.Empty(Press(view, 'c').BuildRequests);
        Assert.Contains("Cancel CI #11?", Frame(view, 80, 24));
        Assert.Empty(Press(view, 'n').BuildRequests);
        Assert.Null(view.Builds.Confirming);

        Press(view, 'c');
        Press(view, ConsoleKey.DownArrow);
        view.Builds.Update(Loaded() with { Runs = [Run(9, BuildState.Running), Run(3, BuildState.Failed)] });
        Assert.Contains("Cancel CI #11?", Frame(view, 80, 24));
        (WorkflowRun run, BuildAction action) = Assert.Single(Press(view, 'y').BuildRequests);
        Assert.Equal((1, BuildAction.CancelRun), (run.Id, action));

        view.Builds.Update(Loaded());
        Press(view, 'c');
        Press(view, ConsoleKey.Tab);
        Press(view, '3');
        Assert.Empty(Press(view, 'y').BuildRequests);

        while (view.Builds.SelectedRun!.State != BuildState.Failed) Press(view, ConsoleKey.DownArrow);
        Press(view, 'c');
        Assert.Contains("already finished", view.Builds.Message);
        Press(view, 'x');
        Assert.Empty(Press(view, ConsoleKey.Enter).BuildRequests);
        Press(view, '?');
        Assert.False(view.HelpOpen);
        Assert.Equal(BuildAction.RerunFailedJobs, Assert.Single(Press(view, 'y').BuildRequests).Action);
        while (view.Builds.SelectedRun!.State != BuildState.Succeeded) Press(view, ConsoleKey.DownArrow);
        Press(view, 'x');
        Assert.Null(view.Builds.Confirming);
        Assert.Contains("no failed jobs", view.Builds.Message);
    }

    [Fact]
    public void Runner_keys_do_nothing_on_the_builds_tab_and_selection_follows_the_run()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded());
        foreach (char key in new[] { 'r', 'd', 'n' }) Assert.Null(new HotkeyController(new Keys()).Handle(new(key, 0, false, false, false), Snapshot(), view));
        Assert.Null(view.Notice);
        Press(view, ConsoleKey.DownArrow);
        long selected = view.Builds.SelectedRun!.Id;
        view.Builds.Update(Loaded() with { Runs = [Run(50, BuildState.Queued), .. Loaded().Runs] });
        Assert.Equal(selected, view.Builds.SelectedRun!.Id);
        view.Builds.Update(BuildsSnapshot.Empty with { Loaded = true });
        foreach (ConsoleKey key in new[] { ConsoleKey.Enter, ConsoleKey.UpArrow, ConsoleKey.DownArrow }) Press(view, key);
        foreach (char key in new[] { 'o', 'x', 'c' }) Press(view, key);
        Assert.Null(view.Builds.SelectedRun);
    }

    [Fact]
    public void Problems_are_explained_and_known_runs_stay()
    {
        DashboardViewState view = View();
        Assert.Contains("not available", Frame(view, 80, 24));
        view.Builds.Update(BuildsSnapshot.Empty);
        Assert.Contains("Asking GitHub", Frame(view, 80, 24));
        view.Builds.Update(BuildsSnapshot.Empty with { Loaded = true });
        Assert.Contains("settings.repositories", Frame(view, 80, 24));
        BuildsError missing = new(BuildsErrorKind.NotInstalled, "GitHub CLI (gh) is not installed; get it from https://cli.github.com.");
        view.Builds.Update(BuildsSnapshot.Empty with { Loaded = true, RepositoryCount = 2, Errors = [missing, missing] });
        string frame = Frame(view, 80, 24);
        Assert.Contains("gh) is not installed", frame);
        Assert.Single(frame.Split('\n'), line => line.Contains("not installed", StringComparison.Ordinal));
        view.Builds.Update(Loaded() with { UpdatedAt = Now.AddMinutes(-3), Errors = [new(BuildsErrorKind.RateLimited, "Paused.", Api, Now)] });
        frame = Frame(view, 80, 24);
        Assert.Contains("Paused. Next try at", frame);
        Assert.Contains("Updated 3m ago", frame);
        Assert.Contains("CI #11", frame);
        view.SelectTab(DashboardTab.Overview);
        Assert.Contains("Active Job", Frame(view, 80, 24));
    }

    [Fact]
    public void Every_state_and_size_fits_and_external_text_is_cleaned()
    {
        WorkflowRun nasty = Run(1, BuildState.Running) with { Title = "\u001b[31m[red]" + new string('長', 200), Workflow = new string('w', 200), Branch = "b\u202Ex", Actor = null };
        BuildsSnapshot snapshot = Loaded() with
        {
            Runs = [nasty, .. Enum.GetValues<BuildState>().Select((state, index) => Run(100 + index, state))], JobsRunId = 1,
            Jobs = [.. MixedJobs().Select(job => job with { Name = new string('長', 90), Labels = [new string('l', 200)] })],
            Errors = [new(BuildsErrorKind.Other, new string('e', 300))],
        };
        foreach (bool opened in new[] { false, true })
            foreach ((int width, int height) in new[] { (1, 1), (5, 5), (10, 8), (20, 10), (40, 12), (60, 20), (80, 24), (120, 12), (160, 45) })
            {
                DashboardViewState view = View();
                view.Builds.Update(snapshot);
                if (opened) Press(view, ConsoleKey.Enter);
                Press(view, 'c');
                string[] lines = Frame(view, width, height).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.True(lines.Length <= height);
                Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width, $"{width}x{height}: {line}"));
                Assert.All(lines, line => Assert.DoesNotContain(line, character => character is '\u001b' or '\u202e'));
            }
    }

    [Fact]
    public void A_question_is_visible_whenever_it_can_be_answered()
    {
        foreach (bool opened in new[] { false, true })
            foreach (int width in new[] { 60, 80, 120, 160 })
                for (int height = 6; height <= 24; height++)
                {
                    DashboardViewState view = View();
                    view.Builds.Update(Loaded() with { Errors = [new(BuildsErrorKind.Other, "broken")], JobsRunId = 1, Jobs = MixedJobs() });
                    if (opened) Press(view, ConsoleKey.Enter);
                    Press(view, 'c');
                    Assert.Contains("Cancel CI #11? [Y] Yes", Frame(view, width, height));
                }
    }

    [Fact]
    public void Help_and_a_missing_pane_never_hide_a_question()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded());
        Press(view, '?');
        Press(view, 'c');
        Assert.False(view.HelpOpen);
        Assert.Contains("[Y] Yes", Frame(view, 160, 45));
        Assert.Single(Press(view, 'y').BuildRequests);
        Press(view, '?');
        Press(view, ConsoleKey.Escape);
        Assert.Equal((false, DashboardTab.Builds), (view.HelpOpen, view.Tab));

        for (int height = 1; height <= 6; height++)
            foreach (bool late in new[] { false, true })
            {
                view = View();
                view.Builds.Update(Loaded());
                if (late) Press(view, 'c');
                Frame(view, 80, height);
                if (!late) Press(view, 'c');
                bool shown = Frame(view, 80, height).Contains("[Y] Yes", StringComparison.Ordinal);
                Assert.Equal(shown ? 1 : 0, Press(view, 'y').BuildRequests.Count);
                Assert.True(shown || height < 4);
            }
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Alerts_show_in_the_header_the_tabs_and_the_runner_lists(int width, int height)
    {
        DashboardSnapshot snapshot = Alerting();
        DashboardViewState view = View();
        view.SelectTab(DashboardTab.Overview);
        string overview = Frame(view, width, height, snapshot);
        Assert.Contains("! 2 alerts", overview);
        Assert.Contains("Runners !1", overview);
        Assert.Contains("Builds !1", overview);
        Assert.Contains(width == 80 ? "! 1/2 Possibly stuck: build on pc. No new output" : "for 16m. Try: buildpane watch", overview);
        if (width == 160)
        {
            Assert.Contains("! Possibly stuck", overview);
            Assert.Contains("! No matching runner: gpu job", overview);
        }
        Assert.Contains("Try: buildpane watch", overview);
        string next = Frame(view, width, height, snapshot, Now.AddSeconds(5));
        Assert.Contains("! 2/2 No matching runner: gpu job", next);
        Assert.Contains("Try: buildpane runner add", next);
        view.Builds.Update(Loaded());
        view.SelectTab(DashboardTab.Builds);
        string builds = Frame(view, width, height, snapshot);
        Assert.Contains(" ! No matching runner: gpu job. Queued for 12m", builds);
        Assert.Equal(1, builds.Split("Try: buildpane runner add").Length - 1);
        view.SelectTab(DashboardTab.Runners);
        string runners = Frame(view, width, height, snapshot);
        Assert.Contains("! Possibly stuck", runners);
        Assert.Contains("almost no CPU use for 16m. Try: buildpane watch", runners);
        Assert.DoesNotContain("alert", Frame(view, width, height, Snapshot()));
    }

    [Fact]
    public void Alerts_fit_every_terminal_size()
    {
        foreach (DashboardTab tab in Enum.GetValues<DashboardTab>())
            foreach (int width in new[] { 1, 5, 20, 40, 74, 80, 99, 100, 120, 160 })
                for (int height = 1; height <= 45; height += height < 12 ? 1 : 11)
                {
                    DashboardViewState view = View();
                    view.SelectTab(tab);
                    string[] lines = Frame(view, width, height, Alerting()).TrimEnd('\n').Split('\n');
                    Assert.True(lines.Length <= height, $"{tab} {width}x{height}: {lines.Length} lines");
                    Assert.All(lines, line => Assert.True(PaneContent.Cells(line) <= width, $"{tab} {width}x{height}: {line}"));
                }
    }

    [Fact]
    public void A_runner_with_an_alert_is_listed_first_and_hidden_alerts_are_counted()
    {
        DashboardSnapshot snapshot = Alerting();
        RunnerState[] runners = Enumerable.Range(0, 9).Select(index => snapshot.Runners[1] with { RunnerId = "r" + index, Name = "r" + index }).ToArray();
        JobAlert alert = snapshot.Alerts[0];
        snapshot = snapshot with { Runners = runners, Alerts = [alert with { RunnerId = "r7" }] };
        DashboardViewState view = View();
        view.SelectTab(DashboardTab.Overview);
        string frame = Frame(view, 160, 45, snapshot);
        Assert.Matches("r7 +! Possibly stuck", frame);
        Assert.DoesNotContain("with an alert", frame);
        snapshot = snapshot with { Alerts = [.. runners.Select(runner => alert with { RunnerId = runner.RunnerId })] };
        Assert.Contains("+4 more  ! 4 with an alert", Frame(view, 160, 45, snapshot));
    }

    private static DashboardSnapshot Alerting()
    {
        DashboardSnapshot snapshot = Snapshot();
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "pc", JobName = "build", Repository = "octo/api", StartedAt = Now.AddMinutes(-16) };
        return snapshot with
        {
            Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }, snapshot.Runners[1]],
            Alerts =
            [
                new(JobAlertKind.Stuck, "build", "octo/api", "pc", Now.AddMinutes(-16), "No new output and almost no CPU use for 16m", "buildpane watch"),
                new(JobAlertKind.NoMatchingRunner, "gpu job", "octo/api", null, Now.AddMinutes(-12), "Queued for 12m; no runner here serves octo/api with the labels gpu", "buildpane runner add"),
            ],
        };
    }

    [Fact]
    public void Messages_go_away_after_a_while()
    {
        DashboardViewState view = View();
        view.Builds.Update(Loaded(), Now);
        view.Builds.SetMessage(1, "done");
        view.Builds.Update(Loaded(), Now);
        view.Builds.Update(Loaded(), Now.AddSeconds(9));
        Assert.Equal("done", view.Builds.Message);
        view.Builds.Update(Loaded(), Now.AddSeconds(10));
        Assert.Null(view.Builds.Message);
    }

    [Fact]
    public async Task Dashboard_loads_jobs_cancels_and_opens_the_browser_without_blocking()
    {
        var client = new Builds();
        var processes = new Processes();
        var time = new FakeTimeProvider(Now);
        var monitor = new BuildsMonitor(client, _ => Task.FromResult(new BuildTargets([Api], [])), time);
        var keys = new Keys();
        var console = new LiveConsole(100, 30);
        var app = new DashboardApp(console, new Source(), keys, time, builds: new(monitor, client, new BrowserLauncher(processes, name => name == "xdg-open")));
        Task<string?> running = app.RunAsync(TestContext.Current.CancellationToken);
        keys.Add('3');
        await Until(time, () => console.Output.Contains("CI #11", StringComparison.Ordinal));
        keys.Add(ConsoleKey.Enter);
        await Until(time, () => console.Output.Contains("Hosted step", StringComparison.Ordinal) || console.Output.Contains("Compile", StringComparison.Ordinal));
        keys.Add('o');
        await Until(time, () => processes.Detached is not null);
        Assert.Contains("https://github.com/octo/api/actions/runs/1", processes.Detached!.Arguments);
        keys.Add('c');
        keys.Add('y');
        await Until(time, () => console.Output.Contains("Requested cancellation.", StringComparison.Ordinal));
        Assert.Equal([1], client.Canceled);
        keys.Add('q');
        await Until(time, () => running.IsCompleted);
        await running;
    }

    [Fact]
    public void Browser_opens_only_https_and_names_the_address_when_there_is_no_browser()
    {
        Assert.Throws<BuildPaneException>(() => new BrowserLauncher(new Processes()).Open("file:///etc/passwd"));
        if (OperatingSystem.IsLinux())
            Assert.Contains("https://github.com/x", Assert.Throws<BuildPaneException>(() => new BrowserLauncher(new Processes(), _ => false).Open("https://github.com/x")).Message);
    }

    [Fact]
    public async Task Builds_command_prints_a_table_or_json_and_reports_errors_separately()
    {
        var client = new Builds();
        (int exit, string output, string error) = await RunAsync(client);
        Assert.Equal((0, ""), (exit, error));
        Assert.Contains("CI #11", output);
        (exit, output, _) = await RunAsync(client, "--json", "--active");
        Assert.Equal(0, exit);
        using JsonDocument json = JsonDocument.Parse(output);
        JsonElement run = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal(("octo/api", "Running", 1), (run.GetProperty("repository").GetString(), run.GetProperty("state").GetString(), run.GetProperty("id").GetInt32()));
        Assert.Equal("https://github.com/octo/api/actions/runs/1", run.GetProperty("url").GetString());

        client.Failure = new(BuildsErrorKind.NotAuthenticated, "GitHub CLI (gh) is not signed in.");
        (exit, output, error) = await RunAsync(client, "--json");
        Assert.Equal(1, exit);
        Assert.Equal("[]", output.Trim());
        Assert.Contains("not signed in", error);
        Assert.Equal(1, (await RunAsync(client, "--repository", "nope")).Exit);
        Assert.Equal(1, (await RunAsync(client, "--limit", "0")).Exit);
    }

    private static async Task<(int Exit, string Output, string Error)> RunAsync(Builds client, params string[] args)
    {
        var console = new TestConsole().Width(160);
        using var error = new StringWriter();
        var services = new ServiceCollection();
        services.AddSingleton(new CommandOutput(console, error)).AddSingleton<IBuildsClient>(client).AddSingleton<IConfigStore>(new Config())
            .AddSingleton<IRunHistoryStore>(new History()).AddSingleton<TimeProvider>(new FakeTimeProvider(Now)).AddSingleton<IAnsiConsole>(console);
        var app = new CommandApp(new TypeRegistrar(services));
        app.Configure(CommandConfiguration.Configure);
        int exit = await app.RunAsync(["builds", .. args], TestContext.Current.CancellationToken);
        return (exit, console.Output, error.ToString());
    }

    private static async Task Until(FakeTimeProvider time, Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition()) { time.Advance(TimeSpan.FromMilliseconds(200)); await Task.Delay(5, timeout.Token); }
    }

    private static DashboardViewState View()
    {
        var view = new DashboardViewState { Mode = DashboardMode.Attached };
        view.SelectTab(DashboardTab.Builds);
        return view;
    }

    private static HotkeyController Press(DashboardViewState view, char key)
    {
        var controller = new HotkeyController(new Keys());
        controller.Handle(new(key, 0, false, false, false), Snapshot(), view);
        return controller;
    }

    private static HotkeyController Press(DashboardViewState view, ConsoleKey key, DashboardSnapshot? snapshot = null)
    {
        var controller = new HotkeyController(new Keys());
        controller.Handle(new('\0', key, false, false, false), snapshot ?? Snapshot(), view);
        return controller;
    }

    private static string Frame(DashboardViewState view, int width, int height, DashboardSnapshot? snapshot = null, DateTimeOffset? now = null)
    {
        var console = new TestConsole().Width(width).Height(height).SupportsUnicode(true);
        console.Write(DashboardView.Render(snapshot ?? Snapshot(), view, width, height, now ?? Now));
        return console.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static readonly string[] RunnerIds = ["pc", "other"];

    private static DashboardSnapshot Snapshot() => new()
    {
        CapturedAt = Now, StartedAt = Now, Version = "1.2.3", ProcessId = 1,
        Runners = [.. RunnerIds.Select(id => new RunnerState { RunnerId = id, Name = id, Target = "octo/api", Status = RunnerStatus.Listening, ChangedAt = Now })],
    };

    private static WorkflowRun Run(long id, BuildState state) => new()
    {
        Id = id, Repository = Api, State = state, Workflow = "CI", RunNumber = 10 + id, Title = "Fix it", Branch = "dev", Event = "push", Actor = "octocat",
        CreatedAt = Now.AddMinutes(-id), StartedAt = Now.AddMinutes(-id), CompletedAt = state is BuildState.Running or BuildState.Queued ? null : Now,
    };

    private static BuildsSnapshot Loaded() => new()
    {
        Loaded = true, RepositoryCount = 1, UpdatedAt = Now,
        Runs = [Run(1, BuildState.Running), Run(2, BuildState.Failed) with { Workflow = "Release", Attempt = 2 }, Run(3, BuildState.Succeeded)],
    };

    private static WorkflowJob[] MixedJobs() =>
    [
        new() { Id = 101, RunId = 1, Repository = Api, Name = "windows", State = BuildState.Running, RunnerKind = BuildRunnerKind.Local, RunnerId = "pc", RunnerName = "PC",
            StartedAt = Now.AddMinutes(-1), Steps = [new(1, "Compile", BuildState.Running, Now.AddSeconds(-30))] },
        new() { Id = 102, RunId = 1, Repository = Api, Name = "mac", State = BuildState.Running, RunnerKind = BuildRunnerKind.GitHubHosted, Labels = ["macos-latest"], RunnerName = "GitHub Actions 3",
            StartedAt = Now.AddMinutes(-1), Steps = [new(1, "Hosted step", BuildState.Succeeded, Now.AddSeconds(-30), Now)] },
        new() { Id = 103, RunId = 1, Repository = Api, Name = "gpu", State = BuildState.Queued, Labels = ["self-hosted", "gpu"] },
    ];

    private sealed class Keys : IKeyReader
    {
        private readonly ConcurrentQueue<ConsoleKeyInfo> queue = new();
        public void Add(char key) => queue.Enqueue(new(key, 0, false, false, false));
        public void Add(ConsoleKey key) => queue.Enqueue(new('\0', key, false, false, false));
        public bool TryReadKey(out ConsoleKeyInfo key) => queue.TryDequeue(out key);
    }

    private sealed class Builds : IBuildsClient
    {
        internal List<long> Canceled { get; } = [];
        internal BuildsError? Failure { get; set; }
        public Task<IReadOnlyList<WorkflowRun>> GetRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default) =>
            Failure is null ? Task.FromResult(Loaded().Runs) : Task.FromException<IReadOnlyList<WorkflowRun>>(new BuildsException(Failure));
        public Task<IReadOnlyList<WorkflowRun>> GetActiveRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WorkflowRun>>([]);
        public Task<WorkflowRun> GetRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) => Task.FromResult(Run(runId, BuildState.Succeeded));
        public Task<IReadOnlyList<WorkflowJob>> GetJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Jobs);
        internal IReadOnlyList<WorkflowJob> Jobs { get; init; } = MixedJobs();
        internal List<(TaskCompletionSource<IReadOnlyList<JobLogLine>?> Answer, CancellationToken Token)> LogRequests { get; } = [];
        public Task<IReadOnlyList<JobLogLine>?> GetJobLogAsync(GitHubRepository repository, long jobId, CancellationToken cancellationToken = default)
        {
            var answer = new TaskCompletionSource<IReadOnlyList<JobLogLine>?>();
            LogRequests.Add((answer, cancellationToken));
            return answer.Task.WaitAsync(cancellationToken);
        }
        public Task RerunFailedJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CancelRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) { Canceled.Add(runId); return Task.CompletedTask; }
        public GitHubRateLimit? RateLimit(string host) => null;
        public DateTimeOffset? RetryAt(string host) => null;
    }

    private sealed class Processes : IProcessRunner
    {
        internal ProcessSpec? Detached { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) { Detached = spec; return 1; }
    }

    private sealed class Source : IDashboardSource
    {
        public DashboardMode Mode => DashboardMode.Attached;
        public DashboardSnapshot Current => Snapshot();
        public Task<string?> Completion { get; } = new TaskCompletionSource<string?>().Task;
        public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) => Task.FromResult(new DashboardCommandResult(true));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Config : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BuildPaneConfig { Settings = new() { Repositories = ["octo/api"] } });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class History : IRunHistoryStore
    {
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<JobExecution>>([]);
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult(RunHistorySummary.Empty);
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
