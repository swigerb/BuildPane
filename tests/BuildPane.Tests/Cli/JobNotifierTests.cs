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
    [InlineData(true, false, JobResult.Skipped, false)]
    [InlineData(true, false, JobResult.Abandoned, true)]
    [InlineData(true, false, JobResult.Unknown, true)]
    [InlineData(false, false, JobResult.Unknown, false)]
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
        IReadOnlyList<string> messages = Texts(notifier.Poll(snapshot, Now.AddSeconds(1)));
        if (expected) Assert.Equal("BuildPane: build " + result switch
        {
            JobResult.Succeeded => "passed", JobResult.Abandoned => "was abandoned", JobResult.Unknown => "ended without a result", _ => result.ToString().ToLowerInvariant(),
        }, Assert.Single(messages));
        else Assert.Empty(messages);
        Assert.Empty(notifier.Poll(snapshot, Now.AddSeconds(2)));
    }

    [Fact]
    public void Low_disk_space_notifies_once_for_each_occurrence()
    {
        static DashboardSnapshot Disks(params (string Path, long Free, bool Low)[] disks) => Snapshot(null) with
        { Host = new() { SampledAt = Now, Disks = [.. disks.Select(disk => new DiskMetrics(disk.Path, disk.Free * 1_073_741_824, 1_073_741_824_000, disk.Low))] } };
        var settings = new NotificationSettings { OnLowDisk = true };
        var notifier = new JobNotifier(Snapshot(null), Now, settings);
        Assert.Empty(notifier.Poll(Disks(("a", 20, false), ("b", 20, false)), Now));
        JobNotice notice = Assert.Single(notifier.Poll(Disks(("a", 9, true), ("b", 9, true)), Now));
        Assert.Contains("of disk space left", notice.Title, StringComparison.Ordinal);
        // Written to between the two reads.
        DashboardSnapshot apart = Disks(("a", 9, true), ("b", 9, true));
        apart = apart with { Host = apart.Host! with { Disks = [apart.Host!.Disks[0], apart.Host.Disks[1] with { FreeBytes = apart.Host.Disks[1].FreeBytes - 8192 }] } };
        Assert.Single(new JobNotifier(Snapshot(null), Now, settings).Poll(apart, Now));
        // Moving around the limit, and a further runner on the same disk.
        Assert.Empty(notifier.Poll(Disks(("a", 11, false), ("b", 11, false)), Now.AddMinutes(1)));
        Assert.Empty(notifier.Poll(Disks(("a", 9, true), ("b", 9, true), ("c", 9, true)), Now.AddMinutes(20)));
        // Another disk.
        Assert.Single(notifier.Poll(Disks(("a", 9, true), ("other", 3, true)), Now.AddMinutes(21)));
        Assert.Single(notifier.Poll(Disks(("a", 9, true)), Now.AddMinutes(90)));

        Assert.Empty(new JobNotifier(Snapshot(null), Now, new() { OnAlert = true }).Poll(Disks(("a", 9, true)), Now));
        Assert.Empty(new JobNotifier(Snapshot(null), Now, settings).Poll(Disks(("a", 9, true)), Now, elsewhere: settings));
        Assert.Empty(new JobNotifier(Disks(("a", 9, true)), Now, settings).Poll(Disks(("a", 9, true)), Now));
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
        Assert.Equal("BuildPane: active passed", Assert.Single(Texts(notifier.Poll(Snapshot(null, done), Now.AddSeconds(2)))));
        Assert.Empty(notifier.Poll(Snapshot(null, done), Now.AddSeconds(3)));
        JobExecution missed = Job("between polls") with { CompletedAt = Now.AddSeconds(3), Result = JobResult.Canceled };
        Assert.Equal("BuildPane: between polls canceled", Assert.Single(Texts(notifier.Poll(Snapshot(null, missed), Now.AddSeconds(3)))));
    }

    [Fact]
    public void Hostile_job_names_cannot_inject_terminal_sequences()
    {
        JobExecution active = Job("evil\e]9;bad\a[31m\nnext");
        var notifier = new JobNotifier(Snapshot(active), Now, new() { OnComplete = true });
        JobExecution done = active with { CompletedAt = Now.AddSeconds(1), Result = JobResult.Failed };
        string message = Assert.Single(Texts(notifier.Poll(Snapshot(null, done), Now.AddSeconds(1))));
        Assert.Equal("BuildPane: evil[31mnext failed", message);
        Assert.DoesNotContain("\e", message);
        Assert.DoesNotContain("\a", message);
    }

    [Fact]
    public void Failed_jobs_say_where_and_at_which_step()
    {
        JobExecution active = Job("build") with { Repository = "octo/app", Workflow = "CI" };
        var notifier = new JobNotifier(Snapshot(active), Now, new() { OnFailure = true });
        JobExecution done = active with { CompletedAt = Now.AddSeconds(1), Result = JobResult.Failed, FailingStep = "Run \e[31mtests" };
        Assert.Equal(new JobNotice(done.Id.ToString("N"), "build failed", "octo/app · CI · Step: Run tests · runner r"), Assert.Single(notifier.Poll(Snapshot(null, done), Now.AddSeconds(1))));
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public void Jobs_that_another_process_notifies_about_are_left_to_it(bool failure, bool complete, int expected)
    {
        JobExecution active = Job("build");
        var notifier = new JobNotifier(Snapshot(active), Now, new() { OnComplete = true });
        var elsewhere = new NotificationSettings { OnFailure = failure, OnComplete = complete };
        JobExecution failed = active with { Result = JobResult.Failed, CompletedAt = Now.AddSeconds(1) };
        Assert.Equal(expected, notifier.Poll(Snapshot(null, failed), Now.AddSeconds(1), elsewhere: elsewhere).Count);
        Assert.Empty(notifier.Poll(Snapshot(null, failed), Now.AddSeconds(2)));
        JobExecution passed = Job("other") with { Result = JobResult.Succeeded, CompletedAt = Now.AddSeconds(3) };
        Assert.Equal(complete ? 0 : 1, notifier.Poll(Snapshot(null, passed), Now.AddSeconds(3), elsewhere: elsewhere).Count);
    }

    [Fact]
    public void An_alert_notifies_once_until_its_condition_begins_again()
    {
        var on = new NotificationSettings { OnAlert = true };
        JobAlert slow = Alert(JobAlertKind.Slow, Now), stuck = Alert(JobAlertKind.Stuck, Now);
        DashboardSnapshot With(params JobAlert[] alerts) => Snapshot(null) with { Alerts = alerts };
        var notifier = new JobNotifier(With(slow), Now, on);
        Assert.Empty(notifier.Poll(With(slow), Now));
        JobNotice notice = Assert.Single(notifier.Poll(With(stuck), Now));
        Assert.Equal(("build may be stuck", "No output · o/r"), (notice.Title, notice.Detail));
        Assert.Empty(notifier.Poll(With(stuck with { Since = Now.AddSeconds(5) }), Now));
        Assert.Empty(notifier.Poll(With(slow), Now));
        Assert.Empty(notifier.Poll(With(stuck), Now));
        Assert.Empty(notifier.Poll(With(), Now));
        Assert.Single(notifier.Poll(With(stuck with { Since = Now.AddHours(1) }), Now));
        Assert.Empty(new JobNotifier(With(), Now, new() { OnComplete = true }).Poll(With(stuck), Now));
    }

    [Fact]
    public void The_daemon_does_not_cover_alerts_about_queued_jobs()
    {
        var on = new NotificationSettings { OnAlert = true };
        var notifier = new JobNotifier(Snapshot(null), Now, on);
        DashboardSnapshot alerts = Snapshot(null) with { Alerts = [Alert(JobAlertKind.Slow, Now), Alert(JobAlertKind.Waiting, Now), Alert(JobAlertKind.NoMatchingRunner, Now)] };
        Assert.Equal(["BuildPane: build is waiting", "BuildPane: build has no matching runner"], Texts(notifier.Poll(alerts, Now, elsewhere: on)));
    }

    private static JobAlert Alert(JobAlertKind kind, DateTimeOffset since) => new(kind, "build", "o/r", "r", since, "No output", "buildpane watch");

    private static string[] Texts(IReadOnlyList<JobNotice> notices) => [.. notices.Select(notice => notice.TerminalText)];

    private static JobExecution Job(string name) => new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = name, StartedAt = Now.AddSeconds(-10) };

    private static DashboardSnapshot Snapshot(JobExecution? current, JobExecution? completed = null) => new()
    {
        CapturedAt = Now, StartedAt = Now, Version = "1", ProcessId = 1,
        Runners = [new() { RunnerId = "r", Name = "r", Target = "o/r", Status = current is null ? RunnerStatus.Listening : RunnerStatus.Busy,
            ChangedAt = Now, CurrentJob = current, LastJob = completed }],
        RecentRuns = completed is null ? [] : [completed],
    };
}
