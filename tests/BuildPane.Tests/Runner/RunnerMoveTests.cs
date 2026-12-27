using System.ComponentModel;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;
using BuildPane.Runner.Supervision;
using Microsoft.Win32.SafeHandles;

namespace BuildPane.Tests.Runner;

public sealed class RunnerMoveTests
{
    [Fact]
    public async Task Default_add_then_remove_deletes_owned_installation()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var manager = new RunnerManager(config, new Downloader(), new Registrar(), new GitHub(), new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await manager.AddAsync(new() { Name = "demo", Scope = RunnerScope.Repository, Target = "o/r" }, cancellationToken: TestContext.Current.CancellationToken);
            string install = Path.Combine(paths.RunnersDirectory, "demo");
            Assert.True(Directory.Exists(install));
            Assert.True(File.Exists(Path.Combine(paths.StateDirectory, "demo.owned")));
            await manager.RemoveAsync("demo", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(install));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Manager_rejects_whitespace_before_downloading()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var downloader = new Downloader();
            var manager = new RunnerManager(config, downloader, new Registrar(), new GitHub(), new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            var error = await Assert.ThrowsAsync<BuildPaneException>(() => manager.AddAsync(new() { Name = "demo", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "bad path") }, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("whitespace", error.Message);
            Assert.False(downloader.Downloaded);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Update_retries_a_brief_windows_directory_handle_without_losing_work()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), WorkDirectory = "work" };
            Directory.CreateDirectory(Path.Combine(profile.InstallDirectory, "work"));
            File.WriteAllText(Path.Combine(profile.InstallDirectory, "work", "keep"), "keep");
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var downloader = new Downloader { Hold = true };
            var manager = new RunnerManager(config, downloader, new Registrar(), new GitHub(), new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            try
            {
                string version = await manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal("2", version);
                Assert.True(downloader.Held);
                Assert.Equal("keep", File.ReadAllText(Path.Combine(profile.InstallDirectory, "work", "keep")));
                Assert.DoesNotContain(Directory.GetDirectories(root), path => path.Contains(".backup-", StringComparison.Ordinal) || path.Contains("r.", StringComparison.Ordinal));
            }
            finally { if (downloader.Release is not null) await downloader.Release; }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Downloader : IRunnerDownloader
    {
        public bool Hold { get; init; }
        public bool Held { get; private set; }
        public bool Downloaded { get; private set; }
        public Task? Release { get; private set; }
        public Task<RunnerRelease> GetLatestReleaseAsync(CancellationToken cancellationToken = default) => Task.FromResult(new RunnerRelease("2", "test", "runner.zip", new Uri("https://example.test/runner"), 1, ""));
        public Task<string> DownloadAsync(RunnerRelease release, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default) { Downloaded = true; return Task.FromResult("archive"); }
        public async Task ExtractAsync(string archivePath, string destinationDirectory, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(destinationDirectory);
            File.WriteAllText(Path.Combine(destinationDirectory, "new"), "new");
            if (Hold)
            {
                SafeFileHandle handle = OpenDirectory(destinationDirectory);
                Held = true;
                Release = Task.Run(async () => { await Task.Delay(250, cancellationToken); handle.Dispose(); }, cancellationToken);
            }
            await Task.CompletedTask;
        }
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        SafeFileHandle handle = CreateFileW(path, 1, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    private sealed class Registrar : IRunnerRegistrar
    {
        public bool IsRegistered(RunnerProfile profile) => true;
        public Task RegisterAsync(RunnerProfile profile, SecretValue registrationToken, bool replace, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnregisterAsync(RunnerProfile profile, SecretValue? removalToken, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class GitHub : IGitHubClient
    {
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(new SecretValue("test"));
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(RepositoryVisibility.Private);
    }

    private sealed class Hooks : IHookManager
    {
        public Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => Task.FromResult(new HookStatus(HookInstallState.Installed));
        public Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => Task.FromResult(new HookStatus(HookInstallState.Installed));
    }
}
