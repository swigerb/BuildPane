using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Diagnostics;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Processes;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Integration;

public sealed class SupervisedJobTests
{
    private static readonly ConcurrentDictionary<int, (Task<string> Output, Task<string> Error, ConcurrentQueue<string> Lines)> Captured = new();
    [Fact]
    public async Task Real_listener_and_hook_feed_supervision_history_and_minutes()
    {
        using var temp = new TempHome();
        var paths = new AppPaths(temp.Root);
        var profile = Profile(paths);
        Directory.CreateDirectory(profile.InstallDirectory);
        string old = Path.Combine(temp.Root, OperatingSystem.IsWindows() ? "old.ps1" : "old.sh");
        File.WriteAllText(old, OperatingSystem.IsWindows() ? "exit 7\n" : "#!/bin/sh\nexit 7\n");
        File.WriteAllText(Path.Combine(profile.InstallDirectory, ".env"), "ACTIONS_RUNNER_HOOK_JOB_STARTED=" + old + "\n");
        var processes = new ProcessRunner();
        var hooks = new HookManager(paths, new HookProcesses(processes));
        Assert.Equal(HookInstallState.Installed, (await hooks.InstallAsync(profile, TestContext.Current.CancellationToken)).State);
        string hook = Path.Combine(paths.HooksDirectory, profile.Id, OperatingSystem.IsWindows() ? "job-started.ps1" : "job-started.sh");
        var environment = new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = "octo/integration", ["GITHUB_WORKFLOW"] = "CI", ["GITHUB_JOB"] = "build",
            ["GITHUB_RUN_ID"] = "123", ["GITHUB_RUN_NUMBER"] = "45", ["GITHUB_REF_NAME"] = "feature/integration",
            ["GITHUB_SHA"] = "abcdef12345678", ["GITHUB_ACTOR"] = "octocat",
        };
        var hookResult = OperatingSystem.IsWindows()
            ? await processes.RunAsync(new("pwsh", ["-command", ". '" + hook.Replace("'", "''", StringComparison.Ordinal) + "'"]) { Environment = environment }, TimeSpan.FromSeconds(40), TestContext.Current.CancellationToken)
            : await processes.RunAsync(new("bash", ["-e", hook]) { Environment = environment }, TimeSpan.FromSeconds(40), TestContext.Current.CancellationToken);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 7, hookResult.ExitCode);
        Assert.Contains("BuildPane chained hook failed", hookResult.StandardOutput + hookResult.StandardError);
        Assert.Single(Directory.GetFiles(Path.Combine(paths.EventsDirectory, profile.Id), "*.json"));

        string finish = Path.Combine(temp.Root, "finish");
        var listener = new FakeProcesses(["--scenario", "success", "--finish-file", finish]);
        using var history = new SqliteRunHistoryStore(paths);
        await using (var supervisor = new RunnerSupervisor(profile, new(), Services(paths, history) with { Processes = listener }))
        {
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy && supervisor.State.CurrentJob?.Repository == "octo/integration");
            Assert.Equal("CI", supervisor.State.CurrentJob!.Workflow);
            Assert.Equal("feature/integration", supervisor.State.CurrentJob.Branch);
            File.WriteAllText(finish, "");
            await UntilAsync(async () => (await history.QueryAsync(new(), TestContext.Current.CancellationToken)).Count == 1);
            JobExecution job = Assert.Single(await history.QueryAsync(new(), TestContext.Current.CancellationToken));
            Assert.Equal("build", job.JobName);
            Assert.Equal(JobResult.Succeeded, job.Result);
            Assert.NotNull(job.CompletedAt);
            Assert.True(job.Saved!.BillableMinutes >= 1);
            Assert.True(job.Saved.LinuxEquivalentMinutes > 0);
            var summary = await history.SummarizeAsync(new(), TestContext.Current.CancellationToken);
            Assert.Equal(1, summary.Succeeded);
            Assert.Equal(job.Saved.LinuxEquivalentMinutes, summary.LinuxEquivalentMinutesSaved);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Ephemeral_real_listener_recycles_and_registers_again_without_github()
    {
        using var temp = new TempHome();
        var paths = new AppPaths(temp.Root);
        var profile = Profile(paths) with { Ephemeral = true };
        Directory.CreateDirectory(profile.InstallDirectory);
        var registrar = new Registrar();
        var github = new GitHub();
        var listener = new FakeProcesses(["--scenario", "ephemeral"], ["--scenario", "idle"]);
        using var history = new SqliteRunHistoryStore(paths);
        var services = Services(paths, history) with { Processes = listener, Registrar = registrar, GitHub = github };
        await using (var supervisor = new RunnerSupervisor(profile, new(), services))
        {
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => listener.Count == 2 && supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, registrar.Calls);
            Assert.Equal(2, github.Calls);
            Assert.Equal(JobResult.Succeeded, Assert.Single(await history.QueryAsync(new(), TestContext.Current.CancellationToken)).Result);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Daemon_real_executable_status_and_watch_detach_leave_job_running()
    {
        using var temp = new TempHome();
        var paths = new AppPaths(temp.Root);
        paths.EnsureCreated();
        var profile = Profile(paths);
        InstallFakeListener(profile);
        await new JsonConfigStore(paths).UpdateAsync(_ => new() { Runners = [profile] }, TestContext.Current.CancellationToken);
        string finish = Path.Combine(temp.Root, "finish");
        string start = Path.Combine(temp.Root, "start");
        var environment = new Dictionary<string, string?> { ["BUILDPANE_HOME"] = temp.Root, ["FAKE_LISTENER_SCENARIO"] = "success", ["FAKE_LISTENER_START_FILE"] = start, ["FAKE_LISTENER_FINISH_FILE"] = finish, ["FAKE_LISTENER_STATE"] = Path.Combine(temp.Root, "fake-state"),
            [TestRunnerLocks.EnvironmentVariable] = TestRunnerLocks.DirectoryFor(temp.Root) };
        using var daemon = StartCli(["daemon"], environment, true);
        Process? watcher = null;
        string lastStatus = "status has not run";
        async Task<string?> StatusAsync()
        {
            var status = await CliAsync(["status", "--json"], environment);
            lastStatus = $"exit {status.ExitCode}; stdout: {status.StandardOutput}; stderr: {status.StandardError}";
            if (status.ExitCode != 0) return null;
            using var json = JsonDocument.Parse(status.StandardOutput);
            if (!json.RootElement.GetProperty("daemonRunning").GetBoolean()) return null;
            return json.RootElement.GetProperty("snapshot").GetProperty("runners")[0].GetProperty("status").GetString();
        }
        try
        {
            await UntilAsync(async () => await StatusAsync() == "Listening", () => lastStatus);
            Assert.False(daemon.HasExited);
            Assert.True(File.Exists(TestRunnerLocks.PathFor(temp.Root, profile.InstallDirectory)));
            watcher = StartCli(["watch", "--no-tui"], environment, true);
            await UntilAsync(async () =>
            {
                if (watcher.HasExited)
                {
                    var error = await Captured[watcher.Id].Error.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    throw new InvalidOperationException($"Watcher exited early with {watcher.ExitCode}: {error}");
                }
                return Captured[watcher.Id].Lines.Any(line => line.Contains("Listening for Jobs", StringComparison.Ordinal));
            }, () => lastStatus + "\nwatcher: " + string.Join("\n", Captured[watcher.Id].Lines));
            File.WriteAllText(start, "");
            await UntilAsync(async () =>
            {
                if (watcher.HasExited)
                {
                    var error = await Captured[watcher.Id].Error.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    throw new InvalidOperationException($"Watcher exited early with {watcher.ExitCode}: {error}");
                }
                return Captured[watcher.Id].Lines.Any(line => line.Contains("Running job: build", StringComparison.Ordinal));
            }, () => lastStatus + "\nwatcher: " + string.Join("\n", Captured[watcher.Id].Lines));
            await UntilAsync(async () => await StatusAsync() == "Busy", () => lastStatus);
            watcher.Kill(true);
            await watcher.WaitForExitAsync(TestContext.Current.CancellationToken);
            var afterDetach = await CliAsync(["status", "--json"], environment);
            Assert.Equal(0, afterDetach.ExitCode);
            using (var json = JsonDocument.Parse(afterDetach.StandardOutput))
            {
                Assert.True(json.RootElement.GetProperty("daemonRunning").GetBoolean());
                Assert.Equal("Busy", json.RootElement.GetProperty("snapshot").GetProperty("runners")[0].GetProperty("status").GetString());
            }
            File.WriteAllText(finish, "");
            await UntilAsync(async () =>
            {
                var result = await CliAsync(["history", "--json"], environment);
                if (result.ExitCode != 0) return false;
                using var json = JsonDocument.Parse(result.StandardOutput);
                return json.RootElement.GetArrayLength() == 1;
            }, () => lastStatus);
            Assert.False(daemon.HasExited);
            var stop = await CliAsync(["stop", "--force"], environment);
            Assert.Equal(0, stop.ExitCode);
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, daemon.ExitCode);
        }
        catch (Exception exception)
        {
            if (watcher is not null && !watcher.HasExited) watcher.Kill(true);
            if (!daemon.HasExited) daemon.Kill(true);
            if (watcher is not null) await watcher.WaitForExitAsync(TestContext.Current.CancellationToken);
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
            var output = await Captured[daemon.Id].Output;
            var error = await Captured[daemon.Id].Error;
            string watcherOutput = watcher is null ? "" : await Captured[watcher.Id].Output;
            string watcherError = watcher is null ? "" : await Captured[watcher.Id].Error;
            throw new InvalidOperationException($"daemon: {output}\n{error}\nwatcher: {watcherOutput}\n{watcherError}", exception);
        }
        finally
        {
            if (watcher is not null)
            {
                if (!watcher.HasExited) watcher.Kill(true);
                await watcher.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
            if (!daemon.HasExited) daemon.Kill(true);
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
            string state = Path.Combine(temp.Root, "fake-state", "listening");
            if (File.Exists(state) && int.TryParse(File.ReadAllText(state), out int pid))
            {
                try { using var child = Process.GetProcessById(pid); if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
                catch (ArgumentException) { }
            }
            watcher?.Dispose();
        }
    }

    private static RunnerProfile Profile(AppPaths paths) => new()
    {
        Id = "integration", Name = "integration", Scope = RunnerScope.Repository, Target = "octo/integration",
        InstallDirectory = Path.Combine(paths.RunnersDirectory, "integration"),
    };

    private static SupervisorServices Services(AppPaths paths, IRunHistoryStore history)
    {
        var redactor = new SecretRedactor();
        return new(new ProcessRunner(), new DiagnosticsParser(), new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System),
            new HookEventReader(paths, TimeProvider.System), new Registrar(), new GitHub(), history, new MinutesEstimator(),
            new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths, Path.Combine(paths.StateDirectory, "locks")), paths, TimeProvider.System);
    }

    private static void InstallFakeListener(RunnerProfile profile)
    {
        string bin = Path.Combine(profile.InstallDirectory, "bin");
        Directory.CreateDirectory(bin);
        string fake = OperatingSystem.IsWindows() ? "BuildPane.FakeListener.exe" : "BuildPane.FakeListener";
        string listener = OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener";
        File.Copy(Path.Combine(AppContext.BaseDirectory, fake), Path.Combine(bin, listener));
        foreach (string suffix in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener" + suffix), Path.Combine(bin, "BuildPane.FakeListener" + suffix));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(bin, listener), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static Process StartCli(string[] args, Dictionary<string, string?> environment, bool drain = false)
    {
        var start = new ProcessStartInfo(Dotnet()) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "buildpane.runtimeconfig.json"));
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "buildpane.dll"));
        foreach (string arg in args) start.ArgumentList.Add(arg);
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        var process = Process.Start(start)!;
        if (drain)
        {
            var lines = new ConcurrentQueue<string>();
            Captured[process.Id] = (ReadLinesAsync(process.StandardOutput, lines), process.StandardError.ReadToEndAsync(), lines);
        }
        return process;
    }

    private static async Task<string> ReadLinesAsync(StreamReader reader, ConcurrentQueue<string> lines)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync() is string line)
        {
            output.AppendLine(line);
            lines.Enqueue(line);
        }
        return output.ToString();
    }

    private static async Task<ProcessResult> CliAsync(string[] args, Dictionary<string, string?> environment)
    {
        using var process = StartCli(args, environment);
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return new(process.ExitCode, await output, await error);
    }

    private static string Dotnet() => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    private static async Task UntilAsync(Func<bool> condition, Func<string>? diagnostic = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { while (!condition()) await Task.Delay(50, timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        { throw new TimeoutException(diagnostic?.Invoke() ?? "Condition was not met within 60 seconds."); }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, Func<string>? diagnostic = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { while (!await condition()) await Task.Delay(100, timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        { throw new TimeoutException(diagnostic?.Invoke() ?? "Condition was not met within 60 seconds."); }
    }

    private sealed class FakeProcesses(params string[][] scenarios) : IProcessRunner
    {
        private readonly ProcessRunner processes = new();
        public int Count { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => processes.RunAsync(spec, timeout, cancellationToken);
        public IManagedProcess Start(ProcessSpec spec)
        {
            string fake = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener.dll");
            string runtime = Path.Combine(AppContext.BaseDirectory, "BuildPane.Tests.runtimeconfig.json");
            string[] scenario = scenarios[Math.Min(Count++, scenarios.Length - 1)];
            return processes.Start(new(Dotnet(), ["exec", "--runtimeconfig", runtime, fake, "run", .. scenario]) { WorkingDirectory = spec.WorkingDirectory });
        }

        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class HookProcesses(ProcessRunner processes) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            spec.Arguments.Contains("Get-ExecutionPolicy") ? Task.FromResult(new ProcessResult(0, "RemoteSigned", "")) : processes.RunAsync(spec, timeout, cancellationToken);
        public IManagedProcess Start(ProcessSpec spec) => processes.Start(spec);
        public int StartDetached(ProcessSpec spec) => processes.StartDetached(spec);
    }

    private sealed class Registrar : IRunnerRegistrar
    {
        public int Calls { get; private set; }
        public bool IsRegistered(RunnerProfile profile) => false;
        public Task RegisterAsync(RunnerProfile profile, SecretValue registrationToken, bool replace, CancellationToken cancellationToken = default)
        { Calls++; return Task.CompletedTask; }
        public Task UnregisterAsync(RunnerProfile profile, SecretValue? removalToken, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class GitHub : IGitHubClient
    {
        public int Calls { get; private set; }
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string? githubUrl, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new SecretValue("test")); }
        public Task<RepositoryVisibility> GetVisibilityAsync(string target, string? githubUrl, CancellationToken cancellationToken = default) => Task.FromResult(RepositoryVisibility.Private);
    }

    private sealed class TempHome : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        public void Dispose()
        {
            TestRunnerLocks.Delete(Root, Path.Combine(Root, "runners", "integration"));
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
