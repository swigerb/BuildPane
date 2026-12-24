using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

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
