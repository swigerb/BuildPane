using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, BuildPaneConfig config, string version, TimeProvider time) : IDashboardSource
{
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DashboardSnapshot current = new() { CapturedAt = time.GetUtcNow(), StartedAt = time.GetUtcNow(), Version = version, ProcessId = Environment.ProcessId };
    private Task? loop;
    private readonly CancellationTokenSource cancellation = new();
    private int started;

    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current => Volatile.Read(ref current);
    public Task<string?> Completion => completion.Task;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return Task.CompletedTask;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, cancellationToken);
        loop = Task.Run(() => UpdateAsync(linked.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default) => log.SubscribeAsync(cancellationToken);

    public async Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        if (command.Kind == DashboardCommandKind.RestartRunner)
        {
            if (command.RunnerId is null) return new(false, "A runner id is required.");
            return new(await fleet.RestartAsync(command.RunnerId, cancellationToken));
        }
        await fleet.StopAsync(command.StopMode, cancellationToken);
        completion.TrySetResult(null);
        return new(true);
    }

    public async ValueTask DisposeAsync()
    {
        await cancellation.CancelAsync();
        if (loop is not null) await loop;
        cancellation.Dispose();
    }

    private async Task UpdateAsync(CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(config.Settings.MetricsIntervalSeconds), time);
        try
        {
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
