using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Doctor;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Platform.Ipc;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Testing;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed partial class CommandTests
{
    [Fact]
    public async Task Runner_pause_and_resume_persist_before_contacting_the_daemon()
    {
        using var setup = new Setup();
        setup.Bridge.Connected = false;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "pause", "configured"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.True(setup.Config.Configuration.Runners[0].Paused);
        int offset = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var status = JsonDocument.Parse(setup.Console.Output[offset..]);
        Assert.Equal("Paused", status.RootElement.GetProperty("snapshot").GetProperty("runners")[0].GetProperty("status").GetString());
        setup.Bridge.Connected = true;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "resume", "configured"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.False(setup.Config.Configuration.Runners[0].Paused);
        Assert.Equal(DashboardCommandKind.ResumeRunner, setup.Bridge.Source.Command!.Kind);
    }

    private static Setup Mixed()
    {
        var setup = new Setup();
        RunnerProfile first = setup.Config.Configuration.Runners[0];
        setup.Config.Configuration = setup.Config.Configuration with { Runners = [first with { Id = "a" }, first with { Id = "b" }, first with { Id = "c", Paused = true }, first with { Id = "off", Enabled = false }] };
        setup.Bridge.Source.Current = setup.Bridge.Source.Current with { Runners = [new() { RunnerId = "b", Name = "b", Target = "owner/repo", Status = RunnerStatus.Busy, ChangedAt = DateTimeOffset.UtcNow,
            CurrentJob = new() { Id = Guid.NewGuid(), RunnerId = "b", JobName = "build", StartedAt = DateTimeOffset.UtcNow } }] };
        return setup;
    }

    [Fact]
    public async Task All_runners_are_paused_except_for_one_that_is_named()
    {
        using Setup setup = Mixed();
        setup.Bridge.Source.Answer = command => command.RunnerId == "a" ? new(false, "No luck.") : new(true);
        Assert.Equal(1, (await setup.Tester.RunAsync(["runner", "pause", "--all", "--yes"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal([new(DashboardCommandKind.PauseRunner, "a"), new(DashboardCommandKind.PauseRunner, "b")], setup.Bridge.Source.Commands);
        Assert.Equal([true, true, true, false], setup.Config.Configuration.Runners.Select(runner => runner.Paused));
        Assert.Contains("Paused 1 of 2 runners.", setup.Console.Output);
        Assert.Contains("a: No luck.", setup.Errors.ToString());
    }

    [Fact]
    public async Task All_runners_are_resumed_with_json_and_without_a_daemon()
    {
        using Setup setup = Mixed();
        setup.Bridge.Connected = false;
        JsonElement result = await JsonAsync(setup, 0, "runner", "resume", "--all", "--yes", "--json");
        JsonElement only = Assert.Single(result.GetProperty("runners").EnumerateArray());
        Assert.Equal(("c", "resumed"), (only.GetProperty("runner").GetString(), only.GetProperty("status").GetString()));
        Assert.All(setup.Config.Configuration.Runners, runner => Assert.False(runner.Paused));
        Assert.Empty((await JsonAsync(setup, 0, "runner", "resume", "--all", "--json")).GetProperty("runners").EnumerateArray());
    }

    [Fact]
    public async Task Pausing_all_asks_with_the_numbers_and_needs_a_clear_target()
    {
        using Setup setup = Mixed();
        Assert.Equal(1, (await setup.Tester.RunAsync(["runner", "pause", "--all"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("Pass --yes to answer: Pause 2 runners? 1 job will finish first.", setup.Errors.ToString());
        foreach (string[] arguments in new string[][] { ["runner", "pause"], ["runner", "pause", "a", "--all"] })
            Assert.Equal(1, (await setup.Tester.RunAsync(arguments, TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("Pass the ID of a runner, or --all.", setup.Errors.ToString());
        Assert.Empty(setup.Bridge.Source.Commands);
        Assert.Equal(1, setup.Config.Configuration.Runners.Count(runner => runner.Paused));
    }

    [Theory]
    [InlineData("yes", 0, true)]
    [InlineData("leaving", 0, true)]
    [InlineData("prompt-yes", 0, true)]
    [InlineData("prompt-no", 0, false)]
    [InlineData("redirected", 1, false)]
    [InlineData("noninteractive", 1, false)]
    [InlineData("idle", 0, false)]
    [InlineData("unknown", 1, false)]
    [InlineData("no-daemon", 0, false)]
    [InlineData("local-watch", 1, false)]
    [InlineData("refused", 1, true)]
    public async Task Runner_cancel_confirms_and_names_the_job(string scenario, int exitCode, bool sent)
    {
        bool prompt = scenario.StartsWith("prompt", StringComparison.Ordinal);
        using var setup = new Setup(inputRedirected: !prompt && scenario != "noninteractive");
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "configured", JobName = "build [red]", StartedAt = DateTimeOffset.UtcNow };
        setup.Bridge.Source.Current = setup.Bridge.Source.Current with { Runners = [new() { RunnerId = "configured", Name = "Configured", Target = "owner/repo",
            Status = RunnerStatus.Busy, ChangedAt = DateTimeOffset.UtcNow, CurrentJob = scenario == "idle" ? null : job }] };
        if (scenario is "no-daemon" or "local-watch") setup.Bridge.Connected = false;
        setup.Lock.Held = scenario == "local-watch";
        if (scenario == "leaving") setup.Config.Configuration = setup.Config.Configuration with { Runners = [] };
        if (scenario == "refused") setup.Bridge.Source.Result = new(false, "That job has already finished.");
        if (prompt || scenario == "redirected") setup.Console.Interactive();
        if (prompt) setup.Console.Input.PushTextWithEnter(scenario == "prompt-yes" ? "y" : "n");
        string[] arguments = ["runner", "cancel", scenario == "unknown" ? "missing" : "configured", .. scenario is "yes" or "leaving" or "refused" ? new[] { "--yes" } : []];
        Assert.Equal(exitCode, (await setup.Tester.RunAsync(arguments, TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(sent ? new DashboardCommand(DashboardCommandKind.CancelJob, "configured", JobId: job.Id) : null, setup.Bridge.Source.Command);
        string output = setup.Console.Output + setup.Errors;
        Assert.Contains(scenario switch
        {
            "yes" or "leaving" or "prompt-yes" => "Canceling job 'build [red]' on configured.",
            "prompt-no" => "Nothing was canceled.",
            "redirected" or "noninteractive" => "Pass --yes",
            "idle" or "no-daemon" => "No active job on configured",
            "unknown" => "Unknown runner.",
            "local-watch" => "local watch",
            _ => "already finished",
        }, output);
    }

    [Fact]
    public async Task Logs_queries_all_matching_jobs_and_last_failed_with_excerpts()
    {
        using var setup = new Setup();
        setup.History.Jobs = [
            new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "one", StartedAt = DateTimeOffset.UtcNow, RunId = 42, Result = JobResult.Failed, FailingStep = "test", LogExcerpt = "error excerpt" },
            new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "two", StartedAt = DateTimeOffset.UtcNow, RunId = 42, Result = JobResult.Canceled }];
        int offset = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["logs", "42", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output[offset..]);
        Assert.Equal(2, json.RootElement.GetArrayLength());
        Assert.Equal("error excerpt", json.RootElement[0].GetProperty("logExcerpt").GetString());
        Assert.Equal(42, setup.History.Query!.RunId);
        Assert.Equal(int.MaxValue, setup.History.Query.Limit);
        Assert.True(setup.History.Query.IncludeExcerpt);
        Assert.Equal(0, (await setup.Tester.RunAsync(["logs", "--last-failed"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("jobs.log", setup.Console.Output);
        Assert.Equal(JobResult.Failed, setup.History.Query!.Result);
        Assert.Equal(1, setup.History.Query.Limit);
        Assert.True(setup.History.Query.IncludeExcerpt);
        Assert.Equal(1, (await setup.Tester.RunAsync(["logs", "42", "--last-failed"], TestContext.Current.CancellationToken)).ExitCode);
    }

    [Fact]
    public async Task Logs_prints_and_searches_the_full_log()
    {
        using var setup = new Setup();
        JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "one", StartedAt = DateTimeOffset.UtcNow, RunId = 42, Result = JobResult.Succeeded };
        setup.History.Jobs = [job, job with { Id = Guid.NewGuid(), JobName = "two" }];
        var store = new BuildPane.Core.History.JobLogStore(setup.Paths, setup.Config, new BuildPane.Core.Logging.LogHub(new BuildPane.Core.Redaction.SecretRedactor(), TimeProvider.System), TimeProvider.System);
        setup.Paths.EnsureCreated();
        using (IJobLogWriter? writer = await store.CreateAsync(job, TestContext.Current.CancellationToken))
        {
            writer!.Write(job.StartedAt, "restore " + new string('x', 200));
            writer.Write(job.StartedAt, "Build FAILED");
        }
        async Task<string> RunAsync(int exit, params string[] arguments)
        {
            int offset = setup.Console.Output.Length;
            Assert.Equal(exit, (await setup.Tester.RunAsync(["logs", .. arguments], TestContext.Current.CancellationToken)).ExitCode);
            return setup.Console.Output[offset..];
        }
        string full = await RunAsync(0, "42", "--full");
        Assert.Contains(new string('x', 200), full);
        Assert.Contains("No full log was kept", full);
        string found = await RunAsync(0, "42", "--search", "failed");
        Assert.Matches(@"(?m)^2: \d\d:\d\d:\d\d Build FAILED", found);
        Assert.DoesNotContain("restore", found);
        Assert.Contains("No line contains this text.", await RunAsync(0, "42", "--search", "missing"));
        using var json = JsonDocument.Parse(await RunAsync(0, "42", "--search", "failed", "--json"));
        JsonElement line = Assert.Single(json.RootElement[0].GetProperty("log").EnumerateArray());
        Assert.Equal((2, "Build FAILED"), (line.GetProperty("number").GetInt32(), line.GetProperty("text").GetString()));
        Assert.Equal(JsonValueKind.Null, json.RootElement[1].GetProperty("log").ValueKind);
        await RunAsync(1, "42", "--search", "");
    }

    [Fact]
    public async Task Logs_prints_excerpt_lines_separately_and_removes_controls()
    {
        using var setup = new Setup();
        setup.History.Jobs = [new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "job", StartedAt = DateTimeOffset.UtcNow,
            RunId = 42, Result = JobResult.Failed, LogExcerpt = "first\u001b[31m red\u001b[0m\r\nsecond\u0007 line\n\nlast line" }];
        int offset = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["logs", "--last-failed"], TestContext.Current.CancellationToken)).ExitCode);
        string text = setup.Console.Output[offset..].ReplaceLineEndings("\n");
        Assert.Contains("first red\nsecond line\n\nlast line\n", text);
        Assert.DoesNotContain("\u001b", text);
        Assert.DoesNotContain("\u0007", text);
        offset = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["logs", "42", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output[offset..]);
        Assert.Equal(setup.History.Jobs[0].LogExcerpt, json.RootElement[0].GetProperty("logExcerpt").GetString());
    }

    [Fact]
    public async Task Stored_history_and_logs_json_omit_steps_even_if_the_store_supplies_them()
    {
        using var setup = new Setup();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        setup.History.Jobs = [
            new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "one", StartedAt = now, RunId = 42, Result = JobResult.Failed,
                FailingStep = "test", LogExcerpt = "error excerpt", Steps = [new(1, "test", StepStatus.Failed, now)] },
            new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "two", StartedAt = now, RunId = 42, Result = JobResult.Canceled }];
        foreach (string[] command in new[] { new[] { "history", "--json" }, new[] { "logs", "42", "--json" }, new[] { "logs", "--last-failed", "--json" } })
        {
            int offset = setup.Console.Output.Length;
            Assert.Equal(0, (await setup.Tester.RunAsync(command, TestContext.Current.CancellationToken)).ExitCode);
            using var json = JsonDocument.Parse(setup.Console.Output[offset..]);
            Assert.True(json.RootElement.GetArrayLength() > 0);
            foreach (JsonElement job in json.RootElement.EnumerateArray())
            {
                Assert.False(job.TryGetProperty("steps", out _));
                Assert.Equal("r", job.GetProperty("runnerId").GetString());
            }
            if (command[0] == "logs") Assert.Equal("error excerpt", json.RootElement[0].GetProperty("logExcerpt").GetString());
        }
    }

    [Fact]
    public async Task History_of_one_run_shows_steps_next_to_their_average()
    {
        using var setup = new Setup();
        setup.Console.Width(160);
        DateTimeOffset now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        setup.History.Jobs = [
            new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "one", StartedAt = now, CompletedAt = now.AddSeconds(95), RunId = 42, Result = JobResult.Succeeded, Steps = [
                new(1, "compile", StepStatus.Succeeded, now, now.AddSeconds(90)) { Average = TimeSpan.FromSeconds(30), Slower = true }, new(2, "sign [x]", StepStatus.Skipped, now, now)] },
            new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "old", StartedAt = now, RunId = 42, Result = JobResult.Failed }];
        Assert.Equal(0, await RunAsync(setup, "history", "42"));
        Assert.Equal((42, true), (setup.History.Query!.RunId, setup.History.Query.IncludeSteps));
        Assert.Contains("Slower than usual", setup.Console.Output);
        Assert.Contains("90s", setup.Console.Output);
        Assert.Contains("30s", setup.Console.Output);
        Assert.Contains("sign [x]", setup.Console.Output);
        Assert.Contains("Steps were not recorded", setup.Console.Output);

        int offset = setup.Console.Output.Length;
        Assert.Equal(0, await RunAsync(setup, "history", "42", "--json"));
        using var json = JsonDocument.Parse(setup.Console.Output[offset..]);
        JsonElement step = json.RootElement[0].GetProperty("steps")[0];
        Assert.Equal(("compile", "00:00:30", true), (step.GetProperty("name").GetString(), step.GetProperty("average").GetString(), step.GetProperty("slower").GetBoolean()));
        Assert.False(json.RootElement[1].TryGetProperty("steps", out _));

        Assert.Equal(1, await RunAsync(setup, "history", "nonsense"));
        setup.History.Jobs = [];
        Assert.Equal(0, await RunAsync(setup, "history", "7"));
        Assert.Contains("No matching runs found", setup.Console.Output);
    }

    [Fact]
    public async Task Status_json_omits_recent_steps_but_preserves_empty_and_populated_live_current_job_steps()
    {
        using var setup = new Setup();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        JobExecution current = new() { Id = Guid.NewGuid(), RunnerId = "configured", JobName = "live", StartedAt = now };
        JobExecution recent = current with { Id = Guid.NewGuid(), JobName = "stored", Steps = [new(1, "stored-step", StepStatus.Succeeded, now)] };
        RunnerState runner = new() { RunnerId = "configured", Name = "Configured", Target = "owner/repo", Status = RunnerStatus.Busy,
            ChangedAt = now, CurrentJob = current, LastJob = recent };
        setup.Bridge.Source.Current = setup.Bridge.Source.Current with { Runners = [runner], RecentRuns = [recent, recent with { Id = Guid.NewGuid(), Steps = [] }] };
        foreach (bool populated in new[] { false, true })
        {
            setup.Bridge.Source.Current = setup.Bridge.Source.Current with { Runners = [runner with { CurrentJob = populated
                ? current with { Steps = [new(1, "live-step", StepStatus.Running, now)] } : current }] };
            int offset = setup.Console.Output.Length;
            Assert.Equal(0, (await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
            using var json = JsonDocument.Parse(setup.Console.Output[offset..]);
            JsonElement snapshot = json.RootElement.GetProperty("snapshot");
            foreach (JsonElement job in snapshot.GetProperty("recentRuns").EnumerateArray()) Assert.False(job.TryGetProperty("steps", out _));
            JsonElement live = snapshot.GetProperty("runners")[0].GetProperty("currentJob");
            Assert.True(live.TryGetProperty("steps", out JsonElement steps));
            Assert.Equal(populated ? 1 : 0, steps.GetArrayLength());
            if (populated) Assert.Equal("live-step", steps[0].GetProperty("name").GetString());
            Assert.Equal("stored-step", snapshot.GetProperty("runners")[0].GetProperty("lastJob").GetProperty("steps")[0].GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task Rerun_requires_authentication_and_passes_repository_and_id_separately()
    {
        using var setup = new Setup();
        setup.History.Jobs = [new() { Id = Guid.NewGuid(), RunnerId = "configured", JobName = "build", StartedAt = DateTimeOffset.UtcNow, RunId = 42, Repository = "owner/repo" }];
        setup.GitHub.Status = GitHubCliStatus.NotInstalled;
        Assert.Equal(1, (await setup.Tester.RunAsync(["rerun", "42"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("not installed", setup.Errors.ToString());
        Assert.Null(setup.Processes.Spec);
        setup.GitHub.Status = GitHubCliStatus.NotAuthenticated;
        Assert.Equal(1, (await setup.Tester.RunAsync(["rerun", "42"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("not authenticated", setup.Errors.ToString());
        setup.GitHub.Status = GitHubCliStatus.Authenticated;
        setup.Processes.Result = new(1, "", "remote denied");
        Assert.Equal(1, (await setup.Tester.RunAsync(["rerun", "42"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("remote denied", setup.Errors.ToString());
        setup.Processes.Result = new(0, "", "");
        Assert.Equal(0, (await setup.Tester.RunAsync(["rerun", "42"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal("gh", setup.Processes.Spec!.FileName);
        Assert.Equal(["run", "rerun", "42", "--failed", "--repo", "owner/repo"], setup.Processes.Spec.Arguments);
    }

    [Fact]
    public async Task Root_and_watch_support_plain_output_and_cancellation()
    {
        using var setup = new Setup();
        setup.Bridge.Source.Complete();
        var root = await setup.Tester.RunAsync(["--no-tui"], TestContext.Current.CancellationToken);
        Assert.Equal(0, root.ExitCode);
        var watch = await setup.Tester.RunAsync(["watch", "--no-tui"], TestContext.Current.CancellationToken);
        Assert.Equal(0, watch.ExitCode);
        Assert.Null(setup.History.Query);
        var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var canceled = await setup.Tester.RunAsync(["watch", "--no-tui"], cancellation.Token);
        Assert.Equal(0, canceled.ExitCode);
        cancellation.Dispose();
    }

    [Fact]
    public async Task Local_first_signal_drains_and_keeps_the_display_running_until_completion()
    {
        using var cancellation = new CancellationTokenSource();
        using var signals = new ShutdownSignals();
        var fleet = new FakeFleet { HoldDrain = true };
        var source = new LocalDashboardSource(fleet, new FakeMetrics(), new FakeHistory(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new FakeLock { Available = true }, fleet, source, signals);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = host.RunAsync(async (local, token) => { entered.TrySetResult(); await local.Completion.WaitAsync(token); }, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        Assert.Equal([StopMode.Drain], fleet.Stops);
        fleet.DrainRelease.TrySetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(StopMode.CancelJobs, fleet.Stops);
    }

    [Fact]
    public async Task Local_second_signal_cancels_an_active_drain()
    {
        using var cancellation = new CancellationTokenSource();
        using var signals = new ShutdownSignals();
        var fleet = new FakeFleet { HoldDrain = true };
        var source = new LocalDashboardSource(fleet, new FakeMetrics(), new FakeHistory(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new FakeLock { Available = true }, fleet, source, signals);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = host.RunAsync(async (local, token) => { entered.TrySetResult(); await local.Completion.WaitAsync(token); }, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        signals.Force();
        await fleet.ForceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(StopMode.Drain, fleet.Stops);
        Assert.Contains(StopMode.CancelJobs, fleet.Stops);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_remove_explains_the_wait_and_force_cancels_the_job(bool force)
    {
        using var setup = new Setup();
        string[] arguments = force ? ["runner", "remove", "configured", "--force"] : ["runner", "remove", "configured"];
        Assert.Equal(0, (await setup.Tester.RunAsync(arguments, TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(force ? StopMode.CancelJobs : StopMode.Drain, setup.Manager.RemovalMode);
        Assert.Contains(force ? "canceling its active job" : "an active job finishes first", setup.Console.Output);
        Assert.Contains("Removed configured.", setup.Console.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_add_says_when_a_running_instance_picks_the_runner_up(bool running)
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Lock.Held = running;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "add", "--name", "demo", "--repo", "owner/repo"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(running, setup.Console.Output.Contains("starts the new runner within a few seconds", StringComparison.Ordinal));
        Assert.DoesNotContain("restart", setup.Console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Runner_commands_and_startup_are_wired_to_fakes()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        var add = await setup.Tester.RunAsync(["runner", "add", "--name", "demo", "--repo", "owner/repo", "--labels", "one,two", "--ephemeral"], TestContext.Current.CancellationToken);
        Assert.Equal(0, add.ExitCode);
        Assert.Equal("demo", setup.Manager.Request!.Name);
        Assert.Equal(["one", "two"], setup.Manager.Request.Labels);
        Assert.True(setup.Manager.Request.Ephemeral);
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "list", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var list = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal("configured", list.RootElement[0].GetProperty("id").GetString());
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "update", "configured"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal("configured", setup.Manager.Updated);
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "remove", "configured", "--local-only"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.True(setup.Manager.LocalOnly);
        Assert.Equal(0, (await setup.Tester.RunAsync(["startup", "enable", "--mode", "background"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(StartupMode.Background, setup.Startup.Mode);
        Assert.Equal(0, (await setup.Tester.RunAsync(["startup", "status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(0, (await setup.Tester.RunAsync(["startup", "disable"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.False(setup.Startup.Enabled);
    }

    [Fact]
    public async Task Init_and_runner_add_end_with_yaml_for_exact_labels_and_group()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "add", "--name", "demo", "--repo", "owner/repo", "--labels", "gpu,true,has: colon,it's"], TestContext.Current.CancellationToken)).ExitCode);
        string output = setup.Console.Output;
        string os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        string architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "ARM64" : "X64";
        Assert.EndsWith($"runs-on: [self-hosted, {os}, {architecture}, gpu, 'true', 'has: colon', 'it''s']\n", output.Replace("\r\n", "\n", StringComparison.Ordinal));
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["init", "--repo", "owner/repo", "--name", "demo", "--group", "team: dev"], TestContext.Current.CancellationToken)).ExitCode);
        output = setup.Console.Output[start..].Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.EndsWith($"runs-on:\n  group: 'team: dev'\n  labels: [self-hosted, {os}, {architecture}]\n", output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workflow_hint_long_labels_and_group_are_not_split_by_the_console(bool grouped)
    {
        using var setup = new Setup();
        setup.Console.Width(80);
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        const string labels = "gpu,cuda-12,large-memory,team-platform,visual-studio-2026,android";
        const string group = "team-platform-and-visual-studio-2026-and-android-and-large-memory-runners";
        string[] arguments = ["runner", "add", "--name", "demo", "--repo", "owner/repo", "--labels", labels];
        if (grouped) arguments = [.. arguments, "--group", group];

        Assert.Equal(0, (await setup.Tester.RunAsync(arguments, TestContext.Current.CancellationToken)).ExitCode);

        string os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        string architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "ARM64" : "X64";
        string expected = $"self-hosted, {os}, {architecture}, gpu, cuda-12, large-memory, team-platform, visual-studio-2026, android";
        string output = setup.Console.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.EndsWith(grouped ? $"runs-on:\n  group: {group}\n  labels: [{expected}]\n" : $"runs-on: [{expected}]\n", output);
    }

    [Fact]
    public async Task Public_repositories_require_confirmation_and_tokens_never_use_arguments()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Public;
        var refused = await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/public"], TestContext.Current.CancellationToken);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("SECURITY WARNING", setup.Errors.ToString());
        Assert.Contains("--allow-public", setup.Errors.ToString());
        Assert.Null(setup.Manager.Request);
        Assert.Equal("", setup.Console.Output);
        var accepted = await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/public", "--allow-public", "--token-stdin"], TestContext.Current.CancellationToken);
        Assert.Equal(0, accepted.ExitCode);
        Assert.Equal("private-token", setup.Manager.Request!.RegistrationToken!.Reveal());
        Assert.DoesNotContain("private-token", setup.Console.Output);
        Assert.DoesNotContain("private-token", setup.Errors.ToString());
        Assert.Contains("SECURITY WARNING", setup.Errors.ToString());
    }

    [Fact]
    public async Task Init_wizard_uses_interactive_prompts_and_optional_startup()
    {
        using var setup = new Setup();
        setup.Console.Interactive();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("owner/repo");
        setup.Console.Input.PushTextWithEnter("wizard");
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("");
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("n");
        var result = await setup.Tester.RunAsync(["init"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("wizard", setup.Manager.Request!.Name);
        Assert.False(setup.Manager.Request.Ephemeral);
        Assert.False(setup.Startup.Enabled);
    }

    [Fact]
    public async Task Init_validates_startup_before_contacting_github_or_registering()
    {
        using var setup = new Setup();
        var result = await setup.Tester.RunAsync(["init", "--repo", "owner/repo", "--startup", "invalid"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Invalid value 'invalid'. Expected Interactive, Background.", setup.Errors.ToString());
        Assert.Equal(0, setup.GitHub.VisibilityCalls);
        Assert.Null(setup.Manager.Request);
        Assert.False(setup.Startup.Enabled);
    }

    [Fact]
    public async Task Init_rejects_platform_unsupported_startup_before_contacting_github_or_registering()
    {
        using var setup = new Setup();
        setup.Startup.Modes = [StartupMode.Background];
        var result = await setup.Tester.RunAsync(["init", "--repo", "owner/repo", "--startup", "INTERACTIVE"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Startup mode 'interactive' is not supported on this platform. Supported modes: background.", setup.Errors.ToString());
        Assert.Equal(0, setup.GitHub.VisibilityCalls);
        Assert.Null(setup.Manager.Request);
        Assert.False(setup.Startup.Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Init_prompt_offers_only_platform_supported_modes(bool windows)
    {
        using var setup = new Setup();
        setup.Startup.Modes = windows ? [StartupMode.Background, StartupMode.Interactive] : [StartupMode.Background];
        setup.Console.Interactive();
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("y");
        if (windows) setup.Console.Input.PushKey(ConsoleKey.DownArrow);
        setup.Console.Input.PushKey(ConsoleKey.Enter);
        var result = await setup.Tester.RunAsync(["init", "--repo", "owner/repo", "--name", "wizard", "--ephemeral", "--labels", "one"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Startup mode", setup.Console.Output);
        Assert.Contains("background", setup.Console.Output);
        if (windows) Assert.Contains("interactive", setup.Console.Output);
        else Assert.DoesNotContain("interactive", setup.Console.Output);
        Assert.Equal(windows ? StartupMode.Interactive : StartupMode.Background, setup.Startup.Mode);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task Init_rejects_empty_token_stdin_before_contacting_github_or_registering(string token)
    {
        using var setup = new Setup(input: token);
        var result = await setup.Tester.RunAsync(["init", "--repo", "owner/repo", "--token-stdin"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Registration token from standard input is empty.", setup.Errors.ToString());
        Assert.Equal(0, setup.GitHub.VisibilityCalls);
        Assert.Null(setup.Manager.Request);
    }

    [Fact]
    public async Task Init_accepts_valid_startup_and_trimmed_token_before_enabling_startup()
    {
        using var setup = new Setup(input: "  token-value\n");
        var result = await setup.Tester.RunAsync(["init", "--repo", "owner/repo", "--token-stdin", "--startup", "interactive"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("token-value", setup.Manager.Request!.RegistrationToken!.Reveal());
        Assert.Equal(StartupMode.Interactive, setup.Startup.Mode);
        Assert.True(setup.Startup.Enabled);
    }

    [Fact]
    public async Task Status_shows_alerts_and_works_without_gh()
    {
        using var setup = new Setup();
        setup.Bridge.Source.Current = setup.Bridge.Source.Current with
        {
            Alerts = [new(JobAlertKind.Slow, "build", "o/r", "configured", DateTimeOffset.UnixEpoch, "Running for 9m, usually takes 4m", "buildpane watch")],
        };
        setup.Processes.Result = new(4, "", "To get started with GitHub CLI, please run:  gh auth login");
        Assert.Equal(0, (await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var status = JsonDocument.Parse(setup.Console.Output);
        JsonElement alert = Assert.Single(status.RootElement.GetProperty("snapshot").GetProperty("alerts").EnumerateArray());
        Assert.Equal(("Slow", "Running for 9m, usually takes 4m", "buildpane watch"),
            (alert.GetProperty("kind").GetString(), alert.GetProperty("reason").GetString(), alert.GetProperty("command").GetString()));
        Assert.DoesNotContain("not checked", setup.Errors.ToString());
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["status"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("! Slow: build on configured.", setup.Console.Output[start..]);
    }

    [Theory]
    [InlineData(ColorTheme.Auto, "10")]
    [InlineData(ColorTheme.Light, "22")]
    [InlineData(ColorTheme.Colorblind, "75")]
    public async Task Stats_charts_use_the_theme(ColorTheme theme, string color)
    {
        using var setup = new Setup();
        setup.Config.Configuration = setup.Config.Configuration with { Settings = new() { Theme = theme } };
        setup.Console.SupportsAnsi(true).Colors(ColorSystem.TrueColor).EmitAnsiSequences();
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains($"\e[38;5;{color}m", setup.Console.Output);
    }

    [Fact]
    public async Task Status_warns_about_a_paused_runner_that_becomes_too_old()
    {
        using var setup = new Setup();
        RunnerProfile runner = setup.Config.Configuration.Runners[0] with { Paused = true, InstallDirectory = Path.Combine(setup.Paths.DataDirectory, "runner") };
        setup.Config.Configuration = setup.Config.Configuration with { Runners = [runner] };
        Directory.CreateDirectory(Path.Combine(runner.InstallDirectory, "bin"));
        // Any library has a version.
        File.Copy(typeof(CommandTests).Assembly.Location, Path.Combine(runner.InstallDirectory, "bin", "Runner.Listener.dll"));
        string version = typeof(CommandTests).Assembly.GetName().Version!.ToString(3);
        setup.GitHub.Support = new(DateTimeOffset.UnixEpoch);
        Assert.Equal(0, (await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var status = JsonDocument.Parse(setup.Console.Output);
        JsonElement support = Assert.Single(status.RootElement.GetProperty("snapshot").GetProperty("runnerSupport").EnumerateArray());
        Assert.Equal((runner.Id, version), (support.GetProperty("runnerId").GetString(), support.GetProperty("version").GetString()));
        Assert.Equal(DateTimeOffset.UnixEpoch, support.GetProperty("endsAt").GetDateTimeOffset());
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["status"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains($"! Run 'buildpane runner update {runner.Id}'", setup.Console.Output[start..]);
    }

    [Fact]
    public async Task Status_history_and_stats_json_is_clean()
    {
        using var setup = new Setup();
        var status = await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, status.ExitCode);
        using var parsed = JsonDocument.Parse(setup.Console.Output);
        Assert.True(parsed.RootElement.GetProperty("daemonRunning").GetBoolean());
        Assert.Equal("configured", parsed.RootElement.GetProperty("configuredRunners")[0].GetProperty("id").GetString());
        int start = setup.Console.Output.Length;
        var history = await setup.Tester.RunAsync(["history", "--json", "--limit", "2", "--result", "Succeeded"], TestContext.Current.CancellationToken);
        Assert.Equal(0, history.ExitCode);
        using var jobs = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal("build", jobs.RootElement[0].GetProperty("jobName").GetString());
        Assert.Equal(2, setup.History.Query!.Limit);
        start = setup.Console.Output.Length;
        var stats = await setup.Tester.RunAsync(["stats", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, stats.ExitCode);
        using var totals = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal(1, totals.RootElement.GetProperty("totalRuns").GetInt32());
    }

    [Fact]
    public async Task Clean_command_json_and_status_total_work_are_wired()
    {
        using var setup = new Setup();
        string install = Path.Combine(setup.Paths.RunnersDirectory, "test");
        string work = Path.Combine(install, "_work");
        Directory.CreateDirectory(Path.Combine(work, "repo"));
        string file = Path.Combine(work, "repo", "file"); File.WriteAllText(file, "12345");
        setup.Config.Configuration = new() { Runners = [new() { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = install }] };
        setup.Lock.RunnerAvailable = true;
        int start = setup.Console.Output.Length;
        var status = await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, status.ExitCode);
        using var statusJson = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal(5, statusJson.RootElement.GetProperty("workBytes").GetInt64());
        start = setup.Console.Output.Length;
        var clean = await setup.Tester.RunAsync(["clean", "--runner", "r", "--older-than", "0", "--dry-run", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, clean.ExitCode);
        using var cleanJson = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.True(cleanJson.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.Equal(5, cleanJson.RootElement.GetProperty("reclaimedBytes").GetInt64());
        Assert.True(File.Exists(file));
        setup.Lock.RunnerAvailable = false;
        start = setup.Console.Output.Length;
        var busy = await setup.Tester.RunAsync(["clean", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, busy.ExitCode);
        using var busyJson = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Contains("buildpane stop", busyJson.RootElement.GetProperty("skipped")[0].GetProperty("reason").GetString());
        setup.Lock.RunnerAvailable = true;
        setup.Config.Configuration = setup.Config.Configuration with { Runners = [setup.Config.Configuration.Runners[0] with { WorkDirectory = install }] };
        start = setup.Console.Output.Length;
        var failure = await setup.Tester.RunAsync(["clean", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(1, failure.ExitCode);
        using var failureJson = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.True(failureJson.RootElement.GetProperty("hasFailures").GetBoolean());
    }

    [Fact]
    public async Task Status_prefers_complete_daemon_work_sizes_and_bounds_uncached_scans()
    {
        using var setup = new Setup();
        string install = Path.Combine(setup.Paths.RunnersDirectory, "measured");
        string work = Path.Combine(install, "_work");
        setup.Config.Configuration = new() { Runners = [new() { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = install }] };
        setup.Bridge.Source.Current = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
            Version = "1", ProcessId = 1, Host = new() { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 10,
                Disks = [new(work, 1, 2, false) { WorkBytes = 1234 }] } };
        int start = setup.Console.Output.Length;
        var status = await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, status.ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal(1234, json.RootElement.GetProperty("workBytes").GetInt64());
        Assert.Null(CommandHelpers.MeasuredWorkSize(setup.Config.Configuration, setup.Bridge.Source.Current with { Host = new()
            { SampledAt = DateTimeOffset.UtcNow, Disks = [new(work, 1, 2, false)] } }));
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "file"), "data");
        Assert.Null(await CommandHelpers.WorkSizeAsync(setup.Config.Configuration, TestContext.Current.CancellationToken, TimeSpan.Zero));
    }

    [Fact]
    public async Task Empty_status_and_runner_list_show_the_same_hint_and_default_disk()
    {
        using var setup = new Setup();
        setup.Config.Configuration = new();
        setup.Bridge.Connected = false;
        setup.Metrics.Snapshot = new() { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 12.5,
            MemoryUsedBytes = 1_500_000_000, MemoryTotalBytes = 8_000_000_000,
            Disks = [new("default-drive", 7L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, false)] };
        Assert.Equal(0, (await setup.Tester.RunAsync(["status"], TestContext.Current.CancellationToken)).ExitCode);
        string status = setup.Console.Output;
        Assert.Contains("No runners configured. Run 'buildpane init' to add one.", status);
        Assert.Contains("12.5%", status);
        Assert.Contains("1.5/8.0 GB", status);
        Assert.Contains("7.5 GB", status);
        Assert.Equal([setup.Paths.RunnersDirectory], setup.Metrics.DiskPaths);
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "list"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal("No runners configured. Run 'buildpane init' to add one.", setup.Console.Output[start..].Trim());
        start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal(0, json.RootElement.GetProperty("configuredRunners").GetArrayLength());
        Assert.Equal("default-drive", json.RootElement.GetProperty("snapshot").GetProperty("host").GetProperty("disks")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Status_json_takes_two_cpu_samples_for_local_and_attached_empty_metrics()
    {
        using var setup = new Setup();
        setup.Config.Configuration = new();
        setup.Bridge.Connected = false;
        setup.Metrics.CpuOnSecondSample = true;
        setup.Metrics.Snapshot = new() { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 42.5, Disks = [new("default-drive", 1, 2, false)] };
        Assert.Equal(0, (await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var local = JsonDocument.Parse(setup.Console.Output);
        Assert.Equal(42.5, local.RootElement.GetProperty("snapshot").GetProperty("host").GetProperty("cpuPercent").GetDouble());
        Assert.Equal(2, setup.Metrics.Samples);

        using var attachedSetup = new Setup();
        attachedSetup.Config.Configuration = new();
        attachedSetup.Metrics.CpuOnSecondSample = true;
        attachedSetup.Metrics.Snapshot = new() { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 42.5, Disks = [new("default-drive", 1, 2, false)] };
        Assert.Equal(0, (await attachedSetup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var attached = JsonDocument.Parse(attachedSetup.Console.Output);
        Assert.True(attached.RootElement.GetProperty("daemonRunning").GetBoolean());
        Assert.Equal(42.5, attached.RootElement.GetProperty("snapshot").GetProperty("host").GetProperty("cpuPercent").GetDouble());
        Assert.Equal(2, attachedSetup.Metrics.Samples);
    }

    [Fact]
    public async Task Stats_lists_slower_and_flaky_jobs()
    {
        using var setup = new Setup();
        setup.Console.Width(160);
        setup.History.Summary = new() { TotalRuns = 40, SlowerJobs = [new("octo/api", "CI", "test", TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(150))],
            FlakyJobs = [new("octo/web", "CI", "e2e [red]", 2, 9, DateTimeOffset.UtcNow) { LastFailedRunId = 4711 }] };
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
        foreach (string text in new[] { "01:40", "02:30", "+50%", "e2e [red]", "2 of 9", "4711" }) Assert.Contains(text, setup.Console.Output);
        JsonElement json = await JsonAsync(setup, 0, "stats", "--json");
        Assert.Equal("test", json.GetProperty("slowerJobs")[0].GetProperty("job").GetString());
        Assert.Equal(2, json.GetProperty("flakyJobs")[0].GetProperty("flakyCommits").GetInt32());
    }

    [Fact]
    public async Task Stats_shows_run_counts_and_rates_without_repository_metadata()
    {
        using var setup = new Setup();
        setup.History.Summary = new() { TotalRuns = 4, Succeeded = 3, Failed = 1 };
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
        string output = setup.Console.Output;
        Assert.Contains("Run results (percent of all runs):", output);
        Assert.Contains("Succeeded (75.0%)", output);
        Assert.Contains("Failed (25.0%)", output);
        Assert.Contains("Other (0.0%)", output);
        Assert.Contains("Linux 1x", output);
        Assert.Contains("Windows 2x", output);
        Assert.Contains("macOS 10x", output);
        setup.History.Summary = setup.History.Summary with { Repositories = [new("owner/repo", 4, 3, 1, TimeSpan.Zero, 0)] };
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("owner/repo", setup.Console.Output[start..]);
    }

    [Fact]
    public async Task Stats_passes_limit_and_filters_to_history()
    {
        using var setup = new Setup();
        var result = await setup.Tester.RunAsync(["stats", "--limit", "2", "--repo", "octo/api", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, setup.History.SummaryQuery!.Limit);
        Assert.Equal("octo/api", setup.History.SummaryQuery.Repository);
        using var json = JsonDocument.Parse(setup.Console.Output);
        Assert.Equal(1, json.RootElement.GetProperty("totalRuns").GetInt32());
    }

    [Fact]
    public async Task Stats_separates_runtime_billable_and_estimates_overall_and_per_repository_and_preserves_json()
    {
        using var setup = new Setup();
        setup.History.Summary = new()
        {
            TotalRuns = 3, Succeeded = 2, Failed = 1, AverageDuration = TimeSpan.FromSeconds(20),
            TotalDuration = TimeSpan.FromSeconds(61), BillableMinutesSaved = 2, LinuxEquivalentMinutesSaved = 20, DollarsSaved = 1234.5m, UnpricedRuns = 2,
            Repositories = [new("octo/api", 3, 2, 1, TimeSpan.FromSeconds(20), 20) { TotalDuration = TimeSpan.FromSeconds(61), BillableMinutesSaved = 2, DollarsSaved = 0.004m }],
        };
        setup.Config.Configuration = setup.Config.Configuration with { Settings = new() { MinuteMultipliers = new() { Linux = 1.5m, Windows = 3m, MacOS = 8m }, MinutePrices = new() { Windows = 0.5m } } };
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
        string output = setup.Console.Output;
        Assert.Contains("Wall-clock runtime", output);
        Assert.Contains("Billable minutes", output);
        Assert.Contains("Est. minutes saved", output);
        Assert.Contains("01:01", output);
        Assert.Contains("Linux 1.5x", output);
        Assert.Contains("Windows 3x", output);
        Assert.Contains("macOS 8x", output);
        Assert.Contains("$1,234.50", output);
        Assert.Contains("<$0.01", output);
        Assert.Contains("Linux $0.006 (Arm $0.005)  Windows $0.5 (Arm $0.010)", output);
        Assert.Contains("2 older runs have no price", output);
        Assert.Contains("octo/api", output);
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output[start..]);
        JsonElement totals = json.RootElement;
        Assert.Equal(3, totals.GetProperty("totalRuns").GetInt32());
        Assert.Equal("00:01:01", totals.GetProperty("totalDuration").GetString());
        Assert.Equal(2, totals.GetProperty("billableMinutesSaved").GetInt32());
        Assert.Equal(20, totals.GetProperty("linuxEquivalentMinutesSaved").GetDecimal());
        Assert.Equal(1.5m, totals.GetProperty("minuteMultipliers").GetProperty("linux").GetDecimal());
        Assert.Equal(3, totals.GetProperty("minuteMultipliers").GetProperty("windows").GetDecimal());
        Assert.Equal(8, totals.GetProperty("minuteMultipliers").GetProperty("macOS").GetDecimal());
        Assert.Equal(1234.5m, totals.GetProperty("dollarsSaved").GetDecimal());
        Assert.Equal(2, totals.GetProperty("unpricedRuns").GetInt32());
        Assert.Equal(0.5m, totals.GetProperty("minutePrices").GetProperty("windows").GetDecimal());
        Assert.Equal(0.062m, totals.GetProperty("minutePrices").GetProperty("macOS").GetDecimal());
        JsonElement repository = totals.GetProperty("repositories")[0];
        Assert.Equal("00:01:01", repository.GetProperty("totalDuration").GetString());
        Assert.Equal(2, repository.GetProperty("billableMinutesSaved").GetInt32());
        Assert.Equal(20, repository.GetProperty("linuxEquivalentMinutesSaved").GetDecimal());
    }

    [Fact]
    public async Task Stats_formats_wall_clock_runtime_over_twenty_four_hours_overall_and_per_repository()
    {
        using var setup = new Setup();
        setup.History.Summary = new()
        {
            TotalRuns = 2, Succeeded = 2, TotalDuration = TimeSpan.FromHours(123) + TimeSpan.FromMinutes(24),
            Repositories = [new("octo/api", 2, 2, 0, TimeSpan.Zero, 0) { TotalDuration = TimeSpan.FromHours(25) + TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3) }],
        };
        Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
        string output = setup.Console.Output;
        Assert.Contains("123:24:00", output);
        Assert.Contains("25:02:03", output);
        Assert.DoesNotContain("444240s", output);
        Assert.DoesNotContain("90123s", output);
    }

    [Fact]
    public async Task Stats_keeps_text_and_json_totals_when_config_json_is_invalid()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        var paths = new AppPaths(root);
        try
        {
            paths.EnsureCreated();
            await File.WriteAllTextAsync(paths.ConfigFile, "{broken", TestContext.Current.CancellationToken);
            using var setup = new Setup(paths: paths, config: new JsonConfigStore(paths));
            setup.History.Summary = new()
            {
                TotalRuns = 3, Succeeded = 2, Failed = 1, BillableMinutesSaved = 7, LinuxEquivalentMinutesSaved = 14,
                Repositories = [new("octo/api", 3, 2, 1, TimeSpan.Zero, 14)],
            };
            Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
            string text = setup.Console.Output;
            Assert.Contains("Runs", text);
            Assert.Contains("Billable minutes", text);
            Assert.Contains("octo/api", text);
            Assert.Contains("Multipliers: unavailable", text);
            Assert.DoesNotContain("Linux 1x", text);
            Assert.Equal("", setup.Errors.ToString());

            int start = setup.Console.Output.Length;
            Assert.Equal(0, (await setup.Tester.RunAsync(["stats", "--json"], TestContext.Current.CancellationToken)).ExitCode);
            using var json = JsonDocument.Parse(setup.Console.Output[start..]);
            JsonElement totals = json.RootElement;
            Assert.Equal(3, totals.GetProperty("totalRuns").GetInt32());
            Assert.Equal(7, totals.GetProperty("billableMinutesSaved").GetInt32());
            Assert.Equal(14, totals.GetProperty("linuxEquivalentMinutesSaved").GetDecimal());
            Assert.Equal("octo/api", totals.GetProperty("repositories")[0].GetProperty("repository").GetString());
            Assert.Equal(JsonValueKind.Null, totals.GetProperty("minuteMultipliers").ValueKind);
            Assert.Equal("", setup.Errors.ToString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Plain_stats_counts_more_than_fifty_saved_runs_in_table_and_json_but_history_defaults_to_fifty()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            using var history = new SqliteRunHistoryStore(paths);
            for (int index = 0; index < 75; index++)
            {
                DateTimeOffset start = DateTimeOffset.UtcNow.AddMinutes(-index);
                await history.SaveAsync(new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = start,
                    CompletedAt = start.AddMinutes(1), Result = JobResult.Succeeded, Saved = new(1, 1) }, TestContext.Current.CancellationToken);
            }
            using var setup = new Setup(history: history);
            Assert.Equal(0, (await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken)).ExitCode);
            string table = setup.Console.Output;
            Assert.Contains("75", table);
            Assert.Contains("Run results (percent of all runs):", table);
            Assert.Contains("Succeeded (100.0%)", table);
            int startIndex = setup.Console.Output.Length;
            Assert.Equal(0, (await setup.Tester.RunAsync(["stats", "--json"], TestContext.Current.CancellationToken)).ExitCode);
            using var stats = JsonDocument.Parse(setup.Console.Output[startIndex..]);
            Assert.Equal(75, stats.RootElement.GetProperty("totalRuns").GetInt32());
            Assert.Equal(75, stats.RootElement.GetProperty("billableMinutesSaved").GetInt32());
            startIndex = setup.Console.Output.Length;
            Assert.Equal(0, (await setup.Tester.RunAsync(["history", "--json"], TestContext.Current.CancellationToken)).ExitCode);
            using var recent = JsonDocument.Parse(setup.Console.Output[startIndex..]);
            Assert.Equal(50, recent.RootElement.GetArrayLength());
            startIndex = setup.Console.Output.Length;
            Assert.Equal(0, (await setup.Tester.RunAsync(["stats", "--limit", "2"], TestContext.Current.CancellationToken)).ExitCode);
            table = setup.Console.Output[startIndex..];
            Assert.Contains("Run results (percent of selected runs):", table);
            Assert.DoesNotContain("all runs", table);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Runner_help_describes_every_subcommand_and_add_has_a_description()
    {
        using var setup = new Setup();
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "--help"], TestContext.Current.CancellationToken)).ExitCode);
        string output = setup.Console.Output;
        Assert.Contains("Download and register", output);
        Assert.Contains("List configured runners", output);
        Assert.Contains("Unregister and remove", output);
        Assert.Contains("Update a configured runner", output);
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "add", "--help"], TestContext.Current.CancellationToken)).ExitCode);
        output = setup.Console.Output[start..];
        Assert.Contains("DESCRIPTION", output);
        Assert.Contains("Download and register", output);
    }

    [Fact]
    public async Task Start_stop_and_daemon_use_bridge_and_report_failures()
    {
        using var setup = new Setup();
        Assert.Equal(0, (await setup.Tester.RunAsync(["start"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(0, (await setup.Tester.RunAsync(["stop", "--force"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(StopMode.CancelJobs, setup.Bridge.Source.Command!.StopMode);
        setup.Bridge.Connected = false;
        Assert.Equal(0, (await setup.Tester.RunAsync(["stop"], TestContext.Current.CancellationToken)).ExitCode);
        setup.Bridge.Connected = true;
        Assert.Equal(1, (await setup.Tester.RunAsync(["daemon"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("already running", setup.Errors.ToString());
    }

    [Fact]
    public async Task Watch_status_and_stop_still_work_with_an_overlong_unix_socket_path()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Named pipes do not have a Unix socket path limit.");
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), new string('a', 120)));
        using var setup = new Setup(paths: paths, realBridge: true);
        setup.Config.Configuration = new();
        var status = await setup.Tester.RunAsync(["status"], TestContext.Current.CancellationToken);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("Daemon: not running", setup.Console.Output);
        var stop = await setup.Tester.RunAsync(["stop"], TestContext.Current.CancellationToken);
        Assert.Equal(0, stop.ExitCode);
        Assert.Contains("No daemon is running.", setup.Console.Output);
        using var cancellation = new CancellationTokenSource();
        Task<CommandAppResult> watch = setup.Tester.RunAsync(["watch", "--no-tui"], cancellation.Token);
        await setup.Fleet.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        Assert.Equal(0, (await watch.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("No runners configured.", setup.Console.Output);
        Assert.Contains("Draining; waiting for active jobs.", setup.Errors.ToString());
        Assert.DoesNotContain("Unix daemon socket path is too long", setup.Errors.ToString());
    }

    [Fact]
    public async Task Start_and_daemon_refuse_an_overlong_unix_socket_path_before_starting_anything()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Named pipes do not have a Unix socket path limit.");
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), new string('a', 120)));
        using var setup = new Setup(paths: paths, realBridge: true);
        var start = await setup.Tester.RunAsync(["start"], TestContext.Current.CancellationToken);
        Assert.Equal(1, start.ExitCode);
        Assert.Contains("Unix daemon socket path is too long", setup.Errors.ToString());
        Assert.False(setup.Processes.Started);
        var daemon = await setup.Tester.RunAsync(["daemon"], TestContext.Current.CancellationToken);
        Assert.Equal(1, daemon.ExitCode);
        Assert.Contains("Unix daemon socket path is too long", setup.Errors.ToString());
        Assert.False(setup.Fleet.Started.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Stop_only_claims_to_wait_or_cancel_when_a_job_is_active(bool active, bool force)
    {
        using var setup = new Setup();
        if (active)
        {
            setup.Bridge.Source.Current = setup.Bridge.Source.Current with { Runners = [new() { RunnerId = "r", Name = "r", Target = "o/r",
                Status = RunnerStatus.Busy, ChangedAt = DateTimeOffset.UtcNow, CurrentJob = new() { Id = Guid.NewGuid(), RunnerId = "r",
                    JobName = "build", StartedAt = DateTimeOffset.UtcNow } }] };
        }
        string[] args = force ? ["stop", "--force"] : ["stop"];
        var result = await setup.Tester.RunAsync(args, TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        string output = setup.Console.Output;
        if (active) Assert.Contains(force ? "Canceling active jobs." : "Waiting for active jobs", output);
        else
        {
            Assert.Contains("Stopping daemon.", output);
            Assert.DoesNotContain("Waiting for active jobs", output);
            Assert.DoesNotContain("Canceling active jobs.", output);
        }
        Assert.Contains("Daemon stopped.", output);
        Assert.Equal(force ? StopMode.CancelJobs : StopMode.Drain, setup.Bridge.Source.Command!.StopMode);
    }

    [Theory]
    [InlineData("watch")]
    [InlineData("status")]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Commands_retry_an_unresponsive_daemon(string command)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var setup = new Setup(time);
        setup.Bridge.Source.Complete();
        setup.Bridge.UnresponsiveAttempts = 1;
        string[] arguments = command == "watch" ? [command, "--no-tui"] : [command];
        var running = setup.Tester.RunAsync(arguments, TestContext.Current.CancellationToken);
        for (int index = 0; index < 50 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal(0, (await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(2, setup.Bridge.Attempts);
    }

    [Fact]
    public void Detached_daemon_discards_inherited_output_without_losing_launch_arguments()
    {
        var spec = DaemonLauncher.Detached(new("path with spaces", ["assembly with spaces"]));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("cmd.exe", Path.GetFileName(spec.FileName).ToLowerInvariant());
            Assert.Equal("\"path with spaces\" \"assembly with spaces\" \"daemon\"", spec.Environment["BUILDPANE_DAEMON_COMMAND"]);
            Assert.Contains(">nul 2>&1", spec.Arguments[^1]);
        }
        else
        {
            Assert.Equal("/bin/sh", spec.FileName);
            Assert.Equal("path with spaces", spec.Arguments[3]);
            Assert.Equal("assembly with spaces", spec.Arguments[4]);
            Assert.Equal("daemon", spec.Arguments[5]);
            Assert.Contains(">/dev/null 2>&1", spec.Arguments[1]);
        }
    }

    [Fact]
    public async Task Doctor_returns_nonzero_for_failed_checks_without_polluting_json()
    {
        using var setup = new Setup();
        setup.Check.Severity = DoctorSeverity.Failed;
        var result = await setup.Tester.RunAsync(["doctor", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output);
        Assert.Equal("Failed", json.RootElement[0].GetProperty("severity").GetString());
        Assert.Equal("", setup.Errors.ToString());
    }

    private sealed class Setup : IDisposable
    {
        internal TestConsole Console { get; } = new();
        internal StringWriter Errors { get; } = new();
        internal FakeManager Manager { get; } = new();
        internal FakeGitHub GitHub { get; } = new();
        internal FakeBridge Bridge { get; } = new();
        internal FakeStartup Startup { get; } = new();
        internal FakeHistory History { get; } = new();
        internal FakeCheck Check { get; } = new();
        internal FakeConfig Config { get; } = new();
        internal FakeMetrics Metrics { get; } = new();
        internal FakeFleet Fleet { get; } = new();
        internal FakeProcesses Processes { get; } = new();
        internal FakeLock Lock { get; } = new();
        internal AppPaths Paths { get; }
        internal CommandAppTester Tester { get; }
        internal IServiceCollection Services { get; }
        private readonly string? ownedRoot;

        internal Setup(TimeProvider? time = null, string input = "private-token\n", IRunHistoryStore? history = null, AppPaths? paths = null, bool realBridge = false, IConfigStore? config = null, bool inputRedirected = true)
        {
            if (paths is null)
            {
                ownedRoot = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "bp-" + Guid.NewGuid().ToString("N")[..10]);
                paths = new(ownedRoot);
            }
            Paths = paths;
            var services = new ServiceCollection().AddBuildPane();
            if (time is not null) services.AddSingleton(time);
            services.AddSingleton<IAnsiConsole>(Console);
            services.AddSingleton(new CommandOutput(Console, Errors, new StringReader(input), inputRedirected));
            services.AddSingleton<IConfigStore>(config ?? Config);
            services.AddSingleton<IRunnerManager>(Manager);
            services.AddSingleton<IGitHubClient>(GitHub);
            if (realBridge) services.AddSingleton<IRunnerBridge>(new RunnerBridge(Paths, "1", time ?? TimeProvider.System));
            else services.AddSingleton<IRunnerBridge>(Bridge);
            services.AddSingleton<IStartupManager>(Startup);
            services.AddSingleton<IRunHistoryStore>(history ?? History);
            services.AddSingleton<IHostMetricsProvider>(Metrics);
            services.AddSingleton<IAppPaths>(Paths);
            services.AddSingleton<IProcessRunner>(Processes);
            services.AddSingleton<IRunnerFleet>(Fleet);
            Lock.Available = realBridge;
            services.AddSingleton<ISupervisorLock>(Lock);
            services.AddSingleton(new DoctorRunner([Check]));
            Services = services;
            Tester = new CommandAppTester(new TypeRegistrar(services), console: Console);
            Tester.SetDefaultCommand<WatchCommand>();
            Tester.Configure(config => { CommandConfiguration.Configure(config); config.PropagateExceptions(); });
        }

        public void Dispose()
        {
            if (ownedRoot is not null && Directory.Exists(ownedRoot)) Directory.Delete(ownedRoot, true);
        }
    }

    private sealed class FakeConfig : IConfigStore
    {
        internal BuildPaneConfig Configuration { get; set; } = new() { Runners = [new() { Id = "configured", Name = "Configured", Scope = RunnerScope.Repository,
            Target = "owner/repo", InstallDirectory = Path.GetTempPath() }] };
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Configuration);
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default)
        { Configuration = update(Configuration); return Task.FromResult(Configuration); }
    }

    private sealed class FakeManager : IRunnerManager
    {
        internal AddRunnerRequest? Request { get; private set; }
        internal List<AddRunnerRequest> Requests { get; } = [];
        internal Func<AddRunnerRequest, Exception?> Failing { get; set; } = _ => null;
        internal string? Updated { get; private set; }
        internal bool LocalOnly { get; private set; }
        internal StopMode? RemovalMode { get; private set; }
        public Task<ProvisioningResult> AddAsync(AddRunnerRequest request, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Request = request;
            if (Failing(request) is { } error) return Task.FromException<ProvisioningResult>(error);
            Requests.Add(request);
            return Task.FromResult(new ProvisioningResult(new() { Id = request.Name, Name = request.Name, Scope = request.Scope, Target = request.Target, InstallDirectory = Path.GetTempPath(),
                Labels = request.Labels, RunnerGroup = request.RunnerGroup },
                "1.0", new(HookInstallState.Installed)));
        }
        public Task RemoveAsync(string runnerId, SecretValue? removalToken, bool localOnly, StopMode mode = StopMode.Drain, Action? waiting = null, CancellationToken cancellationToken = default)
        { LocalOnly = localOnly; RemovalMode = mode; waiting?.Invoke(); return Task.CompletedTask; }
        public Task<string> UpdateAsync(string runnerId, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
        { Updated = runnerId; return Task.FromResult("1.0"); }
    }

    private sealed class FakeGitHub : IGitHubClient
    {
        internal RepositoryVisibility Visibility { get; set; } = RepositoryVisibility.Unknown;
        internal int VisibilityCalls { get; private set; }
        internal GitHubCliStatus Status { get; set; } = GitHubCliStatus.Authenticated;
        internal RunnerVersionSupport? Support { get; set; }
        public Task<RunnerVersionSupport?> GetRunnerVersionSupportAsync(RunnerScope scope, string target, string gitHubUrl, string version, CancellationToken cancellationToken = default) => Task.FromResult(Support);
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(Status);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(new SecretValue("fake"));
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default)
        { VisibilityCalls++; return Task.FromResult(repository.EndsWith("/public", StringComparison.Ordinal) ? RepositoryVisibility.Public : Visibility); }
    }

    private sealed class FakeBridge : IRunnerBridge
    {
        internal FakeSource Source { get; } = new();
        internal bool Connected { get; set; } = true;
        internal BridgeConnection? Refusal { get; set; }
        internal int UnresponsiveAttempts { get; set; }
        internal int Attempts { get; private set; }
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(++Attempts <= UnresponsiveAttempts ? new BridgeConnection(BridgeConnectStatus.Unresponsive) :
                Refusal ?? (Connected ? new BridgeConnection(BridgeConnectStatus.Connected, Source) : new BridgeConnection(BridgeConnectStatus.NotRunning)));
    }

    private sealed class FakeSource : IDashboardSource
    {
        private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>();
        internal DashboardCommand? Command { get; private set; }
        internal DashboardCommandResult Result { get; set; } = new(true);
        public DashboardMode Mode => DashboardMode.Attached;
        public DashboardSnapshot Current { get; internal set; } = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1", ProcessId = 1 };
        public Task<string?> Completion => completion.Task;
        internal void Publish(LogEntry entry) => logs.Writer.TryWrite(entry);
        internal void Complete() { completion.TrySetResult(null); logs.Writer.TryComplete(); }
        public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await foreach (var entry in logs.Reader.ReadAllAsync(cancellationToken)) yield return entry; }
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
        { Command = command; Commands.Add(command); return Task.FromResult(Answer?.Invoke(command) ?? Result); }
        internal List<DashboardCommand> Commands { get; } = [];
        internal Func<DashboardCommand, DashboardCommandResult>? Answer { get; set; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeStartup : IStartupManager
    {
        internal IReadOnlyList<StartupMode> Modes { get; set; } = [StartupMode.Background, StartupMode.Interactive];
        public IReadOnlyList<StartupMode> SupportedModes => Modes;
        internal bool Enabled { get; private set; }
        internal StartupMode? Mode { get; private set; }
        public Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default) { Enabled = true; Mode = mode; return Task.CompletedTask; }
        public Task DisableAsync(CancellationToken cancellationToken = default) { Enabled = false; return Task.CompletedTask; }
        public Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new StartupStatus(Enabled, Mode, true));
    }

    private sealed class FakeHistory : IRunHistoryStore
    {
        internal RunHistoryQuery? Query { get; private set; }
        internal IReadOnlyList<JobExecution>? Jobs { get; set; }
        internal RunHistoryQuery? SummaryQuery { get; private set; }
        internal RunHistorySummary Summary { get; set; } = new() { TotalRuns = 1, Succeeded = 1 };
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
        { Query = query; return Task.FromResult<IReadOnlyList<JobExecution>>(Jobs ?? [new() { Id = Guid.NewGuid(), RunnerId = "configured", JobName = "build", StartedAt = DateTimeOffset.UtcNow }]); }
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
        { SummaryQuery = query; return Task.FromResult(Summary); }
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class FakeMetrics : IHostMetricsProvider
    {
        internal int Samples { get; private set; }
        internal IReadOnlyList<string>? DiskPaths { get; private set; }
        internal HostMetricsSnapshot? Snapshot { get; set; }
        internal bool CpuOnSecondSample { get; set; }
        public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default)
        {
            Samples++;
            DiskPaths = diskPaths;
            HostMetricsSnapshot snapshot = Snapshot ?? new() { SampledAt = DateTimeOffset.UtcNow };
            return ValueTask.FromResult(CpuOnSecondSample && Samples == 1 ? snapshot with { CpuPercent = null } : snapshot);
        }
    }

    private sealed class FakeFleet : IRunnerFleet
    {
        internal bool HoldDrain { get; init; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DrainEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DrainRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ForceEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal System.Collections.Concurrent.ConcurrentQueue<StopMode> Stops { get; } = new();
        public IReadOnlyList<RunnerState> States => [];
        public Task StartAsync(CancellationToken cancellationToken = default) { Started.TrySetResult(); return Task.CompletedTask; }
        public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
        {
            Stops.Enqueue(mode);
            if (mode == StopMode.Drain)
            {
                DrainEntered.TrySetResult();
                if (HoldDrain) await DrainRelease.Task;
            }
            else
            {
                ForceEntered.TrySetResult();
                DrainRelease.TrySetResult();
            }
        }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLock : ISupervisorLock
    {
        internal bool Available { get; set; }
        internal bool RunnerAvailable { get; set; }
        public IDisposable? TryAcquire() => Available ? new Lease() : null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => RunnerAvailable ? new Lease() : null;
        public IDisposable? TryAcquireCleaning(RunnerProfile profile) => new Lease();
        internal bool Held { get; set; }
        public bool IsHeld() => Held;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeProcesses : IProcessRunner
    {
        internal bool Started { get; private set; }
        internal ProcessSpec? Spec { get; private set; }
        internal int Calls { get; private set; }
        internal ProcessResult Result { get; set; } = new(0, "", "");
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) { Spec = spec; Calls++; return Task.FromResult(Result); }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) { Started = true; return 1; }
    }

    private sealed class FakeCheck : IDoctorCheck
    {
        internal DoctorSeverity Severity { get; set; } = DoctorSeverity.Passed;
        public string Name => "fake";
        public Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DoctorResult(Name, Severity, "fake"));
    }
}
