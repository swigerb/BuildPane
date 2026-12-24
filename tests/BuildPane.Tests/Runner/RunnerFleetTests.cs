using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Runner;

public sealed class RunnerFleetTests
{
    [Fact]
    public async Task Config_changes_apply_to_local_watch_without_losing_other_changes()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Paused = true };
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            await using var fleet = new RunnerFleet(config, RunnerSupervisorTests.Services(paths));
            await fleet.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Paused, Assert.Single(fleet.States).Status);
            await config.UpdateAsync(value => value with { Settings = value.Settings with { LogBufferLines = 99 } }, TestContext.Current.CancellationToken);
            Assert.True(await fleet.SetPausedAsync("r", true, TestContext.Current.CancellationToken));
            Assert.Equal(99, (await config.LoadAsync(TestContext.Current.CancellationToken)).Settings.LogBufferLines);
            Assert.True((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners[0].Paused);
            await config.UpdateAsync(value => value with { Runners = [profile with { Paused = false }] }, TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && fleet.States[0].Status == RunnerStatus.Paused; i++) await Task.Delay(30, TestContext.Current.CancellationToken);
            Assert.NotEqual(RunnerStatus.Paused, fleet.States[0].Status);
            await fleet.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_command_wins_over_a_config_read_that_started_before_it(bool pause)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            CancellationToken token = TestContext.Current.CancellationToken;
            var paths = new AppPaths(root);
            var config = new HeldReads(new JsonConfigStore(paths));
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Paused = !pause };
            Directory.CreateDirectory(profile.InstallDirectory);
            await config.UpdateAsync(value => value with { Runners = [profile] }, token);
            var time = new FakeTimeProvider();
            var processes = new RunnerSupervisorTests.Processes(new RunnerSupervisorTests.Child(0, ["Listening for Jobs"], hold: true));
            await using var fleet = new RunnerFleet(config, RunnerSupervisorTests.Services(paths) with { Processes = processes, Time = time });
            await fleet.StartAsync(token);
            await RunnerSupervisorTests.UntilAsync(() => fleet.States[0].Status == (pause ? RunnerStatus.Listening : RunnerStatus.Paused));

            config.Hold = true;
            time.Advance(TimeSpan.FromSeconds(1));
            TaskCompletionSource stale = await config.Held.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            Task<bool> command = fleet.SetPausedAsync("r", pause, token);
            await Task.WhenAny(command, Task.Delay(500, token));
            stale.SetResult();
            Assert.True(await command.WaitAsync(TimeSpan.FromSeconds(5), token));

            // The next read starts only after the stale one was handled, and it is held before it can correct anything.
            time.Advance(TimeSpan.FromSeconds(1));
            TaskCompletionSource next = await config.Held.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            await RunnerSupervisorTests.UntilAsync(() => fleet.States[0].Status == (pause ? RunnerStatus.Paused : RunnerStatus.Listening));
            Assert.Equal(1, processes.Count);
            config.Hold = false;
            next.SetResult();
            await fleet.StopAsync(StopMode.CancelJobs, token);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class HeldReads(IConfigStore inner) : IConfigStore
    {
        private readonly Channel<TaskCompletionSource> held = Channel.CreateUnbounded<TaskCompletionSource>();
        internal volatile bool Hold;
        internal ChannelReader<TaskCompletionSource> Held => held.Reader;
        public async Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default)
        {
            BuildPaneConfig value = await inner.LoadAsync(cancellationToken);
            if (!Hold) return value;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            held.Writer.TryWrite(release);
            await release.Task.WaitAsync(cancellationToken);
            return value;
        }
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => inner.UpdateAsync(update, cancellationToken);
    }

    [Fact]
    public async Task Empty_fleet_starts_and_rejects_unknown_restart()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var fleet = new RunnerFleet(config, RunnerSupervisorTests.Services(paths));
            await fleet.StartAsync(TestContext.Current.CancellationToken);
            Assert.Empty(fleet.States);
            Assert.False(await fleet.RestartAsync("missing", TestContext.Current.CancellationToken));
            await fleet.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
