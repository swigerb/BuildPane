using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class RunnerFleetTests
{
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
