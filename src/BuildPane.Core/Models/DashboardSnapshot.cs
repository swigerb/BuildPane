namespace BuildPane.Core.Models;

public enum DashboardMode
{
    Local,
    Attached,
}

/// <summary>Everything the dashboard draws except log lines, which are streamed separately.</summary>
public sealed record DashboardSnapshot
{
    public required DateTimeOffset CapturedAt { get; init; }

    /// <summary>When supervision started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    public required string Version { get; init; }
    public required int ProcessId { get; init; }
    public IReadOnlyList<RunnerState> Runners { get; init; } = [];
    public HostMetricsSnapshot? Host { get; init; }

    /// <summary>The labels that GitHub assigns to runners of the computer the snapshot is from. Empty when an older daemon sent it.</summary>
    public IReadOnlyList<string> AssignedLabels { get; init; } = [];

    /// <summary>Every label a workflow can use for a runner of this snapshot.</summary>
    public IReadOnlyList<string> LabelsOf(RunnerState runner) =>
        AssignedLabels.Count == 0 ? RunnerLabels.Effective(runner.Labels) : [.. AssignedLabels.Concat(runner.Labels).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Newest first.</summary>
    public IReadOnlyList<JobExecution> RecentRuns { get; init; } = [];

    /// <summary>
    /// Slow and possibly stuck jobs. Alerts about queued jobs need GitHub and are added by the process that shows them.
    /// </summary>
    public IReadOnlyList<JobAlert> Alerts { get; init; } = [];

    /// <summary>The latest automatic cleanup since supervision started.</summary>
    public CleanupResult? LastCleanup { get; init; }

    public RunHistorySummary Totals { get; init; } = RunHistorySummary.Empty;

    /// <summary>
    /// Newest published runner version, or null when it is not known. Compare it with
    /// <see cref="RunnerState.RunnerVersion"/> through <see cref="RunnerVersion.IsOutdated"/>.
    /// </summary>
    public string? LatestRunnerVersion { get; init; }

    /// <summary>How long the versions of paused and stopped runners are supported, where GitHub says so.</summary>
    public IReadOnlyList<RunnerSupport> RunnerSupport { get; init; } = [];

    /// <summary>What to do about paused and stopped runners that are or soon will be too old.</summary>
    public IEnumerable<(string RunnerId, string Text)> SupportWarnings()
    {
        foreach (RunnerSupport support in RunnerSupport)
            // Without supervision nothing is known about a runner, because it is stopped.
            if (Models.RunnerSupport.Applies(Runners.FirstOrDefault(runner => runner.RunnerId == support.RunnerId)?.Status ?? RunnerStatus.Stopped) && support.Warning(CapturedAt) is { } text)
                yield return (support.RunnerId, text);
    }

    /// <summary>What the daemon sends desktop notifications for, so that dashboards don't repeat them. Null when it sends none.</summary>
    public NotificationSettings? DesktopNotifications { get; init; }

    /// <summary>The latest notifications that the daemon could not deliver, for dashboards that had left them to it.</summary>
    public IReadOnlyList<string> UndeliveredNotices { get; init; } = [];
}

/// <param name="Removed">How many checkouts, old logs, and parts of checkouts that could not be removed whole.</param>
public sealed record CleanupResult(DateTimeOffset CompletedAt, int Removed, long Bytes);

public enum StopMode
{
    /// <summary>Let active jobs finish, then stop.</summary>
    Drain,

    /// <summary>Stop now. The runner cancels its active job.</summary>
    CancelJobs,
}

public enum DashboardCommandKind
{
    /// <summary>Restart one runner; waits for an active job to finish.</summary>
    RestartRunner,

    /// <summary>Stop all runners and end the supervising process.</summary>
    Shutdown,

    /// <summary>Let an active job finish, then keep one runner stopped until it is resumed.</summary>
    PauseRunner,

    /// <summary>Start a paused runner, or cancel a pause that is still draining.</summary>
    ResumeRunner,

    /// <summary>Cancel the active job of one runner and keep the runner in service.</summary>
    CancelJob,

    /// <summary>List the processes of a runner's active job in <see cref="DashboardCommandResult.Processes"/>.</summary>
    ListProcesses,

    /// <summary>End one process of a runner's active job and everything below it.</summary>
    EndProcess,
}

/// <param name="JobId">For commands about a job: refuse if the runner is on another one by now.</param>
/// <param name="Process">For <see cref="DashboardCommandKind.EndProcess"/>.</param>
public sealed record DashboardCommand(
    DashboardCommandKind Kind,
    string? RunnerId = null,
    StopMode StopMode = StopMode.Drain,
    Guid? JobId = null,
    ProcessReference? Process = null);

/// <param name="Accepted">The command was started, not necessarily finished; progress shows up in snapshots.</param>
public sealed record DashboardCommandResult(bool Accepted, string? Message = null)
{
    public IReadOnlyList<JobProcess>? Processes { get; init; }
}
