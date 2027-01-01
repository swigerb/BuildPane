using BuildPane.Core.History;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class JobTrendsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Oldest first, an hour apart, each on a commit of its own.</summary>
    private static JobExecution[] Runs(params int[] seconds) => [.. seconds.Select((took, index) => Run(seconds.Length - index, took))];

    private static JobExecution Run(int hoursAgo, int seconds, JobResult result = JobResult.Succeeded, string? sha = null, string name = "test") => new()
    {
        Id = Guid.NewGuid(), RunnerId = "r", JobName = name, JobKey = "test", Workflow = "CI", Repository = "octo/api", CommitSha = sha ?? "sha" + hoursAgo, RunId = hoursAgo,
        StartedAt = Now.AddHours(-hoursAgo), CompletedAt = Now.AddHours(-hoursAgo).AddSeconds(seconds), Result = result,
    };

    [Fact]
    public void Clear_trend_is_found_and_failed_runs_do_not_hide_it()
    {
        JobExecution[] runs = [.. Runs(100, 104, 98, 101, 99, 103, 100, 160, 158, 161, 159, 162), Run(0, 5, JobResult.Failed)];
        SlowerJob job = Assert.Single(JobTrends.Find(runs).Slower);
        Assert.Equal(("octo/api", "CI", "test", TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(160)), (job.Repository, job.Workflow, job.Job, job.Before, job.Now));
    }

    [Theory]
    [InlineData(100, 100, 100, 100, 160, 160, 160, 160, 160)] // Too few.
    [InlineData(100, 100, 100, 100, 100, 100, 100, 500, 100, 100, 500)] // Two that stand out.
    [InlineData(60, 300, 70, 280, 90, 310, 65, 200, 210, 60, 220, 300)] // Always different.
    [InlineData(10, 10, 10, 10, 10, 20, 20, 20, 20, 20)] // A few seconds.
    [InlineData(600, 600, 600, 600, 600, 660, 660, 660, 660, 660)] // A tenth.
    [InlineData(160, 160, 160, 160, 160, 100, 100, 100, 100, 100)] // Faster.
    public void Noise_and_little_data_are_no_trend(params int[] seconds) => Assert.Empty(JobTrends.Find(Runs(seconds)).Slower);

    [Fact]
    public void Matrix_jobs_are_not_mixed()
    {
        JobExecution[] fast = Runs(100, 100, 100, 100, 100), slow = [.. Runs(300, 300, 300, 300, 300).Select(job => job with { JobName = "test (windows)", StartedAt = job.StartedAt.AddDays(1), CompletedAt = job.CompletedAt!.Value.AddDays(1) })];
        Assert.Empty(JobTrends.Find([.. fast, .. slow]).Slower);
        JobExecution[] results = [.. Enumerable.Range(1, 6).SelectMany(hour => new[] { Run(hour, 60, name: "test (linux)"), Run(hour, 60, JobResult.Failed, name: "test (windows)") })];
        Assert.Empty(JobTrends.Find(results).Flaky);
    }

    [Fact]
    public void Same_commit_that_failed_and_succeeded_is_flaky_in_another_attempt_or_run()
    {
        JobExecution[] runs = [.. Runs(60, 60, 60, 60), Run(9, 60, JobResult.Failed, "a"), Run(8, 60, sha: "a") with { RunId = 9 }, Run(7, 60, sha: "b"), Run(6, 60, JobResult.Failed, "b"), Run(5, 60, JobResult.Failed, "c")];
        FlakyJob job = Assert.Single(JobTrends.Find(runs).Flaky);
        Assert.Equal(("test", 2, 7, Now.AddHours(-6), 6L), (job.Job, job.FlakyCommits, job.Commits, job.LastFailedAt, job.LastFailedRunId));
    }

    [Fact]
    public void Last_failure_is_the_newest_of_all_flaky_commits()
    {
        JobExecution[] runs = [Run(10, 60, JobResult.Failed, "a"), Run(3, 60, JobResult.Failed, "b"), Run(2, 60, sha: "b"), Run(1, 60, sha: "a"), Run(12, 60)];
        Assert.Equal(3, Assert.Single(JobTrends.Find(runs).Flaky).LastFailedRunId);
    }

    [Fact]
    public void Too_few_old_and_canceled_runs_are_not_flaky()
    {
        Assert.Empty(JobTrends.Find([Run(2, 60, JobResult.Failed, "a"), Run(1, 60, sha: "a")]).Flaky);
        Assert.Empty(JobTrends.Find([.. Runs(60, 60, 60, 60, 60), Run(900, 60, JobResult.Failed, "a"), Run(899, 60, sha: "a")]).Flaky);
        Assert.Empty(JobTrends.Find([.. Runs(60, 60, 60, 60, 60), Run(9, 60, JobResult.Canceled, "a"), Run(8, 60, sha: "a")]).Flaky);
        Assert.Empty(JobTrends.Find([.. Runs(60, 60, 60, 60, 60), Run(9, 60, JobResult.Failed, ""), Run(8, 60, sha: "")]).Flaky);
    }
}
