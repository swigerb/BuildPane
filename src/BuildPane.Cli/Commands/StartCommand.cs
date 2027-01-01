using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class StartCommand(CommandOutput outputService, DaemonLauncher launcher, IKeyReader keys, TimeProvider time, IConfigStore? config = null,
    IRunHistoryStore? history = null, RerunService? rerun = null, BuildsAccess? builds = null, IMachineConnector? connector = null, IJobLogStore? jobLogs = null, IUpdateChecker? updates = null) : BuildPaneCommand<StartSettings>(outputService)
{
    protected override async Task<int> RunAsync(StartSettings settings, CancellationToken cancellationToken)
    {
        var connection = await launcher.EnsureAsync(cancellationToken);
        await using IDashboardSource source = connection.Source!;
        string message = source.Current.Runners.Any(runner => runner.Status == Core.Models.RunnerStatus.Draining)
            ? "Daemon is running and draining; waiting for active jobs to finish." : "Daemon is running.";
        if (settings.Watch)
            await WatchCommand.DisplayAsync(Output, source, settings, keys, time, cancellationToken, config, history, rerun, builds, connector, jobLogs: jobLogs, updates: updates);
        else if (settings.Json)
            Output.Json(new CommandMessage(message));
        else
            Output.Line(message);
        return 0;
    }
}
