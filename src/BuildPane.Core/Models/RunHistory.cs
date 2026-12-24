namespace BuildPane.Core.Models;

public sealed record RunHistoryQuery
{
    public DateTimeOffset? Since { get; init; }
    public string? Repository { get; init; }
    public string? RunnerId { get; init; }
    public JobResult? Result { get; init; }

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
    public int BillableMinutesSaved { get; init; }
    public decimal LinuxEquivalentMinutesSaved { get; init; }
    public IReadOnlyList<RepositorySummary> Repositories { get; init; } = [];
}

/// <param name="Repository">Null groups runs whose hook metadata was missing.</param>
public sealed record RepositorySummary(
    string? Repository,
    int TotalRuns,
    int Succeeded,
    int Failed,
    TimeSpan AverageDuration,
    decimal LinuxEquivalentMinutesSaved);
