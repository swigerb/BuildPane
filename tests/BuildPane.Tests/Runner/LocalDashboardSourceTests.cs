using System.Reflection;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Distribution;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class LocalDashboardSourceTests
{
    [Fact]
    public async Task Errors_do_not_freeze_state_and_last_good_metrics_are_preserved()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var redactor = new SecretRedactor();
            var log = new LogHub(redactor, TimeProvider.System);
            var metrics = new Metrics();
            var fleet = new Fleet();
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            await using var source = new LocalDashboardSource(fleet, metrics, new SqliteRunHistoryStore(paths), log,
                new() { Settings = new() { MetricsIntervalSeconds = 1 } }, "1", time);
            await source.StartAsync(TestContext.Current.CancellationToken);
            await WaitAsync(() => source.Current.Host is not null);
            var first = source.Current.Host;
            Assert.NotNull(first);
            metrics.Fail = true;
            fleet.Change();
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitAsync(() => source.Current.Runners.Count != 0);
            Assert.Same(first, source.Current.Host);
            Assert.Equal(RunnerLabels.Effective([]), source.Current.AssignedLabels);
            Assert.Single(source.Current.Runners);
            Assert.False(source.Completion.IsCompleted);
            metrics.Fail = false;
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitAsync(() => source.Current.Host is not null && !ReferenceEquals(first, source.Current.Host));
            Assert.NotSame(first, source.Current.Host);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    [Fact]
    public async Task Alerts_are_part_of_the_snapshot_and_follow_changed_settings()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var store = new JsonConfigStore(paths);
            await store.UpdateAsync(config => config with { Settings = config.Settings with { MetricsIntervalSeconds = 1 } }, TestContext.Current.CancellationToken);
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var fleet = new Fleet { Job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = time.GetUtcNow().AddMinutes(-9), AverageDuration = TimeSpan.FromMinutes(4) } };
            fleet.Change();
            await using var source = LocalDashboardSource.FromConfigStore(fleet, new Metrics(), new SqliteRunHistoryStore(paths), new LogHub(new SecretRedactor(), TimeProvider.System),
                store, "1", time, processes: new NoProcesses());
            await source.StartAsync(TestContext.Current.CancellationToken);
            await WaitAsync(() => source.Current.Alerts is [{ Kind: JobAlertKind.Slow, RunnerId: "r" }]);
            await store.UpdateAsync(config => config with { Settings = config.Settings with { Alerts = new() { SlowMultiplier = 0 } } }, TestContext.Current.CancellationToken);
            await WaitAsync(() => { time.Advance(TimeSpan.FromSeconds(1)); return source.Current.Alerts.Count == 0; });
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class NoProcesses : IProcessSampler
    {
        public IReadOnlyList<ProcessUsage>? Sample() => null;
    }

    [Fact]
    public async Task Restart_command_requires_an_id_and_shutdown_completes_source()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var fleet = new Fleet();
            var redactor = new SecretRedactor();
            await using var source = new LocalDashboardSource(fleet, Fake<IHostMetricsProvider>(), new SqliteRunHistoryStore(paths), new LogHub(redactor, TimeProvider.System), new(), "1", TimeProvider.System);
            Assert.False((await source.SendAsync(new(DashboardCommandKind.RestartRunner), TestContext.Current.CancellationToken)).Accepted);
            Assert.True((await source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken)).Accepted);
            Assert.Null(await source.Completion.WaitAsync(TestContext.Current.CancellationToken));
            Assert.True(fleet.Stopped);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Draining_publishes_the_final_job_before_completion_without_waiting_for_metrics()
    {
        var fleet = new Fleet { Drain = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var source = new LocalDashboardSource(fleet, new Metrics(), new FailingHistory(), new CapturingLog(),
            new() { Settings = new() { MetricsIntervalSeconds = 60 } }, "1", time);
        await source.StartAsync(TestContext.Current.CancellationToken);
        JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "drained", StartedAt = time.GetUtcNow() };
        fleet.Job = job;
        fleet.Change();
        time.Advance(TimeSpan.FromSeconds(60));
        await WaitAsync(() => source.Current.Runners.Count != 0 && source.Current.Runners[0].CurrentJob?.Id == job.Id);
        Task<DashboardCommandResult> shutdown = source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken);
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fleet.Job = job with { CompletedAt = time.GetUtcNow(), Result = JobResult.Succeeded };
        fleet.Drain.TrySetResult();

        Assert.True((await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Accepted);
        Assert.Null(await source.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        RunnerState final = Assert.Single(source.Current.Runners);
        Assert.Equal(RunnerStatus.Stopped, final.Status);
        Assert.Null(final.CurrentJob);
        Assert.Equal(job.Id, final.LastJob?.Id);
        Assert.Equal(JobResult.Succeeded, final.LastJob?.Result);
        Assert.Equal(time.GetUtcNow(), final.LastJob?.CompletedAt);
    }

    [Fact]
    public async Task Active_job_gets_history_average_once_per_job_and_preserves_live_state()
    {
        var fleet = new Fleet();
        var history = new FailingHistory { Average = TimeSpan.FromMinutes(3) };
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var source = new LocalDashboardSource(fleet, new Metrics(), history, new CapturingLog(),
            new() { Settings = new() { MetricsIntervalSeconds = 1 } }, "1", time);
        await source.StartAsync(TestContext.Current.CancellationToken);
        JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "display", JobKey = "build", StartedAt = time.GetUtcNow(), Repository = "o/r", Workflow = "CI" };
        fleet.Job = job;
        fleet.Change();
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitAsync(() => source.Current.Runners.Count > 0 && source.Current.Runners[0].CurrentJob?.AverageDuration == TimeSpan.FromMinutes(3));
        Assert.Equal(("o/r", "CI", "build"), history.AverageKey);
        Assert.Equal(1, history.AverageCalls);
        fleet.Job = job with { Branch = "new" };
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitAsync(() => source.Current.Runners.Count > 0 && source.Current.Runners[0].CurrentJob?.Branch == "new");
        Assert.Equal(TimeSpan.FromMinutes(3), source.Current.Runners[0].CurrentJob?.AverageDuration);
        Assert.Equal(1, history.AverageCalls);
        fleet.Job = job with { Id = Guid.NewGuid(), JobKey = null };
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitAsync(() => history.AverageCalls == 2);
        Assert.Equal(("o/r", "CI", "display"), history.AverageKey);
    }

    [Fact]
    public async Task Totals_are_read_again_only_after_a_change_and_old_history_is_removed_daily()
    {
        var history = new FailingHistory { Counted = 0 };
        var metrics = new Metrics();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 29, 22, 0, 0, TimeSpan.Zero));
        await using var source = new LocalDashboardSource(new Fleet(), metrics, history, new CapturingLog(),
            new() { Settings = new() { MetricsIntervalSeconds = 1 } }, "1", time);
        await source.StartAsync(TestContext.Current.CancellationToken);
        async Task TickAsync(TimeSpan step)
        {
            DateTimeOffset expected = time.GetUtcNow() + step;
            time.Advance(step);
            await WaitAsync(() => source.Current.CapturedAt == expected);
        }
        await WaitAsync(() => source.Current.Host is not null);
        await TickAsync(TimeSpan.FromSeconds(1));
        await TickAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, history.Cycles);
        history.Fail = true;
        history.Counted = 1;
        await TickAsync(TimeSpan.FromSeconds(1));
        history.Fail = false;
        await TickAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(3, history.Cycles);
        await TickAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(3, history.Cycles);

        Assert.Equal(1, history.Prunes);
        await TickAsync(TimeSpan.FromHours(25));
        Assert.Equal(2, history.Prunes);
        await TickAsync(TimeSpan.FromHours(25));
        Assert.Equal(3, history.Prunes);
    }

    [Theory]
    [InlineData((DashboardCommandKind)999)]
    public async Task Commands_that_are_not_supported_never_stop_the_fleet(DashboardCommandKind kind)
    {
        var fleet = new Fleet();
        await using var source = new LocalDashboardSource(fleet, Fake<IHostMetricsProvider>(), new FailingHistory(),
            new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        DashboardCommandResult result = await source.SendAsync(new(kind, "r"), TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.NotNull(result.Message);
        Assert.False(source.Completion.IsCompleted);
        Assert.False(fleet.Stopped);
    }

    [Theory]
    [InlineData(DashboardCommandKind.PauseRunner, true)]
    [InlineData(DashboardCommandKind.ResumeRunner, false)]
    public async Task Pause_commands_forward_the_runner_and_report_missing_ids(DashboardCommandKind kind, bool paused)
    {
        var fleet = new Fleet { PauseResult = true };
        await using var source = new LocalDashboardSource(fleet, Fake<IHostMetricsProvider>(), new FailingHistory(),
            new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        Assert.True((await source.SendAsync(new(kind, "r"), TestContext.Current.CancellationToken)).Accepted);
        Assert.Equal(("r", paused), fleet.Pause);
        Assert.Equal("A runner id is required.", (await source.SendAsync(new(kind), TestContext.Current.CancellationToken)).Message);
        fleet.PauseResult = false;
        Assert.Equal("Unknown runner.", (await source.SendAsync(new(kind, "r"), TestContext.Current.CancellationToken)).Message);
        Assert.False(fleet.Stopped);
    }

    [Fact]
    public async Task Initial_snapshot_contains_configured_runners_before_metrics_return()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var fleet = new Fleet();
            fleet.Change();
            var metrics = new WaitingMetrics();
            await using var source = new LocalDashboardSource(fleet, metrics, new SqliteRunHistoryStore(new AppPaths(root)),
                new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
            await source.StartAsync(TestContext.Current.CancellationToken);
            await metrics.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("r", Assert.Single(source.Current.Runners).RunnerId);
            Assert.Null(source.Current.Host);
            metrics.Release.TrySetResult();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Repeating_background_errors_are_logged_once_until_recovery_or_change()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var metrics = new Metrics();
        var history = new FailingHistory();
        var log = new CapturingLog();
        await using var source = new LocalDashboardSource(new Fleet(), metrics, history, log,
            new() { Settings = new() { MetricsIntervalSeconds = 1, HistoryRetentionDays = 0 } }, "1", time);
        metrics.Fail = true;
        await source.StartAsync(TestContext.Current.CancellationToken);
        await log.WaitAsync("Host metrics unavailable: sample failed");
        history.Fail = true;
        time.Advance(TimeSpan.FromSeconds(1));
        await log.WaitAsync("History summary unavailable: same");
        int cycle = history.Cycles;
        Assert.Equal(int.MaxValue, history.SummaryLimit);
        time.Advance(TimeSpan.FromSeconds(1));
        await history.WaitForCycleAsync(cycle + 1);
        Assert.Equal(1, log.Count("History unavailable: same"));
        Assert.Equal(1, log.Count("History summary unavailable: same"));
        Assert.Equal(1, log.Count("Host metrics unavailable: sample failed"));
        history.Message = "changed";
        time.Advance(TimeSpan.FromSeconds(1));
        await log.WaitAsync("History summary unavailable: changed");
        history.Fail = false;
        cycle = history.Cycles;
        time.Advance(TimeSpan.FromSeconds(1));
        await history.WaitForCycleAsync(cycle + 1);
        history.Fail = true;
        history.Message = "same";
        time.Advance(TimeSpan.FromSeconds(1));
        await log.WaitAsync("History unavailable: same", 2);
        Assert.Equal(1, log.Count("History unavailable: changed"));
        Assert.Equal(2, log.Count("History unavailable: same"));
    }

    [Fact]
    public async Task Release_check_is_background_cached_and_throttled_across_restarts()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
            var downloader = new Downloader { Version = "2.331.0", Block = true };
            var log = new CapturingLog();
            var metrics = new Metrics();
            await using (var source = new LocalDashboardSource(new Fleet(), metrics, new FailingHistory(), log, new(), "1", time, downloader, paths))
            {
                await source.StartAsync(TestContext.Current.CancellationToken);
                await WaitAsync(() => source.Current.Host is not null && downloader.Calls == 1);
                Assert.Null(source.Current.LatestRunnerVersion);
                downloader.Release.TrySetResult();
                await WaitAsync(() => source.Current.LatestRunnerVersion == "2.331.0");
            }
            var next = new Downloader { Version = "2.332.0" };
            await using (var source = new LocalDashboardSource(new Fleet(), metrics, new FailingHistory(), log, new(), "1", time, next, paths))
            {
                await source.StartAsync(TestContext.Current.CancellationToken);
                await WaitAsync(() => source.Current.LatestRunnerVersion == "2.331.0");
                Assert.Equal(0, next.Calls);
                time.Advance(TimeSpan.FromHours(23));
                Assert.Equal(0, next.Calls);
                time.Advance(TimeSpan.FromHours(1));
                await WaitAsync(() => source.Current.LatestRunnerVersion == "2.332.0");
                Assert.Equal(1, next.Calls);
                time.Advance(TimeSpan.FromHours(1));
                Assert.Equal(1, next.Calls);
            }
            Assert.Contains("2.332.0", await File.ReadAllTextAsync(Path.Combine(paths.StateDirectory, "runner-release.json"), TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Release_failures_are_silent_and_throttled_even_after_restart()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
            var log = new CapturingLog();
            var failed = new Downloader { Failure = true };
            await using (var source = new LocalDashboardSource(new Fleet(), new Metrics(), new FailingHistory(), log, new(), "1", time, failed, paths))
            {
                await source.StartAsync(TestContext.Current.CancellationToken);
                await WaitAsync(() => failed.Calls == 1 && File.Exists(Path.Combine(paths.StateDirectory, "runner-release.json")));
                Assert.Null(source.Current.LatestRunnerVersion);
            }
            var next = new Downloader { Version = "2.332.0" };
            await using (var source = new LocalDashboardSource(new Fleet(), new Metrics(), new FailingHistory(), log, new(), "1", time, next, paths))
            {
                await source.StartAsync(TestContext.Current.CancellationToken);
                await WaitAsync(() => source.Current.Host is not null);
                time.Advance(TimeSpan.FromHours(23));
                Assert.Equal(0, next.Calls);
                Assert.Null(source.Current.LatestRunnerVersion);
                time.Advance(TimeSpan.FromHours(1));
                await WaitAsync(() => source.Current.LatestRunnerVersion == "2.332.0");
                Assert.Equal(1, next.Calls);
            }
            Assert.Equal(0, log.Count("release failed"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Release_timeout_preserves_cached_version_and_never_blocks_metrics()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
            var first = new Downloader { Version = "2.331.0" };
            await using (var source = new LocalDashboardSource(new Fleet(), new Metrics(), new FailingHistory(), new CapturingLog(), new(), "1", time, first, paths))
            {
                await source.StartAsync(TestContext.Current.CancellationToken);
                await WaitAsync(() => source.Current.LatestRunnerVersion == "2.331.0");
            }
            time.Advance(TimeSpan.FromDays(1));
            var failed = new Downloader { Block = true };
            await using var next = new LocalDashboardSource(new Fleet(), new Metrics(), new FailingHistory(), new CapturingLog(), new(), "1", time, failed, paths);
            await next.StartAsync(TestContext.Current.CancellationToken);
            await WaitAsync(() => failed.Calls == 1 && next.Current.Host is not null);
            Assert.Equal("2.331.0", next.Current.LatestRunnerVersion);
            time.Advance(TimeSpan.FromSeconds(5));
            await WaitAsync(() => failed.Canceled);
            Assert.Equal("2.331.0", next.Current.LatestRunnerVersion);
            Assert.Equal(1, failed.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(400)]
    public async Task Future_release_timestamps_are_expired_and_disposal_succeeds(int days)
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
            Directory.CreateDirectory(paths.StateDirectory);
            await File.WriteAllTextAsync(Path.Combine(paths.StateDirectory, "runner-release.json"),
                System.Text.Json.JsonSerializer.Serialize(new { checkedAt = time.GetUtcNow().AddDays(days), version = "2.330.0" }), TestContext.Current.CancellationToken);
            var downloader = new Downloader { Version = "2.332.0" };
            var metrics = new WaitingMetrics();
            await using (var source = new LocalDashboardSource(new Fleet(), metrics, new FailingHistory(), new CapturingLog(), new(), "1", time, downloader, paths))
            {
                await source.StartAsync(TestContext.Current.CancellationToken);
                await metrics.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                await WaitAsync(() => downloader.Calls == 1 && source.Current.LatestRunnerVersion == "2.332.0");
                Assert.Null(source.Current.Host);
                metrics.Release.TrySetResult();
                await WaitAsync(() => source.Current.Host is not null);
                Assert.NotNull(source.Current.Host);
            }
            Assert.Equal(1, downloader.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Unexpected_release_monitor_failure_is_reported_without_faulting_disposal()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var cache = new RunnerReleaseCache(new Downloader(), paths, time);
            Exception? observed = null;
            await cache.MonitorAsync(_ => throw new InvalidOperationException("monitor failed"), TestContext.Current.CancellationToken,
                error => observed = error);
            Assert.IsType<InvalidOperationException>(observed);
            Assert.Equal("monitor failed", observed.Message);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static T Fake<T>() where T : class => DispatchProxy.Create<T, EmptyProxy>();
    public class EmptyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }

    private sealed class Fleet : IRunnerFleet
    {
        public bool Stopped { get; private set; }
        internal bool PauseResult { get; set; }
        internal (string, bool)? Pause { get; private set; }
        public JobExecution? Job { get; set; }
        internal TaskCompletionSource? Drain { get; init; }
        internal TaskCompletionSource DrainEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int changed;
        public IReadOnlyList<RunnerState> States => Volatile.Read(ref changed) != 0 ? [new() { RunnerId = "r", Name = "R", Target = "o/r",
            Status = Stopped ? RunnerStatus.Stopped : Job is null ? RunnerStatus.Listening : RunnerStatus.Busy,
            CurrentJob = Stopped ? null : Job, LastJob = Stopped ? Job : null, ChangedAt = DateTimeOffset.UtcNow }] : [];
        public void Change() => Volatile.Write(ref changed, 1);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
        {
            DrainEntered.TrySetResult();
            if (Drain is not null) await Drain.Task.WaitAsync(cancellationToken);
            Stopped = true;
        }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> SetPausedAsync(string runnerId, bool paused, CancellationToken cancellationToken = default) { Pause = (runnerId, paused); return Task.FromResult(PauseResult); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task The_pc_stays_awake_only_while_a_job_runs_and_the_setting_allows_it()
    {
        var fleet = new Fleet();
        fleet.Change();
        var awake = new Awake();
        var log = new LogHub(new SecretRedactor(), TimeProvider.System);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var config = new MemoryConfig();
        var source = LocalDashboardSource.FromConfigStore(fleet, new Metrics(), new FailingHistory(), log, config, "1", time, keepAwake: awake);
        await source.StartAsync(TestContext.Current.CancellationToken);
        async Task Until(bool expected)
        {
            for (int i = 0; i < 500 && awake.Current != expected; i++) { time.Advance(TimeSpan.FromSeconds(2)); await Task.Delay(10, TestContext.Current.CancellationToken); }
            Assert.Equal(expected, awake.Current);
        }
        await Until(false);
        fleet.Job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = time.GetUtcNow() };
        await Until(true);
        config.Value = config.Value with { Settings = new() { KeepAwake = false } };
        await Until(false);
        config.Value = config.Value with { Settings = new() };
        await Until(true);
        fleet.Job = null;
        await Until(false);
        fleet.Job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = time.GetUtcNow() };
        await Until(true);
        await source.DisposeAsync();
        Assert.False(awake.Current);
    }

    private sealed class MemoryConfig : IConfigStore
    {
        internal BuildPaneConfig Value { get; set; } = new();
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Value);
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => Task.FromResult(Value = update(Value));
    }

    private sealed class Awake : IKeepAwake
    {
        internal bool? Current;
        public ValueTask<string?> SetAsync(bool awake) { Current = awake; return ValueTask.FromResult<string?>(null); }
    }

    private sealed class Metrics : IHostMetricsProvider
    {
        internal volatile bool Fail;
        public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new IOException("sample failed");
            return ValueTask.FromResult(new HostMetricsSnapshot { SampledAt = DateTimeOffset.UtcNow });
        }
    }

    private sealed class Downloader : IRunnerDownloader
    {
        internal string Version = "2.330.0";
        internal bool Failure;
        internal bool Block;
        internal volatile bool Canceled;
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        public async Task<RunnerRelease> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            if (Failure) throw new IOException("release failed");
            if (Block)
            {
                try { await Release.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { Canceled = true; throw; }
            }
            return new(Version, "win-x64", "runner.zip", new Uri("https://example.test/runner.zip"), 1, new string('0', 64));
        }
        public Task<string> DownloadAsync(RunnerRelease release, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExtractAsync(string archivePath, string destinationDirectory, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class WaitingMetrics : IHostMetricsProvider
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new() { SampledAt = DateTimeOffset.UtcNow };
        }
    }

    private sealed class FailingHistory : IRunHistoryStore
    {
        internal volatile bool Fail;
        internal volatile string Message = "same";
        internal TimeSpan? Average;
        internal int AverageCalls;
        internal int Prunes;
        internal long? Counted;
        public long? Changes => Counted;
        internal (string, string, string)? AverageKey;
        internal int SummaryLimit { get; private set; }
        private int cycles;
        internal int Cycles => Volatile.Read(ref cycles);
        internal async Task WaitForCycleAsync(int cycle)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, TestContext.Current.CancellationToken);
            while (Cycles < cycle) await Task.Delay(10, linked.Token);
        }
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
            => Fail ? Task.FromException<IReadOnlyList<JobExecution>>(new IOException(Message)) : Task.FromResult<IReadOnlyList<JobExecution>>([]);
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
        {
            SummaryLimit = query.Limit;
            Interlocked.Increment(ref cycles);
            return Fail ? Task.FromException<RunHistorySummary>(new IOException(Message)) : Task.FromResult(RunHistorySummary.Empty);
        }
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default)
        {
            AverageKey = (repository, workflow, jobKey);
            AverageCalls++;
            return Task.FromResult(Average);
        }
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
        {
            Prunes++;
            return Fail ? Task.FromException<int>(new IOException(Message)) : Task.FromResult(0);
        }
    }

    private sealed class CapturingLog : ILogHub
    {
        private readonly object gate = new();
        private readonly List<string> messages = [];
        public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null)
        {
            lock (gate) messages.Add(text);
        }
        internal int Count(string message) { lock (gate) return messages.Count(value => value == message); }
        internal async Task WaitAsync(string message, int count = 1)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, TestContext.Current.CancellationToken);
            while (true)
            {
                if (Count(message) >= count) return;
                await Task.Delay(10, linked.Token);
            }
        }
        public IAsyncEnumerable<LogEntry> SubscribeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Configure(int lines) => throw new NotSupportedException();
    }
}
