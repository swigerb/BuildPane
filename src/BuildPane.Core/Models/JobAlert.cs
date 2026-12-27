namespace BuildPane.Core.Models;

public enum JobAlertKind
{
    /// <summary>Running much longer than it usually takes.</summary>
    Slow,

    /// <summary>No output and almost no CPU use for a while.</summary>
    Stuck,

    /// <summary>Queued although a listening runner here could take it.</summary>
    Waiting,

    /// <summary>Queued, and no runner here has its labels.</summary>
    NoMatchingRunner,
}

/// <summary>Something about a job that the user may want to act on. BuildPane itself never cancels anything.</summary>
/// <param name="RunnerId">The runner that has the job, or could take it. Null when there is none.</param>
/// <param name="Since">When the condition began, not when the alert was raised.</param>
/// <param name="Reason">For display; a sentence without its final period.</param>
/// <param name="Command">A command that helps to look into it.</param>
public sealed record JobAlert(JobAlertKind Kind, string Job, string? Repository, string? RunnerId, DateTimeOffset Since, string Reason, string Command);

/// <summary>When to raise a <see cref="JobAlert"/>. 0 turns an alert off.</summary>
public sealed record AlertSettings
{
    /// <summary>Times the usual duration of the job.</summary>
    public double SlowMultiplier { get; init; } = 2;

    public int StuckMinutes { get; init; } = 15;

    /// <summary>For queued jobs, with or without a matching runner.</summary>
    public int WaitingMinutes { get; init; } = 10;
}
