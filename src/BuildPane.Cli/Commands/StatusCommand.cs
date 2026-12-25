using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class StatusCommand(CommandOutput outputService, IConfigStore config, IRunnerBridge bridge, IHostMetricsProvider metrics,
    IAppPaths paths, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<OutputSettings>(outputService)
{
    protected override async Task<int> RunAsync(OutputSettings settings, CancellationToken cancellationToken)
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
        if (settings.Json) Output.StatusJson(new StatusOutput(source is not null, configuration.Runners, snapshot, workBytes));
        else
        {
            Output.Line(source is null ? supervisorLock.IsHeld() ? "Daemon: not running; local watch is supervising." : "Daemon: not running" :
                source.Mode == DashboardMode.Local ? "Daemon: not running; local watch is supervising." : "Daemon: running");
            if (configuration.Runners.Count == 0) Output.Line("No runners configured. Run 'buildpane init' to add one.");
            else Output.Table(["Runner", "Target", "State", "Job"], configuration.Runners.Select(runner =>
                {
                    RunnerState? state = snapshot.Runners.FirstOrDefault(value => value.RunnerId == runner.Id);
                    return new string?[] { runner.Name, runner.Target, state?.Status.ToString() ?? (runner.Paused ? "Paused" : "Stopped"), state?.CurrentJob?.JobName };
                }));
            if (snapshot.Host is { } host)
                Output.Table(["CPU", "Memory", "Disk"], [new string?[] { host.CpuPercent is { } cpu ? $"{cpu:0.#}%" : null,
                    host.MemoryUsedBytes is { } used && host.MemoryTotalBytes is { } total
                        ? FormattableString.Invariant($"{used / 1_000_000_000d:0.0}/{total / 1_000_000_000d:0.0} GB") : null,
                    string.Join(", ", host.Disks.Select(disk => FormattableString.Invariant($"{disk.Path}: {disk.FreeBytes / 1_000_000_000d:0.0} GB{(disk.IsLow ? " LOW" : "")}"))) }]);
            Output.Line($"_work: {Display.WorkSize(workBytes)}");
        }
        return 0;
    }
}
