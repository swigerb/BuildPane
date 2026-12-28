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
        Assert.Equal(new MinutesEstimate(billable, saved), Minutes(estimator.Estimate(job, new(), new())));
        Assert.Equal(new MinutesEstimate(billable, billable * 1.5m), Minutes(estimator.Estimate(job, new() { Linux = 1.5m, Windows = 1.5m, MacOS = 1.5m }, new())));
    }

    [Fact]
    public void Bills_completed_jobs_that_finish_in_the_same_second()
    {
        var estimator = new MinutesEstimator(OSPlatform.Windows);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start };
        Assert.Equal(new MinutesEstimate(1, 2m), Minutes(estimator.Estimate(job, new(), new())));
    }

    [Fact]
    public void Rounds_per_job_and_excludes_public_and_skipped()
    {
        var estimator = new MinutesEstimator(OSPlatform.Windows);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start.AddSeconds(61) };
        Assert.Equal(new MinutesEstimate(2, 4m), Minutes(estimator.Estimate(job, new(), new())));
        Assert.Equal(new MinutesEstimate(0, 0), Minutes(estimator.Estimate(job with { Visibility = RepositoryVisibility.Public }, new(), new())));
        Assert.Equal(new MinutesEstimate(0, 0), Minutes(estimator.Estimate(job with { Result = JobResult.Skipped }, new(), new())));
    }

    [Theory]
    [InlineData("Linux", Architecture.X64, 61, "0.012")]
    [InlineData("Linux", Architecture.Arm64, 61, "0.010")]
    [InlineData("Windows", Architecture.X64, 60, "0.010")]
    [InlineData("Windows", Architecture.Arm64, 121, "0.030")]
    [InlineData("OSX", Architecture.Arm64, 1, "0.062")]
    [InlineData("OSX", Architecture.X64, 61, "0.124")]
    public void Dollars_use_the_published_price_of_each_system_and_processor(string os, Architecture architecture, int seconds, string dollars)
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start.AddSeconds(seconds) };
        var estimator = new MinutesEstimator(os == "Windows" ? OSPlatform.Windows : os == "OSX" ? OSPlatform.OSX : OSPlatform.Linux, architecture);
        Assert.Equal(decimal.Parse(dollars, System.Globalization.CultureInfo.InvariantCulture), estimator.Estimate(job, new(), new()).Dollars);
        Assert.Equal(0, estimator.Estimate(job with { Visibility = RepositoryVisibility.Public }, new(), new()).Dollars);
        Assert.Equal(0, estimator.Estimate(job with { Result = JobResult.Skipped }, new(), new()).Dollars);
        MinutePrices own = new() { Linux = 1, LinuxArm = 1, Windows = 1, WindowsArm = 1, MacOS = 1 };
        MinutesEstimate changed = estimator.Estimate(job, new(), own);
        Assert.Equal(changed.BillableMinutes, changed.Dollars);
    }

    private static MinutesEstimate Minutes(MinutesEstimate estimate) => estimate with { Dollars = null };
}
