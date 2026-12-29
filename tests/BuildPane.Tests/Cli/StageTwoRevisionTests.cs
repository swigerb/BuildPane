using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Testing;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class StageTwoRevisionTests
{
    [Fact]
    public async Task Real_container_config_error_is_reported_and_detached_start_failure_is_logged()
    {
        string root = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "bp-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureCreated();
            File.WriteAllText(paths.ConfigFile, "{ broken");
            var console = new TestConsole();
            var errors = new StringWriter();
            var services = new ServiceCollection().AddBuildPane();
            services.AddSingleton<IAnsiConsole>(console);
            services.AddSingleton<IAppPaths>(paths);
            services.AddSingleton(new CommandOutput(console, errors));
            services.AddSingleton<IRunnerBridge>(new Bridge());
            services.AddSingleton<IRunnerFleet>(new Fleet());
            services.AddSingleton<ISupervisorLock>(new Lock());
            var tester = new CommandAppTester(new TypeRegistrar(services), console: console);
            tester.SetDefaultCommand<WatchCommand>();
            tester.Configure(config => { CommandConfiguration.Configure(config); config.PropagateExceptions(); });
            var result = await tester.RunAsync(["watch", "--no-tui"], TestContext.Current.CancellationToken);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("config.json", errors.ToString());
            Assert.DoesNotContain("Could not resolve type", errors.ToString());
            File.WriteAllText(paths.ConfigFile, """{"schemaVersion":1,"runners":[],"settings":{}}""");
            result = await tester.RunAsync(["daemon"], TestContext.Current.CancellationToken);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("detached startup failed", errors.ToString());
            string log = File.ReadAllText(Path.Combine(paths.LogsDirectory, "daemon.log"));
            Assert.Contains("detached startup failed", log);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Real_container_local_dashboard_can_be_disposed_twice()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var services = new ServiceCollection().AddBuildPane();
            services.AddSingleton<IAppPaths>(paths);
            services.AddSingleton<IRunnerFleet>(new Fleet());
            services.AddSingleton<IHostMetricsProvider>(new Metrics());
            services.AddSingleton<IRunHistoryStore>(new History());
            await using var provider = services.BuildServiceProvider();
            var source = provider.GetRequiredService<LocalDashboardSource>();
            await source.DisposeAsync();
            await source.DisposeAsync();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cancellation_keeps_rollback_message_and_returns_130()
    {
        var console = new TestConsole();
        var errors = new StringWriter();
        var services = new ServiceCollection().AddBuildPane();
        services.AddSingleton<IAnsiConsole>(console);
        services.AddSingleton(new CommandOutput(console, errors));
        services.AddSingleton<IRunnerManager>(new Manager());
        var tester = new CommandAppTester(new TypeRegistrar(services), console: console);
        tester.Configure(config => { CommandConfiguration.Configure(config); config.PropagateExceptions(); });
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var result = await tester.RunAsync(["runner", "update", "r"], cancellation.Token);
        Assert.Equal(130, result.ExitCode);
        Assert.Contains("rollback failed", errors.ToString());
    }

    [Fact]
    public async Task First_cancellation_after_a_drain_forces_immediately()
    {
        using var cancellation = new CancellationTokenSource();
        var fleet = new DrainingFleet();
        var source = new LocalDashboardSource(fleet, new Metrics(), new History(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new Lock(), fleet, source);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = host.RunAsync(async (local, token) => { entered.TrySetResult(); await local.Completion.WaitAsync(token); }, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task<DashboardCommandResult> drain = source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken);
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await drain.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(StopMode.CancelJobs, fleet.Stops);
    }

    [Fact]
    public async Task First_plain_watch_cancellation_reports_drain_and_second_signal_reports_cancel()
    {
        using var cancellation = new CancellationTokenSource();
        using var signals = new ShutdownSignals();
        var fleet = new DrainingFleet();
        var source = new LocalDashboardSource(fleet, new Metrics(), new History(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new Lock(), fleet, source, signals);
        var console = new TestConsole();
        var errors = new StringWriter();
        var command = new WatchCommand(new CommandOutput(console, errors), new Bridge(), host, new Keys(), TimeProvider.System, signals);
        Task<int> running = command.ExecuteAsync(null!, new() { NoTui = true }, cancellation.Token);
        await fleet.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains("Draining; waiting for active jobs. Press Ctrl+C again to cancel them.", errors.ToString());
        Assert.DoesNotContain("Canceling active jobs.", errors.ToString());
        signals.Force();
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Contains("Canceling active jobs.", errors.ToString());
    }

    [Fact]
    public async Task Second_stop_waits_for_the_same_drain_and_force_can_cancel_it()
    {
        var fleet = new DrainingFleet();
        var source = new LocalDashboardSource(fleet, new Metrics(), new History(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        Task<DashboardCommandResult> first = source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken);
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task<DashboardCommandResult> second = source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        Assert.Single(fleet.Stops);
        Task<DashboardCommandResult> force = source.SendAsync(new(DashboardCommandKind.Shutdown, StopMode: StopMode.CancelJobs), TestContext.Current.CancellationToken);
        Assert.True((await force.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Accepted);
        Assert.True((await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Accepted);
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Accepted);
        Assert.Equal([StopMode.Drain, StopMode.CancelJobs], fleet.Stops);
        await source.DisposeAsync();
    }

    [Fact]
    public async Task Stop_prints_waiting_before_request_and_stopped_after_completion()
    {
        var fleet = new DrainingFleet();
        var source = new LocalDashboardSource(fleet, new Metrics(), new History(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        await source.StartAsync(TestContext.Current.CancellationToken);
        var console = new TestConsole();
        var output = new CommandOutput(console);
        var command = new StopCommand(output, new ConnectedBridge(source));
        Task<int> first = command.ExecuteAsync(null!, new StopSettings(), TestContext.Current.CancellationToken);
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains("Waiting for active jobs", console.Output);
        Assert.DoesNotContain("Daemon stopped.", console.Output);
        var secondConsole = new TestConsole();
        var secondCommand = new StopCommand(new CommandOutput(secondConsole), new ConnectedBridge(source));
        Task<int> second = secondCommand.ExecuteAsync(null!, new StopSettings(), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        Assert.Contains("Waiting for active jobs", secondConsole.Output);
        Assert.DoesNotContain("Daemon stopped.", secondConsole.Output);
        fleet.Release();
        Assert.Equal(0, await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(0, await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Contains("Daemon stopped.", console.Output);
        Assert.Contains("Daemon stopped.", secondConsole.Output);
        await source.DisposeAsync();
    }

    [Fact]
    public async Task Retention_and_log_capacity_are_applied_and_file_is_redacted_rotated_and_lazy()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(root, "logs", "daemon.log");
            var redactor = new SecretRedactor();
            redactor.AddSecret("private-token");
            var log = new LogHub(redactor, TimeProvider.System, logPath: path, maxLogBytes: 180);
            Assert.False(File.Exists(path));
            log.Configure(2);
            log.Publish(null, LogSource.BuildPane, LogSeverity.Info, "private-token");
            log.Publish(null, LogSource.BuildPane, LogSeverity.Info, "second");
            log.Publish(null, LogSource.BuildPane, LogSeverity.Info, new string('x', 125));
            log.Publish(null, LogSource.BuildPane, LogSeverity.Info, "last");
            Assert.True(File.Exists(path + ".1"));
            Assert.True(new FileInfo(path).Length <= 180);
            Assert.True(new FileInfo(path + ".1").Length <= 180);
            Assert.DoesNotContain("private-token", File.ReadAllText(path) + File.ReadAllText(path + ".1"));
            using var cancellation = new CancellationTokenSource();
            await using var entries = log.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(3, entries.Current.Sequence);
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(4, entries.Current.Sequence);
            await cancellation.CancelAsync();

            var history = new History();
            var source = new LocalDashboardSource(new Fleet(), new Metrics(), history, log,
                new() { Settings = new() { HistoryRetentionDays = 7 } }, "1", TimeProvider.System);
            await source.StartAsync(TestContext.Current.CancellationToken);
            await history.Pruned.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.InRange(history.PrunedAt, DateTimeOffset.UtcNow.AddDays(-7).AddSeconds(-5), DateTimeOffset.UtcNow.AddDays(-7).AddSeconds(5));
            await source.DisposeAsync();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Bridge : IRunnerBridge
    {
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new BridgeConnection(BridgeConnectStatus.NotRunning));
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ConnectedBridge(IDashboardSource source) : IRunnerBridge
    {
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new BridgeConnection(BridgeConnectStatus.Connected, source));
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Fleet : IRunnerFleet
    {
        public IReadOnlyList<RunnerState> States => [];
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new BuildPaneException("detached startup failed");
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DrainingFleet : IRunnerFleet
    {
        internal TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DrainEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<StopMode> Stops { get; } = [];
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release() => release.TrySetResult();
        public IReadOnlyList<RunnerState> States => [new() { RunnerId = "r", Name = "r", Target = "o/r", Status = RunnerStatus.Busy, ChangedAt = DateTimeOffset.UtcNow }];
        public Task StartAsync(CancellationToken cancellationToken = default) { StartEntered.TrySetResult(); return Task.CompletedTask; }
        public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
        {
            Stops.Add(mode);
            if (mode == StopMode.Drain) { DrainEntered.TrySetResult(); await release.Task; }
            else release.TrySetResult();
        }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Lock : ISupervisorLock
    {
        public IDisposable? TryAcquire() => new Lease();
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => null;
        public bool IsHeld() => false;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class Keys : BuildPane.Cli.Dashboard.IKeyReader
    {
        public bool TryReadKey(out ConsoleKeyInfo key) { key = default; return false; }
    }

    private sealed class Metrics : IHostMetricsProvider
    {
        public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new HostMetricsSnapshot { SampledAt = DateTimeOffset.UtcNow });
    }

    private sealed class History : IRunHistoryStore
    {
        internal TaskCompletionSource Pruned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DateTimeOffset PrunedAt { get; private set; }
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<JobExecution>>([]);
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult(RunHistorySummary.Empty);
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
        { PrunedAt = olderThan; Pruned.TrySetResult(); return Task.FromResult(0); }
    }

    private sealed class Manager : IRunnerManager
    {
        public Task<ProvisioningResult> AddAsync(AddRunnerRequest request, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(string runnerId, SecretValue? removalToken, bool localOnly, StopMode mode = StopMode.Drain, Action? waiting = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> UpdateAsync(string runnerId, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException("rollback failed", cancellationToken);
    }
}
