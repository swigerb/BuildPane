using System.Collections.Concurrent;
using System.Reflection;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Doctor;
using BuildPane.Cli.Doctor.Checks;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Cli;

public sealed class DesktopNotifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly JobExecution Running = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = Now.AddMinutes(-1) };

    [Fact]
    public async Task A_failed_job_is_sent_once_redacted_and_shortened_and_dashboards_know()
    {
        await using var setup = await Setup.StartAsync(new() { OnFailure = true });
        await setup.UntilAsync(() => setup.Source.Current.DesktopNotifications is { OnFailure: true });
        setup.Fleet.Finish(JobResult.Failed, "ghp_0123456789abcdefghijklmnopqrstuvwxyz " + new string('x', 300));
        await setup.UntilAsync(() => !setup.Desktop.Sent.IsEmpty);
        await setup.TicksAsync(3);
        (string title, string detail) = Assert.Single(setup.Desktop.Sent);
        Assert.Equal("build failed", title);
        Assert.DoesNotContain("ghp_", detail);
        Assert.Equal(250, detail.Length);
        Assert.EndsWith("…", detail);
    }

    [Fact]
    public async Task Nothing_is_checked_or_sent_unless_it_is_turned_on_which_works_without_a_restart()
    {
        await using var setup = await Setup.StartAsync(new());
        setup.Fleet.Finish(JobResult.Failed);
        await setup.TicksAsync(3);
        Assert.Equal(0, setup.Desktop.Checks);
        Assert.Null(setup.Source.Current.DesktopNotifications);

        setup.Config.Notifications = new() { OnComplete = true };
        await setup.UntilAsync(() => setup.Source.Current.DesktopNotifications is not null);
        Assert.Empty(setup.Desktop.Sent);
        setup.Fleet.Finish(JobResult.Succeeded, id: Guid.NewGuid());
        await setup.UntilAsync(() => !setup.Desktop.Sent.IsEmpty);
        Assert.Equal("build passed", Assert.Single(setup.Desktop.Sent).Title);
    }

    [Fact]
    public async Task Without_a_desktop_it_says_so_once_and_leaves_notifications_to_dashboards()
    {
        await using var setup = await Setup.StartAsync(new() { OnComplete = true }, "No desktop.");
        await setup.UntilAsync(() => setup.Desktop.Checks == 1);
        setup.Fleet.Finish(JobResult.Failed);
        await setup.TicksAsync(3);
        Assert.Empty(setup.Desktop.Sent);
        Assert.Null(setup.Source.Current.DesktopNotifications);
        setup.Time.Advance(DesktopNotifier.RetryInterval);
        await setup.UntilAsync(() => setup.Desktop.Checks >= 2);
        Assert.Single(setup.Log.Texts, text => text.Contains("No desktop.", StringComparison.Ordinal));

        setup.Desktop.Problem = null;
        setup.Time.Advance(DesktopNotifier.RetryInterval);
        await setup.UntilAsync(() => setup.Source.Current.DesktopNotifications is not null);
        Assert.Empty(setup.Desktop.Sent);
    }

    [Fact]
    public async Task A_job_that_finishes_as_the_daemon_stops_is_still_sent()
    {
        await using var setup = await Setup.StartAsync(new() { OnFailure = true });
        await setup.UntilAsync(() => setup.Source.Current.DesktopNotifications is not null);
        setup.Fleet.Finish(JobResult.Failed);
        await setup.Source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken);
        await setup.StopAsync();
        Assert.Single(setup.Desktop.Sent);
    }

    [Fact]
    public async Task A_job_whose_notification_failed_goes_back_to_open_dashboards()
    {
        await using var setup = await Setup.StartAsync(new() { OnFailure = true });
        await setup.UntilAsync(() => setup.Source.Current.DesktopNotifications is not null);
        var dashboard = new JobNotifier(setup.Source.Current, Now, new() { OnFailure = true });
        setup.Desktop.SendProblem = "Broken.";
        setup.Fleet.Finish(JobResult.Failed);
        var shown = new List<string>();
        await setup.UntilAsync(() =>
        {
            var current = setup.Source.Current;
            shown.AddRange(dashboard.Poll(current, setup.Time.GetUtcNow(), elsewhere: current.DesktopNotifications).Select(notice => notice.Title));
            return current.UndeliveredNotices.Count > 0;
        });
        await setup.TicksAsync(2);
        shown.AddRange(dashboard.Poll(setup.Source.Current, setup.Time.GetUtcNow()).Select(notice => notice.Title));
        Assert.Equal(["build failed"], shown);
        Assert.Null(setup.Source.Current.DesktopNotifications);
        Assert.Single(setup.Desktop.Sent);
    }

    [Fact]
    public void A_dashboard_shows_what_it_left_to_a_daemon_that_failed_once()
    {
        NotificationSettings on = new() { OnFailure = true };
        RunnerState runner = new() { RunnerId = "r", Name = "r", Target = "o/r", Status = RunnerStatus.Busy, ChangedAt = Now, CurrentJob = Running };
        DashboardSnapshot before = new() { CapturedAt = Now, ProcessId = 1, StartedAt = Now, Version = "1", Runners = [runner] };
        DashboardSnapshot failed = new() { CapturedAt = Now, ProcessId = 1, StartedAt = Now, Version = "1", Runners = [runner with { CurrentJob = null, LastJob = Running with { Result = JobResult.Failed, CompletedAt = Now } }] };
        var dashboard = new JobNotifier(before, Now, on);
        Assert.Empty(dashboard.Poll(failed, Now, elsewhere: on));
        failed = failed with { UndeliveredNotices = ["other", Running.Id.ToString("N")] };
        Assert.Equal("build failed", Assert.Single(dashboard.Poll(failed, Now)).Title);
        Assert.Empty(dashboard.Poll(failed, Now));
        Assert.Empty(new JobNotifier(failed, Now, on).Poll(failed, Now));
    }

    [Fact]
    public async Task A_notification_that_a_shutdown_interrupts_is_sent_again()
    {
        await using var setup = await Setup.StartAsync(new() { OnFailure = true });
        await setup.UntilAsync(() => setup.Source.Current.DesktopNotifications is not null);
        setup.Desktop.Hang = true;
        setup.Fleet.Finish(JobResult.Failed);
        await setup.UntilAsync(() => setup.Desktop.Hanging);
        setup.Desktop.Hang = false;
        await setup.StopAsync();
        Assert.Single(setup.Desktop.Sent);
    }

    [Theory]
    [InlineData(false, null, DoctorSeverity.Passed, "Off, but should work")]
    [InlineData(true, null, DoctorSeverity.Passed, "On, and should work")]
    [InlineData(false, "No desktop.", DoctorSeverity.Passed, "Off, and not available here: No desktop.")]
    [InlineData(true, "No desktop.", DoctorSeverity.Warning, "No desktop.")]
    public async Task Doctor_says_whether_notifications_can_work(bool enabled, string? problem, DoctorSeverity severity, string message)
    {
        var check = new NotificationChecks(new Config { Notifications = new() { OnAlert = enabled } }, new Desktop { Problem = problem });
        DoctorResult result = await check.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(severity, result.Severity);
        Assert.StartsWith(message, result.Message);
    }

    private sealed class Setup : IAsyncDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private Task run = Task.CompletedTask;
        internal FakeTimeProvider Time { get; } = new(Now);
        internal Fleet Fleet { get; } = new();
        internal Desktop Desktop { get; } = new();
        internal Config Config { get; } = new();
        internal Log Log { get; } = new();
        internal LocalDashboardSource Source { get; }

        private Setup() => Source = new(Fleet, DispatchProxy.Create<IHostMetricsProvider, DaemonConnectionTests.UnusedProxy>(),
            DispatchProxy.Create<IRunHistoryStore, DaemonConnectionTests.UnusedProxy>(), Log, new() { Settings = new() { MetricsIntervalSeconds = 1 } }, "1", Time);

        internal static async Task<Setup> StartAsync(NotificationSettings settings, string? problem = null)
        {
            var setup = new Setup();
            setup.Config.Notifications = settings;
            setup.Desktop.Problem = problem;
            await setup.Source.StartAsync(TestContext.Current.CancellationToken);
            setup.run = new DesktopNotifier(setup.Desktop, setup.Config, setup.Source, new SecretRedactor(), setup.Log, setup.Time).RunAsync(setup.cancellation.Token);
            return setup;
        }

        internal async Task UntilAsync(Func<bool> condition)
        {
            for (int i = 0; i < 500 && !condition(); i++) await TicksAsync(1);
            Assert.True(condition());
        }

        internal async Task TicksAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                Time.Advance(DesktopNotifier.Interval);
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        internal async Task StopAsync()
        {
            await cancellation.CancelAsync();
            await run;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            await Source.DisposeAsync();
            cancellation.Dispose();
        }
    }

    private sealed class Desktop : IDesktopNotifications
    {
        private int checks;
        internal volatile string? Problem, SendProblem;
        internal volatile bool Hang, Hanging;
        internal int Checks => Volatile.Read(ref checks);
        internal ConcurrentQueue<(string Title, string Detail)> Sent { get; } = [];
        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) { Interlocked.Increment(ref checks); return Task.FromResult(Problem); }
        public async Task<string?> SendAsync(string title, string detail, CancellationToken cancellationToken = default)
        {
            if (Hang)
            {
                Hanging = true;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            Sent.Enqueue((title, detail));
            return Problem ?? SendProblem;
        }
    }

    private sealed class Config : IConfigStore
    {
        internal volatile NotificationSettings Notifications = new();
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BuildPaneConfig { Notifications = Notifications });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> change, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Log : ILogHub
    {
        internal ConcurrentQueue<string> Texts { get; } = [];
        public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null) => Texts.Enqueue(text);
        public IAsyncEnumerable<LogEntry> SubscribeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Fleet : IRunnerFleet
    {
        private RunnerState state = new() { RunnerId = "r", Name = "r", Target = "o/r", Status = RunnerStatus.Busy, ChangedAt = Now, CurrentJob = Running };
        public IReadOnlyList<RunnerState> States => [Volatile.Read(ref state)];
        internal void Finish(JobResult result, string? step = null, Guid? id = null) => Volatile.Write(ref state, state with
        {
            Status = RunnerStatus.Listening, CurrentJob = null,
            LastJob = Running with { Id = id ?? Running.Id, Result = result, CompletedAt = id is null ? Now : Now.AddSeconds(1), FailingStep = step },
        });
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
