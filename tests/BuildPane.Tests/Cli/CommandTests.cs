using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Doctor;
using BuildPane.Core.Abstractions;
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

public sealed class CommandTests
{
    [Fact]
    public async Task Root_and_watch_support_plain_output_and_cancellation()
    {
        var setup = new Setup();
        setup.Bridge.Source.Complete();
        var root = await setup.Tester.RunAsync(["--no-tui"], TestContext.Current.CancellationToken);
        Assert.Equal(0, root.ExitCode);
        var watch = await setup.Tester.RunAsync(["watch", "--no-tui"], TestContext.Current.CancellationToken);
        Assert.Equal(0, watch.ExitCode);
        var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var canceled = await setup.Tester.RunAsync(["watch", "--no-tui"], cancellation.Token);
        Assert.Equal(0, canceled.ExitCode);
        cancellation.Dispose();
    }

    [Fact]
    public async Task Local_first_signal_drains_and_keeps_the_display_running_until_completion()
    {
        using var cancellation = new CancellationTokenSource();
        using var signals = new ShutdownSignals();
        var fleet = new FakeFleet { HoldDrain = true };
        var source = new LocalDashboardSource(fleet, new FakeMetrics(), new FakeHistory(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new FakeLock { Available = true }, fleet, source, signals);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = host.RunAsync(async (local, token) => { entered.TrySetResult(); await local.Completion.WaitAsync(token); }, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        Assert.Equal([StopMode.Drain], fleet.Stops);
        fleet.DrainRelease.TrySetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(StopMode.CancelJobs, fleet.Stops);
    }

    [Fact]
    public async Task Local_second_signal_cancels_an_active_drain()
    {
        using var cancellation = new CancellationTokenSource();
        using var signals = new ShutdownSignals();
        var fleet = new FakeFleet { HoldDrain = true };
        var source = new LocalDashboardSource(fleet, new FakeMetrics(), new FakeHistory(), new LogHub(new SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new FakeLock { Available = true }, fleet, source, signals);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = host.RunAsync(async (local, token) => { entered.TrySetResult(); await local.Completion.WaitAsync(token); }, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await fleet.DrainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        signals.Force();
        await fleet.ForceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(StopMode.Drain, fleet.Stops);
        Assert.Contains(StopMode.CancelJobs, fleet.Stops);
    }

    [Fact]
    public async Task Runner_commands_and_startup_are_wired_to_fakes()
    {
        var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        var add = await setup.Tester.RunAsync(["runner", "add", "--name", "demo", "--repo", "owner/repo", "--labels", "one,two", "--ephemeral"], TestContext.Current.CancellationToken);
        Assert.Equal(0, add.ExitCode);
        Assert.Equal("demo", setup.Manager.Request!.Name);
        Assert.Equal(["one", "two"], setup.Manager.Request.Labels);
        Assert.True(setup.Manager.Request.Ephemeral);
        int start = setup.Console.Output.Length;
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "list", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        using var list = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal("configured", list.RootElement[0].GetProperty("id").GetString());
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "update", "configured"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal("configured", setup.Manager.Updated);
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "remove", "configured", "--local-only"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.True(setup.Manager.LocalOnly);
        Assert.Equal(0, (await setup.Tester.RunAsync(["startup", "enable", "--mode", "background"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(StartupMode.Background, setup.Startup.Mode);
        Assert.Equal(0, (await setup.Tester.RunAsync(["startup", "status", "--json"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(0, (await setup.Tester.RunAsync(["startup", "disable"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.False(setup.Startup.Enabled);
    }

    [Fact]
    public async Task Public_repositories_require_confirmation_and_tokens_never_use_arguments()
    {
        var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Public;
        var refused = await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/public"], TestContext.Current.CancellationToken);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("SECURITY WARNING", setup.Errors.ToString());
        Assert.Contains("--allow-public", setup.Errors.ToString());
        Assert.Null(setup.Manager.Request);
        Assert.Equal("", setup.Console.Output);
        var accepted = await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/public", "--allow-public", "--token-stdin"], TestContext.Current.CancellationToken);
        Assert.Equal(0, accepted.ExitCode);
        Assert.Equal("private-token", setup.Manager.Request!.RegistrationToken!.Reveal());
        Assert.DoesNotContain("private-token", setup.Console.Output);
        Assert.DoesNotContain("private-token", setup.Errors.ToString());
        Assert.Contains("SECURITY WARNING", setup.Errors.ToString());
    }

    [Fact]
    public async Task Init_wizard_uses_interactive_prompts_and_optional_startup()
    {
        var setup = new Setup();
        setup.Console.Interactive();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("owner/repo");
        setup.Console.Input.PushTextWithEnter("wizard");
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("n");
        var result = await setup.Tester.RunAsync(["init"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("wizard", setup.Manager.Request!.Name);
        Assert.False(setup.Manager.Request.Ephemeral);
        Assert.False(setup.Startup.Enabled);
    }

    [Fact]
    public async Task Status_history_and_stats_json_is_clean()
    {
        var setup = new Setup();
        var status = await setup.Tester.RunAsync(["status", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, status.ExitCode);
        using var parsed = JsonDocument.Parse(setup.Console.Output);
        Assert.True(parsed.RootElement.GetProperty("daemonRunning").GetBoolean());
        Assert.Equal("configured", parsed.RootElement.GetProperty("configuredRunners")[0].GetProperty("id").GetString());
        int start = setup.Console.Output.Length;
        var history = await setup.Tester.RunAsync(["history", "--json", "--limit", "2", "--result", "Succeeded"], TestContext.Current.CancellationToken);
        Assert.Equal(0, history.ExitCode);
        using var jobs = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal("build", jobs.RootElement[0].GetProperty("jobName").GetString());
        Assert.Equal(2, setup.History.Query!.Limit);
        start = setup.Console.Output.Length;
        var stats = await setup.Tester.RunAsync(["stats", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, stats.ExitCode);
        using var totals = JsonDocument.Parse(setup.Console.Output[start..]);
        Assert.Equal(1, totals.RootElement.GetProperty("totalRuns").GetInt32());
    }

    [Fact]
    public async Task Start_stop_and_daemon_use_bridge_and_report_failures()
    {
        var setup = new Setup();
        Assert.Equal(0, (await setup.Tester.RunAsync(["start"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(0, (await setup.Tester.RunAsync(["stop", "--force"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(StopMode.CancelJobs, setup.Bridge.Source.Command!.StopMode);
        setup.Bridge.Connected = false;
        Assert.Equal(0, (await setup.Tester.RunAsync(["stop"], TestContext.Current.CancellationToken)).ExitCode);
        setup.Bridge.Connected = true;
        Assert.Equal(1, (await setup.Tester.RunAsync(["daemon"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Contains("already running", setup.Errors.ToString());
    }

    [Fact]
    public void Detached_daemon_discards_inherited_output_without_losing_launch_arguments()
    {
        var spec = DaemonLauncher.Detached(new("path with spaces", ["assembly with spaces"]));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("cmd.exe", Path.GetFileName(spec.FileName).ToLowerInvariant());
            Assert.Equal("\"path with spaces\" \"assembly with spaces\" \"daemon\"", spec.Environment["BUILDPANE_DAEMON_COMMAND"]);
            Assert.Contains(">nul 2>&1", spec.Arguments[^1]);
        }
        else
        {
            Assert.Equal("/bin/sh", spec.FileName);
            Assert.Equal("path with spaces", spec.Arguments[3]);
            Assert.Equal("assembly with spaces", spec.Arguments[4]);
            Assert.Equal("daemon", spec.Arguments[5]);
            Assert.Contains(">/dev/null 2>&1", spec.Arguments[1]);
        }
    }

    [Fact]
    public async Task Doctor_returns_nonzero_for_failed_checks_without_polluting_json()
    {
        var setup = new Setup();
        setup.Check.Severity = DoctorSeverity.Failed;
        var result = await setup.Tester.RunAsync(["doctor", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(setup.Console.Output);
        Assert.Equal("Failed", json.RootElement[0].GetProperty("severity").GetString());
        Assert.Equal("", setup.Errors.ToString());
    }

    private sealed class Setup
    {
        internal TestConsole Console { get; } = new();
        internal StringWriter Errors { get; } = new();
        internal FakeManager Manager { get; } = new();
        internal FakeGitHub GitHub { get; } = new();
        internal FakeBridge Bridge { get; } = new();
        internal FakeStartup Startup { get; } = new();
        internal FakeHistory History { get; } = new();
        internal FakeCheck Check { get; } = new();
        internal CommandAppTester Tester { get; }

        internal Setup()
        {
            var services = new ServiceCollection().AddBuildPane();
            services.AddSingleton<IAnsiConsole>(Console);
            services.AddSingleton(new CommandOutput(Console, Errors, new StringReader("private-token\n"), true));
            services.AddSingleton<IConfigStore>(new FakeConfig());
            services.AddSingleton<IRunnerManager>(Manager);
            services.AddSingleton<IGitHubClient>(GitHub);
            services.AddSingleton<IRunnerBridge>(Bridge);
            services.AddSingleton<IStartupManager>(Startup);
            services.AddSingleton<IRunHistoryStore>(History);
            services.AddSingleton<IHostMetricsProvider>(new FakeMetrics());
            services.AddSingleton<IRunnerFleet>(new FakeFleet());
            services.AddSingleton<ISupervisorLock>(new FakeLock());
            services.AddSingleton(new DoctorRunner([Check]));
            Tester = new CommandAppTester(new TypeRegistrar(services), console: Console);
            Tester.SetDefaultCommand<WatchCommand>();
            Tester.Configure(config => { CommandConfiguration.Configure(config); config.PropagateExceptions(); });
        }
    }

    private sealed class FakeConfig : IConfigStore
    {
        private BuildPaneConfig configuration = new() { Runners = [new() { Id = "configured", Name = "Configured", Scope = RunnerScope.Repository,
            Target = "owner/repo", InstallDirectory = Path.GetTempPath() }] };
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(configuration);
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default)
        { configuration = update(configuration); return Task.FromResult(configuration); }
    }

    private sealed class FakeManager : IRunnerManager
    {
        internal AddRunnerRequest? Request { get; private set; }
        internal string? Updated { get; private set; }
        internal bool LocalOnly { get; private set; }
        public Task<ProvisioningResult> AddAsync(AddRunnerRequest request, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new ProvisioningResult(new() { Id = request.Name, Name = request.Name, Scope = request.Scope, Target = request.Target, InstallDirectory = Path.GetTempPath() },
                "1.0", new(HookInstallState.Installed)));
        }
        public Task RemoveAsync(string runnerId, SecretValue? removalToken, bool localOnly, CancellationToken cancellationToken = default)
        { LocalOnly = localOnly; return Task.CompletedTask; }
        public Task<string> UpdateAsync(string runnerId, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
        { Updated = runnerId; return Task.FromResult("1.0"); }
    }

    private sealed class FakeGitHub : IGitHubClient
    {
        internal RepositoryVisibility Visibility { get; set; } = RepositoryVisibility.Unknown;
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(new SecretValue("fake"));
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(Visibility);
    }

    private sealed class FakeBridge : IRunnerBridge
    {
        internal FakeSource Source { get; } = new();
        internal bool Connected { get; set; } = true;
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(Connected ? new BridgeConnection(BridgeConnectStatus.Connected, Source) : new BridgeConnection(BridgeConnectStatus.NotRunning));
    }

    private sealed class FakeSource : IDashboardSource
    {
        private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>();
        internal DashboardCommand? Command { get; private set; }
        public DashboardMode Mode => DashboardMode.Attached;
        public DashboardSnapshot Current { get; } = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1", ProcessId = 1 };
        public Task<string?> Completion => completion.Task;
        internal void Complete() { completion.TrySetResult(null); logs.Writer.TryComplete(); }
        public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await foreach (var entry in logs.Reader.ReadAllAsync(cancellationToken)) yield return entry; }
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
        { Command = command; return Task.FromResult(new DashboardCommandResult(true)); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeStartup : IStartupManager
    {
        internal bool Enabled { get; private set; }
        internal StartupMode? Mode { get; private set; }
        public Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default) { Enabled = true; Mode = mode; return Task.CompletedTask; }
        public Task DisableAsync(CancellationToken cancellationToken = default) { Enabled = false; return Task.CompletedTask; }
        public Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new StartupStatus(Enabled, Mode, true));
    }

    private sealed class FakeHistory : IRunHistoryStore
    {
        internal RunHistoryQuery? Query { get; private set; }
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
        { Query = query; return Task.FromResult<IReadOnlyList<JobExecution>>([new() { Id = Guid.NewGuid(), RunnerId = "configured", JobName = "build", StartedAt = DateTimeOffset.UtcNow }]); }
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunHistorySummary { TotalRuns = 1, Succeeded = 1 });
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class FakeMetrics : IHostMetricsProvider
    {
        public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new HostMetricsSnapshot { SampledAt = DateTimeOffset.UtcNow });
    }

    private sealed class FakeFleet : IRunnerFleet
    {
        internal bool HoldDrain { get; init; }
        internal TaskCompletionSource DrainEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DrainRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ForceEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal System.Collections.Concurrent.ConcurrentQueue<StopMode> Stops { get; } = new();
        public IReadOnlyList<RunnerState> States => [];
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
        {
            Stops.Enqueue(mode);
            if (mode == StopMode.Drain)
            {
                DrainEntered.TrySetResult();
                if (HoldDrain) await DrainRelease.Task;
            }
            else
            {
                ForceEntered.TrySetResult();
                DrainRelease.TrySetResult();
            }
        }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLock : ISupervisorLock
    {
        internal bool Available { get; init; }
        public IDisposable? TryAcquire() => Available ? new Lease() : null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => null;
        public bool IsHeld() => false;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeCheck : IDoctorCheck
    {
        internal DoctorSeverity Severity { get; set; } = DoctorSeverity.Passed;
        public string Name => "fake";
        public Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DoctorResult(Name, Severity, "fake"));
    }
}
