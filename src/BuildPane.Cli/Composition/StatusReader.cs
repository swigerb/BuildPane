using BuildPane.Cli.Commands;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Composition;

/// <summary>Reads what <c>buildpane status</c> shows, with or without a daemon.</summary>
public sealed class StatusReader(IConfigStore config, IRunnerBridge bridge, IHostMetricsProvider metrics, IAppPaths paths, TimeProvider time)
{
    /// <returns>The status, and how the daemon is attached or null when none is running.</returns>
    internal async Task<(StatusOutput Status, DashboardMode? Mode)> ReadAsync(CancellationToken cancellationToken)
    {
        var configuration = await config.LoadAsync(cancellationToken);
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status is not (BridgeConnectStatus.Connected or BridgeConnectStatus.NotRunning))
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.");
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
        long? workBytes = CommandHelpers.MeasuredWorkSize(configuration, snapshot) ?? await CommandHelpers.WorkSizeAsync(configuration, cancellationToken);
        return (new StatusOutput(source is not null, configuration.Runners, snapshot, workBytes), source?.Mode);
    }
}
