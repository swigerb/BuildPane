using BuildPane.Core.Models;

namespace BuildPane.Core.History;

/// <summary>Finds jobs that got slower, and jobs that fail and succeed without a change of the code.</summary>
public static class JobTrends
{
    /// <summary>Compared with those before them.</summary>
    internal const int Recent = 5;
    internal const int Earlier = 20;
    internal const int MinimumEarlier = 5;
    internal const int MinimumRuns = 5;

    /// <summary>The largest differences come first; the rest is left out.</summary>
    internal const int Shown = 10;
    private const double Factor = 1.25;
    private static readonly TimeSpan Difference = TimeSpan.FromSeconds(30);

    /// <summary>Before the newest run. What happened earlier says nothing about the job as it is now.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);

    public static (IReadOnlyList<SlowerJob> Slower, IReadOnlyList<FlakyJob> Flaky) Find(IReadOnlyList<JobExecution> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count == 0) return ([], []);
        DateTimeOffset since = jobs.Max(job => job.StartedAt) - Window;
        List<SlowerJob> slower = [];
        List<FlakyJob> flaky = [];
        // Matrix jobs share a key but not a name, and are jobs of their own.
        foreach (var group in jobs.Where(job => job is { Repository: not null, Workflow: not null, CompletedAt: not null } && (Succeeded(job) || job.Result == JobResult.Failed))
            .GroupBy(job => (Repository: job.Repository!.ToLowerInvariant(), job.Workflow, job.JobKey, job.JobName)))
        {
            JobExecution[] runs = [.. group.OrderByDescending(job => job.StartedAt)];
            if (runs[0].StartedAt < since) continue;
            if (Slower(runs) is { } trend) slower.Add(trend);
            if (Flaky([.. runs.Where(job => job.StartedAt >= since)]) is { } unsure) flaky.Add(unsure);
        }
        return ([.. slower.OrderByDescending(job => job.Now - job.Before).Take(Shown)], [.. flaky.OrderByDescending(job => (double)job.FlakyCommits / job.Commits).ThenByDescending(job => job.FlakyCommits).Take(Shown)]);
    }

    private static SlowerJob? Slower(JobExecution[] runs)
    {
        // A failed run often ends early.
        TimeSpan[] times = [.. runs.Where(Succeeded).Take(Recent + Earlier).Select(job => job.ElapsedAt(job.CompletedAt!.Value))];
        if (times.Length < Recent + MinimumEarlier) return null;
        TimeSpan[] recent = [.. times.Take(Recent).Order()], earlier = [.. times.Skip(Recent).Order()];
        TimeSpan now = recent[Recent / 2], before = earlier[earlier.Length / 2];
        // Times that always vary a lot are no trend, so most of the recent runs also have to be slower than most of the earlier ones.
        return now >= before * Factor && now - before >= Difference && recent[1] > earlier[earlier.Length * 3 / 4]
            ? new(runs[0].Repository!, runs[0].Workflow!, runs[0].JobName, before, now) : null;
    }

    private static FlakyJob? Flaky(JobExecution[] runs)
    {
        if (runs.Length < MinimumRuns) return null;
        // Attempts of one run and separate runs both count, as long as the code is the same.
        var commits = runs.Where(job => !string.IsNullOrEmpty(job.CommitSha)).GroupBy(job => job.CommitSha).ToArray();
        var both = commits.Where(commit => commit.Any(Succeeded) && commit.Any(job => job.Result == JobResult.Failed)).ToArray();
        if (both.Length == 0) return null;
        JobExecution last = both.SelectMany(commit => commit).Where(job => job.Result == JobResult.Failed).MaxBy(job => job.StartedAt)!;
        return new(last.Repository!, last.Workflow!, last.JobName, both.Length, commits.Length, last.StartedAt) { LastFailedRunId = last.RunId };
    }

    private static bool Succeeded(JobExecution job) => job.Result is JobResult.Succeeded or JobResult.SucceededWithIssues;
}
