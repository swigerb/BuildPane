using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class RunnerFleet(IConfigStore config, SupervisorServices services, IHookManager? hooks = null) : IRunnerFleet
{
    private readonly List<IRunnerSupervisor> runners = [];

    public IReadOnlyList<RunnerState> States => runners.Select(runner => runner.State).ToArray();

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        if (runners.Count == 0)
            foreach (RunnerProfile profile in configuration.Runners.Where(profile => profile.Enabled))
                runners.Add(new RunnerSupervisor(profile, configuration.Settings.MinuteMultipliers, services));
        foreach (IRunnerSupervisor runner in runners)
        {
            if (hooks is not null)
            {
                try { await hooks.RefreshAsync(runner.Profile, cancellationToken); }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (error is not OutOfMemoryException)
                { services.Log.Publish(runner.Profile.Id, LogSource.BuildPane, LogSeverity.Warning, "Could not refresh job hooks; starting with existing scripts: " + services.Redactor.Redact(error.Message)); }
            }
            await runner.StartAsync(cancellationToken);
        }
    }

    public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(runners.Select(runner => runner.StopAsync(mode, cancellationToken)));
    }

    public async Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default)
    {
        IRunnerSupervisor? runner = runners.FirstOrDefault(runner => runner.Profile.Id == runnerId);
        if (runner is null) return false;
        await runner.RestartAsync(cancellationToken);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IRunnerSupervisor runner in runners) await runner.DisposeAsync();
    }
}
