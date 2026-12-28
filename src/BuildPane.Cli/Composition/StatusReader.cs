using BuildPane.Cli.Commands;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using BuildPane.Runner.Distribution;

namespace BuildPane.Cli.Composition;

/// <summary>Reads what <c>buildpane status</c> shows, with or without a daemon.</summary>
public sealed class StatusReader(IConfigStore config, IRunnerBridge bridge, IHostMetricsProvider metrics, IAppPaths paths, TimeProvider time,
    IBuildsClient builds, IRunHistoryStore history, RunnerSupportReader? support = null)
{
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(10);

    internal static string Unchecked(string problem) => "Some queued jobs were not checked: " + problem;

    /// <returns>
    /// The status, how the daemon is attached or null when none is running, and why some queued jobs could not be checked.
    /// </returns>
    internal async Task<(StatusOutput Status, DashboardMode? Mode, string? QueueProblem)> ReadAsync(CancellationToken cancellationToken)
    {
        var configuration = await config.LoadAsync(cancellationToken);
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status is not (BridgeConnectStatus.Connected or BridgeConnectStatus.NotRunning))
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        await using IDashboardSource? source = connection.Source;
        var snapshot = source?.Current;
        if (snapshot?.Host is not { } currentHost || currentHost.CpuPercent is null || currentHost.Disks.Count == 0)
        {
            string[] disks = CommandHelpers.DiskPaths(configuration, paths);
            long threshold = configuration.Settings.LowDiskThresholdGigabytes * 1024L * 1024 * 1024;
            HostMetricsSnapshot initial = await metrics.SampleAsync(disks, threshold, cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(250), time, cancellationToken);
            HostMetricsSnapshot host = await metrics.SampleAsync(disks, threshold, cancellationToken);
            if (snapshot is null)
                snapshot = new DashboardSnapshot { CapturedAt = host.SampledAt, StartedAt = host.SampledAt, Version = ApplicationVersion.Value,
                    ProcessId = Environment.ProcessId, Host = host };
            else
                snapshot = snapshot with { Host = snapshot.Host is null ? host : snapshot.Host with {
                    CpuPercent = snapshot.Host.CpuPercent ?? host.CpuPercent ?? initial.CpuPercent,
                    MemoryUsedBytes = snapshot.Host.MemoryUsedBytes ?? host.MemoryUsedBytes,
                    MemoryTotalBytes = snapshot.Host.MemoryTotalBytes ?? host.MemoryTotalBytes,
                    Disks = snapshot.Host.Disks.Count == 0 ? host.Disks : snapshot.Host.Disks } };
        }
        snapshot = snapshot with { Runners = [.. snapshot.Runners, .. configuration.Runners.Where(runner => runner.Enabled && runner.Paused && !snapshot.Runners.Any(state => state.RunnerId == runner.Id))
            .Select(runner => new RunnerState { RunnerId = runner.Id, Name = runner.Name, Target = runner.Target, Status = RunnerStatus.Paused, ChangedAt = snapshot.CapturedAt, Labels = runner.Labels, Ephemeral = runner.Ephemeral })] };
        (IReadOnlyList<JobAlert> queue, string? problem) = await QueueAlertsAsync(configuration, snapshot.Runners, cancellationToken);
        snapshot = snapshot with { Alerts = [.. snapshot.Alerts, .. queue] };
        snapshot = snapshot with { RunnerSupport = await SupportAsync(configuration, snapshot, cancellationToken) };
        long? workBytes = CommandHelpers.MeasuredWorkSize(configuration, snapshot) ?? await CommandHelpers.WorkSizeAsync(configuration, cancellationToken);
        return (new StatusOutput(source is not null, configuration.Runners, snapshot, workBytes), source?.Mode, problem);
    }

    private async Task<IReadOnlyList<RunnerSupport>> SupportAsync(BuildPaneConfig configuration, DashboardSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (support is null) return snapshot.RunnerSupport;
        using var limit = new CancellationTokenSource(QueueTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try
        {
            return await support.ReadAsync(configuration.Runners.Where(runner => runner.Enabled && runner.Removing is null &&
                RunnerSupport.Applies(snapshot.Runners.FirstOrDefault(state => state.RunnerId == runner.Id)?.Status ?? RunnerStatus.Stopped)), linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return snapshot.RunnerSupport; }
    }

    /// <summary>Works without <c>gh</c>: then there are no alerts about queued jobs, and nothing to report.</summary>
    private async Task<(IReadOnlyList<JobAlert> Alerts, string? Problem)> QueueAlertsAsync(BuildPaneConfig configuration, IReadOnlyList<RunnerState> runners, CancellationToken cancellationToken)
    {
        if (configuration.Settings.Alerts.WaitingMinutes <= 0 || configuration.Runners.All(runner => !runner.Enabled) && configuration.Settings.Repositories.Count == 0) return ([], null);
        // The shared monitor belongs to the dashboard, and several reads can run at once in the MCP server.
        var monitor = new BuildsMonitor(builds, token => BuildTargets.LoadAsync(config, history, token), time);
        using var limit = new CancellationTokenSource(QueueTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try
        {
            BuildsSnapshot snapshot = await monitor.FetchQueueAsync(linked.Token);
            return (monitor.QueueAlerts(runners), snapshot.Errors.Append(snapshot.QueueError).OfType<BuildsError>()
                .FirstOrDefault(error => error.Kind is not (BuildsErrorKind.NotInstalled or BuildsErrorKind.NotAuthenticated))?.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return ([], "GitHub did not answer in time."); }
    }
}
