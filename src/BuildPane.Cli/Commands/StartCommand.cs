using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class StartCommand(CommandOutput outputService, DaemonLauncher launcher, IKeyReader keys, TimeProvider time) : BuildPaneCommand<StartSettings>(outputService)
{
    protected override async Task<int> RunAsync(StartSettings settings, CancellationToken cancellationToken)
    {
        var connection = await launcher.EnsureAsync(cancellationToken);
        await using IDashboardSource source = connection.Source!;
        if (settings.Watch)
            await WatchCommand.DisplayAsync(Output, source, settings, keys, time, cancellationToken);
        else if (settings.Json)
            Output.Json(new CommandMessage("Daemon is running."));
        else
            Output.Line("Daemon is running.");
        return 0;
    }
}
