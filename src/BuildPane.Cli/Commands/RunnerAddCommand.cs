using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerAddCommand(CommandOutput outputService, IRunnerManager manager, IGitHubClient github) : BuildPaneCommand<AddSettings>(outputService)
{
    protected override async Task<int> RunAsync(AddSettings settings, CancellationToken cancellationToken)
    {
        var request = await RegistrationInput.RequestAsync(Output, settings, github, false, cancellationToken);
        var result = await manager.AddAsync(request, cancellationToken: cancellationToken);
        Output.Line($"Added {result.Profile.Name} ({result.Profile.Id}), runner {result.RunnerVersion}.");
        if (result.Hooks.Message is not null) Output.ErrorLine(result.Hooks.Message);
        return 0;
    }
}
