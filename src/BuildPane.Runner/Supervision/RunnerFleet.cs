using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class RunnerFleet(IConfigStore config, SupervisorServices services, IHookManager? hooks = null) : IRunnerFleet
{
    private readonly List<IRunnerSupervisor> runners = [];
    private readonly object gate = new();
    // Covers reading or saving the pause setting together with applying it, so an older read can't undo a newer command.
    private readonly SemaphoreSlim pauseGate = new(1, 1);
    private CancellationTokenSource? watcherCancellation;
    private Task? watcher;
    private int disposed;

    public IReadOnlyList<RunnerState> States { get { lock (gate) return runners.Select(runner => runner.State).ToArray(); } }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        lock (gate)
        {
            if (runners.Count == 0)
                foreach (RunnerProfile profile in configuration.Runners.Where(profile => profile.Enabled))
                    runners.Add(new RunnerSupervisor(profile, configuration.Settings.MinuteMultipliers, services));
            if (runners.Count > 0 && watcher is null)
            {
                watcherCancellation = new();
                watcher = WatchConfigAsync(watcherCancellation.Token);
            }
        }
        IRunnerSupervisor[] current;
        lock (gate) current = runners.ToArray();
        foreach (IRunnerSupervisor runner in current)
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
        Task? pending;
        lock (gate) { watcherCancellation?.Cancel(); pending = watcher; }
        if (pending is not null) await pending;
        IRunnerSupervisor[] current;
        lock (gate) current = runners.ToArray();
        await Task.WhenAll(current.Select(runner => runner.StopAsync(mode, cancellationToken)));
    }

    public async Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default)
    {
        IRunnerSupervisor? runner;
        lock (gate) runner = runners.FirstOrDefault(runner => runner.Profile.Id == runnerId);
        if (runner is null) return false;
        await runner.RestartAsync(cancellationToken);
        return true;
    }

    public async Task<DashboardCommandResult> CancelJobAsync(string runnerId, Guid? jobId = null, CancellationToken cancellationToken = default)
    {
        IRunnerSupervisor? runner;
        lock (gate) runner = runners.FirstOrDefault(runner => runner.Profile.Id == runnerId);
        return runner is null ? new(false, "Unknown runner.") : await runner.CancelJobAsync(jobId, cancellationToken);
    }

    public async Task<bool> SetPausedAsync(string runnerId, bool paused, CancellationToken cancellationToken = default)
    {
        await pauseGate.WaitAsync(cancellationToken);
        try
        {
            BuildPaneConfig updated = await config.UpdateAsync(value => value.Runners.Any(runner => runner.Id == runnerId)
                ? value with { Runners = value.Runners.Select(runner => runner.Id == runnerId ? runner with { Paused = paused } : runner).ToArray() } : value, cancellationToken);
            if (!updated.Runners.Any(runner => runner.Id == runnerId)) return false;
            IRunnerSupervisor? runner;
            lock (gate) runner = runners.FirstOrDefault(runner => runner.Profile.Id == runnerId);
            if (runner is not null) await runner.SetPausedAsync(paused, cancellationToken);
            return true;
        }
        finally { pauseGate.Release(); }
    }

    private async Task WatchConfigAsync(CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1), services.Time);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                await pauseGate.WaitAsync(token);
                try
                {
                    BuildPaneConfig current = await config.LoadAsync(token);
                    IRunnerSupervisor[] snapshot;
                    lock (gate) snapshot = runners.ToArray();
                    foreach (IRunnerSupervisor runner in snapshot)
                    {
                        RunnerProfile? profile = current.Runners.FirstOrDefault(value => value.Id == runner.Profile.Id);
                        if (profile is not null && profile.Paused != runner.Profile.Paused) await runner.SetPausedAsync(profile.Paused, token);
                    }
                }
                catch (ConfigException error)
                {
                    services.Log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "Could not watch runner pause settings: " + services.Redactor.Redact(error.Message));
                }
                finally { pauseGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            services.Log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "Could not watch runner pause settings: " + services.Redactor.Redact(error.Message));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        watcherCancellation?.Cancel();
        if (watcher is not null) await watcher;
        watcherCancellation?.Dispose();
        IRunnerSupervisor[] current;
        lock (gate) current = runners.ToArray();
        foreach (IRunnerSupervisor runner in current) await runner.DisposeAsync();
    }
}
