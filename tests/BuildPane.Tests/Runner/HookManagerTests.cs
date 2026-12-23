using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Runner;

public sealed class HookManagerTests
{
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
