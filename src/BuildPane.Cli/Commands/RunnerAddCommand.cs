using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerAddCommand(CommandOutput outputService, IRunnerManager manager, IGitHubClient github, IAppPaths paths, IConfigStore config, ISupervisorLock supervisorLock) : BuildPaneCommand<AddSettings>(outputService)
{
    protected override async Task<int> RunAsync(AddSettings settings, CancellationToken cancellationToken)
    {
        var request = await RegistrationInput.RequestAsync(Output, settings, github, paths, config, false, cancellationToken);
        var result = await RegistrationInput.ProgressAsync(Output, progress => manager.AddAsync(request, progress, cancellationToken));
        Output.Line($"Added {result.Profile.Name} ({result.Profile.Id}), runner {result.RunnerVersion}.");
        if (supervisorLock.FollowsConfiguration()) Output.Line("BuildPane is already running and starts the new runner within a few seconds.");
        else if (supervisorLock.IsHeld()) Output.Line("An older version of BuildPane is still running. Restart BuildPane to start the new runner.");
        if (result.Hooks.Message is not null) Output.ErrorLine(result.Hooks.Message);
        RegistrationInput.WorkflowHint(Output, result.Profile);
        return 0;
    }
}
