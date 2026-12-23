using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class StartupDisableCommand(CommandOutput outputService, IStartupManager startup) : BuildPaneCommand<EmptyCommandSettings>(outputService)
{
    protected override async Task<int> RunAsync(EmptyCommandSettings settings, CancellationToken cancellationToken)
    {
        await startup.DisableAsync(cancellationToken);
        Output.Line("Startup disabled.");
        return 0;
    }
}
