using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

/// <param name="Key">The same in every process that reports this job or alert.</param>
/// <param name="Detail">More about the title for notifications with room for it; can be empty.</param>
internal sealed record JobNotice(string Key, string Title, string Detail)
{
    internal string TerminalText => "BuildPane: " + Title;
}

/// <summary>Turns finished jobs and new alerts into notices, each once.</summary>
internal sealed class JobNotifier
{
    private readonly DateTimeOffset opened;
    private readonly NotificationSettings settings;
    private readonly HashSet<Guid> active = [];
    private readonly HashSet<Guid> seen = [];

    /// <summary>Left to another process, in case it cannot deliver them.</summary>
    private readonly Dictionary<string, JobNotice> delegated = new(StringComparer.Ordinal);
    private readonly HashSet<(JobAlertKind, string?, string, string?, DateTimeOffset)> seenAlerts = [];
    private HashSet<(JobAlertKind, string?, string, string?)> currentAlerts;

    /// <summary>Free space moves around the limit. It has to stay above it for a while before another notice.</summary>
    internal static readonly TimeSpan DiskQuiet = TimeSpan.FromMinutes(30);

    /// <summary>When each work folder's disk was last low.</summary>
    private readonly Dictionary<string, DateTimeOffset> lowDisks = new(StringComparer.Ordinal);

    internal JobNotifier(DashboardSnapshot initial, DateTimeOffset opened, NotificationSettings settings)
    {
        this.opened = opened;
        this.settings = settings;
        foreach (JobExecution job in Jobs(initial))
        {
            if (job.CompletedAt is not null) seen.Add(job.Id);
            else active.Add(job.Id);
        }
        currentAlerts = [.. initial.Alerts.Select(Key)];
        foreach (DiskMetrics disk in Low(initial)) lowDisks[disk.Path] = opened;
        foreach (JobAlert alert in initial.Alerts) seenAlerts.Add(Occurrence(alert));
    }

    /// <param name="changed">Replaces the settings given at the start.</param>
    /// <param name="elsewhere">What another process already notifies about. It only knows about running jobs, not queued ones.</param>
    internal IReadOnlyList<JobNotice> Poll(DashboardSnapshot snapshot, DateTimeOffset now, NotificationSettings? changed = null, NotificationSettings? elsewhere = null)
    {
        NotificationSettings wanted = changed ?? settings;
        var notices = new List<JobNotice>();
        foreach (JobExecution job in Jobs(snapshot))
        {
            if (job.CompletedAt is null)
            {
                if (snapshot.Runners.Any(runner => runner.CurrentJob?.Id == job.Id)) active.Add(job.Id);
                continue;
            }
            if (seen.Contains(job.Id)) continue;
            if (job.CompletedAt < opened || job.CompletedAt == opened && !active.Contains(job.Id)) continue;
            if (job.CompletedAt > now) continue;
            seen.Add(job.Id);
            if (!Wants(wanted, job)) continue;
            string result = job.Result switch
            {
                JobResult.Succeeded or JobResult.SucceededWithIssues => "passed",
                JobResult.Failed => "failed",
                JobResult.Canceled => "canceled",
                JobResult.Skipped => "skipped",
                JobResult.Abandoned => "was abandoned",
                _ => "ended without a result",
            };
            string step = job.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues) && PaneContent.Clean(job.FailingStep) is { Length: > 0 } failing ? "Step: " + failing : "";
            Add(new(job.Id.ToString("N"), $"{Name(job.JobName)} {result}", Join(job.Repository, job.Workflow, step, "runner " + job.RunnerId)), elsewhere is not null && Wants(elsewhere, job));
        }

