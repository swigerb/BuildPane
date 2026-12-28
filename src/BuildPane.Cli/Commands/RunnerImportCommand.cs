using System.ComponentModel;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class RunnerImportSettings : GlobalSettings
{
    [CommandArgument(0, "<folder>")]
    [Description("Folder of an installed and registered runner.")]
    public required string Folder { get; init; }

    [CommandOption("--labels")]
    [Description("Comma-separated custom labels, or \"\" for none. The runner's settings don't contain them; by default they are read from GitHub through gh.")]
    public string? Labels { get; init; }

    [CommandOption("--name")]
    [Description("Runner name on GitHub, if the runner's settings don't have it.")]
    public string? Name { get; init; }

    [CommandOption("--url")]
    [Description("Repository or organization URL, if the runner's settings don't have it.")]
    public string? Url { get; init; }

    [CommandOption("--work-directory")]
    [Description("Work directory, if the runner's settings don't have it.")]
    public string? WorkDirectory { get; init; }
}

public sealed class RunnerImportCommand(CommandOutput outputService, IRunnerImporter importer, IGitHubClient github, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerImportSettings>(outputService)
{
    protected override async Task<int> RunAsync(RunnerImportSettings settings, CancellationToken cancellationToken)
    {
        InstalledRunner runner = await importer.InspectAsync(settings.Folder, cancellationToken);
        string? name = runner.Name ?? settings.Name, url = runner.RegistrationUrl ?? settings.Url, work = runner.WorkDirectory ?? settings.WorkDirectory;
        bool interactive = CommandHelpers.Interactive(Output);
        if (interactive)
        {
            name ??= await Output.Console.AskAsync<string>("Runner name on GitHub:", cancellationToken);
            url ??= await Output.Console.AskAsync<string>("Repository or organization URL:", cancellationToken);
            work ??= await Output.Console.AskAsync<string>("Work directory:", cancellationToken);
        }
        RegistrationTarget? registration = url is null ? null : RegistrationTarget.Parse(url);
        IReadOnlyList<string>? labels = settings.Labels is null ? null : Split(settings.Labels);
        if (labels is null && registration is not null && runner.AgentId is { } id)
            labels = await github.GetRunnerLabelsAsync(registration.Scope, registration.Target, registration.GitHubUrl, id, cancellationToken);
        if (labels is null && interactive)
            labels = Split(await Output.Console.PromptAsync(new TextPrompt<string>("Custom labels (comma-separated, optional):").AllowEmpty(), cancellationToken));

        List<string> missing = [];
        if (name is null) missing.Add("name (--name)");
        if (registration is null) missing.Add("repository or organization URL (--url)");
        if (work is null) missing.Add("work directory (--work-directory)");
        if (labels is null) missing.Add("custom labels (--labels, \"\" for none)");
        if (missing.Count > 0) throw new BuildPaneException($"Could not read the runner's {string.Join(", ", missing)}. Pass the options shown.") { Code = ErrorCodes.InputRequired };

        await RegistrationInput.WarnAsync(Output, registration!, github, cancellationToken);
        ImportResult result = await importer.ImportAsync(new()
        {
            Directory = runner.Directory, Name = name!, Registration = registration!, WorkDirectory = work!, Labels = labels!,
            RunnerGroup = runner.RunnerGroup, Ephemeral = runner.Ephemeral,
        }, cancellationToken);
        Output.Line($"Imported {result.Profile.Name} ({result.Profile.Id}) for {result.Profile.Target}.");
        if (supervisorLock.FollowsConfiguration()) Output.Line("BuildPane is already running and starts the runner within a few seconds.");
        else if (supervisorLock.IsHeld()) Output.Line("An older version of BuildPane is still running. Restart BuildPane to start the runner.");
        if (result.Hooks.Message is not null) Output.ErrorLine(result.Hooks.Message);
        RegistrationInput.WorkflowHint(Output, result.Profile);
        return 0;
    }

    private static string[] Split(string labels) => labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
