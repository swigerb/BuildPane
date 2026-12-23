using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Safe for use by several threads and processes. Creates or migrates the database on first use.</summary>
public interface IRunHistoryStore
{
    /// <summary>
    /// Inserts or replaces by <see cref="JobExecution.Id"/>. Free text must already be redacted. Steps are not stored.
    /// </summary>
    Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default);

    Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default);

    /// <summary>Deletes runs that started before <paramref name="olderThan"/> and returns how many.</summary>
    Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default);
}
