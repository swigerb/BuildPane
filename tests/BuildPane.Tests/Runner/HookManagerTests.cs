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
            string old = Path.Combine(root, OperatingSystem.IsWindows() ? "old.ps1" : "old.sh");
            File.WriteAllText(old, OperatingSystem.IsWindows() ? "exit 7\n" : "#!/bin/sh\nexit 7\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(old, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".env"), "ACTIONS_RUNNER_HOOK_JOB_STARTED=" + old + "\n");
            var manager = new HookManager(paths, new Policies());
            await manager.InstallAsync(profile, TestContext.Current.CancellationToken);
            string script = Path.Combine(paths.HooksDirectory, profile.Id, OperatingSystem.IsWindows() ? "job-started.ps1" : "job-started.sh");
            string content = File.ReadAllText(script);
            if (!OperatingSystem.IsWindows()) Assert.DoesNotContain("\r", content);
            ProcessResult result = await Execute(script);
            Assert.Equal(7, result.ExitCode);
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
            Assert.True(expected == result.ExitCode, $"Expected {expected}; got {result.ExitCode}: {result.StandardOutput}\n{result.StandardError}");
            if (scenario == "pass") Assert.Contains("PASS", result.StandardOutput);
            if (scenario == "missing") Assert.Contains("BuildPane chained hook is missing", result.StandardOutput + result.StandardError);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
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
    public async Task Fleet_refreshes_hooks_before_starting_supervision()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            await using var fleet = new BuildPane.Runner.Supervision.RunnerFleet(config, RunnerSupervisorTests.Services(paths), new FailingRefresh());
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => fleet.StartAsync(TestContext.Current.CancellationToken));
            Assert.Equal("refreshed before listener", error.Message);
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
        public Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> RefreshAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new InvalidOperationException("refreshed before listener");
        public Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static async Task<ProcessResult> Execute(string script)
    {
        var processes = new ProcessRunner();
        if (OperatingSystem.IsWindows())
        {
            try { return await processes.RunAsync(new("pwsh", ["-NoProfile", "-File", script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
            catch (System.ComponentModel.Win32Exception) { return await processes.RunAsync(new("powershell.exe", ["-NoProfile", "-File", script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
        }
        try { return await processes.RunAsync(new("bash", [script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
        catch (System.ComponentModel.Win32Exception) { return await processes.RunAsync(new("sh", [script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); }
    }
}
