using BuildPane.Cli.Dashboard;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Cli;

public sealed class JobNotifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, false, JobResult.Succeeded, false)]
    [InlineData(false, false, JobResult.Failed, false)]
    [InlineData(false, false, JobResult.Canceled, false)]
    [InlineData(true, false, JobResult.Succeeded, false)]
    [InlineData(true, false, JobResult.Failed, true)]
    [InlineData(true, false, JobResult.Canceled, false)]
    [InlineData(false, true, JobResult.Succeeded, true)]
    [InlineData(false, true, JobResult.Failed, true)]
    [InlineData(false, true, JobResult.Canceled, true)]
    [InlineData(true, true, JobResult.Succeeded, true)]
    public void Configured_settings_filter_results_and_each_job_notifies_once(bool failure, bool complete, JobResult result, bool expected)
    {
        JobExecution active = Job("build");
        var notifier = new JobNotifier(Snapshot(active), Now, new() { OnFailure = failure, OnComplete = complete });
        JobExecution done = active with { Result = result, CompletedAt = Now.AddSeconds(1) };
        DashboardSnapshot snapshot = Snapshot(null, done);
        IReadOnlyList<string> messages = notifier.Poll(snapshot, Now.AddSeconds(1));
        if (expected) Assert.Equal($"BuildPane: build {(result == JobResult.Succeeded ? "passed" : result.ToString().ToLowerInvariant())}", Assert.Single(messages));
        else Assert.Empty(messages);
        Assert.Empty(notifier.Poll(snapshot, Now.AddSeconds(2)));
    }

    [Fact]
    public void Initial_completions_are_not_replayed_but_jobs_active_on_reconnect_can_finish()
    {
        JobExecution old = Job("old") with { CompletedAt = Now.AddSeconds(-1), Result = JobResult.Failed };
        JobExecution active = Job("active");
        var notifier = new JobNotifier(Snapshot(active, old), Now, new() { OnComplete = true });
        Assert.Empty(notifier.Poll(Snapshot(active, old), Now));
        Assert.Empty(notifier.Poll(Snapshot(null, old with { CompletedAt = Now.AddSeconds(1) }), Now.AddSeconds(1)));
        JobExecution done = active with { CompletedAt = Now.AddSeconds(2), Result = JobResult.Succeeded };
        Assert.Equal("BuildPane: active passed", Assert.Single(notifier.Poll(Snapshot(null, done), Now.AddSeconds(2))));
        Assert.Empty(notifier.Poll(Snapshot(null, done), Now.AddSeconds(3)));
        JobExecution missed = Job("between polls") with { CompletedAt = Now.AddSeconds(3), Result = JobResult.Canceled };
        Assert.Equal("BuildPane: between polls canceled", Assert.Single(notifier.Poll(Snapshot(null, missed), Now.AddSeconds(3))));
    }

    [Fact]
    public void Hostile_job_names_cannot_inject_terminal_sequences()
    {
        JobExecution active = Job("evil\e]9;bad\a[31m\nnext");
        var notifier = new JobNotifier(Snapshot(active), Now, new() { OnComplete = true });
        JobExecution done = active with { CompletedAt = Now.AddSeconds(1), Result = JobResult.Failed };
        string message = Assert.Single(notifier.Poll(Snapshot(null, done), Now.AddSeconds(1)));
        Assert.Equal("BuildPane: evil[31mnext failed", message);
        Assert.DoesNotContain("\e", message);
        Assert.DoesNotContain("\a", message);
    }

    private static JobExecution Job(string name) => new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = name, StartedAt = Now.AddSeconds(-10) };

    private static DashboardSnapshot Snapshot(JobExecution? current, JobExecution? completed = null) => new()
    {
        CapturedAt = Now, StartedAt = Now, Version = "1", ProcessId = 1,
        Runners = [new() { RunnerId = "r", Name = "r", Target = "o/r", Status = current is null ? RunnerStatus.Listening : RunnerStatus.Busy,
            ChangedAt = Now, CurrentJob = current, LastJob = completed }],
        RecentRuns = completed is null ? [] : [completed],
    };
}
