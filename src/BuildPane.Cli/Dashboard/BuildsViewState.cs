using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public enum BuildAction
{
    RerunFailedJobs,
    CancelRun,
}

/// <summary>Selection and confirmations of the Builds tab. The builds themselves come from a monitor.</summary>
public sealed class BuildsViewState
{
    private static readonly TimeSpan MessageDuration = TimeSpan.FromSeconds(10);

    // Set by background tasks too, so it is replaced as a whole.
    private Note? message;
    private int runIndex;
    private long? runAnchor;
    private int jobIndex;
    private long? jobAnchor;

    /// <summary>Null when this dashboard has no access to GitHub at all.</summary>
    public BuildsSnapshot? Snapshot { get; set; }

    /// <summary>The run whose jobs are shown; null while the list of runs is shown.</summary>
    public WorkflowRun? Opened { get; private set; }

    /// <summary>Holds the run itself, so that the answer applies to the run in the question whatever happens to the list.</summary>
    public (BuildAction Action, WorkflowRun Run)? Confirming { get; private set; }

    public WorkflowStartViewState Start { get; } = new();

    /// <summary>The log of a job of the opened run.</summary>
    public JobLogViewState Log { get; } = new();

    /// <summary>False when the terminal has no row for the builds. A question nobody can read must not be answered.</summary>
    public bool Visible { get; set; } = true;
    public string? Message => Volatile.Read(ref message) is { } shown && SelectedRun?.Id == shown.RunId ? shown.Text : null;

    public WorkflowRun? SelectedRun => Opened ?? (Snapshot is { Runs.Count: > 0 } snapshot ? snapshot.Runs[RunIndex] : null);

    /// <summary>Empty until the jobs of the opened run have arrived.</summary>
    public IReadOnlyList<WorkflowJob> Jobs => Snapshot is { } snapshot && Opened is { } run && snapshot.JobsRunId == run.Id ? snapshot.Jobs : [];
    public WorkflowJob? SelectedJob => Jobs is { Count: > 0 } jobs ? jobs[JobIndex] : null;

    public int RunIndex => Index(Snapshot?.Runs ?? [], run => run.Id, runAnchor, runIndex);
    public int JobIndex => Index(Jobs, job => job.Id, jobAnchor, jobIndex);

    /// <summary>Follows the selected run and job by identity while new ones arrive above them.</summary>
    public void Update(BuildsSnapshot? snapshot, DateTimeOffset? now = null)
    {
        if (now is { } moment && Volatile.Read(ref message) is { } shown)
        {
            if (shown.Until is null) Interlocked.CompareExchange(ref message, shown with { Until = moment + MessageDuration }, shown);
            else if (shown.Until <= moment) Interlocked.CompareExchange(ref message, null, shown);
        }
        Snapshot = snapshot;
        if (Opened is { } run)
        {
            Opened = snapshot?.Runs.FirstOrDefault(item => item.Id == run.Id && item.Repository.Equals(run.Repository)) ?? run;
            if (Jobs.Count > 0) { jobIndex = JobIndex; jobAnchor = Jobs[jobIndex].Id; }
        }
        else if (snapshot is { Runs.Count: > 0 }) { runIndex = RunIndex; runAnchor = snapshot.Runs[runIndex].Id; }
    }

    public void Move(int delta)
    {
        if (Confirming is not null) return;
        if (Opened is not null)
        {
            if (Jobs.Count == 0) return;
            jobIndex = Math.Clamp(JobIndex + delta, 0, Jobs.Count - 1);
            jobAnchor = Jobs[jobIndex].Id;
        }
        else if (Snapshot is { Runs.Count: > 0 } snapshot)
        {
            runIndex = Math.Clamp(RunIndex + delta, 0, snapshot.Runs.Count - 1);
            runAnchor = snapshot.Runs[runIndex].Id;
        }
    }

    public void Open()
    {
        if (Opened is not null || SelectedRun is not { } run) return;
        Opened = run;
        runAnchor = run.Id;
        jobIndex = 0;
        jobAnchor = null;
    }

    /// <summary>Asks before <paramref name="action"/>, or explains why it does not apply.</summary>
    public void Ask(BuildAction action)
    {
        if (SelectedRun is not { } run) return;
        if (action == BuildAction.CancelRun && !run.IsActive) SetMessage(run.Id, "This run has already finished.");
        else if (action == BuildAction.RerunFailedJobs && run.State is not (BuildState.Failed or BuildState.Canceled)) SetMessage(run.Id, "This run has no failed jobs to rerun.");
        else Confirming = (action, run);
    }

    public void ClearConfirmation() => Confirming = null;
    public void SetMessage(long runId, string message)
    {
        Volatile.Write(ref this.message, new(runId, message));
        if (Log.Page?.RunId == runId) Log.Say(message);
    }

    /// <returns>False when there was nothing to go back from.</returns>
    public bool Escape()
    {
        if (Confirming is not null) { Confirming = null; return true; }
        if (Opened is null) return false;
        Opened = null;
        return true;
    }

    private static int Index<T>(IReadOnlyList<T> items, Func<T, long> id, long? anchor, int index)
    {
        if (anchor is not null)
            for (int i = 0; i < items.Count; i++)
                if (id(items[i]) == anchor) return i;
        return Math.Clamp(index, 0, Math.Max(0, items.Count - 1));
    }

    private sealed record Note(long RunId, string Text, DateTimeOffset? Until = null);
}
