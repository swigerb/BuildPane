using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class StatusCommand(CommandOutput outputService, StatusReader reader, ISupervisorLock supervisorLock) : BuildPaneCommand<OutputSettings>(outputService)
{
    protected override async Task<int> RunAsync(OutputSettings settings, CancellationToken cancellationToken)
    {
        var (status, mode, problem) = await reader.ReadAsync(cancellationToken);
        var (_, runners, snapshot, workBytes) = status;
        if (settings.Json) Output.StatusJson(status);
        else
        {
            Output.Line(mode is null ? supervisorLock.IsHeld() ? "Daemon: not running; local watch is supervising." : "Daemon: not running" :
                mode == DashboardMode.Local ? "Daemon: not running; local watch is supervising." : "Daemon: running");
            if (runners.Count == 0) Output.Line("No runners configured. Run 'buildpane init' to add one.");
            else Output.Table(["Runner", "Target", "State", "Job"], runners.Select(runner =>
                {
                    RunnerState? state = snapshot!.Runners.FirstOrDefault(value => value.RunnerId == runner.Id);
                    return new string?[] { runner.Name, runner.Target, state is { Hold: { } hold } ? $"{state.Status}: {hold.Text}" : state?.Status.ToString() ?? (runner.Paused ? "Paused" : "Stopped"), state?.CurrentJob?.JobName };
                }));
            foreach (JobAlert alert in snapshot!.Alerts) Output.Line("! " + Display.Alert(alert));
            foreach ((_, string warning) in snapshot.SupportWarnings()) Output.Line($"! {warning}.");
            if (snapshot.Host is { } host)
                Output.Table(["CPU", "Memory", "Disk"], [new string?[] { host.CpuPercent is { } cpu ? $"{cpu:0.#}%" : null,
                    host.MemoryUsedBytes is { } used && host.MemoryTotalBytes is { } total
                        ? FormattableString.Invariant($"{used / 1_000_000_000d:0.0}/{total / 1_000_000_000d:0.0} GB") : null,
                    string.Join(", ", host.Disks.Select(disk => FormattableString.Invariant($"{disk.Path}: {disk.FreeBytes / 1_000_000_000d:0.0} GB{(disk.IsLow ? " LOW" : "")}"))) }]);
            if (snapshot.LastCleanup is { } cleanup) Output.Line(Display.Cleanup(cleanup) + $" ({cleanup.CompletedAt.ToLocalTime():g})");
            Output.Line($"_work: {Display.WorkSize(workBytes)}");
        }
        if (problem is not null) Output.ErrorLine(StatusReader.Unchecked(problem));
        return 0;
    }
}
