using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class StartupEnableCommand(CommandOutput outputService, IStartupManager startup) : BuildPaneCommand<StartupEnableSettings>(outputService)
{
    protected override async Task<int> RunAsync(StartupEnableSettings settings, CancellationToken cancellationToken)
    {
        var mode = CommandHelpers.Parse(settings.Mode, StartupMode.Background);
        await startup.EnableAsync(mode, cancellationToken);
        Output.Line($"Startup enabled ({mode}).");
        return 0;
    }
}
