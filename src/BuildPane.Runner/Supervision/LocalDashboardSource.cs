using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;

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
    private readonly JobWatch? watch;
    private readonly JobProcesses? jobProcesses;
    private readonly RunnerReleaseCache? releaseCache;
    private readonly RunnerSupportReader? support;
    private readonly IKeepAwake? keepAwake;
    private readonly AutoCleanup? cleanup;
    private readonly IJobLogStore? jobLogs;
    private readonly JobLimiter? limiter;
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DashboardSnapshot current;
    private Task? loop;
    private Task? releaseLoop;
    private Task? supportLoop;
    private Task? limitLoop;
    internal static readonly TimeSpan SupportInterval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan PruneInterval = TimeSpan.FromDays(1);
    private readonly CancellationTokenSource cancellation = new();
    private CancellationTokenSource? linked;
    private int started;
    private int disposed;
    private int drainStarted;
    private bool fleetStopped;
    private readonly object shutdownGate = new();
    private readonly object snapshotGate = new();
    private TaskCompletionSource<DashboardCommandResult>? drain;
    private TaskCompletionSource<DashboardCommandResult>? force;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> backgroundErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (string Repository, string Workflow, string Key, string Name, TimeSpan? Average)> jobAverages = [];

    public LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, BuildPaneConfig config, string version, TimeProvider time,
        IRunnerDownloader? downloader = null, IAppPaths? paths = null, IProcessSampler? processes = null, JobProcesses? jobProcesses = null, RunnerSupportReader? support = null, IKeepAwake? keepAwake = null, AutoCleanup? cleanup = null, IJobLogStore? jobLogs = null, JobLimiter? limiter = null)
        : this(fleet, metrics, history, log, config, null, version, time, downloader, paths, processes, jobProcesses, support, keepAwake, cleanup, jobLogs, limiter) { }

    private LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, IConfigStore configStore, string version, TimeProvider time,
        IRunnerDownloader? downloader, IAppPaths? paths, IProcessSampler? processes, JobProcesses? jobProcesses, RunnerSupportReader? support, IKeepAwake? keepAwake, AutoCleanup? cleanup, IJobLogStore? jobLogs, JobLimiter? limiter)
        : this(fleet, metrics, history, log, null, configStore, version, time, downloader, paths, processes, jobProcesses, support, keepAwake, cleanup, jobLogs, limiter) { }

    public static LocalDashboardSource FromConfigStore(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, IConfigStore configStore, string version, TimeProvider time,
        IRunnerDownloader? downloader = null, IAppPaths? paths = null, IProcessSampler? processes = null, JobProcesses? jobProcesses = null, RunnerSupportReader? support = null, IKeepAwake? keepAwake = null, AutoCleanup? cleanup = null, IJobLogStore? jobLogs = null, JobLimiter? limiter = null)
        => new(fleet, metrics, history, log, configStore, version, time, downloader, paths, processes, jobProcesses, support, keepAwake, cleanup, jobLogs, limiter);

    private LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, BuildPaneConfig? config, IConfigStore? configStore, string version, TimeProvider time,
        IRunnerDownloader? downloader, IAppPaths? paths, IProcessSampler? processes, JobProcesses? jobProcesses, RunnerSupportReader? support, IKeepAwake? keepAwake, AutoCleanup? cleanup, IJobLogStore? jobLogs, JobLimiter? limiter)
    {
        this.fleet = fleet; this.metrics = metrics; this.history = history; this.log = log;
        this.config = config; this.configStore = configStore; this.time = time;
        this.jobProcesses = jobProcesses; this.support = support; this.keepAwake = keepAwake; this.cleanup = cleanup; this.jobLogs = jobLogs; this.limiter = limiter;
        watch = processes is null ? null : new(processes);
        if (downloader is not null && paths is not null) releaseCache = new(downloader, paths, time);
        current = new() { CapturedAt = time.GetUtcNow(), StartedAt = time.GetUtcNow(), Version = version, ProcessId = Environment.ProcessId, AssignedLabels = RunnerLabels.Effective([]) };
    }

    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current => Volatile.Read(ref current);
    public Task<string?> Completion => completion.Task;
    /// <summary>See <see cref="DashboardSnapshot.DesktopNotifications"/>.</summary>
    public NotificationSettings? DesktopNotifications
    {
        set { if (Current.DesktopNotifications != value) UpdateSnapshot(snapshot => snapshot with { DesktopNotifications = value }); }
    }

    /// <summary>See <see cref="DashboardSnapshot.UndeliveredNotices"/>.</summary>
    public IReadOnlyList<string> UndeliveredNotices
    {
        get => Current.UndeliveredNotices;
        set => UpdateSnapshot(snapshot => snapshot with { UndeliveredNotices = value });
    }

    public bool DrainRequested => Volatile.Read(ref drainStarted) != 0;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        BuildPaneConfig settings = config ?? await configStore!.LoadAsync(cancellationToken);
        UpdateSnapshot(snapshot => snapshot with { Runners = fleet.States });
        linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, cancellationToken);
        loop = Task.Run(() => UpdateAsync(settings, linked.Token), CancellationToken.None);
        if (releaseCache is not null)
            releaseLoop = Task.Run(() => releaseCache.MonitorAsync(version => UpdateSnapshot(snapshot => snapshot with { LatestRunnerVersion = version }), linked.Token,
                error => BackgroundError("release", "Runner release monitor unavailable", error)), CancellationToken.None);
        if (limiter is not null) limitLoop = Task.Run(() => LimitJobsAsync(limiter, settings, linked.Token), CancellationToken.None);
        if (support is not null) supportLoop = Task.Run(() => MonitorSupportAsync(support, settings, linked.Token), CancellationToken.None);
    }

    /// <summary>On its own, because the measurements of the other loop can take longer than a job needs to get to its first step.</summary>
    private async Task LimitJobsAsync(JobLimiter limiter, BuildPaneConfig config, CancellationToken token)
    {
        using PeriodicTimer timer = new(JobLimiter.Interval, time);
        try
        {
            do
            {
                try { await limiter.UpdateAsync(fleet.States, async cancel => configStore is null ? config : config = await configStore.LoadAsync(cancel), token); BackgroundRecovered("limits"); }
                catch (Exception e) when (e is not OutOfMemoryException && !(e is OperationCanceledException && token.IsCancellationRequested)) { BackgroundError("limits", "Job limits unavailable", e); }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>GitHub is asked once a day. The short interval notices runners that were paused, updated or added.</summary>
    private async Task MonitorSupportAsync(RunnerSupportReader support, BuildPaneConfig config, CancellationToken token)
    {
        using PeriodicTimer timer = new(SupportInterval, time);
        try
        {
            do
            {
                try
                {
                    if (configStore is not null) config = await configStore.LoadAsync(token);
                    HashSet<string> stopped = [.. fleet.States.Where(state => RunnerSupport.Applies(state.Status)).Select(state => state.RunnerId)];
                    IReadOnlyList<RunnerSupport> found = await support.ReadAsync(config.Runners.Where(runner => stopped.Contains(runner.Id)), token);
                    UpdateSnapshot(snapshot => snapshot with { RunnerSupport = found });
                    BackgroundRecovered("support");
                }
                catch (ConfigException) { }
                catch (Exception e) when (e is not OutOfMemoryException && !(e is OperationCanceledException && token.IsCancellationRequested)) { BackgroundError("support", "Runner version check unavailable", e); }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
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
            if (!await fleet.SetPausedAsync(command.RunnerId, paused, cancellationToken)) return new(false, "Unknown runner.");
            return new(true, paused ? null : fleet.Hold?.Text);
        }
        if (command.Kind == DashboardCommandKind.CancelJob)
        {
            if (command.RunnerId is null) return new(false, "A runner id is required.");
            return await fleet.CancelJobAsync(command.RunnerId, command.JobId, cancellationToken);
        }
        if (command.Kind is DashboardCommandKind.ListProcesses or DashboardCommandKind.EndProcess)
        {
            if (jobProcesses is null) return new(false, "Processes are unavailable.");
            RunnerState? runner = fleet.States.FirstOrDefault(state => state.RunnerId == command.RunnerId);
            if (command.Kind == DashboardCommandKind.ListProcesses) return await Task.Run(() => jobProcesses.List(runner, command.JobId), cancellationToken);
            DashboardCommandResult ended = await Task.Run(() => jobProcesses.End(runner, command.JobId, command.Process), cancellationToken);
            if (ended.Accepted) log.Publish(command.RunnerId, LogSource.BuildPane, LogSeverity.Warning, $"Ended process {command.Process!.Id} of the job, and everything below it, on request.");
            return ended;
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
            UpdateSnapshot(snapshot =>
            {
                fleetStopped = true;
                return snapshot with { CapturedAt = time.GetUtcNow(), Runners = fleet.States };
            });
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
        if (releaseLoop is not null) await releaseLoop;
        if (supportLoop is not null) await supportLoop;
        if (limitLoop is not null) await limitLoop;
        if (cleanup is not null) await cleanup.Completion;
        await KeepAwakeAsync(false);
        linked?.Dispose();
        cancellation.Dispose();
    }

    private void UpdateSnapshot(Func<DashboardSnapshot, DashboardSnapshot> update)
    {
        lock (snapshotGate) Volatile.Write(ref current, update(current));
    }

    private async Task UpdateAsync(BuildPaneConfig config, CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(config.Settings.MetricsIntervalSeconds), time);
        DateTimeOffset nextPrune = DateTimeOffset.MinValue;
        long? readRuns = null, readTotals = null;
        try
        {
            while (true)
            {
                if (time.GetUtcNow() >= nextPrune)
                {
                    nextPrune = time.GetUtcNow() + PruneInterval;
                    try { if (config.Settings.HistoryRetentionDays > 0) await history.PruneAsync(time.GetUtcNow().AddDays(-config.Settings.HistoryRetentionDays), token); BackgroundRecovered("prune"); }
                    catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("prune", "History pruning unavailable", e); }
                    try { if (jobLogs is not null) await jobLogs.PruneAsync(token); BackgroundRecovered("logs"); }
                    catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("logs", "Old job logs could not be removed", e); }
                }
                if (configStore is not null)
                {
                    // Runners and alert thresholds can change while this runs. The fleet reports an invalid file.
                    try
                    {
                        BuildPaneConfig changed = await configStore.LoadAsync(token);
                        config = config with { Runners = changed.Runners, Settings = config.Settings with { Alerts = changed.Settings.Alerts, KeepAwake = changed.Settings.KeepAwake, Cleanup = changed.Settings.Cleanup } };
                    }
                    catch (ConfigException) { }
                }
                await KeepAwakeAsync(config.Settings.KeepAwake && fleet.States.Any(state => state.CurrentJob is not null));
                HostMetricsSnapshot? host = Current.Host;
                IReadOnlyList<JobExecution> runs = Current.RecentRuns;
                RunHistorySummary totals = Current.Totals;
                try
                {
                    metrics.SetActive([.. config.Runners.Where(runner => fleet.States.Any(state => state.RunnerId == runner.Id && state.CurrentJob is not null)).Select(runner => Path.Combine(runner.InstallDirectory, runner.WorkDirectory))]);
                    host = await metrics.SampleAsync(config.Runners.Select(runner => Path.Combine(runner.InstallDirectory, runner.WorkDirectory)).ToArray(), config.Settings.LowDiskThresholdGigabytes * 1024L * 1024L * 1024L, token);
                    BackgroundRecovered("metrics");
                }
                catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("metrics", "Host metrics unavailable", e); }
                if (!DrainRequested) cleanup?.Check(host, config, result => UpdateSnapshot(snapshot => snapshot with { LastCleanup = result }), token);
                // Taken before reading, so a job saved meanwhile is read the next time.
                long? changes = history.Changes;
                if (changes is null || changes != readRuns)
                {
                    try { runs = await history.QueryAsync(new() { Limit = 8 }, token); readRuns = changes; BackgroundRecovered("history"); }
                    catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("history", "History unavailable", e); }
                }
                if (changes is null || changes != readTotals)
                {
                    try { totals = await history.SummarizeAsync(new() { Limit = int.MaxValue }, token); readTotals = changes; BackgroundRecovered("summary"); }
                    catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("summary", "History summary unavailable", e); }
                }
                IReadOnlyList<RunnerState> runners = fleet.States;
                foreach (RunnerState runner in runners)
                {
                    JobExecution? job = runner.CurrentJob;
                    if (job is null || job.AverageDuration is not null || job.Repository is not { } repository || job.Workflow is not { } workflow)
                    {
                        continue;
                    }
                    string key = job.JobKey ?? job.JobName;
                    if (jobAverages.TryGetValue(job.Id, out var cached) && cached.Repository == repository && cached.Workflow == workflow && cached.Key == key && cached.Name == job.JobName)
                    {
                        continue;
                    }
                    try
                    {
                        TimeSpan? average = await history.AverageDurationAsync(repository, workflow, key, job.JobName, token);
                        jobAverages[job.Id] = (repository, workflow, key, job.JobName, average);
                        BackgroundRecovered("average");
                    }
                    catch (Exception e) when (e is not OutOfMemoryException && e is not OperationCanceledException) { BackgroundError("average", "Job duration history unavailable", e); }
                }
                runners = fleet.States;
                foreach (Guid id in jobAverages.Keys.Where(id => runners.All(runner => runner.CurrentJob?.Id != id)).ToArray()) jobAverages.Remove(id);
                RunnerState[] withAverages = runners.Select(runner =>
                {
                    JobExecution? job = runner.CurrentJob;
                    if (job is null || job.AverageDuration is not null || !jobAverages.TryGetValue(job.Id, out var cached) || cached.Average is not { } average) return runner;
                    return runner with { CurrentJob = job with { AverageDuration = average } };
                }).ToArray();
                IReadOnlyList<JobAlert> alerts = watch?.Update(withAverages, config.Settings, time.GetUtcNow()) ?? [];
                if (watch is not null) withAverages = [.. withAverages.Select(watch.WithUsage)];
                UpdateSnapshot(snapshot => snapshot with { CapturedAt = time.GetUtcNow(), Runners = fleetStopped ? snapshot.Runners : withAverages, Alerts = fleetStopped ? [] : alerts, Host = host, RecentRuns = runs, Totals = totals });
                if (!await timer.WaitForNextTickAsync(token)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task KeepAwakeAsync(bool awake)
    {
        if (keepAwake is null) return;
        try
        {
            if (await keepAwake.SetAsync(awake) is { } refused)
                log.Publish(null, LogSource.BuildPane, LogSeverity.Warning, "This PC can go to sleep during the job: " + refused);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { BackgroundError("awake", "Keeping the PC awake is unavailable", e); }
    }

    private void BackgroundError(string key, string label, Exception error)
    {
        string message = label + ": " + error.Message;
        if (backgroundErrors.TryGetValue(key, out string? previous) && previous == message) return;
        backgroundErrors[key] = message;
        log.Publish(null, LogSource.BuildPane, LogSeverity.Error, message);
    }

    private void BackgroundRecovered(string key) => backgroundErrors.TryRemove(key, out _);
}
