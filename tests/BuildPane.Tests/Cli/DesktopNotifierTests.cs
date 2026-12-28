using System.Collections.Concurrent;
using System.Reflection;
using BuildPane.Cli.Composition;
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
        internal volatile string? Problem;
        internal int Checks => Volatile.Read(ref checks);
        internal ConcurrentQueue<(string Title, string Detail)> Sent { get; } = [];
        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) { Interlocked.Increment(ref checks); return Task.FromResult(Problem); }
        public Task<string?> SendAsync(string title, string detail, CancellationToken cancellationToken = default) { Sent.Enqueue((title, detail)); return Task.FromResult(Problem); }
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
