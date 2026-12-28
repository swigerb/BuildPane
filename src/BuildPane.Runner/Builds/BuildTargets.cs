using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Builds;

/// <summary>The repositories to show builds for, and the runners that count as local.</summary>
public sealed record BuildTargets(IReadOnlyList<GitHubRepository> Repositories, IReadOnlyList<RunnerProfile> Runners)
{
    /// <summary>An organization runner has no repository of its own, so the ones it built most often stand in for it.</summary>
    internal const int MaxRepositoriesPerOrganization = 10;

    /// <summary>Repositories taken from history. Losing access to one is not worth reporting.</summary>
    public IReadOnlySet<GitHubRepository> FromHistory { get; init; } = new HashSet<GitHubRepository>();

    /// <summary>Why repositories are missing, when history could not be read.</summary>
    public string? Problem { get; init; }

    public AlertSettings Alerts { get; init; } = new();

    /// <summary>
    /// Runners that are disabled, or were removed while this process ran. They take no new jobs, but one they already
    /// have is still a local one.
    /// </summary>
    public IReadOnlyList<RunnerProfile> Former { get; init; } = [];

    /// <summary>For repeated use: remembers removed runners, and does not take a missing file for an empty one.</summary>
    public static Func<CancellationToken, Task<BuildTargets>> Loader(IConfigStore config, IRunHistoryStore history, IAppPaths paths)
    {
        var seen = new Dictionary<string, RunnerProfile>(StringComparer.Ordinal);
        bool any = false;
        return async token =>
        {
            BuildTargets targets = await LoadAsync(config, history, token);
            if (targets.Repositories.Count > 0) any = true;
            // An editor may be replacing the file.
            else if (any && !File.Exists(paths.ConfigFile)) throw new BuildPaneException($"{paths.ConfigFile} is missing.");
            foreach (RunnerProfile runner in targets.Runners.Concat(targets.Former)) seen[runner.Id] = runner;
            return targets with { Former = seen.Values.Where(runner => targets.Runners.All(active => active.Id != runner.Id)).ToArray() };
        };
    }

    public static async Task<BuildTargets> LoadAsync(IConfigStore config, IRunHistoryStore history, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        if (!configuration.Runners.Any(runner => runner.Enabled && runner.Scope == RunnerScope.Organization)) return From(configuration, []);
        try { return From(configuration, (await history.SummarizeAsync(new() { Limit = int.MaxValue }, cancellationToken)).Repositories); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return From(configuration, []) with { Problem = "Repositories of organization runners are missing because history could not be read: " + error.Message };
        }
    }

    public static BuildTargets From(BuildPaneConfig configuration, IReadOnlyList<RepositorySummary> history)
    {
        RunnerProfile[] runners = configuration.Runners.Where(runner => runner.Enabled).ToArray();
        List<GitHubRepository> repositories = [];
        HashSet<GitHubRepository> guessed = [];
        HashSet<GitHubRepository> chosen = [];
        foreach (RunnerProfile runner in runners)
        {
            if (runner.Scope == RunnerScope.Repository) { if (Add(Host(runner), runner.Target) is { } own) chosen.Add(own); }
            else
                foreach (RepositorySummary known in history.Where(item => item.Repository?.StartsWith(runner.Target + "/", StringComparison.OrdinalIgnoreCase) == true)
                    .OrderByDescending(item => item.TotalRuns).Take(MaxRepositoriesPerOrganization))
                    if (Add(Host(runner), known.Repository!) is { } found) guessed.Add(found);
        }
        foreach (string text in configuration.Settings.Repositories)
            if (GitHubRepository.TryParse(text, out GitHubRepository? repository)) { repositories.Add(repository); chosen.Add(repository); }
        guessed.ExceptWith(chosen);
        return new(repositories.Distinct().ToArray(), runners) { FromHistory = guessed, Former = configuration.Runners.Where(runner => !runner.Enabled).ToArray(), Alerts = configuration.Settings.Alerts };

        GitHubRepository? Add(string host, string name)
        {
            if (!GitHubRepository.TryCreate(host, name, out GitHubRepository? repository)) return null;
            repositories.Add(repository);
            return repository;
        }
    }

    /// <summary>Marks a job as local when a configured runner of that name can serve the repository.</summary>
    public WorkflowJob Classify(WorkflowJob job)
    {
        if (job.RunnerName is null || job.RunnerKind == BuildRunnerKind.GitHubHosted) return job;
        RunnerProfile? runner = Runners.Concat(Former).FirstOrDefault(runner => string.Equals(runner.Name, job.RunnerName, StringComparison.OrdinalIgnoreCase) && Serves(runner, job.Repository));
        return runner is null ? job : job with { RunnerKind = BuildRunnerKind.Local, RunnerId = runner.Id };
    }

    public static bool Serves(RunnerProfile runner, GitHubRepository repository) => Host(runner) == repository.Host &&
        string.Equals(runner.Target, runner.Scope == RunnerScope.Repository ? repository.Name : repository.Owner, StringComparison.OrdinalIgnoreCase);

    private static string Host(RunnerProfile runner) => new Uri(runner.GitHubUrl).Host.ToLowerInvariant();
}
