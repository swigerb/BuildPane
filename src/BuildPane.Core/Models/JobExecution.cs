namespace BuildPane.Core.Models;

public enum JobResult
{
    /// <summary>Still running, or the listener died before reporting a result.</summary>
    Unknown,
    Succeeded,
    SucceededWithIssues,
    Failed,
    Canceled,
    Skipped,
    Abandoned,
}

public enum RepositoryVisibility
{
    Unknown,
    Private,
    Internal,
    Public,
}

/// <summary>
/// One job on one runner. The display name, times and result come from the runner's output; repository metadata
/// comes from the job-started hook and stays null when hooks are unavailable.
/// </summary>
public sealed record JobExecution
{
    /// <summary>Assigned by BuildPane when the job starts; the history key.</summary>
    public required Guid Id { get; init; }

    public required string RunnerId { get; init; }

    /// <summary>Display name from the runner output, which can differ from <see cref="JobKey"/>.</summary>
    public required string JobName { get; init; }

    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public JobResult Result { get; init; }

    public string? Repository { get; init; }
    public string? Workflow { get; init; }

    /// <summary><c>GITHUB_JOB</c>: the job's key in the workflow file.</summary>
    public string? JobKey { get; init; }

    public long? RunId { get; init; }
    public long? RunNumber { get; init; }
    public string? Branch { get; init; }
    public string? CommitSha { get; init; }
    public string? Actor { get; init; }
    public RepositoryVisibility Visibility { get; init; }

    /// <summary>Set on completion.</summary>
    public MinutesEstimate? Saved { get; init; }

    /// <summary>Address of the workflow run on GitHub.</summary>
    public string? RunUrl { get; init; }

    /// <summary>Name of the step that made the job fail, when known. Redacted.</summary>
    public string? FailingStep { get; init; }

    /// <summary>
    /// Redacted end of the log of a job that did not succeed: at most <see cref="MaxExcerptLines"/> lines and
    /// <see cref="MaxExcerptBytes"/> of UTF-8. Queries return it only for <see cref="RunHistoryQuery.IncludeExcerpt"/>,
    /// and it does not belong in snapshots, which are sent several times a second.
    /// </summary>
    public string? LogExcerpt { get; init; }

    public const int MaxExcerptLines = 40;
    public const int MaxExcerptBytes = 16 * 1024;

    /// <summary>
    /// Live only: how long earlier runs of this job took, or null when there are none. Not stored in history.
    /// </summary>
    public TimeSpan? AverageDuration { get; init; }

    /// <summary>History queries return them only for <see cref="RunHistoryQuery.IncludeSteps"/>; then empty means that they were not recorded.</summary>
    public IReadOnlyList<JobStep> Steps { get; init; } = [];

    public TimeSpan ElapsedAt(DateTimeOffset now)
    {
        TimeSpan elapsed = (CompletedAt ?? now) - StartedAt;
        return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
    }
}

public enum StepStatus
{
    /// <summary>The log ended without an outcome. Show it as neither succeeded nor failed.</summary>
    Unknown,
    Running,
    Succeeded,
    Failed,
    Canceled,
    Skipped,
}

/// <param name="Number">1-based order of appearance; names can repeat within a job.</param>
public sealed record JobStep(
    int Number,
    string Name,
    StepStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt = null)
{
    /// <summary>From history only: how long this step took in recent earlier runs of the job, when known.</summary>
    public TimeSpan? Average { get; init; }

    /// <summary>From history only: whether the step took much longer than <see cref="Average"/>. Null when there is nothing to compare.</summary>
    public bool? Slower { get; init; }
}

/// <summary>What a job would have used on a GitHub-hosted runner.</summary>
/// <param name="BillableMinutes">Duration rounded up to a whole minute; 0 when nothing would have been billed.</param>
/// <param name="LinuxEquivalentMinutes"><paramref name="BillableMinutes"/> times the operating system multiplier.</param>
public sealed record MinutesEstimate(int BillableMinutes, decimal LinuxEquivalentMinutes)
{
    /// <summary>US dollars at the prices of that time. Null for runs from before prices were recorded.</summary>
    public decimal? Dollars { get; init; }
}
