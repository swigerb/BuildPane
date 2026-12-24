using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Commands;

public sealed class RunnerRemoveCommand(CommandOutput outputService, IRunnerManager manager) : BuildPaneCommand<RunnerRemoveSettings>(outputService)
{
    protected override async Task<int> RunAsync(RunnerRemoveSettings settings, CancellationToken cancellationToken)
    {
        var token = await RegistrationInput.TokenAsync(Output, settings.TokenStdin, cancellationToken, "Removal");
        await manager.RemoveAsync(settings.Runner, token, settings.LocalOnly, cancellationToken);
        Output.Line($"Removed {settings.Runner}.");
        return 0;
    }
}
