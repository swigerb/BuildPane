using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Commands;

public sealed class RunnerUpdateCommand(CommandOutput outputService, IRunnerManager manager) : BuildPaneCommand<RunnerIdSettings>(outputService)
{
    protected override async Task<int> RunAsync(RunnerIdSettings settings, CancellationToken cancellationToken)
    {
        string version = await manager.UpdateAsync(settings.Runner, cancellationToken: cancellationToken);
        Output.Line($"{settings.Runner}: {version}");
        return 0;
    }
}
