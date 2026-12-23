using System.Runtime.InteropServices;
using BuildPane.Core.History;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class MinutesEstimatorTests
{
    [Fact]
    public void Bills_completed_jobs_that_finish_in_the_same_second()
    {
        var estimator = new MinutesEstimator(OSPlatform.Windows);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start };
        Assert.Equal(new MinutesEstimate(1, 1.67m), estimator.Estimate(job, new()));
    }

    [Fact]
    public void Rounds_per_job_and_excludes_public_and_skipped()
    {
        var estimator = new MinutesEstimator(OSPlatform.Windows);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start.AddSeconds(61) };
        Assert.Equal(new MinutesEstimate(2, 3.34m), estimator.Estimate(job, new()));
        Assert.Equal(new MinutesEstimate(0, 0), estimator.Estimate(job with { Visibility = RepositoryVisibility.Public }, new()));
        Assert.Equal(new MinutesEstimate(0, 0), estimator.Estimate(job with { Result = JobResult.Skipped }, new()));
    }
}
