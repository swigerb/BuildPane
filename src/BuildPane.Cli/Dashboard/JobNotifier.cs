using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

internal sealed class JobNotifier
{
    private readonly DateTimeOffset opened;
    private readonly NotificationSettings settings;
    private readonly HashSet<Guid> active = [];
    private readonly HashSet<Guid> seen = [];

    internal JobNotifier(DashboardSnapshot initial, DateTimeOffset opened, NotificationSettings settings)
    {
        this.opened = opened;
        this.settings = settings;
        foreach (JobExecution job in Jobs(initial))
        {
            if (job.CompletedAt is not null) seen.Add(job.Id);
            else active.Add(job.Id);
        }
    }

    internal IReadOnlyList<string> Poll(DashboardSnapshot snapshot, DateTimeOffset now)
    {
        var messages = new List<string>();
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
            if (!settings.OnComplete && !(settings.OnFailure && job.Result == JobResult.Failed)) continue;
            string name = PaneContent.Clean(job.JobName);
            if (name.Length == 0) name = "Job";
            string result = job.Result switch
            {
                JobResult.Succeeded or JobResult.SucceededWithIssues => "passed",
                JobResult.Failed => "failed",
                JobResult.Canceled => "canceled",
                JobResult.Skipped => "skipped",
                JobResult.Abandoned => "abandoned",
                _ => "finished",
            };
            messages.Add($"BuildPane: {name} {result}");
        }
        return messages;
    }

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
