using System.Globalization;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class WorkflowListCommand(CommandOutput output, IWorkflowsClient client, IConfigStore config, IRunHistoryStore history) : BuildPaneCommand<WorkflowSettings>(output)
{
    protected override async Task<int> RunAsync(WorkflowSettings settings, CancellationToken cancellationToken)
    {
        GitHubRepository repository = await WorkflowTarget.RepositoryAsync(settings.Repository, config, history, cancellationToken);
        StartableWorkflows found = await client.GetStartableAsync(repository, cancellationToken);
        if (settings.Json) Output.Json<IReadOnlyList<WorkflowOutput>>([.. found.Workflows.Select(workflow => WorkflowOutput.From(repository, workflow))]);
        else if (found.Workflows.Count == 0) Output.Line($"{repository} has no workflow with a manual trigger (workflow_dispatch) on {found.DefaultBranch}.");
        else Output.Table(["Workflow", "File", "Inputs"], found.Workflows.Select(workflow => new string?[]
        {
            workflow.Name, workflow.File, string.Join(", ", workflow.Inputs.Select(input => input.Name + (input.Required && input.Default is null ? " (required)" : ""))),
        }));
        return 0;
    }
}

public sealed class WorkflowRunCommand(CommandOutput output, IWorkflowsClient client, IConfigStore config, IRunHistoryStore history) : BuildPaneCommand<WorkflowRunSettings>(output)
{
    protected override async Task<int> RunAsync(WorkflowRunSettings settings, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string text in settings.Inputs)
        {
            int separator = text.IndexOf('=', StringComparison.Ordinal);
            if (separator < 1 || !values.TryAdd(text[..separator], text[(separator + 1)..]))
                throw new BuildPaneException("--input must be name=value, once for each name.") { Code = ErrorCodes.InvalidArgument };
        }
        bool ask = CommandHelpers.Interactive(Output) && !Output.InputRedirected && !settings.Yes;
        GitHubRepository repository = await WorkflowTarget.RepositoryAsync(settings.Repository, config, history, cancellationToken);
        StartableWorkflows found = await client.GetStartableAsync(repository, cancellationToken);
        ManualWorkflow workflow = Find(found, settings.Workflow);
        string branch = settings.Branch ?? found.DefaultBranch;
        if (branch != found.DefaultBranch)
            workflow = await client.GetOnBranchAsync(repository, workflow, branch, cancellationToken)
                ?? throw new BuildPaneException($"{workflow.File} cannot be started on '{branch}': the branch is missing, or the workflow has no manual trigger there.") { Code = ErrorCodes.NotFound };
        if (values.Keys.FirstOrDefault(name => workflow.Inputs.All(input => input.Name != name)) is { } unknown)
            throw new BuildPaneException($"{workflow.File} has no input '{unknown}'." + (workflow.Inputs.Count == 0 ? "" : $" It has: {string.Join(", ", workflow.Inputs.Select(input => input.Name))}.")) { Code = ErrorCodes.InvalidArgument };
        foreach (WorkflowInput input in workflow.Inputs)
        {
            bool given = values.TryGetValue(input.Name, out string? value);
            if (!given && ask) { if (await AskAsync(input, cancellationToken) is { } answer) values[input.Name] = answer; }
            else if (given && input.Check(value) is { } wrong) throw new BuildPaneException(wrong) { Code = ErrorCodes.InvalidArgument };
            else if (!given && input.Required && string.IsNullOrEmpty(input.Default))
                throw new BuildPaneException($"'{input.Name}' needs a value. Pass --input {input.Name}=<value>." + (input.Options.Count == 0 ? "" : $" It is one of: {string.Join(", ", input.Options)}.")) { Code = ErrorCodes.InputRequired };
        }
        string name = $"{workflow.Name} ({workflow.File}) on {branch} in {repository}";
        if (!settings.Yes)
        {
            if (!ask) throw new BuildPaneException($"Pass --yes to start {name} without a prompt.") { Code = ErrorCodes.InputRequired };
            foreach (WorkflowInput input in workflow.Inputs)
                Output.Line($"  {input.Name}: {(values.TryGetValue(input.Name, out string? value) ? value : input.Default is { } standard ? $"{standard} (default)" : "(empty)")}");
            if (!await Output.Console.ConfirmAsync(Markup.Escape(CommandHelpers.Clean($"Start {name}?")!), false, cancellationToken))
            {
                Output.Line("Nothing was started.");
                return 0;
            }
        }
        long? run = await client.StartAsync(repository, workflow, branch, values, cancellationToken);
        string url = $"https://{repository.Host}/{repository.Name}/actions/" + (run is { } id ? "runs/" + id.ToString(CultureInfo.InvariantCulture) : "workflows/" + workflow.File);
        if (settings.Json) Output.Json(new StartedWorkflowOutput("started", repository.ToString(), workflow.Name, workflow.File, branch, values, run, url));
        else { Output.Line($"Started {name}."); Output.Raw(url); }
        return 0;
    }

    private static ManualWorkflow Find(StartableWorkflows found, string text)
    {
        ManualWorkflow[] matches = [.. found.Workflows.Where(workflow => workflow.Path == text || workflow.File.Equals(text, StringComparison.OrdinalIgnoreCase) || workflow.Id.ToString(CultureInfo.InvariantCulture) == text)];
        if (matches.Length == 0) matches = [.. found.Workflows.Where(workflow => workflow.Name.Equals(text, StringComparison.OrdinalIgnoreCase))];
        if (matches.Length == 1) return matches[0];
        if (matches.Length > 1) throw new BuildPaneException($"'{text}' matches several workflows. Use one of: {string.Join(", ", matches.Select(workflow => workflow.File))}.") { Code = ErrorCodes.InvalidArgument };
        throw new BuildPaneException($"{found.Repository} has no workflow '{text}' with a manual trigger (workflow_dispatch) on {found.DefaultBranch}."
            + (found.Workflows.Count == 0 ? "" : $" These can be started: {string.Join(", ", found.Workflows.Select(workflow => workflow.File))}.")) { Code = ErrorCodes.NotFound };
    }

    /// <returns>Null to leave the input out, which gives it its default.</returns>
    private async Task<string?> AskAsync(WorkflowInput input, CancellationToken cancellationToken)
    {
        string title = CommandHelpers.Clean(input.Name + (string.IsNullOrWhiteSpace(input.Description) ? "" : $" ({input.Description})"))!;
        // Spectre would read brackets in a default as its own markup.
        string standard = string.IsNullOrEmpty(input.Default) ? "" : CommandHelpers.Clean($" [{input.Default}]")!;
        if (input.Type == WorkflowInputType.Boolean)
            return await Output.Console.ConfirmAsync(Markup.Escape(title), input.Default == "true", cancellationToken) ? "true" : "false";
        var prompt = new TextPrompt<string>(Markup.Escape(title + standard + ":")).Validate(value => input.Check(value) is { } wrong && (value.Length > 0 || input.Default is null) ? ValidationResult.Error(Markup.Escape(CommandHelpers.Clean(wrong)!)) : ValidationResult.Success());
        if (input.Options.Count > 0) Output.Line("  One of: " + string.Join(", ", input.Options));
        if (!string.IsNullOrEmpty(input.Default)) prompt.DefaultValue(input.Default).HideDefaultValue();
        else if (!input.Required) prompt.AllowEmpty();
        string answer = await Output.Console.PromptAsync(prompt, cancellationToken);
        return answer.Length == 0 ? null : answer;
    }
}

