using System.Collections.Concurrent;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;
using BuildPane.Runner.Supervision;
using Child = BuildPane.Tests.Runner.RunnerSupervisorTests.Child;

namespace BuildPane.Tests.Runner;

/// <summary>Configuration changes while a fleet is supervising.</summary>
public sealed class RunnerFleetChangeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task First_runner_added_to_an_empty_fleet_starts()
    {
        await using var home = await Home.StartAsync();
        Assert.Empty(home.Fleet.States);
        await home.SaveAsync(home.Profile("a"));
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening);
    }

    [Fact]
    public async Task Changing_enabled_adds_and_removes_a_runner_without_touching_the_others()
    {
        await using var home = await Home.StartAsync("a", "c");
        Child a = home.Listeners.Only("a");
        a.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);

        await home.SaveAsync(home.Profile("a"), home.Profile("b"), home.Profile("c"));
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening);
        Assert.Equal(["a", "b", "c"], home.Fleet.States.Select(state => state.RunnerId));

        await home.SaveAsync(home.Profile("a"), home.Profile("b") with { Enabled = false }, home.Profile("c"));
        await home.UntilAsync(() => home.Status("b") is null);
        Assert.Equal(1, home.Listeners.Only("b").Interrupts);

        await home.SaveAsync(home.Profile("a"), home.Profile("b"), home.Profile("c"));
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening);
        Assert.Equal(2, home.Listeners.Of("b").Count);
        Assert.Equal(RunnerStatus.Busy, home.Status("a"));
        Assert.Equal(0, a.Interrupts);
        Assert.Equal(0, home.Listeners.Only("c").Interrupts);
    }

    [Fact]
    public async Task Disabling_a_busy_runner_waits_for_its_job_and_enabling_it_meanwhile_brings_it_back()
    {
        await using var home = await Home.StartAsync("a");
        Child first = home.Listeners.Only("a");
        first.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        await home.SaveAsync(home.Profile("a") with { Enabled = false });
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        await home.SaveAsync(home.Profile("a"));
        await Task.Delay(1500, Token);
        Assert.Equal(0, first.Interrupts);
        Assert.Equal(RunnerStatus.Draining, home.Status("a"));
        // Resuming must not start a runner that is on its way out.
        Assert.True(await home.Fleet.SetPausedAsync("a", false, Token));
        Assert.Equal(RunnerStatus.Draining, home.Status("a"));
        first.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening && home.Listeners.Of("a").Count == 2);
    }

    [Fact]
    public async Task Resuming_or_restarting_a_paused_runner_during_a_shutdown_does_not_start_it()
    {
        await using var home = await Home.StartAsync("a");
        await home.SaveAsync(home.Profile("a"), home.Profile("b") with { Paused = true });
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Paused);
        Child busy = home.Listeners.Only("a");
        busy.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);

        Task stop = home.Fleet.StopAsync(StopMode.Drain, Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        Assert.True(await home.Fleet.SetPausedAsync("b", false, Token));
        await home.Fleet.RestartAsync("b", Token);
        Assert.False(stop.IsCompleted);

        busy.Publish("Job build completed with result: Succeeded");
        await stop;
        Assert.Empty(home.Listeners.Of("b"));
        BuildPaneConfig saved = await home.Config.LoadAsync(Token);
        Assert.False(saved.Runners.Single(runner => runner.Id == "b").Paused);
    }

    [Fact]
    public async Task Quiet_hours_let_the_job_finish_and_the_runner_comes_back_by_itself()
    {
        await using var home = await Home.StartAsync("a", "b");
        await home.Fleet.SetPausedAsync("b", true, Token);
        Child busy = home.Listeners.Only("a");
        busy.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy && home.Status("b") == RunnerStatus.Paused);

        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { QuietHours = [new() { From = "00:00", To = "00:00" }] } }, Token);
        await home.UntilAsync(() => home.State("a") is { Status: RunnerStatus.Draining, Hold.Text: "Quiet hours all week.", Message: "Quiet hours all week." });
        Assert.Equal(0, busy.Interrupts);
        // The user's own pause is not the rule's.
        Assert.Null(home.State("b")!.Hold);
        busy.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.State("a") is { Status: RunnerStatus.Paused, Hold: not null });

        // Resuming does not override the rule, and pausing during it stays afterwards.
        await home.Fleet.SetPausedAsync("b", false, Token);
        Assert.NotNull(home.State("b")!.Hold);
        await home.Fleet.SetPausedAsync("a", true, Token);
        Assert.True(home.State("a") is { Status: RunnerStatus.Paused, Hold: null, Message: null });
        await home.Fleet.RestartAsync("b", Token);
        await home.SaveAsync(home.Profile("a") with { Paused = true }, home.Profile("b"), home.Profile("c"));
        await home.UntilAsync(() => home.State("c") is { Status: RunnerStatus.Paused, Hold: not null });
        Assert.Empty(home.Listeners.Of("c"));

        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { QuietHours = [] } }, Token);
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening && home.Status("c") == RunnerStatus.Listening);
        Assert.Equal(RunnerStatus.Paused, home.Status("a"));
        Assert.Single(home.Listeners.Of("a"));
        Assert.DoesNotContain((await home.Config.LoadAsync(Token)).Runners, runner => runner.Id != "a" && runner.Paused);
    }

    [Fact]
    public async Task On_battery_no_runner_starts_until_the_rule_is_gone()
    {
        await using var home = new Home(power: new Power());
        await home.SaveAsync(home.Profile("a"));
        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { Battery = new() { PauseBelowPercent = 50 } } }, Token);
        await home.RunAsync();
        Assert.True(home.State("a") is { Status: RunnerStatus.Paused, Hold: not null });
        Assert.Contains("below 50%", home.State("a")!.Message, StringComparison.Ordinal);
        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { Battery = new() { PauseBelowPercent = 40 } } }, Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening);
        Assert.Null(home.State("a")!.Hold);
        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { Battery = new() { Pause = true } } }, Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Paused);
    }

    [Fact]
    public async Task Automatic_cleanup_takes_idle_runners_only_and_stops_when_enough_is_free()
    {
        await using var home = await Home.StartAsync("a", "b", "c", "d");
        string Checkout(string id, string name)
        {
            string folder = Directory.CreateDirectory(Path.Combine(home.Profile(id).InstallDirectory, "_work", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "file"), "12345");
            File.SetLastWriteTimeUtc(Path.Combine(folder, "file"), DateTime.UtcNow.AddDays(-3));
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-3));
            return folder;
        }
        string[] a = [Checkout("a", "one"), Checkout("a", "two")];
        string b = Checkout("b", "one");
        string recent = Directory.CreateDirectory(Path.Combine(home.Profile("a").InstallDirectory, "_work", "recent")).FullName;
        string c = Checkout("c", "one");
        string[] d = [Checkout("d", "one"), Checkout("d", "two")];
        Child busy = home.Listeners.Only("b");
        busy.Publish("Running job: build");
        await home.Fleet.SetPausedAsync("c", true, Token);
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Busy && home.Status("c") == RunnerStatus.Paused);

        const long GB = 1024L * 1024 * 1024;
        // Each removed checkout gives 3 GB. a and c together are not enough, and one of d is.
        long Free() => 10 * GB + 3 * GB * a.Append(c).Concat(d).Count(folder => !Directory.Exists(folder));
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var cleanup = new AutoCleanup(home.Fleet, home.Config, home.Locks, home.Log, time, _ => Free(), _ => false);
        List<CleanupResult> results = [];
        async Task CheckAsync(int limit)
        {
            BuildPaneConfig config = await home.Config.LoadAsync(Token);
            cleanup.Check(new() { SampledAt = time.GetUtcNow(), Disks = [.. config.Runners.Select(runner => new DiskMetrics(Path.Combine(runner.InstallDirectory, runner.WorkDirectory), Free(), 100 * GB, true))] },
                config with { Settings = new() { Cleanup = new() { BelowGigabytes = limit } } }, results.Add, Token);
            await cleanup.Completion;
        }
        await CheckAsync(0);
        await CheckAsync(10);
        Assert.Empty(results);
        await CheckAsync(20);
        Assert.Equal((4, 20L), (Assert.Single(results).Removed, results[0].Bytes));
        Assert.All(a.Append(c), folder => Assert.False(Directory.Exists(folder)));
        Assert.True(Directory.Exists(b));
        Assert.True(Directory.Exists(recent));
        Assert.False(Directory.Exists(d[0]));
        Assert.True(Directory.Exists(d[1]));
        Assert.Contains(home.Log.Texts, text => text.Contains("removed " + a[0], StringComparison.Ordinal));
        Assert.Equal(0, busy.Interrupts);
        Assert.Equal(RunnerStatus.Paused, home.Status("c"));
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening && home.Status("d") == RunnerStatus.Listening);

        // Nothing is stopped again soon, even if space is still low.
        await CheckAsync(30);
        Assert.Single(results);
        time.Advance(AutoCleanup.Interval);
        await CheckAsync(30);
        Assert.Equal(1, results[1].Removed);
        await home.UntilAsync(() => home.Status("d") == RunnerStatus.Listening);
        time.Advance(AutoCleanup.Interval);
        await CheckAsync(30);
        Assert.Equal(0, results[2].Removed);
        Assert.Contains(home.Log.Texts, text => text.Contains("found nothing to remove", StringComparison.Ordinal));

        // Runners that have nothing to remove were never stopped for it.
        Assert.Equal(2, home.Listeners.Of("a").Count);
        // The busy one gets its turn as soon as its job has ended.
        Assert.Single(home.Log.Texts, text => text.Contains("cleaned when the runner is idle", StringComparison.Ordinal));
        busy.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening);
        await CheckAsync(30);
        Assert.Equal(1, results[3].Removed);
        Assert.False(Directory.Exists(b));
    }

    [Fact]
    public async Task Automatic_cleanup_does_not_hide_an_earlier_result_and_says_why_a_folder_was_refused()
    {
        await using var home = await Home.StartAsync("a", "b", "c");
        string Work(string id) => Directory.CreateDirectory(Path.Combine(home.Profile(id).InstallDirectory, "_work")).FullName;
        Directory.CreateDirectory(Path.Combine(Work("a"), "old"));
        Directory.SetLastWriteTimeUtc(Path.Combine(Work("a"), "old"), DateTime.UtcNow.AddDays(-3));
        for (int index = 0; index < 8; index++) File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Work("c"), "copy" + index)).FullName, "config.sh"), "");
        foreach (string folder in Directory.GetDirectories(Work("c"))) File.WriteAllText(Path.Combine(folder, "run.sh"), "");
        Child busy = home.Listeners.Only("b");
        busy.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Busy);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var cleanup = new AutoCleanup(home.Fleet, home.Config, home.Locks, home.Log, time, _ => 1, _ => false);
        List<CleanupResult> results = [];
        async Task CheckAsync()
        {
            BuildPaneConfig config = await home.Config.LoadAsync(Token);
            cleanup.Check(new() { SampledAt = time.GetUtcNow(), Disks = [.. config.Runners.Select(runner => new DiskMetrics(Path.Combine(runner.InstallDirectory, runner.WorkDirectory), 1, 100, true))] },
                config with { Settings = new() { Cleanup = new() { BelowGigabytes = 1 } } }, results.Add, Token);
            await cleanup.Completion;
        }
        await CheckAsync();
        Assert.Equal(1, Assert.Single(results).Removed);
        Assert.Equal(5, home.Log.Texts.Count(text => text.Contains("Contains runner files", StringComparison.Ordinal)));
        Assert.Contains(home.Log.Texts, text => text.Contains("3 more were not cleaned", StringComparison.Ordinal));
        Assert.Single(home.Listeners.Of("c"));
        busy.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening);
        time.Advance(TimeSpan.FromMinutes(5));
        await CheckAsync();
        Assert.Single(results);
        Assert.DoesNotContain(home.Log.Texts, text => text.Contains("found nothing to remove", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_runner_returns_after_maintenance_as_the_user_and_the_rules_want(bool fails)
    {
        await using var home = await Home.StartAsync("a", "b");
        async Task RunAsync(string id, Func<Task> during, bool userPaused = false)
        {
            Task<bool> work = home.Fleet.RunWhileIdleAsync(id, new("test"), async () =>
            {
                // The user's own pause is shown before any other reason.
                Assert.Equal((RunnerStatus.Paused, userPaused ? null : "test"), (home.State(id)!.Status, home.State(id)!.Hold?.Text));
                await during();
                if (fails) throw new IOException("test");
            }, Token);
            if (fails) await Assert.ThrowsAsync<IOException>(() => work);
            else Assert.True(await work);
        }
        await RunAsync("a", () => Task.CompletedTask);
        await home.UntilAsync(() => home.State("a") is { Status: RunnerStatus.Listening, Hold: null });
        await RunAsync("a", () => home.Fleet.SetPausedAsync("a", true, Token));
        Assert.True(home.State("a") is { Status: RunnerStatus.Paused, Hold: null });
        await RunAsync("a", () => home.Fleet.SetPausedAsync("a", false, Token), userPaused: true);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening);
        await RunAsync("b", async () =>
        {
            await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { QuietHours = [new() { From = "00:00", To = "00:00" }] } }, Token);
            await home.UntilAsync(() => home.Status("a") == RunnerStatus.Paused);
        });
        Assert.True(home.State("b") is { Status: RunnerStatus.Paused, Hold.Text: "Quiet hours all week." });
        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { QuietHours = [] } }, Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening && home.Status("b") == RunnerStatus.Listening);
    }

    [Fact]
    public async Task Plugging_in_during_the_job_keeps_the_runner_in_service()
    {
        var power = new Power { State = new(false, 90) };
        await using var home = new Home(power: power);
        await home.SaveAsync(home.Profile("a"));
        await home.Config.UpdateAsync(value => value with { Settings = value.Settings with { Battery = new() { Pause = true } } }, Token);
        await home.RunAsync();
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening);
        Child child = home.Listeners.Only("a");
        child.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        power.State = new(true, 90);
        await home.UntilAsync(() => home.State("a") is { Status: RunnerStatus.Draining, Hold: not null });
        power.State = new(false, 90);
        await home.UntilAsync(() => home.State("a") is { Status: RunnerStatus.Busy, Hold: null });
        child.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening);
        Assert.Equal(0, child.Interrupts);
        Assert.Single(home.Listeners.Of("a"));
    }

    [Fact]
    public async Task Nothing_runs_while_a_runner_is_busy_or_unknown()
    {
        await using var home = await Home.StartAsync("a");
        bool ran = false;
        Task Run() { ran = true; return Task.CompletedTask; }
        Assert.False(await home.Fleet.RunWhileIdleAsync("x", new("test"), Run, Token));
        home.Listeners.Only("a").Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        Assert.False(await home.Fleet.RunWhileIdleAsync("a", new("test"), Run, Token));
        Assert.False(ran);
        Assert.Equal(RunnerStatus.Busy, home.Status("a"));
    }

    private sealed class Power : IPowerReader
    {
        internal PowerState State { get; set; } = new(true, 40);
        public ValueTask<PowerState?> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<PowerState?>(State);
    }

    [Fact]
    public async Task Paused_runners_can_be_added_and_removed()
    {
        await using var home = await Home.StartAsync("a");
        await home.SaveAsync(home.Profile("a"), home.Profile("b") with { Paused = true });
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Paused);
        await home.Manager().RemoveAsync("b", null, false, cancellationToken: Token);
        await home.UntilAsync(() => home.Status("b") is null);
        Assert.Empty(home.Listeners.Of("b"));
    }

    [Fact]
    public async Task An_id_reused_for_another_runner_gets_a_new_supervisor()
    {
        await using var home = await Home.StartAsync("a");
        await home.SaveAsync(home.Profile("a") with { Target = "o/other" });
        await home.UntilAsync(() => home.Fleet.States is [{ Target: "o/other", Status: RunnerStatus.Listening }]);
        Assert.Equal(1, home.Listeners.Of("a")[0].Interrupts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unusable_configuration_is_reported_once_and_changes_nothing(bool missing)
    {
        await using var home = await Home.StartAsync("a");
        string valid = File.ReadAllText(home.Paths.ConfigFile);
        if (missing) File.Delete(home.Paths.ConfigFile);
        else Replace(home.Paths.ConfigFile, "{ \"runners\": [");
        await home.UntilAsync(() => home.Log.Contains("Could not apply configuration changes"));
        await Task.Delay(1500, Token);
        Assert.Single(home.Log.Texts, text => text.Contains("Could not apply configuration changes", StringComparison.Ordinal));
        Assert.Equal(RunnerStatus.Listening, home.Status("a"));
        Assert.Equal(0, home.Listeners.Only("a").Interrupts);
        Replace(home.Paths.ConfigFile, valid);
        await home.UntilAsync(() => home.Log.Contains("can be read again"));
        await home.SaveAsync(home.Profile("a"), home.Profile("b"));
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening);
    }

    /// <summary>In one step, so that the fleet can't read half a file.</summary>
    private static void Replace(string path, string text)
    {
        File.WriteAllText(path + ".new", text);
        for (int attempt = 0; ; attempt++)
        {
            try { File.Move(path + ".new", path, true); return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 50) { Thread.Sleep(20); }
        }
    }

    [Fact]
    public async Task A_runner_whose_lock_was_held_starts_once_the_lock_is_free()
    {
        await using var home = await Home.StartAsync("a");
        RunnerProfile profile = home.Profile("b");
        using (IDisposable? lease = home.Locks.TryAcquireRunner(profile))
        {
            Assert.NotNull(lease);
            await home.SaveAsync(home.Profile("a"), profile);
            await home.UntilAsync(() => home.Status("b") == RunnerStatus.Faulted);
            DateTimeOffset since = home.Fleet.States[1].ChangedAt;
            await Task.Delay(1500, Token);
            Assert.Equal(since, home.Fleet.States[1].ChangedAt);
        }
        await home.UntilAsync(() => home.Status("b") == RunnerStatus.Listening);
    }

    [Fact]
    public async Task Renaming_the_id_of_a_busy_runner_starts_the_new_one_after_the_job()
    {
        await using var home = await Home.StartAsync("a");
        Child first = home.Listeners.Only("a");
        first.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        await home.SaveAsync(home.Profile("a") with { Id = "b" });
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        await Task.Delay(1500, Token);
        Assert.Null(home.Status("b"));
        first.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.Status("a") is null && home.Status("b") == RunnerStatus.Listening);
    }

    [Theory]
    [InlineData(StopMode.Drain)]
    [InlineData(StopMode.CancelJobs)]
    public async Task Removing_an_ephemeral_runner_while_it_registers_unregisters_it(StopMode mode)
    {
        var registrar = new SlowRegistrar();
        await using var home = new Home(registrar);
        RunnerProfile profile = home.Profile("a") with { Ephemeral = true };
        File.Delete(Path.Combine(profile.InstallDirectory, ".runner"));
        await home.SaveAsync(profile);
        await home.RunAsync();
        await registrar.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Task removal = home.Manager(registrar).RemoveAsync("a", null, false, mode, cancellationToken: Token);
        await Task.Delay(2500, Token);
        Assert.False(removal.IsCompleted);
        registrar.Release.SetResult();
        await removal.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(registrar.Unregistered);
        Assert.Empty(home.Listeners.Of("a"));
        Assert.Null(home.Status("a"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_busy_ephemeral_runner_is_unregistered_on_github_only_when_it_is_removed(bool remove)
    {
        var registrar = new SlowRegistrar();
        await using var home = new Home(registrar);
        RunnerProfile profile = home.Profile("a") with { Ephemeral = true };
        await home.SaveAsync(profile);
        await home.RunAsync();
        await home.UntilAsync(() => home.Listeners.Of("a").Count == 1);
        home.Listeners.Only("a").Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        if (remove) await home.Manager(registrar).RemoveAsync("a", null, false, StopMode.CancelJobs, cancellationToken: Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        else
        {
            // Disabling keeps the runner, so only the used local registration goes.
            await home.SaveAsync(profile with { Enabled = false });
            await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
            home.Listeners.Only("a").Interrupt();
            await home.UntilAsync(() => home.Status("a") is null);
        }
        Assert.Equal(remove, Assert.Single(registrar.Tokens) is not null);
        Assert.False(registrar.IsRegistered(profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ephemeral_runner_registers_again_when_its_removal_is_called_off_after_its_job(bool fails)
    {
        var registrar = new SlowRegistrar { RejectsTokens = fails };
        registrar.Release.SetResult();
        await using var home = new Home(registrar);
        RunnerProfile profile = home.Profile("a") with { Ephemeral = true };
        await home.SaveAsync(profile);
        await home.RunAsync();
        await home.UntilAsync(() => home.Listeners.Of("a").Count == 1);
        Child listener = home.Listeners.Only("a");
        listener.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task removal = home.Manager(registrar).RemoveAsync("a", null, false, fails ? StopMode.CancelJobs : StopMode.Drain, cancellationToken: cancel.Token);
        if (fails) await Assert.ThrowsAsync<BuildPaneException>(() => removal.WaitAsync(TimeSpan.FromSeconds(10), Token));
        else
        {
            await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removal);
            Assert.True((await home.Fleet.CancelJobAsync("a", null, Token)).Accepted);
        }
        await home.UntilAsync(() => home.Listeners.Of("a").Count == 2 && home.Status("a") == RunnerStatus.Listening);
        Assert.Equal(1, registrar.Registrations);
        Assert.Null(registrar.Tokens.Last());
        Assert.True(registrar.IsRegistered(profile));
    }

    private sealed class SlowRegistrar : IRunnerRegistrar
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Unregistered { get; private set; }
        internal bool RejectsTokens { get; init; }
        internal int Registrations { get; private set; }
        internal System.Collections.Concurrent.ConcurrentQueue<SecretValue?> Tokens { get; } = new();
        public bool IsRegistered(RunnerProfile profile) => File.Exists(Path.Combine(profile.InstallDirectory, ".runner"));
        public async Task RegisterAsync(RunnerProfile profile, SecretValue registrationToken, bool replace, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            Registrations++;
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".runner"), "registered");
        }
        public Task UnregisterAsync(RunnerProfile profile, SecretValue? removalToken, CancellationToken cancellationToken = default)
        {
            Unregistered = true;
            Tokens.Enqueue(removalToken);
            if (RejectsTokens && removalToken is not null) throw new BuildPaneException("GitHub rejected the removal token.");
            File.Delete(Path.Combine(profile.InstallDirectory, ".runner"));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Removing_a_busy_runner_waits_for_the_job_then_unregisters_it()
    {
        await using var home = await Home.StartAsync("a", "b");
        Child listener = home.Listeners.Only("a");
        listener.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        var registrar = new RunnerManagerTests.Registrar { FileRegistration = true };
        int waits = 0;
        Task removal = home.Manager(registrar).RemoveAsync("a", null, false, StopMode.Drain, () => waits++, Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        await Task.Delay(500, Token);
        Assert.False(removal.IsCompleted);
        Assert.False(registrar.RemovalAttempted);
        Assert.Equal(0, listener.Interrupts);
        listener.Publish("Job build completed with result: Succeeded");
        await removal.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(registrar.Removed);
        Assert.Equal(1, waits);
        Assert.Null(home.Status("a"));
        Assert.Equal("b", Assert.Single((await home.Config.LoadAsync(Token)).Runners).Id);
        Assert.Equal(RunnerStatus.Listening, home.Status("b"));
        Assert.Equal(0, home.Listeners.Only("b").Interrupts);
    }

    [Fact]
    public async Task Forcing_a_removal_overrides_one_that_waits_for_the_job()
    {
        await using var home = await Home.StartAsync("a");
        Child listener = home.Listeners.Only("a");
        listener.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        Task waiting = home.Manager().RemoveAsync("a", null, false, cancellationToken: Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        Task forced = home.Manager().RemoveAsync("a", null, false, StopMode.CancelJobs, cancellationToken: Token);
        await Task.WhenAll(waiting, forced).WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(1, listener.Interrupts);
        Assert.Null(home.Status("a"));
        Assert.Empty((await home.Config.LoadAsync(Token)).Runners);
    }

    [Fact]
    public async Task A_removal_that_fails_to_unregister_starts_the_runner_again()
    {
        await using var home = await Home.StartAsync("a");
        var registrar = new RunnerManagerTests.Registrar { FileRegistration = true, FailRemoval = true };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => home.Manager(registrar).RemoveAsync("a", null, false, cancellationToken: Token));
        Assert.Equal("unregister failed", failure.Message);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening && home.Listeners.Of("a").Count == 2);
        Assert.Null(Assert.Single((await home.Config.LoadAsync(Token)).Runners).Removing);
    }

    [Fact]
    public async Task Without_a_removal_token_a_forced_removal_leaves_the_job_alone()
    {
        await using var home = await Home.StartAsync("a");
        home.Listeners.Only("a").Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        await Assert.ThrowsAsync<RegistrationTokenRequiredException>(() => home.Manager(github: new() { RefuseRemoval = true })
            .RemoveAsync("a", null, false, StopMode.CancelJobs, cancellationToken: Token));
        await Task.Delay(1500, Token);
        Assert.Equal(RunnerStatus.Busy, home.Status("a"));
        Assert.Equal(0, home.Listeners.Only("a").Interrupts);
    }

    [Fact]
    public async Task Canceling_a_waiting_removal_keeps_the_runner()
    {
        await using var home = await Home.StartAsync("a");
        Child listener = home.Listeners.Only("a");
        listener.Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        using var cancellation = new CancellationTokenSource();
        Task removal = home.Manager().RemoveAsync("a", null, false, cancellationToken: cancellation.Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removal);
        Assert.Null(Assert.Single((await home.Config.LoadAsync(Token)).Runners).Removing);
        listener.Publish("Job build completed with result: Succeeded");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Listening && home.Listeners.Of("a").Count == 2);
    }

    [Fact]
    public async Task An_interrupted_removal_is_reported_at_start_and_can_be_finished()
    {
        await using var home = new Home();
        await home.SaveAsync(home.Profile("a") with { Removing = StopMode.Drain });
        await home.RunAsync();
        Assert.Empty(home.Fleet.States);
        Assert.True(home.Log.Contains("buildpane runner remove a"));
        await home.Manager().RemoveAsync("a", null, false, cancellationToken: Token);
        Assert.Empty((await home.Config.LoadAsync(Token)).Runners);
    }

    [Fact]
    public async Task Stopping_the_fleet_ends_a_removal_that_is_waiting()
    {
        await using var home = await Home.StartAsync("a");
        home.Listeners.Only("a").Publish("Running job: build");
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Busy);
        Task removal = home.Manager().RemoveAsync("a", null, false, cancellationToken: Token);
        await home.UntilAsync(() => home.Status("a") == RunnerStatus.Draining);
        await home.Fleet.StopAsync(StopMode.CancelJobs, Token);
        await removal.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Empty((await home.Config.LoadAsync(Token)).Runners);
    }

    [Fact]
    public async Task Two_changes_at_the_same_time_are_both_applied()
    {
        await using var home = await Home.StartAsync("a");
        await Task.WhenAll(
            home.Manager().RemoveAsync("a", null, false, cancellationToken: Token),
            home.Config.UpdateAsync(value => value with { Runners = [.. value.Runners, home.Profile("b")] }, Token),
            home.Config.UpdateAsync(value => value with { Runners = [.. value.Runners, home.Profile("c")] }, Token));
        await home.UntilAsync(() => home.Status("a") is null && home.Status("b") == RunnerStatus.Listening && home.Status("c") == RunnerStatus.Listening);
    }

    private sealed class Home : IAsyncDisposable
    {
        private readonly string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        internal SupervisorLock Locks { get; }
        private IDisposable? lease;
        internal AppPaths Paths { get; }
        internal JsonConfigStore Config { get; }
        internal RunnerFleet Fleet { get; }
        internal Listeners Listeners { get; } = new();
        internal CapturingLog Log { get; } = new();

        internal Home(IRunnerRegistrar? registrar = null, IPowerReader? power = null)
        {
            Paths = new(root);
            Config = new(Paths);
            Locks = new(Paths, Path.Combine(root, "locks"));
            SupervisorServices services = RunnerSupervisorTests.Services(Paths) with { Processes = Listeners, Lock = Locks, Log = Log, GitHub = new RunnerManagerTests.GitHub() };
            Fleet = new(Config, registrar is null ? services : services with { Registrar = registrar }, power: power) { PowerInterval = TimeSpan.Zero };
        }

        internal static async Task<Home> StartAsync(params string[] ids)
        {
            var home = new Home();
            if (ids.Length > 0) await home.SaveAsync([.. ids.Select(home.Profile)]);
            await home.RunAsync();
            await home.UntilAsync(() => ids.All(id => home.Status(id) == RunnerStatus.Listening));
            return home;
        }

        internal async Task RunAsync()
        {
            lease = Locks.TryAcquire();
            Assert.NotNull(lease);
            await Fleet.StartAsync(Token);
        }

        internal RunnerProfile Profile(string id)
        {
            var profile = new RunnerProfile { Id = id, Name = id, Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, id), Labels = ["one"] };
            Directory.CreateDirectory(profile.InstallDirectory);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".runner"), "registered");
            return profile;
        }

        internal RunnerManager Manager(IRunnerRegistrar? registrar = null, RunnerManagerTests.GitHub? github = null) =>
            new(Config, new RunnerManagerTests.Downloader(), registrar ?? new RunnerManagerTests.Registrar { FileRegistration = true }, github ?? new(), new RunnerManagerTests.Hooks(), Locks, Paths);

        internal Task<BuildPaneConfig> SaveAsync(params RunnerProfile[] profiles) => Config.UpdateAsync(value => value with { Runners = profiles }, Token);
        internal RunnerState? State(string id) => Fleet.States.FirstOrDefault(state => state.RunnerId == id);
        internal RunnerStatus? Status(string id) => Fleet.States.FirstOrDefault(state => state.RunnerId == id)?.Status;

        internal async Task UntilAsync(Func<bool> condition)
        {
            for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(10, Token);
            Assert.True(condition(), string.Join(", ", Fleet.States.Select(state => $"{state.RunnerId}: {state.Status} {state.Message}").Concat(Log.Texts)));
        }

        public async ValueTask DisposeAsync()
        {
            await Fleet.StopAsync(StopMode.CancelJobs, CancellationToken.None);
            await Fleet.DisposeAsync();
            lease?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class Listeners : IProcessRunner
    {
        private readonly ConcurrentQueue<(string Id, Child Child)> started = new();
        internal IReadOnlyList<Child> Of(string id) => [.. started.Where(value => value.Id == id).Select(value => value.Child)];
        internal Child Only(string id) => Assert.Single(Of(id));
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec)
        {
            var child = new Child(0, ["Listening for Jobs"], hold: true);
            started.Enqueue((Path.GetFileName(spec.WorkingDirectory)!, child));
            return child;
        }
    }

    private sealed class CapturingLog : ILogHub
    {
        private readonly ConcurrentQueue<string> texts = new();
        internal IReadOnlyCollection<string> Texts => texts;
        internal bool Contains(string value) => texts.Any(text => text.Contains(value, StringComparison.Ordinal));
        public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null) => texts.Enqueue(text);
        public IAsyncEnumerable<LogEntry> SubscribeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
