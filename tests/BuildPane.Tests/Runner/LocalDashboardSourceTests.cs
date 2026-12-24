using System.Reflection;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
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
        private int changed;
        public IReadOnlyList<RunnerState> States => Volatile.Read(ref changed) != 0 ? [new() { RunnerId = "r", Name = "R", Target = "o/r", Status = RunnerStatus.Listening, ChangedAt = DateTimeOffset.UtcNow }] : [];
        public void Change() => Volatile.Write(ref changed, 1);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) { Stopped = true; return Task.CompletedTask; }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> SetPausedAsync(string runnerId, bool paused, CancellationToken cancellationToken = default) { Pause = (runnerId, paused); return Task.FromResult(PauseResult); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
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
