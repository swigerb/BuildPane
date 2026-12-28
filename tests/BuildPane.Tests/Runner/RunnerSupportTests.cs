using System.Collections.Concurrent;
using System.Reflection;
using BuildPane.Cli.Doctor;
using BuildPane.Cli.Doctor.Checks;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Configuration;
using BuildPane.Runner.Distribution;
using BuildPane.Runner.Supervision;
using BuildPane.Tests.Cli;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Runner;

public sealed class RunnerSupportTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Version = typeof(RunnerSupportTests).Assembly.GetName().Version!.ToString(3);
    private readonly string root = Path.Combine(Path.GetTempPath(), "bp-support-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider time = new(Now);
    private readonly GitHub github = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    [Theory]
    [InlineData(8, null)]
    [InlineData(7, "before 2027-01-04")]
    [InlineData(1, "before 2026-12-29")]
    [InlineData(0, "since 2026-12-28")]
    [InlineData(-40, "since 2026-11-18")]
    public void It_warns_from_a_week_before_the_end_with_the_command(int days, string? expected)
    {
        string? warning = new RunnerSupport("api", "2.329.0", Now.AddDays(days)).Warning(Now);
        if (expected is null) { Assert.Null(warning); return; }
        Assert.Contains(expected, warning);
        Assert.Contains("'buildpane runner update api'", warning);
        Assert.Contains("2.329.0", warning);
    }

    [Fact]
    public void Only_paused_and_stopped_runners_are_warned_about()
    {
        foreach (RunnerStatus status in Enum.GetValues<RunnerStatus>())
        {
            var snapshot = Snapshot(Now) with { Runners = [State(status)] };
            Assert.Equal(status is RunnerStatus.Paused or RunnerStatus.Stopped, snapshot.SupportWarnings().Any());
        }
        // Nothing supervises, so there is no state.
        Assert.Single(Snapshot(Now).SupportWarnings());
        Assert.Empty(Snapshot(Now.AddDays(-8)).SupportWarnings());
    }

    [Fact]
    public async Task GitHub_is_asked_once_a_day_for_each_version_and_the_answer_is_kept()
    {
        RunnerProfile[] runners = [Install("a"), Install("b"), Install("missing", binary: false)];
        github.Answer = new(Now.AddDays(3));
        using (var reader = Reader())
        {
            IReadOnlyList<RunnerSupport> found = await reader.ReadAsync(runners, Token);
            Assert.Equal([new("a", Version, Now.AddDays(3)), new("b", Version, Now.AddDays(3))], found);
            Assert.Equal(["o/a " + Version], github.Asked);
        }
        using var next = Reader();
        time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(2, (await next.ReadAsync(runners, Token)).Count);
        Assert.Single(github.Asked);

        // An answer that cannot be refreshed stays, and is asked for again after an hour.
        time.Advance(TimeSpan.FromHours(1));
        github.Answer = null;
        Assert.Equal(Now.AddDays(3), (await next.ReadAsync(runners, Token))[0].EndsAt);
        Assert.Equal(["o/a " + Version, "o/a " + Version, "o/b " + Version], github.Asked);
        time.Advance(TimeSpan.FromHours(1));
        github.Answer = new(null);
        Assert.Empty(await next.ReadAsync(runners, Token));
    }

    [Fact]
    public async Task An_answer_that_arrived_before_time_ran_out_is_kept()
    {
        github.Answer = new(Now.AddDays(3));
        using var canceled = new CancellationTokenSource();
        RunnerProfile first = Install("a");
        // Another host has an answer of its own.
        RunnerProfile second = Install("b") with { GitHubUrl = "https://github.example.com" };
        github.Asking = target => { if (target == "o/b") { canceled.Cancel(); canceled.Token.ThrowIfCancellationRequested(); } };
        using (var reader = Reader())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync([first, second], canceled.Token));
        github.Asking = null;
        using var next = Reader();
        Assert.Single(await next.ReadAsync([first], Token));
        Assert.Equal(["o/a " + Version, "o/b " + Version], github.Asked);
    }

    [Fact]
    public async Task Without_an_answer_or_with_a_broken_cache_nothing_is_reported()
    {
        Directory.CreateDirectory(new AppPaths(root).StateDirectory);
        await File.WriteAllTextAsync(Path.Combine(new AppPaths(root).StateDirectory, "runner-support.json"), "{\"github.com/1\":null,", Token);
        using var reader = Reader();
        Assert.Empty(await reader.ReadAsync([Install("a")], Token));
        Assert.Single(github.Asked);
        await File.WriteAllTextAsync(Path.Combine(root, "runners", "b.dll"), "", Token);
        Directory.CreateDirectory(Path.Combine(root, "runners", "text", "bin"));
        await File.WriteAllTextAsync(Path.Combine(root, "runners", "text", "bin", "Runner.Listener.dll"), "not a library", Token);
        Assert.Null(RunnerSupportReader.InstalledVersion(Path.Combine(root, "runners", "text")));
    }

    [Theory]
    [InlineData(true, true, 2, DoctorSeverity.Warning, "buildpane runner update a")]
    [InlineData(false, false, 2, DoctorSeverity.Warning, "buildpane runner update a")]
    [InlineData(false, true, 2, DoctorSeverity.Passed, "No paused or stopped runners")]
    [InlineData(true, true, 30, DoctorSeverity.Passed, "until 2027-01-27")]
    [InlineData(true, true, null, DoctorSeverity.Passed, "gave no end date")]
    public async Task Doctor_checks_runners_that_do_not_run(bool paused, bool supervised, int? days, DoctorSeverity severity, string message)
    {
        github.Answer = days is null ? null : new(Now.AddDays(days.Value));
        using var reader = Reader();
        var check = new RunnerSupportChecks(new Config(new() { Runners = [Install("a") with { Paused = paused }] }), reader, new Lock(supervised), time);
        DoctorResult result = await check.CheckAsync(Token);
        Assert.Equal(severity, result.Severity);
        Assert.Contains(message, result.Message);
    }

    [Fact]
    public async Task The_supervisor_reports_paused_runners_to_dashboards()
    {
        github.Answer = new(Now.AddDays(1));
        RunnerProfile profile = Install("a");
        var fleet = new Fleet { State = State(RunnerStatus.Listening) };
        using var reader = Reader();
        await using var source = new LocalDashboardSource(fleet, DispatchProxy.Create<IHostMetricsProvider, DaemonConnectionTests.UnusedProxy>(),
            DispatchProxy.Create<IRunHistoryStore, DaemonConnectionTests.UnusedProxy>(), new Log(), new() { Runners = [profile] }, "1", time, support: reader);
        await source.StartAsync(Token);
        await UntilAsync(() => source.Current.Runners.Count == 1);
        Assert.Empty(github.Asked);
        fleet.State = State(RunnerStatus.Paused);
        await UntilAsync(() => source.Current.SupportWarnings().Any());
        Assert.Equal("a", Assert.Single(source.Current.RunnerSupport).RunnerId);
        fleet.State = State(RunnerStatus.Listening);
        await UntilAsync(() => source.Current.RunnerSupport.Count == 0);

        async Task UntilAsync(Func<bool> condition)
        {
            for (int i = 0; i < 300 && !condition(); i++)
            {
                time.Advance(TimeSpan.FromSeconds(10));
                await Task.Delay(20, Token);
            }
            Assert.True(condition());
        }
    }

    private RunnerSupportReader Reader() => new(github, new AppPaths(root), time);

    private RunnerProfile Install(string id, bool binary = true)
    {
        string directory = Path.Combine(root, "runners", id);
        Directory.CreateDirectory(Path.Combine(directory, "bin"));
        // Any library has a version.
        if (binary) File.Copy(typeof(RunnerSupportTests).Assembly.Location, Path.Combine(directory, "bin", "Runner.Listener.dll"));
        return new() { Id = id, Name = id, Scope = RunnerScope.Repository, Target = "o/" + id, InstallDirectory = directory };
    }

    private static DashboardSnapshot Snapshot(DateTimeOffset now) =>
        new() { CapturedAt = now, StartedAt = now, Version = "1", ProcessId = 1, RunnerSupport = [new("a", "2.329.0", Now)] };

    private static RunnerState State(RunnerStatus status) => new() { RunnerId = "a", Name = "a", Target = "o/a", Status = status, ChangedAt = Now };

    private sealed class GitHub : IGitHubClient
    {
        internal RunnerVersionSupport? Answer;
        internal Action<string>? Asking;
        internal ConcurrentQueue<string> Asked { get; } = [];
        public Task<RunnerVersionSupport?> GetRunnerVersionSupportAsync(RunnerScope scope, string target, string gitHubUrl, string version, CancellationToken cancellationToken = default)
        {
            Asked.Enqueue(target + " " + version);
            Asking?.Invoke(target);
            return Task.FromResult(Answer);
        }
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Config(BuildPaneConfig value) : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(value);
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> change, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Lock(bool held) : ISupervisorLock
    {
        public bool IsHeld() => held;
        public IDisposable? TryAcquire() => throw new NotSupportedException();
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => throw new NotSupportedException();
        public bool FollowsConfiguration() => throw new NotSupportedException();
    }

    private sealed class Log : ILogHub
    {
        public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null) { }
        public IAsyncEnumerable<LogEntry> SubscribeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Fleet : IRunnerFleet
    {
        internal volatile RunnerState State = null!;
        public IReadOnlyList<RunnerState> States => [State];
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
