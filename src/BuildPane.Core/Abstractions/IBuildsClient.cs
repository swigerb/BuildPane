using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Reads and steers GitHub Actions runs through the GitHub CLI. Failures are <see cref="BuildsException"/>.</summary>
public interface IBuildsClient
{
    /// <summary>The most runs that <see cref="GetRunsAsync"/> returns.</summary>
    const int NewestRuns = 30;

    /// <summary>The newest runs of a repository, whichever runner they use.</summary>
    Task<IReadOnlyList<WorkflowRun>> GetRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default);

    /// <summary>
    /// The unfinished runs of a repository, however old. Costs several requests, and is only needed when
    /// <see cref="GetRunsAsync"/> returned <see cref="NewestRuns"/> runs, because older ones can be active too.
    /// </summary>
    Task<IReadOnlyList<WorkflowRun>> GetActiveRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default);

    Task<WorkflowRun> GetRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default);

    /// <summary>The jobs of the latest attempt, with their steps.</summary>
    Task<IReadOnlyList<WorkflowJob>> GetJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default);

    /// <summary>The masked log of a finished job, from whichever runner. Null when GitHub has none, or not anymore.</summary>
    Task<IReadOnlyList<JobLogLine>?> GetJobLogAsync(GitHubRepository repository, long jobId, CancellationToken cancellationToken = default);

    Task RerunFailedJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default);
    Task CancelRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default);

    /// <summary>What the last answer from this host said, or null before the first one.</summary>
    GitHubRateLimit? RateLimit(string host);

    /// <summary>When this host accepts requests again after it refused one for asking too much, or null if it never did.</summary>
    DateTimeOffset? RetryAt(string host);
}
