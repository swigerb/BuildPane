using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class JobLimiterTests
{
    private static readonly RunnerProfile One = new() { Id = "one", Name = "one", Scope = RunnerScope.Repository, Target = "octo/api", InstallDirectory = OperatingSystem.IsWindows() ? @"C:\r\one" : "/r/one" };
    private static readonly RunnerProfile Two = One with { Id = "two", InstallDirectory = One.InstallDirectory + "2", Jobs = new() { Priority = JobPriority.Normal, CpuPercent = 30 } };
    private readonly Sampler sampler = new();
    private readonly Limiter limiter = new();
    private readonly Log log = new();
    private int loads;

    private Task UpdateAsync(JobLimiter jobs, JobLimitSettings all, params RunnerState[] states) =>
        jobs.UpdateAsync(states, _ => { loads++; return Task.FromResult(new BuildPaneConfig { Runners = [One, Two], Settings = new() { Jobs = all } }); }, TestContext.Current.CancellationToken);

    private static RunnerState State(string id, int process, Guid? job) => new()
    {
        RunnerId = id, Name = id, Target = "octo/api", Status = job is null ? RunnerStatus.Listening : RunnerStatus.Busy, ProcessId = process, ChangedAt = DateTimeOffset.UtcNow,
        CurrentJob = job is { } value ? new() { Id = value, RunnerId = id, JobName = "test", StartedAt = DateTimeOffset.UtcNow } : null,
    };

    [Fact]
    public async Task Job_is_limited_twice_once_its_worker_exists_and_the_listener_never()
    {
        var jobs = new JobLimiter(sampler, limiter, log);
        JobLimitSettings low = new() { Priority = JobPriority.Low };
        Guid job = Guid.NewGuid();
        sampler.Processes = [new(10, 1, 1, default)];
        await UpdateAsync(jobs, low, State("one", 10, null));
        Assert.Equal(0, loads);
        await UpdateAsync(jobs, low, State("one", 10, job));
        Assert.Empty(limiter.Calls);
        sampler.Processes = [new(10, 1, 1, default), new(11, 10, 2, default), new(12, 11, 3, default), new(99, 1, 1, default)];
        for (int round = 0; round < 5; round++) await UpdateAsync(jobs, low, State("one", 10, job));
        Assert.Equal(2, limiter.Calls.Count);
        Assert.All(limiter.Calls, call => Assert.Equal([11, 12], call.Tree));
        Assert.Equal((JobPriority.Low, 100), (limiter.Calls[0].Limits.Priority, limiter.Calls[0].Limits.CpuPercent));
        await UpdateAsync(jobs, low, State("one", 10, null));
        Assert.Equal([job], limiter.Released);
        await UpdateAsync(jobs, low, State("one", 10, Guid.NewGuid()));
        Assert.Equal(3, limiter.Calls.Count);
    }

    [Fact]
    public async Task Runner_has_limits_of_its_own_and_nothing_happens_without_any()
    {
        var jobs = new JobLimiter(sampler, limiter, log);
        sampler.Processes = [new(10, 1, 1, default), new(11, 10, 2, default), new(20, 1, 1, default), new(21, 20, 2, default)];
        await UpdateAsync(jobs, new(), State("one", 10, Guid.NewGuid()), State("two", 20, Guid.NewGuid()));
        var call = Assert.Single(limiter.Calls);
        Assert.Equal([21], call.Tree);
        Assert.Equal((JobPriority.Normal, 30), (call.Limits.Priority, call.Limits.CpuPercent));
    }

    [Fact]
    public async Task Problem_is_told_once_for_a_job()
    {
        var jobs = new JobLimiter(sampler, limiter, log);
        limiter.Problem = "no way";
        sampler.Processes = [new(10, 1, 1, default), new(11, 10, 2, default)];
        Guid job = Guid.NewGuid();
        for (int round = 0; round < 3; round++) await UpdateAsync(jobs, new() { CpuPercent = 50 }, State("one", 10, job));
        Assert.Equal(("one", LogSeverity.Warning, "This job runs without all of its limits: no way"), Assert.Single(log.Entries));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void Percent_is_checked_for_all_runners_and_for_one(int percent)
    {
        Assert.Contains("Job cpuPercent must be 1 to 100.", ConfigValidator.Validate(new() { Settings = new() { Jobs = new() { CpuPercent = percent } } }));
        Assert.Contains("Job cpuPercent must be 1 to 100.", ConfigValidator.Validate(new() { Runners = [One with { Jobs = new() { CpuPercent = percent } }] }));
        Assert.Empty(ConfigValidator.Validate(new() { Runners = [One, Two] }));
    }

    private sealed class Log : ILogHub
    {
        internal List<(string?, LogSeverity, string)> Entries { get; } = [];
        public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null) => Entries.Add((runnerId, severity, text));
        public IAsyncEnumerable<LogEntry> SubscribeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Sampler : IProcessSampler
    {
        internal IReadOnlyList<ProcessUsage> Processes { get; set; } = [];
        public IReadOnlyList<ProcessUsage> Sample() => Processes;
    }

    private sealed class Limiter : IProcessLimiter
    {
        internal List<(int[] Tree, JobLimitSettings Limits)> Calls { get; } = [];
        internal List<Guid> Released { get; } = [];
        internal string? Problem { get; set; }
        public Task<string?> LimitAsync(Guid job, IReadOnlyList<ProcessUsage> tree, JobLimitSettings limits, CancellationToken cancellationToken = default)
        {
            Calls.Add(([.. tree.Select(process => process.Id)], limits));
            return Task.FromResult(Problem);
        }
        public void Release(Guid job) => Released.Add(job);
        public string? Check(JobLimitSettings limits) => null;
    }
}
