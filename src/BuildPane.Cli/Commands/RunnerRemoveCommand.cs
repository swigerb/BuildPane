using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerRemoveCommand(CommandOutput outputService, IRunnerManager manager) : BuildPaneCommand<RunnerRemoveSettings>(outputService)
{
    protected override async Task<int> RunAsync(RunnerRemoveSettings settings, CancellationToken cancellationToken)
    {
        var token = await RegistrationInput.TokenAsync(Output, settings.TokenStdin, cancellationToken, "Removal");
        await manager.RemoveAsync(settings.Runner, token, settings.LocalOnly, settings.Force ? StopMode.CancelJobs : StopMode.Drain,
            () => Output.Line(settings.Force ? $"Stopping {settings.Runner} and canceling its active job."
                : $"Stopping {settings.Runner}; an active job finishes first. Press Ctrl+C to keep the runner, or use --force to cancel the job."), cancellationToken);
        if (settings.Json) Output.Json(new RunnerActionOutput(settings.Runner, "removed"));
        else Output.Line($"Removed {settings.Runner}.");
        return 0;
    }
}
