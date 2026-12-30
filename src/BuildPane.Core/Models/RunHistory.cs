namespace BuildPane.Core.Models;

public sealed record RunHistoryQuery
{
    public Guid? Id { get; init; }
    public DateTimeOffset? Since { get; init; }
    public string? Repository { get; init; }
    public string? RunnerId { get; init; }
    public JobResult? Result { get; init; }

    /// <summary><c>GITHUB_RUN_ID</c>. One run can match several jobs and attempts.</summary>
    public long? RunId { get; init; }

    /// <summary>Also read <see cref="JobExecution.LogExcerpt"/>, which is too large to load for every list.</summary>
    public bool IncludeExcerpt { get; init; }

    /// <summary>Also read <see cref="JobExecution.Steps"/> and compare them with earlier runs of the same job.</summary>
    public bool IncludeSteps { get; init; }

    /// <summary>Maximum number of newest matching runs to return or summarize.</summary>
    public int Limit { get; init; } = 50;
}

public sealed record RunHistorySummary
{
    public static RunHistorySummary Empty { get; } = new();

    public int TotalRuns { get; init; }

    /// <summary>Includes runs that succeeded with issues.</summary>
    public int Succeeded { get; init; }

    public int Failed { get; init; }

    /// <summary>Canceled, skipped, abandoned and unknown.</summary>
    public int Other { get; init; }

    public TimeSpan AverageDuration { get; init; }

    /// <summary>Wall-clock time of all completed runs, neither rounded nor multiplied.</summary>
    public TimeSpan TotalDuration { get; init; }

    public int BillableMinutesSaved { get; init; }
    public decimal LinuxEquivalentMinutesSaved { get; init; }

    /// <summary>Of the runs that have a price. Null when none of the runs that would have been billed has one.</summary>
    public decimal? DollarsSaved { get; init; }

    /// <summary>Runs that would have been billed, but were recorded before prices were. They are not part of <see cref="DollarsSaved"/>.</summary>
    public int UnpricedRuns { get; init; }

    public IReadOnlyList<RepositorySummary> Repositories { get; init; } = [];

    /// <summary>Jobs whose last successful runs took longer than those before, by the largest difference.</summary>
    public IReadOnlyList<SlowerJob> SlowerJobs { get; init; } = [];

    /// <summary>Jobs that both failed and succeeded on the same commit in the last 30 days, by how often.</summary>
    public IReadOnlyList<FlakyJob> FlakyJobs { get; init; } = [];
}

/// <param name="Before">Median of up to 20 successful runs before the last 5.</param>
/// <param name="Now">Median of the last 5 successful runs.</param>
public sealed record SlowerJob(string Repository, string Workflow, string Job, TimeSpan Before, TimeSpan Now);

/// <param name="FlakyCommits">Commits on which the job both failed and succeeded.</param>
/// <param name="Commits">All commits it ran on.</param>
public sealed record FlakyJob(string Repository, string Workflow, string Job, int FlakyCommits, int Commits, DateTimeOffset LastFailedAt)
{
    public long? LastFailedRunId { get; init; }
}

/// <param name="Repository">Null groups runs whose hook metadata was missing.</param>
public sealed record RepositorySummary(
    string? Repository,
    int TotalRuns,
    int Succeeded,
    int Failed,
    TimeSpan AverageDuration,
    decimal LinuxEquivalentMinutesSaved)
{
    /// <inheritdoc cref="RunHistorySummary.TotalDuration"/>
    public TimeSpan TotalDuration { get; init; }

    public int BillableMinutesSaved { get; init; }

    /// <inheritdoc cref="RunHistorySummary.DollarsSaved"/>
    public decimal? DollarsSaved { get; init; }

    /// <inheritdoc cref="RunHistorySummary.UnpricedRuns"/>
    public int UnpricedRuns { get; init; }
}
