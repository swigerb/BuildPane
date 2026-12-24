using System.Runtime.InteropServices;
using BuildPane.Core.History;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class MinutesEstimatorTests
{
    [Theory]
    [InlineData("Linux", 1, 1, 1)]
    [InlineData("Linux", 60, 1, 1)]
    [InlineData("Linux", 61, 2, 2)]
    [InlineData("Windows", 1, 1, 2)]
    [InlineData("Windows", 60, 1, 2)]
    [InlineData("Windows", 61, 2, 4)]
    [InlineData("OSX", 1, 1, 10)]
    [InlineData("OSX", 60, 1, 10)]
    [InlineData("OSX", 61, 2, 20)]
    public void Rounds_per_job_with_default_multipliers_on_each_os(string os, int seconds, int billable, int saved)
    {
        OSPlatform platform = os == "Windows" ? OSPlatform.Windows : os == "OSX" ? OSPlatform.OSX : OSPlatform.Linux;
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start.AddSeconds(seconds) };
        var estimator = new MinutesEstimator(platform);
        Assert.Equal(new MinutesEstimate(billable, saved), estimator.Estimate(job, new()));
        Assert.Equal(new MinutesEstimate(billable, billable * 1.5m), estimator.Estimate(job, new() { Linux = 1.5m, Windows = 1.5m, MacOS = 1.5m }));
    }

    [Fact]
    public void Bills_completed_jobs_that_finish_in_the_same_second()
    {
        var estimator = new MinutesEstimator(OSPlatform.Windows);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start };
        Assert.Equal(new MinutesEstimate(1, 2m), estimator.Estimate(job, new()));
    }

    [Fact]
    public void Rounds_per_job_and_excludes_public_and_skipped()
    {
        var estimator = new MinutesEstimator(OSPlatform.Windows);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start.AddSeconds(61) };
        Assert.Equal(new MinutesEstimate(2, 4m), estimator.Estimate(job, new()));
        Assert.Equal(new MinutesEstimate(0, 0), estimator.Estimate(job with { Visibility = RepositoryVisibility.Public }, new()));
        Assert.Equal(new MinutesEstimate(0, 0), estimator.Estimate(job with { Result = JobResult.Skipped }, new()));
    }
}