        HashSet<(JobAlertKind, string?, string, string?)> present = [.. snapshot.Alerts.Select(Key)];
        foreach (JobAlert alert in snapshot.Alerts)
        {
            // The start of a condition can shift while it lasts, and an alert can disappear briefly without a new cause.
            bool raised = seenAlerts.Add(Occurrence(alert)) && !currentAlerts.Contains(Key(alert));
            if (!raised || !wanted.OnAlert) continue;
            string problem = alert.Kind switch
            {
                JobAlertKind.Slow => "is slow",
                JobAlertKind.Stuck => "may be stuck",
                JobAlertKind.Waiting => "is waiting",
                _ => "has no matching runner",
            };
            Add(new($"{alert.Kind}/{alert.RunnerId}/{alert.Repository}/{alert.Job}/{alert.Since.UtcTicks}", $"{Name(alert.Job)} {problem}", Join(alert.Reason, alert.Repository)),
                elsewhere is { OnAlert: true } && alert.Kind is (JobAlertKind.Slow or JobAlertKind.Stuck));
        }
        currentAlerts = present;
        DiskMetrics[] low = [.. Low(snapshot)];
        // Several runners usually share a disk, which gives one notice.
        foreach (DiskMetrics[] disk in SameDisk(low))
        {
            if (!wanted.OnLowDisk || disk.Any(item => lowDisks.TryGetValue(item.Path, out DateTimeOffset last) && now - last < DiskQuiet)) continue;
            Add(new($"disk/{disk[0].Path}/{now.UtcTicks / DiskQuiet.Ticks}", $"Only {Display.Capacity(disk[0].FreeBytes)} of disk space left", Join(disk[0].Path, "'buildpane clean' frees space")), elsewhere is { OnLowDisk: true });
        }
        foreach (DiskMetrics disk in low) lowDisks[disk.Path] = now;
        foreach (string key in snapshot.UndeliveredNotices)
            if (delegated.Remove(key, out JobNotice? returned)) notices.Add(returned);
        return notices;

        void Add(JobNotice notice, bool leave)
        {
            if (!leave) { notices.Add(notice); return; }
            if (delegated.Count >= 200) delegated.Clear();
            delegated[notice.Key] = notice;
        }
    }

    /// <summary>A job without a clear result was lost with its runner, for example in a crash. Someone has to look at it as well.</summary>
    private static bool Wants(NotificationSettings settings, JobExecution job) =>
        settings.OnComplete || settings.OnFailure && job.Result is (JobResult.Failed or JobResult.Abandoned or JobResult.Unknown);

    private static (JobAlertKind, string?, string, string?) Key(JobAlert alert) => (alert.Kind, alert.Repository, alert.Job, alert.RunnerId);

    private static (JobAlertKind, string?, string, string?, DateTimeOffset) Occurrence(JobAlert alert) => (alert.Kind, alert.Repository, alert.Job, alert.RunnerId, alert.Since);

    private static IEnumerable<DiskMetrics> Low(DashboardSnapshot snapshot) => snapshot.Host?.Disks.Where(disk => disk.IsLow) ?? [];

    /// <summary>Paths don't say which disk they are on. Space is read once for each path, so it differs a little while something writes.</summary>
    private static IEnumerable<DiskMetrics[]> SameDisk(DiskMetrics[] disks)
    {
        const long Written = 256L * 1024 * 1024;
        List<List<DiskMetrics>> groups = [];
        foreach (DiskMetrics disk in disks)
        {
            if (groups.Find(group => group[0].TotalBytes == disk.TotalBytes && Math.Abs(group[0].FreeBytes - disk.FreeBytes) <= Written) is { } same) same.Add(disk);
            else groups.Add([disk]);
        }
        return groups.Select(group => group.ToArray());
    }

    private static string Name(string job) => PaneContent.Clean(job) is { Length: > 0 } name ? name : "Job";

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Select(PaneContent.Clean).Where(part => part.Length > 0));

    private static IEnumerable<JobExecution> Jobs(DashboardSnapshot snapshot)
    {
        foreach (RunnerState runner in snapshot.Runners)
        {
            if (runner.CurrentJob is { } current) yield return current;
            if (runner.LastJob is { } last) yield return last;
        }
        foreach (JobExecution job in snapshot.RecentRuns) yield return job;
    }
}
