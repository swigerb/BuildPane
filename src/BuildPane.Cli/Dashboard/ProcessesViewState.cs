using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

/// <summary>The processes of one running job, shown instead of the job or the runner list.</summary>
public sealed class ProcessesViewState
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>Null when the view is closed.</summary>
    public (string RunnerId, Guid JobId)? Target { get; private set; }
    public string Title { get; private set; } = "";
    /// <summary>Set when they run on another machine.</summary>
    public string? Machine { get; private set; }
    public IReadOnlyList<JobProcess>? Items { get; private set; }
    public string? Error { get; private set; }

    /// <summary>The process that a question is about. It stays the same when the list changes.</summary>
    public JobProcess? Confirming { get; private set; }

    /// <summary>False when the view is covered or has no room. Nothing is asked or confirmed then.</summary>
    public bool Visible { get; set; }

    private ProcessReference? selected;
    private int index;
    private DateTimeOffset? nextRefresh;

    public void Open(RunnerState runner, JobExecution job, string? machine = null)
    {
        Close();
        Target = (runner.RunnerId, job.Id);
        Machine = machine;
        Title = $"Processes of {job.JobName} on {runner.Name}";
    }

    public void Close()
    {
        Target = null;
        Items = null;
        Error = null;
        Confirming = null;
        Visible = false;
        selected = null;
        index = 0;
        nextRefresh = null;
    }

    public bool RefreshDue(DateTimeOffset now) => Target is not null && (nextRefresh is null || now >= nextRefresh);
    public void RefreshStarted(DateTimeOffset now) => nextRefresh = now + Interval;

    public void Update((string RunnerId, Guid JobId) target, DashboardCommandResult result)
    {
        // The answer can arrive after the view was closed or opened for another job.
        if (Target != target) return;
        Error = result.Accepted ? null : result.Message ?? "Processes are unavailable.";
        if (!result.Accepted) return;
        Items = result.Processes ?? [];
        index = SelectedIndex;
        selected = Items.Count == 0 ? null : Items[index].Reference;
        if (Confirming is { } asked && Items.All(item => item.Reference != asked.Reference)) Confirming = null;
    }

    public int SelectedIndex
    {
        get
        {
            if (Items is null || Items.Count == 0) return 0;
            for (int position = 0; position < Items.Count; position++) if (Items[position].Reference == selected) return position;
            return Math.Clamp(index, 0, Items.Count - 1);
        }
    }

    public void Move(int delta)
    {
        if (Items is null || Items.Count == 0) return;
        index = Math.Clamp(SelectedIndex + delta, 0, Items.Count - 1);
        selected = Items[index].Reference;
    }

    public void Ask() { if (Visible && Items is { Count: > 0 }) Confirming = Items[SelectedIndex]; }
    public void ClearConfirmation() => Confirming = null;
}
