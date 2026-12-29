using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Safe for use by several threads and processes. Creates or migrates the database on first use.</summary>
public interface IRunHistoryStore
{
    /// <summary>
    /// Rises whenever this instance has changed the history, so that totals are only read again when they can differ.
    /// Only the supervising process writes history. Null when the store doesn't keep count.
    /// </summary>
    long? Changes => null;

    /// <summary>
    /// Inserts or replaces by <see cref="JobExecution.Id"/>. Free text must already be redacted.
    /// A null <see cref="JobExecution.RunUrl"/>, <see cref="JobExecution.FailingStep"/> or
    /// <see cref="JobExecution.LogExcerpt"/>, or a job without steps, keeps the stored value, because a job is saved again when its metadata arrives.
    /// </summary>
    Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default);

    /// <summary>
    /// Newest first. The last failed run is <c>new() { Result = JobResult.Failed, Limit = 1 }</c>.
    /// </summary>
    Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default);

    Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mean duration of the latest successful runs of one job, or null without any. Failed runs often end early, so they
    /// say little about how long the job takes. Matrix jobs share a key but not a name, and can take very different times.
    /// </summary>
    Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default);

    /// <summary>Deletes runs that started before <paramref name="olderThan"/> and returns how many.</summary>
    Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default);
}
