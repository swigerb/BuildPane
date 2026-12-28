using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;

namespace BuildPane.Cli.Commands;

public sealed class BuildsCommand(CommandOutput output, IBuildsClient client, IConfigStore config, IRunHistoryStore history, TimeProvider time) : BuildPaneCommand<BuildsSettings>(output)
{
    protected override async Task<int> RunAsync(BuildsSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Limit < 1) throw new BuildPaneException("--limit must be positive.") { Code = ErrorCodes.InvalidArgument };
        GitHubRepository? only = null;
        if (settings.Repository is not null && !GitHubRepository.TryParse(settings.Repository, out only))
            throw new BuildPaneException("--repository must be owner/repo or host/owner/repo.") { Code = ErrorCodes.InvalidArgument };
        var monitor = new BuildsMonitor(client, async token =>
            only is null ? await BuildTargets.LoadAsync(config, history, token) : new([only], (await config.LoadAsync(token)).Runners), time);
        BuildsSnapshot snapshot = await monitor.FetchAsync(cancellationToken);
        WorkflowRun[] runs = snapshot.Runs.Where(run => !settings.Active || run.IsActive).Take(settings.Limit).ToArray();
        if (settings.Json) Output.Json<IReadOnlyList<BuildOutput>>(runs.Select(BuildOutput.From).ToArray());
        else if (snapshot.Errors.Count == 0 && snapshot.RepositoryCount == 0)
            Output.Line("No repositories to show. Add a runner, or list repositories under settings.repositories in config.json.");
        else if (snapshot.Errors.Count == 0 && runs.Length == 0) Output.Line("No builds found.");
        else if (runs.Length > 0)
        {
            DateTimeOffset now = time.GetUtcNow();
            Output.Table(["Run", "Repository", "Workflow", "Branch", "State", "Created", "Duration"], runs.Select(run => new string?[]
            {
                run.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), run.Repository.ToString(), $"{run.Workflow} #{run.RunNumber}", run.Branch,
                run.State.ToString(), run.CreatedAt.ToString("u"), Display.BuildElapsed(run, now) is { } elapsed ? Display.Duration(elapsed) : null,
            }));
        }
        foreach (string message in snapshot.Errors.Select(BuildsPane.Describe).Distinct()) Output.Failure(ErrorCodes.GitHub, message);
        return snapshot.Errors.Count == 0 ? 0 : 1;
    }
}

internal sealed record BuildOutput(long Id, string Repository, string Workflow, long RunNumber, int Attempt, string Title, BuildState State, string? Branch,
    string? Event, string? Actor, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string Url)
{
    public static BuildOutput From(WorkflowRun run) => new(run.Id, run.Repository.ToString(), run.Workflow, run.RunNumber, run.Attempt, run.Title, run.State, run.Branch,
        run.Event, run.Actor, run.CreatedAt, run.StartedAt, run.CompletedAt, run.Url);
}
