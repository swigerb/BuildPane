using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Commands;

public sealed class RunnerUpdateCommand(CommandOutput outputService, IRunnerManager manager) : BuildPaneCommand<RunnerIdSettings>(outputService)
{
    protected override async Task<int> RunAsync(RunnerIdSettings settings, CancellationToken cancellationToken)
    {
        string version = await RegistrationInput.ProgressAsync(Output, progress => manager.UpdateAsync(settings.Runner, progress, cancellationToken));
        Output.Line($"{settings.Runner}: {version}");
        return 0;
    }
}
