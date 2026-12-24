using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class LocalDashboardSource : IDashboardSource
{
    private readonly IRunnerFleet fleet;
    private readonly IHostMetricsProvider metrics;
    private readonly IRunHistoryStore history;
    private readonly ILogHub log;
    private readonly BuildPaneConfig? config;
    private readonly IConfigStore? configStore;
    private readonly TimeProvider time;
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DashboardSnapshot current;
    private Task? loop;
    private readonly CancellationTokenSource cancellation = new();
    private CancellationTokenSource? linked;
    private int started;
    private int disposed;
    private int drainStarted;
    private readonly object shutdownGate = new();
    private TaskCompletionSource<DashboardCommandResult>? drain;
    private TaskCompletionSource<DashboardCommandResult>? force;
    private readonly Dictionary<string, string> backgroundErrors = new(StringComparer.Ordinal);

    public LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, BuildPaneConfig config, string version, TimeProvider time)
        : this(fleet, metrics, history, log, config, null, version, time) { }

    private LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, IConfigStore configStore, string version, TimeProvider time)
        : this(fleet, metrics, history, log, null, configStore, version, time) { }

    public static LocalDashboardSource FromConfigStore(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, IConfigStore configStore, string version, TimeProvider time)
        => new(fleet, metrics, history, log, configStore, version, time);

    private LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, BuildPaneConfig? config, IConfigStore? configStore, string version, TimeProvider time)
    {
        this.fleet = fleet; this.metrics = metrics; this.history = history; this.log = log;
        this.config = config; this.configStore = configStore; this.time = time;
        current = new() { CapturedAt = time.GetUtcNow(), StartedAt = time.GetUtcNow(), Version = version, ProcessId = Environment.ProcessId };
    }

    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current => Volatile.Read(ref current);
    public Task<string?> Completion => completion.Task;
    public bool DrainRequested => Volatile.Read(ref drainStarted) != 0;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        BuildPaneConfig settings = config ?? await configStore!.LoadAsync(cancellationToken);
        Volatile.Write(ref current, Current with { Runners = fleet.States });
        linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, cancellationToken);
        loop = Task.Run(() => UpdateAsync(settings, linked.Token), CancellationToken.None);
    }

    public IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default) => log.SubscribeAsync(cancellationToken);

    public async Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        if (command.Kind == DashboardCommandKind.RestartRunner)
        {
            if (command.RunnerId is null) return new(false, "A runner id is required.");
            return new(await fleet.RestartAsync(command.RunnerId, cancellationToken));
        }
        if (command.Kind is DashboardCommandKind.PauseRunner or DashboardCommandKind.ResumeRunner)
        {
            if (command.RunnerId is null) return new(false, "A runner id is required.");
            bool paused = command.Kind == DashboardCommandKind.PauseRunner;
            return await fleet.SetPausedAsync(command.RunnerId, paused, cancellationToken) ? new(true) : new(false, "Unknown runner.");
        }
        if (command.Kind != DashboardCommandKind.Shutdown) return new(false, "Unknown command.");
        TaskCompletionSource<DashboardCommandResult> request;
        bool start = false;
        lock (shutdownGate)
        {
            if (command.StopMode == StopMode.CancelJobs)
            {
                if (force is null)
                {
                    force = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    start = true;
                }
                request = force;
                Interlocked.Exchange(ref drainStarted, 1);
            }
            else
            {
                if (drain is null)
                {
                    drain = force ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
                    start = force is null;
                }
                request = drain;
                Interlocked.Exchange(ref drainStarted, 1);
            }
        }
        if (start) _ = StopAsync(command.StopMode, request);
        return await request.Task.WaitAsync(cancellationToken);
    }

    private async Task StopAsync(StopMode mode, TaskCompletionSource<DashboardCommandResult> request)
    {
        try
        {
            await fleet.StopAsync(mode, CancellationToken.None);
            request.TrySetResult(new(true));
            if (mode == StopMode.CancelJobs)
            {
                TaskCompletionSource<DashboardCommandResult>? pending;
                lock (shutdownGate) pending = drain;
                pending?.TrySetResult(new(true));
            }
            completion.TrySetResult(null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            request.TrySetException(error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await cancellation.CancelAsync();
        if (loop is not null) await loop;
        linked?.Dispose();
        cancellation.Dispose();
    }

    private async Task UpdateAsync(BuildPaneConfig config, CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(config.Settings.MetricsIntervalSeconds), time);
        try
        {
            if (config.Settings.HistoryRetentionDays > 0)
            {
                try { await history.PruneAsync(time.GetUtcNow().AddDays(-config.Settings.HistoryRetentionDays), token); BackgroundRecovered("prune"); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("prune", "History pruning unavailable", e); }
            }
            while (true)
            {
                HostMetricsSnapshot? host = Current.Host;
                IReadOnlyList<JobExecution> runs = Current.RecentRuns;
                RunHistorySummary totals = Current.Totals;
                try
                {
                    host = await metrics.SampleAsync(config.Runners.Select(runner => Path.Combine(runner.InstallDirectory, runner.WorkDirectory)).ToArray(), config.Settings.LowDiskThresholdGigabytes * 1024L * 1024L * 1024L, token);
                    BackgroundRecovered("metrics");
                }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("metrics", "Host metrics unavailable", e); }
                try { runs = await history.QueryAsync(new() { Limit = 8 }, token); BackgroundRecovered("history"); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("history", "History unavailable", e); }
                try { totals = await history.SummarizeAsync(new() { Limit = int.MaxValue }, token); BackgroundRecovered("summary"); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("summary", "History summary unavailable", e); }
                Volatile.Write(ref current, Current with { CapturedAt = time.GetUtcNow(), Runners = fleet.States, Host = host, RecentRuns = runs, Totals = totals });
                if (!await timer.WaitForNextTickAsync(token)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void BackgroundError(string key, string label, Exception error)
    {
        string message = label + ": " + error.Message;
        if (backgroundErrors.TryGetValue(key, out string? previous) && previous == message) return;
        backgroundErrors[key] = message;
        log.Publish(null, LogSource.BuildPane, LogSeverity.Error, message);
    }

    private void BackgroundRecovered(string key) => backgroundErrors.Remove(key);
}
