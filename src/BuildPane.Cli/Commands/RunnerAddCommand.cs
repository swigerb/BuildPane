using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerAddCommand(CommandOutput outputService, IRunnerManager manager, IGitHubClient github, IAppPaths paths, IConfigStore config, ISupervisorLock supervisorLock, RunnerBatch batch) : BuildPaneCommand<AddSettings>(outputService)
{
    protected override async Task<int> RunAsync(AddSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Count is < 1 or > RunnerBatch.MaxCount) throw new BuildPaneException($"--count must be between 1 and {RunnerBatch.MaxCount}.") { Code = ErrorCodes.InvalidArgument };
        string[] targets = [.. settings.Targets.Distinct(StringComparer.OrdinalIgnoreCase)];
        if (settings.Count > 1 || targets.Length > 1) return await AddSeveralAsync(settings, targets, cancellationToken) ? 0 : 1;
        var request = await RegistrationInput.RequestAsync(Output, settings, targets.SingleOrDefault(), github, paths, config, false, cancellationToken);
        var result = await RegistrationInput.ProgressAsync(Output, progress => manager.AddAsync(request, progress, cancellationToken));
        if (settings.Json) { Output.Json(new AddOutput([AddedRunner.From(result)], [])); return 0; }
        Output.Line($"Added {result.Profile.Name} ({result.Profile.Id}), runner {result.RunnerVersion}.");
        RunnerBatch.SupervisorHint(Output, supervisorLock, "runner");
        if (result.Hooks.Message is not null) Output.ErrorLine(result.Hooks.Message);
        RegistrationInput.WorkflowHint(Output, result.Profile);
        return 0;
    }

    private async Task<bool> AddSeveralAsync(AddSettings settings, string[] targets, CancellationToken cancellationToken)
    {
        if (settings.Directory is not null) throw new BuildPaneException("--directory is for one runner. Leave it out, or set settings.runnersDirectory in config.json.") { Code = ErrorCodes.InvalidArgument };
        if (settings.Organization is not null && targets.Length > 0) throw new BuildPaneException("Use either --org or --repo to add several runners.") { Code = ErrorCodes.InvalidArgument };
        RunnerScope scope = settings.Organization is not null ? RunnerScope.Organization : CommandHelpers.Parse(settings.Scope, RunnerScope.Repository);
        if (settings.Organization is not null) targets = [settings.Organization];
        if (targets.Length == 0) throw new BuildPaneException("A repository (owner/repo) or organization is required. Use --repo or --org.") { Code = ErrorCodes.InputRequired };
        if (settings.TokenStdin && targets.Length > 1) throw new BuildPaneException("A registration token is only valid for one repository. Sign in to gh to add runners for several.") { Code = ErrorCodes.InvalidArgument };
        SecretValue? token = await RegistrationInput.TokenAsync(Output, settings.TokenStdin, cancellationToken);
        if (token is null && targets.Length == 1 && CommandHelpers.Interactive(Output)) token = await RegistrationInput.AskTokenAsync(Output, cancellationToken);
        if (settings.Ephemeral) Output.ErrorLine("Ephemeral runners require authenticated gh for unattended recycling.");
        var template = new AddRunnerRequest
        {
            Name = "", Scope = scope, Target = "", GitHubUrl = settings.GitHubUrl, Labels = RegistrationInput.Labels(settings.Labels), RunnerGroup = settings.Group,
            WorkDirectory = settings.WorkDirectory, Ephemeral = settings.Ephemeral, Replace = settings.Replace, RegistrationToken = token,
        };
        return await batch.AddAsync([.. targets.Select(target => (scope, target))], settings.Count, settings.Name, template, settings.AllowPublic, null, cancellationToken);
    }
}
