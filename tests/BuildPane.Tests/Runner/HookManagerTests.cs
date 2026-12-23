using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Runner;

public sealed class HookManagerTests
{
    [Fact]
    public async Task Chained_hook_failure_does_not_fail_the_job_and_unix_scripts_have_lf()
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
            var processes = new ProcessRunner();
            ProcessResult result = OperatingSystem.IsWindows()
                ? await processes.RunAsync(new("pwsh", ["-NoProfile", "-File", script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)
                : await processes.RunAsync(new("sh", [script]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("BuildPane chained hook failed", result.StandardError + result.StandardOutput);
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(paths.EventsDirectory, profile.Id), "*.json"));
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

    private sealed class Policies : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new ProcessResult(0, "RemoteSigned", ""));
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
