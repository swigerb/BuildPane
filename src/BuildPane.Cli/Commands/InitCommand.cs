using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class InitCommand(CommandOutput outputService, IRunnerManager manager, IGitHubClient github, IStartupManager startup, IAppPaths paths, IConfigStore config) : BuildPaneCommand<InitSettings>(outputService)
{
    protected override async Task<int> RunAsync(InitSettings settings, CancellationToken cancellationToken)
    {
        StartupMode? mode = settings.Startup is null ? null : CommandHelpers.Parse<StartupMode>(settings.Startup, StartupMode.Background);
        if (mode is { } requested && !startup.SupportedModes.Contains(requested))
            throw new BuildPaneException($"Startup mode '{requested.ToString().ToLowerInvariant()}' is not supported on this platform. Supported modes: {string.Join(", ", startup.SupportedModes.Select(value => value.ToString().ToLowerInvariant()))}.");
        var request = await RegistrationInput.RequestAsync(Output, settings, settings.Target, github, paths, config, true, cancellationToken);
        var result = await RegistrationInput.ProgressAsync(Output, progress => manager.AddAsync(request, progress, cancellationToken));
        Output.Line($"Added {result.Profile.Name} ({result.Profile.Id}), runner {result.RunnerVersion}.");
        if (result.Hooks.Message is not null) Output.ErrorLine(result.Hooks.Message);
        if (mode is null && CommandHelpers.Interactive(Output) &&
            await Output.Console.ConfirmAsync("Configure BuildPane to start with this operating system?", false, cancellationToken))
        {
            string selected = await Output.Console.PromptAsync(new SelectionPrompt<string>().Title("Startup mode")
                .AddChoices(startup.SupportedModes.Select(value => value.ToString().ToLowerInvariant())), cancellationToken);
            mode = CommandHelpers.Parse<StartupMode>(selected, StartupMode.Background);
        }
        if (mode is { } selectedMode) await startup.EnableAsync(selectedMode, cancellationToken);
        RegistrationInput.WorkflowHint(Output, result.Profile);
        return 0;
    }
}
