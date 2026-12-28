using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Runner;

public sealed class HookManagerTests
{
    [Fact]
    public async Task Chained_hook_failure_preserves_the_exit_code_and_unix_scripts_have_lf()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            string old = Path.Combine(root, OperatingSystem.IsWindows() ? "old's.ps1" : "old's.sh");
            File.WriteAllText(old, OperatingSystem.IsWindows() ? "exit 7\n" : "#!/bin/sh\nexit 7\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(old, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".env"), "ACTIONS_RUNNER_HOOK_JOB_STARTED=" + old + "\n");
            var manager = new HookManager(paths, new Policies());
            await manager.InstallAsync(profile, TestContext.Current.CancellationToken);
            string script = Path.Combine(paths.HooksDirectory, profile.Id, OperatingSystem.IsWindows() ? "job-started.ps1" : "job-started.sh");
            string content = File.ReadAllText(script);
            if (!OperatingSystem.IsWindows()) Assert.DoesNotContain("\r", content);
            ProcessResult result = await Execute(script);
            Assert.Equal(OperatingSystem.IsWindows() ? 1 : 7, result.ExitCode);
            Assert.Contains("BuildPane chained hook failed", result.StandardError + result.StandardOutput);
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(paths.EventsDirectory, profile.Id), "*.json"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("pass", false, 0)]
    [InlineData("fail", false, 7)]
    [InlineData("fail", true, 0)]
    [InlineData("missing", false, 127)]
    [InlineData("missing", true, 127)]
    [InlineData("no-hook", false, 0)]
    [InlineData("throw", false, 1)]
    [InlineData("throw", true, 0)]
    public async Task Generated_scripts_preserve_policy_and_fail_open_for_telemetry(string scenario, bool ignore, int expected)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = root };
            string original = Path.Combine(root, OperatingSystem.IsWindows() ? "original.ps1" : "original.sh");
            string script = Path.Combine(root, OperatingSystem.IsWindows() ? "generated.ps1" : "generated.sh");
            string queue = Path.Combine(root, "not-a-directory");
            File.WriteAllText(queue, "block telemetry");
            if (scenario != "missing" && scenario != "no-hook")
            {
                string contents = OperatingSystem.IsWindows()
                    ? scenario switch { "pass" => "Write-Output 'PASS'", "throw" => "throw 'policy failure'", _ => "exit 7" }
                    : scenario switch { "pass" => "#!/bin/sh\nprintf 'PASS\\n'", "throw" => "#!/bin/sh\nexit 1", _ => "#!/bin/sh\nexit 7" };
                File.WriteAllText(original, contents);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(original, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.WriteAllText(script, HookScripts.Script(profile, queue, HookEventKind.JobStarted, scenario == "no-hook" ? null : original, ignore));
            ProcessResult result = await Execute(script);
            int actual = OperatingSystem.IsWindows() && scenario == "fail" && !ignore ? 1 : expected;
            Assert.True(actual == result.ExitCode, $"Expected {actual}; got {result.ExitCode}: {result.StandardOutput}\n{result.StandardError}");
            if (scenario == "pass") Assert.Contains("PASS", result.StandardOutput);
            if (scenario == "missing") Assert.Contains("BuildPane chained hook is missing", result.StandardOutput + result.StandardError);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("false\nprintf 'allowed\\n'", 1)]
    [InlineData("[[ 1 == 1 ]]\nprintf 'bash\\n'", 0)]
    public async Task Shell_hooks_match_runner_bash_semantics_even_without_executable_bit(string contents, int expected)
    {
        if (OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path.Combine(root, "policy's"));
        try
        {
            var profile = Profile(root);
            string original = Path.Combine(root, "policy's", "old.sh");
            File.WriteAllText(original, contents);
            File.SetUnixFileMode(original, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string wrapper = Path.Combine(root, "wrapper.sh");
            File.WriteAllText(wrapper, HookScripts.Script(profile, Path.Combine(root, "queue"), HookEventKind.JobStarted, original));
            ProcessResult direct = await Execute(original);
            ProcessResult chained = await Execute(wrapper);
            Assert.Equal(expected, direct.ExitCode);
            Assert.Equal(direct.ExitCode, chained.ExitCode);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("cmd /c exit 1\nWrite-Host ok", 0)]
    [InlineData("cmd /c exit 3", 0)]
    [InlineData("Get-Item (Join-Path $env:TEMP 'buildpane-missing-hook-test-item')\nWrite-Host ok", 0)]
    [InlineData("Write-Error bad", 0)]
    [InlineData("exit 7", 1)]
    [InlineData("throw 'bad'", 1)]
    [InlineData("exit -1", 1)]
    [InlineData("cmd /c exit 1\nexit 0", 0)]
    public async Task PowerShell_hooks_match_direct_runner_command_and_quote_apostrophes(string contents, int expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path.Combine(root, "policy's"));
        try
        {
            var profile = Profile(root);
            string original = Path.Combine(root, "policy's", "old.ps1");
            File.WriteAllText(original, contents);
            string wrapper = Path.Combine(root, "wrapper.ps1");
            File.WriteAllText(wrapper, HookScripts.Script(profile, Path.Combine(root, "queue"), HookEventKind.JobStarted, original));
            foreach (string shell in new[] { "pwsh", "powershell.exe" })
            {
                ProcessResult direct = await Execute(original, shell);
                ProcessResult chained = await Execute(wrapper, shell);
                Assert.Equal(expected, direct.ExitCode);
                Assert.Equal(direct.ExitCode, chained.ExitCode);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task JavaScript_hook_uses_the_bundled_node_and_preserves_its_exit()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path.Combine(root, "policy's"));
        try
        {
            var profile = Profile(root);
            string bundled = Path.Combine(root, "externals", "node24", "bin", OperatingSystem.IsWindows() ? "node.exe" : "node");
            Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
            string systemNode = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(path => Path.Combine(path, OperatingSystem.IsWindows() ? "node.exe" : "node")).First(File.Exists);
            // A copied Homebrew node can't find the libraries next to the original.
            if (OperatingSystem.IsWindows()) File.Copy(systemNode, bundled);
            else File.WriteAllText(bundled, $"#!/bin/sh\nexec '{systemNode}' \"$@\"\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(bundled, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string original = Path.Combine(root, "policy's", "old.js");
            File.WriteAllText(original, "process.exit(9)");
            string wrapper = Path.Combine(root, OperatingSystem.IsWindows() ? "wrapper.ps1" : "wrapper.sh");
            File.WriteAllText(wrapper, HookScripts.Script(profile, Path.Combine(root, "queue"), HookEventKind.JobStarted, original));
            ProcessResult direct = await new ProcessRunner().RunAsync(new(bundled, [original]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            ProcessResult chained = await Execute(wrapper);
            Assert.Equal(9, direct.ExitCode);
            Assert.Equal(direct.ExitCode, chained.ExitCode);
        }
        finally
        {
            // Windows can hold on to an executable for a moment after its process has exited.
            for (int attempt = 1; Directory.Exists(root); attempt++)
            {
                try { Directory.Delete(root, true); }
                catch (Exception error) when (attempt < 50 && (error is IOException or UnauthorizedAccessException)) { await Task.Delay(100, CancellationToken.None); }
            }
        }
    }

    [Fact]
    public async Task Refreshes_exact_legacy_scripts_and_preserves_external_edits_and_originals()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var manager = new HookManager(paths, new Policies(), config);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            string original = Path.Combine(root, "original");
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".env"), "ACTIONS_RUNNER_HOOK_JOB_STARTED=" + original + "\nACTIONS_RUNNER_HOOK_JOB_COMPLETED=" + original + "\nOTHER=keep\n");
            Assert.Equal(HookInstallState.Installed, (await manager.InstallAsync(profile, TestContext.Current.CancellationToken)).State);
            string directory = Path.Combine(paths.HooksDirectory, profile.Id);
            string start = Path.Combine(directory, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
            string end = Path.Combine(directory, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
            string queue = Path.Combine(paths.EventsDirectory, profile.Id);
            string legacy = HookScripts.Script(profile, queue, HookEventKind.JobStarted, original, legacy: true);
            File.WriteAllText(start, legacy);
            File.WriteAllText(end, HookScripts.Script(profile, queue, HookEventKind.JobCompleted, original, legacy: true));
            Assert.Equal(HookInstallState.Outdated, (await manager.GetStatusAsync(profile, TestContext.Current.CancellationToken)).State);
            Assert.Equal(HookInstallState.Installed, (await manager.RefreshAsync(profile, TestContext.Current.CancellationToken)).State);
            Assert.NotEqual(legacy, File.ReadAllText(start));
            File.WriteAllText(start, HookScripts.Script(profile, queue, HookEventKind.JobStarted, original, previous: true));
            Assert.Equal(HookInstallState.Outdated, (await manager.GetStatusAsync(profile, TestContext.Current.CancellationToken)).State);
            Assert.Equal(HookInstallState.Installed, (await manager.RefreshAsync(profile, TestContext.Current.CancellationToken)).State);
            Assert.Equal(start, RunnerEnvFile.Get(RunnerEnvFile.Read(profile.InstallDirectory), RunnerEnvFile.Started));
            await config.UpdateAsync(value => value with { Hooks = new() { IgnoreChainedHookExitCode = true } }, TestContext.Current.CancellationToken);
            Assert.Equal(HookInstallState.Outdated, (await manager.GetStatusAsync(profile, TestContext.Current.CancellationToken)).State);
            File.AppendAllText(end, "\n# external edit\n");
            await manager.RefreshAsync(profile, TestContext.Current.CancellationToken);
            Assert.Contains("job continues", File.ReadAllText(start));
            Assert.Contains("# external edit", File.ReadAllText(end));
            Assert.Equal(HookInstallState.Damaged, (await manager.GetStatusAsync(profile, TestContext.Current.CancellationToken)).State);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".env"), "ACTIONS_RUNNER_HOOK_JOB_STARTED=/external\nACTIONS_RUNNER_HOOK_JOB_COMPLETED=" + end + "\nOTHER=keep\n");
            await manager.RefreshAsync(profile, TestContext.Current.CancellationToken);
            Assert.Contains("/external", File.ReadAllText(Path.Combine(profile.InstallDirectory, ".env")));
            Assert.Contains("# external edit", File.ReadAllText(end));
            await manager.UninstallAsync(profile, TestContext.Current.CancellationToken);
            string[] restored = RunnerEnvFile.Read(profile.InstallDirectory);
            Assert.Equal("/external", RunnerEnvFile.Get(restored, RunnerEnvFile.Started));
            Assert.Equal(original, RunnerEnvFile.Get(restored, RunnerEnvFile.Completed));
            Assert.Equal("keep", restored.Single(line => line == "OTHER=keep").Split('=')[1]);
            Assert.True(File.Exists(end));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Installs_idempotently_and_restores_existing_hooks()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".env"), "ACTIONS_RUNNER_HOOK_JOB_STARTED=/old/start\nOTHER=keep\n");
            var manager = new HookManager(paths, new Policies());
            HookStatus status = await manager.InstallAsync(profile, TestContext.Current.CancellationToken);
            Assert.Equal(HookInstallState.Installed, status.State);
            Assert.True(status.ChainsExistingHooks);
            Assert.Equal(HookInstallState.Installed, (await manager.InstallAsync(profile, TestContext.Current.CancellationToken)).State);
            await manager.UninstallAsync(profile, TestContext.Current.CancellationToken);
            Assert.Contains("ACTIONS_RUNNER_HOOK_JOB_STARTED=/old/start", File.ReadAllText(Path.Combine(profile.InstallDirectory, ".env")));
            Assert.Contains("OTHER=keep", File.ReadAllText(Path.Combine(profile.InstallDirectory, ".env")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Fleet_reports_refresh_failure_and_starts_every_runner()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var first = new RunnerProfile { Id = "first", Name = "First", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "first") };
            var second = first with { Id = "second", Name = "Second", InstallDirectory = Path.Combine(root, "second") };
            await config.UpdateAsync(value => value with { Runners = [first, second] }, TestContext.Current.CancellationToken);
            var processes = new RecordingProcesses();
            var services = RunnerSupervisorTests.Services(paths) with { Processes = processes };
            var hooks = new FailingRefresh();
            await using var fleet = new BuildPane.Runner.Supervision.RunnerFleet(config, services, hooks);
            await fleet.StartAsync(TestContext.Current.CancellationToken);
            await processes.Both.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(["first", "second"], hooks.Attempts);
            Assert.Equal(new[] { first.InstallDirectory, second.InstallDirectory }.Order(), processes.Started.Order());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await foreach (LogEntry entry in services.Log.SubscribeAsync(timeout.Token))
                if (entry.RunnerId == "first" && entry.Text.Contains("Could not refresh job hooks", StringComparison.Ordinal))
                { Assert.Contains("refreshed before listener", entry.Text); break; }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Fleet_propagates_refresh_cancellation()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = Profile(Path.Combine(root, "runner"));
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var processes = new RecordingProcesses();
            var services = RunnerSupervisorTests.Services(paths) with { Processes = processes };
            await using var fleet = new BuildPane.Runner.Supervision.RunnerFleet(config, services, new CanceledRefresh());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fleet.StartAsync(TestContext.Current.CancellationToken));
            Assert.Empty(processes.Started);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Env_retries_a_really_held_windows_file_and_cleans_temporary_files_on_permanent_failure()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string env = Path.Combine(root, ".env");
            File.WriteAllText(env, "original");
            using (var held = new FileStream(env, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Task writing = RunnerEnvFile.WriteAsync(root, ["updated"], TestContext.Current.CancellationToken);
                await Task.Delay(150, TestContext.Current.CancellationToken);
                Assert.False(writing.IsCompleted);
                held.Dispose();
                await writing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
            Assert.Equal(["updated"], File.ReadAllLines(env));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            using (var held = new FileStream(env, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAnyAsync<Exception>(() => RunnerEnvFile.WriteAsync(root, ["denied"], TestContext.Current.CancellationToken));
            }
            Assert.Equal(["updated"], File.ReadAllLines(env));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Policies : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new ProcessResult(0, "RemoteSigned", ""));
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class FailingRefresh : IHookManager
    {
        internal List<string> Attempts { get; } = [];
        public Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> RefreshAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
        { Attempts.Add(profile.Id); return profile.Id == "first" ? throw new InvalidOperationException("refreshed before listener") : Task.FromResult(new HookStatus(HookInstallState.Installed)); }
        public Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingProcesses : IProcessRunner
    {
        internal List<string> Started { get; } = [];
        internal TaskCompletionSource Both { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec)
        { lock (Started) { Started.Add(spec.WorkingDirectory!); if (Started.Count == 2) Both.TrySetResult(); } throw new InvalidOperationException("listener launched"); }
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class CanceledRefresh : IHookManager
    {
        public Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> RefreshAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new OperationCanceledException(cancellationToken);
        public Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static RunnerProfile Profile(string root) => new() { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = root };

    private static async Task<ProcessResult> Execute(string script, string? shell = null)
    {
        var processes = new ProcessRunner();
        if (OperatingSystem.IsWindows())
        {
            string command = ". '" + script.Replace("'", "''", StringComparison.Ordinal) + "'";
            if (shell is not null) return await processes.RunAsync(new(shell, ["-NoProfile", "-command", command]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            try { return await processes.RunAsync(new("pwsh", ["-NoProfile", "-command", command]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
            catch (System.ComponentModel.Win32Exception) { return await processes.RunAsync(new("powershell.exe", ["-NoProfile", "-command", command]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
        }
        try { return await processes.RunAsync(new("bash", ["-e", script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
        catch (System.ComponentModel.Win32Exception) { return await processes.RunAsync(new("sh", ["-e", script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
    }
}
