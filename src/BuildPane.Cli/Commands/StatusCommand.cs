using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class StatusCommand(CommandOutput outputService, IConfigStore config, IRunnerBridge bridge, IHostMetricsProvider metrics) : BuildPaneCommand<OutputSettings>(outputService)
{
    protected override async Task<int> RunAsync(OutputSettings settings, CancellationToken cancellationToken)
    {
        var configuration = await config.LoadAsync(cancellationToken);
        var connection = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status is not (BridgeConnectStatus.Connected or BridgeConnectStatus.NotRunning))
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.");
        await using IDashboardSource? source = connection.Source;
        var snapshot = source?.Current;
        if (snapshot is null)
        {
            var host = await metrics.SampleAsync(configuration.Runners.Select(runner => Path.IsPathRooted(runner.WorkDirectory)
                ? runner.WorkDirectory : Path.Combine(runner.InstallDirectory, runner.WorkDirectory)).ToArray(),
                configuration.Settings.LowDiskThresholdGigabytes * 1024L * 1024 * 1024, cancellationToken);
            snapshot = new DashboardSnapshot { CapturedAt = host.SampledAt, StartedAt = host.SampledAt, Version = ApplicationVersion.Value,
                ProcessId = Environment.ProcessId, Host = host };
        }
        if (settings.Json) Output.Json(new StatusOutput(source is not null, configuration.Runners, snapshot));
        else
        {
            Output.Line(source is null ? "Daemon: not running" : "Daemon: running");
            Output.Table(["Runner", "Target", "State", "Job"], configuration.Runners.Select(runner =>
            {
                RunnerState? state = snapshot.Runners.FirstOrDefault(value => value.RunnerId == runner.Id);
                return new string?[] { runner.Name, runner.Target, state?.Status.ToString() ?? "Stopped", state?.CurrentJob?.JobName };
            }));
            if (snapshot.Host is { } host)
                Output.Table(["CPU", "Memory", "Disk"], [new string?[] { host.CpuPercent is { } cpu ? $"{cpu:0.#}%" : null,
                    host.MemoryUsedBytes is { } used && host.MemoryTotalBytes is { } total ? $"{used / 1024 / 1024}/{total / 1024 / 1024} MiB" : null,
                    string.Join(", ", host.Disks.Select(disk => $"{disk.Path}: {disk.FreeBytes / 1024 / 1024 / 1024} GiB{(disk.IsLow ? " LOW" : "")}")) }]);
        }
        return 0;
    }
}
