using System.Net;
using BuildPane.Cli.Doctor;
using BuildPane.Cli.Doctor.Checks;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Cli;

public sealed class DoctorTests
{
    [Fact]
    public async Task Doctor_checks_the_unix_socket_path_without_starting_a_daemon()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), new string('a', 120)));
        var check = new SocketPathChecks(paths);
        DoctorResult result = await check.CheckAsync(TestContext.Current.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(DoctorSeverity.Passed, result.Severity);
            return;
        }
        Assert.Equal(DoctorSeverity.Failed, result.Severity);
        Assert.Contains("BUILDPANE_HOME", result.Message);
        Assert.Contains(OperatingSystem.IsMacOS() ? "103" : "107", result.Message);
        Assert.False(Directory.Exists(paths.RuntimeDirectory));
    }

    [Fact]
    public async Task Doctor_reports_timeouts_and_unexpected_failures_but_propagates_caller_cancellation()
    {
        var runner = new DoctorRunner([
            new FailingCheck("timeout", () => throw new TaskCanceledException("network")),
            new FailingCheck("invalid", () => throw new InvalidOperationException("bad state")),
            new FakeCheck("last", () => new DoctorResult("last", DoctorSeverity.Passed, "ok")),
        ]);
        IReadOnlyList<DoctorResult> results = await runner.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Check timed out.", results[0].Message);
        Assert.Equal("bad state", results[1].Message);
        Assert.Equal(DoctorSeverity.Passed, results[2].Severity);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DoctorRunner([new FailingCheck("cancel", () => throw new OperationCanceledException())]).RunAsync(cancellation.Token));
    }

    [Fact]
    public async Task Doctor_continues_after_known_failures_and_preserves_their_messages()
    {
        var runner = new DoctorRunner([
            new FakeCheck("first", () => throw new IOException("permission denied")),
            new FakeCheck("second", () => new DoctorResult("second", DoctorSeverity.Passed, "ok")),
        ]);
        IReadOnlyList<DoctorResult> results = await runner.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["first", "second"], results.Select(result => result.Name));
        Assert.Equal(DoctorSeverity.Failed, results[0].Severity);
        Assert.Equal("permission denied", results[0].Message);
        Assert.Equal(DoctorSeverity.Passed, results[1].Severity);
    }

    [Fact]
    public async Task GitHub_reports_connectivity_and_authentication_separately()
    {
        using var http = new HttpClient(new FakeHttp());
        var github = new FakeGitHub();
        var check = new GitHubChecks(github, http);
        DoctorResult result = await check.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DoctorSeverity.Warning, result.Severity);
        Assert.Contains("not installed", result.Message);
        Assert.Contains("reachable", result.Message);
        github.Status = GitHubCliStatus.Authenticated;
        Assert.Equal(DoctorSeverity.Passed, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
    }

    [Fact]
    public async Task Hooks_distinguish_damage_from_chained_hooks_and_uninstalled_hooks()
    {
        var config = new FakeConfig();
        var hooks = new FakeHooks();
        var check = new HookChecks(config, hooks);
        Assert.Equal(DoctorSeverity.Warning, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        hooks.Status = new HookStatus(HookInstallState.Damaged);
        Assert.Equal(DoctorSeverity.Failed, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        hooks.Status = new HookStatus(HookInstallState.Installed, true, "Existing hooks are chained; their failures block jobs (hooks.ignoreChainedHookExitCode=false).");
        DoctorResult chained = await check.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DoctorSeverity.Warning, chained.Severity);
        Assert.Contains("failures block jobs", chained.Message);
        hooks.Status = new HookStatus(HookInstallState.Outdated, false, "BuildPane-owned hook scripts are outdated");
        DoctorResult outdated = await check.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DoctorSeverity.Warning, outdated.Severity);
        Assert.Contains("outdated", outdated.Message);
    }

    [Fact]
    public async Task Runner_checks_detect_missing_binaries_and_registration()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "doctor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        try
        {
            var config = new FakeConfig(root);
            var check = new RunnerChecks(config);
            DoctorResult missing = await check.CheckAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DoctorSeverity.Failed, missing.Severity);
            Assert.Contains("binary is missing", missing.Message);
            string binary = Path.Combine(root, "bin", OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener");
            await File.WriteAllTextAsync(binary, "fake", TestContext.Current.CancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            DoctorResult unregistered = await check.CheckAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DoctorSeverity.Failed, unregistered.Severity);
            Assert.Contains("not registered", unregistered.Message);
            await File.WriteAllTextAsync(Path.Combine(root, ".runner"), "{}", TestContext.Current.CancellationToken);
            Assert.Equal(DoctorSeverity.Passed, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Disk_and_startup_checks_report_unavailable_and_unhealthy_states()
    {
        var config = new FakeConfig();
        var metrics = new FakeMetrics();
        var disk = new DiskChecks(config, metrics, new AppPaths(AppContext.BaseDirectory));
        Assert.Equal(DoctorSeverity.Warning, (await disk.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        metrics.Disks = [new DiskMetrics("_work", 1, 100, true)];
        Assert.Equal(DoctorSeverity.Failed, (await disk.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        metrics.Disks = [new DiskMetrics("_work", 60, 100, false)];
        Assert.Equal(DoctorSeverity.Passed, (await disk.CheckAsync(TestContext.Current.CancellationToken)).Severity);

        var startup = new FakeStartup();
        var check = new StartupChecks(startup);
        Assert.Equal(DoctorSeverity.Warning, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        startup.Status = new StartupStatus(true, StartupMode.Background, false, "broken");
        Assert.Equal("broken", (await check.CheckAsync(TestContext.Current.CancellationToken)).Message);
        startup.Status = new StartupStatus(true, StartupMode.Background, true);
        Assert.Equal(DoctorSeverity.Passed, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
    }

    [Fact]
    public async Task Disk_check_falls_back_to_the_default_install_drive_when_no_runners_exist()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var config = new FakeConfig { Empty = true };
        var metrics = new FakeMetrics { Disks = [new("fallback", 60, 100, false)] };
        var check = new DiskChecks(config, metrics, paths);
        Assert.Equal(DoctorSeverity.Passed, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        Assert.Equal([paths.RunnersDirectory], metrics.Paths);
        config.DefaultDirectory = Path.Combine(root, "custom-runners");
        Assert.Equal(DoctorSeverity.Passed, (await check.CheckAsync(TestContext.Current.CancellationToken)).Severity);
        Assert.Equal([config.DefaultDirectory], metrics.Paths);
    }

    [Fact]
    public async Task Work_size_reports_total_and_unavailable_without_failing()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var config = new FakeConfig(root);
            var check = new WorkFolderChecks(config);
            DoctorResult missing = await check.CheckAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DoctorSeverity.Warning, missing.Severity);
            Assert.Contains("missing or unreadable", missing.Message);
            Assert.DoesNotContain("timed out", missing.Message);
            Directory.CreateDirectory(Path.Combine(root, "_work"));
            File.WriteAllText(Path.Combine(root, "_work", "file"), "12345");
            var result = await check.CheckAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DoctorSeverity.Passed, result.Severity);
            Assert.Contains("5 B", result.Message);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Doctor_waits_beyond_status_limit_for_work_size()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var check = new WorkFolderChecks(new FakeConfig(), time, (paths, token) =>
        {
            Assert.Single(paths);
            time.Advance(TimeSpan.FromSeconds(1));
            return Task.FromResult<long?>(5);
        });

        DoctorResult result = await check.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Passed, result.Severity);
        Assert.Contains("5 B", result.Message);
    }

    [Fact]
    public async Task Doctor_reports_a_work_size_timeout_but_status_keeps_its_short_limit()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = new WorkFolderChecks(new FakeConfig(), time, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, time, token);
            return null;
        });
        Task<DoctorResult> checking = check.CheckAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.False(checking.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(14));
        Assert.False(checking.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(750));

        DoctorResult result = await checking.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DoctorSeverity.Warning, result.Severity);
        Assert.Contains("timed out", result.Message);
        Assert.Contains("15 seconds", result.Message);

        var config = await new FakeConfig().LoadAsync(TestContext.Current.CancellationToken);
        var statusEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<long?> status = BuildPane.Cli.Commands.CommandHelpers.WorkSizeAsync(config, TestContext.Current.CancellationToken, time: time, measure: async (_, token) =>
        {
            statusEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, time, token);
            return null;
        });
        await statusEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(249));
        Assert.False(status.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(await status.WaitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Doctor_propagates_cancellation_while_measuring_work_size()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = new WorkFolderChecks(new FakeConfig(), time, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, time, token);
            return null;
        });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<DoctorResult> checking = check.CheckAsync(cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checking);
    }

    private sealed class FakeCheck(string name, Func<DoctorResult> action) : IDoctorCheck
    {
        public string Name => name;
        public Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(action());
    }

    private sealed class FailingCheck(string name, Action action) : IDoctorCheck
    {
        public string Name => name;
        public Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default) { action(); return Task.FromResult(new DoctorResult(name, DoctorSeverity.Passed, "ok")); }
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class FakeGitHub : IGitHubClient
    {
        public GitHubCliStatus Status { get; set; }
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(Status);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeConfig(string? root = null) : IConfigStore
    {
        public bool Empty { get; init; }
        public string? DefaultDirectory { get; set; }
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new BuildPaneConfig { Settings = new() { RunnersDirectory = DefaultDirectory },
                Runners = Empty ? [] : [new RunnerProfile { Id = "first", Name = "first", Scope = RunnerScope.Repository, Target = "octo/api", InstallDirectory = root ?? AppContext.BaseDirectory }] });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeHooks : IHookManager
    {
        public HookStatus Status { get; set; } = new(HookInstallState.NotInstalled);
        public Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => Task.FromResult(Status);
    }

    private sealed class FakeMetrics : IHostMetricsProvider
    {
        public IReadOnlyList<DiskMetrics> Disks { get; set; } = [];
        public IReadOnlyList<string>? Paths { get; private set; }
        public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default)
        {
            Paths = diskPaths;
            return ValueTask.FromResult(new HostMetricsSnapshot { SampledAt = DateTimeOffset.UnixEpoch, Disks = Disks });
        }
    }

    private sealed class FakeStartup : IStartupManager
    {
        public IReadOnlyList<StartupMode> SupportedModes => [StartupMode.Background, StartupMode.Interactive];
        public StartupStatus Status { get; set; } = new(false, null, true);
        public Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisableAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(Status);
    }
}