internal static class WorkflowTarget
{
    internal static async Task<GitHubRepository> RepositoryAsync(string? text, IConfigStore config, IRunHistoryStore history, CancellationToken cancellationToken)
    {
        if (text is not null)
            return GitHubRepository.TryParse(text, out GitHubRepository? given) ? given
                : throw new BuildPaneException("--repository must be owner/repo or host/owner/repo.") { Code = ErrorCodes.InvalidArgument };
        IReadOnlyList<GitHubRepository> known = (await BuildTargets.LoadAsync(config, history, cancellationToken)).Repositories;
        return known.Count == 1 ? known[0] : throw new BuildPaneException("Pass --repository owner/repo." + (known.Count == 0 ? "" : $" BuildPane knows: {string.Join(", ", known)}.")) { Code = ErrorCodes.InputRequired };
    }
}

internal sealed record WorkflowInputOutput(string Name, WorkflowInputType Type, bool Required, string? Default, string? Description, IReadOnlyList<string>? Options);

internal sealed record WorkflowOutput(string Repository, long Id, string Name, string File, IReadOnlyList<WorkflowInputOutput> Inputs)
{
    public static WorkflowOutput From(GitHubRepository repository, ManualWorkflow workflow) => new(repository.ToString(), workflow.Id, workflow.Name, workflow.File,
        [.. workflow.Inputs.Select(input => new WorkflowInputOutput(input.Name, input.Type, input.Required, input.Default, input.Description, input.Options.Count == 0 ? null : input.Options))]);
}

/// <param name="Inputs">Those that were sent. GitHub uses the default of the others.</param>
/// <param name="RunId">Missing when GitHub does not say.</param>
internal sealed record StartedWorkflowOutput(string Status, string Repository, string Workflow, string File, string Branch, IReadOnlyDictionary<string, string> Inputs, long? RunId, string Url);
