using BuildPane.Cli.Composition;
using BuildPane.Cli.Commands;
using System.Reflection;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Ipc;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class DaemonConnectionTests
{
    [Fact]
    public async Task Unresponsive_retries_for_ten_seconds_and_caps_the_final_attempt()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Unresponsive, Message: "slow") };
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        for (int index = 0; index < 60 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(BridgeConnectStatus.Unresponsive, result.Status);
        Assert.Equal("slow", result.Message);
        Assert.Equal(TimeSpan.FromSeconds(10), time.GetElapsedTime(bridge.Started));
        Assert.Equal(TimeSpan.FromSeconds(2), bridge.Timeouts[0]);
        Assert.True(bridge.Timeouts.Count > 2);
        Assert.All(bridge.Timeouts, timeout => Assert.InRange(timeout, TimeSpan.Zero, TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(BridgeConnectStatus.NotRunning)]
    [InlineData(BridgeConnectStatus.AccessDenied)]
    [InlineData(BridgeConnectStatus.IncompatibleVersion)]
    [InlineData(BridgeConnectStatus.Busy)]
    [InlineData(BridgeConnectStatus.Connected)]
    public async Task Other_statuses_return_immediately(BridgeConnectStatus status)
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = _ => new(status) };
        var result = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(status, result.Status);
        Assert.Single(bridge.Timeouts);
        Assert.Equal(TimeSpan.Zero, time.GetElapsedTime(bridge.Started));
    }

    [Fact]
    public void Stop_explains_when_the_startup_service_is_waiting_for_a_local_watch()
    {
        Assert.Equal("No daemon is running.", StopCommand.NotRunningMessage(null));
        Assert.Equal("No daemon is running.", StopCommand.NotRunningMessage(new(true, StartupMode.Background, false)));
        string message = StopCommand.NotRunningMessage(new(true, StartupMode.Background, true, WaitingForLocalWatch: true));
        Assert.Contains("startup service", message);
        Assert.Contains("local watch", message);
        Assert.Contains("Close the watch", message);
    }

    [Fact]
    public async Task Linux_stop_reports_waiting_startup_without_stopping_local_watch()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This state is reported by the Linux startup manager.");
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time);
        var console = new TestConsole();
        var startup = new WaitingStartup();
        var command = new StopCommand(new CommandOutput(console), bridge, time, startup);

        Assert.Equal(0, await command.ExecuteAsync(null!, new(), TestContext.Current.CancellationToken));
        Assert.Contains("waiting for a local watch", console.Output);
        Assert.Contains("Close the watch", console.Output);
        Assert.True(startup.Checked);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("lock")]
    public async Task Linux_stop_still_succeeds_when_optional_startup_status_fails(string failure)
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This state is reported by the Linux startup manager.");
        var time = new FakeTimeProvider();
        var console = new TestConsole();
        var startup = new WaitingStartup
        {
            Failure = failure == "timeout" ? new TimeoutException("systemctl timed out") :
                new BuildPaneException("Cannot access supervisor lock", new UnauthorizedAccessException())
        };
        var command = new StopCommand(new CommandOutput(console), new Bridge(time), time, startup);

        Assert.Equal(0, await command.ExecuteAsync(null!, new(), TestContext.Current.CancellationToken));
        Assert.Equal("No daemon is running.", console.Output.Trim());
        Assert.True(startup.Checked);
    }

    [Fact]
    public async Task Linux_stop_propagates_caller_cancellation_during_startup_status()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This state is reported by the Linux startup manager.");
        var time = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var startup = new WaitingStartup { Failure = new OperationCanceledException(), Cancel = cancellation };
        var command = new StopCommand(new CommandOutput(new TestConsole()), new Bridge(time), time, startup);

        Assert.Equal(130, await command.ExecuteAsync(null!, new(), cancellation.Token));
    }

    [Fact]
    public async Task Not_running_after_an_unresponsive_attempt_stops_retrying()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = attempt => new(attempt == 1 ? BridgeConnectStatus.Unresponsive : BridgeConnectStatus.NotRunning) };
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        for (int index = 0; index < 10 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal(BridgeConnectStatus.NotRunning, (await running).Status);
        Assert.Equal(2, bridge.Timeouts.Count);
    }

    [Fact]
    public async Task Cancellation_stops_retrying()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Unresponsive) };
        using var cancellation = new CancellationTokenSource();
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Single(bridge.Timeouts);
    }

    [Fact]
    public async Task Busy_after_unresponsive_retries_until_connected()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = attempt => new(attempt == 1 ? BridgeConnectStatus.Unresponsive :
            attempt == 2 ? BridgeConnectStatus.Busy : BridgeConnectStatus.Connected) };
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        for (int index = 0; index < 20 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal(BridgeConnectStatus.Connected, (await running).Status);
        Assert.Equal(3, bridge.Timeouts.Count);
    }

    [Fact]
    public async Task Started_but_unresponsive_daemon_reports_the_bridge_message()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = attempt => new(attempt == 1 ? BridgeConnectStatus.NotRunning : BridgeConnectStatus.Unresponsive, Message: "Daemon started but did not answer.") };
        var processes = new Processes();
        var launcher = new DaemonLauncher(processes, bridge, new Lock(), new("buildpane", []), time);
        Task<BridgeConnection> running = launcher.EnsureAsync(TestContext.Current.CancellationToken);
        for (int index = 0; index < 80 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => running);
        Assert.Equal("Daemon started but did not answer.", failure.Message);
        Assert.True(processes.Started);
    }

    [Theory]
    [InlineData(BridgeProtocol.ShutdownReason, 0)]
    [InlineData("The daemon connection was lost.", 1)]
    [InlineData(null, 1)]
    [InlineData("Unexpected daemon failure.", 1)]
    public async Task Managed_duplicate_waits_for_existing_daemon_and_restarts_only_on_failure(string? reason, int exit)
    {
        var time = new FakeTimeProvider();
        var source = new Platform.TestSource();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Connected), Source = source };
        var errors = new StringWriter();
        var command = new DaemonCommand(new CommandOutput(new TestConsole(), errors), bridge, null!, null!, true);
        Task<int> running = command.ExecuteAsync(null!, new(), TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        source.Complete(reason);
        Assert.Equal(exit, await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        if (exit == 1) Assert.Contains(reason ?? BridgeProtocol.FailureReason, errors.ToString());
        else Assert.Equal("", errors.ToString());
    }

    [Fact]
    public async Task Manual_duplicate_still_reports_existing_daemon()
    {
        var time = new FakeTimeProvider();
        var source = new Platform.TestSource();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Connected), Source = source };
        var errors = new StringWriter();
        var command = new DaemonCommand(new CommandOutput(new TestConsole(), errors), bridge, null!, null!, false);
        Assert.Equal(1, await command.ExecuteAsync(null!, new(), TestContext.Current.CancellationToken));
        Assert.Contains("A daemon is already running.", errors.ToString());
    }

    [Fact]
    public async Task Managed_duplicate_discards_logs_while_waiting_for_existing_daemon()
    {
        var time = new FakeTimeProvider();
        var source = new Platform.TestSource();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Connected), Source = source };
        var console = new TestConsole();
        var command = new DaemonCommand(new CommandOutput(console), bridge, null!, null!, true);
        Task<int> running = command.ExecuteAsync(null!, new(), TestContext.Current.CancellationToken);
        await source.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        source.Publish(new(1, DateTimeOffset.UtcNow, null, LogSource.BuildPane, LogSeverity.Info, "private daemon output"));
        await source.Consumed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        Assert.DoesNotContain("private daemon output", console.Output);
        source.Complete(BridgeProtocol.ShutdownReason);
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_configuration_reports_error_and_stops_managed_restarts(bool managed)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureCreated();
            File.WriteAllText(paths.ConfigFile, "{");
            var config = new JsonConfigStore(paths);
            var log = new LogHub(new SecretRedactor(), TimeProvider.System);
            var fleet = new Fleet();
            var source = new LocalDashboardSource(fleet, DispatchProxy.Create<IHostMetricsProvider, UnusedProxy>(),
                DispatchProxy.Create<IRunHistoryStore, UnusedProxy>(), log, new(), "1", TimeProvider.System);
            var host = new SupervisionHost(new Lock { Available = true }, fleet, source, config: config, log: log);
            var errors = new StringWriter();
            var bridge = new Bridge(new FakeTimeProvider());
            var command = new DaemonCommand(new CommandOutput(new TestConsole(), errors), bridge, host, log, managed);
            int code = await command.ExecuteAsync(null!, new(), TestContext.Current.CancellationToken);
            Assert.Equal(managed ? OperatingSystem.IsMacOS() ? 0 : DaemonCommand.ConfigurationExitCode : 1, code);
            Assert.Contains("Could not read valid configuration", errors.ToString());
            Assert.False(fleet.Started);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Bridge(FakeTimeProvider time) : IRunnerBridge
    {
        internal Func<int, BridgeConnection> Next { get; init; } = _ => new(BridgeConnectStatus.NotRunning);
        internal IDashboardSource? Source { get; init; }
        internal List<TimeSpan> Timeouts { get; } = [];
        internal long Started { get; } = time.GetTimestamp();
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Timeouts.Add(timeout);
            var result = Next(Timeouts.Count);
            if (result.Status == BridgeConnectStatus.Unresponsive) time.Advance(timeout);
            return Task.FromResult(result.Status == BridgeConnectStatus.Connected && Source is not null ? result with { Source = Source } : result);
        }
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Processes : IProcessRunner
    {
        internal bool Started { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) { Started = true; return 1; }
    }

    private sealed class Lock : ISupervisorLock
    {
        internal bool Available { get; init; }
        public IDisposable? TryAcquire() => Available ? new Lease() : null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => null;
        public bool IsHeld() => false;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class WaitingStartup : IStartupManager
    {
        internal bool Checked { get; private set; }
        internal Exception? Failure { get; init; }
        internal CancellationTokenSource? Cancel { get; init; }
        public IReadOnlyList<StartupMode> SupportedModes => [StartupMode.Background];
        public Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisableAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Checked = true;
            Cancel?.Cancel();
            if (Failure is not null) return Task.FromException<StartupStatus>(Failure);
            return Task.FromResult(new StartupStatus(true, StartupMode.Background, true, WaitingForLocalWatch: true));
        }
    }

    private sealed class Fleet : IRunnerFleet
    {
        internal bool Started { get; private set; }
        public IReadOnlyList<RunnerState> States => [];
        public Task StartAsync(CancellationToken cancellationToken = default) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public class UnusedProxy : DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Changes" ? null : throw new NotSupportedException();
    }
}
