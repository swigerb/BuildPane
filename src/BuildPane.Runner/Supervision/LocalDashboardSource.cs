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
                try { await history.PruneAsync(time.GetUtcNow().AddDays(-config.Settings.HistoryRetentionDays), token); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "History pruning unavailable: " + e.Message); }
            while (true)
            {
                HostMetricsSnapshot? host = Current.Host;
                IReadOnlyList<JobExecution> runs = Current.RecentRuns;
                RunHistorySummary totals = Current.Totals;
                try { host = await metrics.SampleAsync(config.Runners.Select(runner => Path.Combine(runner.InstallDirectory, runner.WorkDirectory)).ToArray(), config.Settings.LowDiskThresholdGigabytes * 1024L * 1024L * 1024L, token); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "Host metrics unavailable: " + e.Message); }
                try { runs = await history.QueryAsync(new() { Limit = 8 }, token); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "History unavailable: " + e.Message); }
                try { totals = await history.SummarizeAsync(new(), token); }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "History summary unavailable: " + e.Message); }
                Volatile.Write(ref current, Current with { CapturedAt = time.GetUtcNow(), Runners = fleet.States, Host = host, RecentRuns = runs, Totals = totals });
                if (!await timer.WaitForNextTickAsync(token)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
