using System.Reflection;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Provisioning;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class RunnerManagerTests
{
    [Fact]
    public async Task Remove_and_update_with_real_lock_succeed_on_disk_for_paused_runner()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Paused = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, ".runner"), "registered");
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            paths.EnsureCreated();
            File.WriteAllText(Path.Combine(paths.StateDirectory, "r.owned"), profile.InstallDirectory);
            var downloader = new Downloader();
            var lockService = new SupervisorLock(paths, Path.Combine(root, "locks"));
            var other = new SupervisorLock(new AppPaths(Path.Combine(root, "other")), Path.Combine(root, "locks"));
            using (IDisposable? lease = lockService.TryAcquireRunner(profile))
            {
                Assert.NotNull(lease);
                Assert.Null(other.TryAcquireRunner(profile));
            }
            var hooks = new Hooks();
            var manager = new RunnerManager(config, downloader, new Registrar(), new GitHub(), hooks, lockService, paths);
            Assert.Equal("2.0.0", await manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken));
            Assert.True((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners[0].Paused);
            Assert.True(hooks.Refreshed);
            Assert.Equal("registered", File.ReadAllText(Path.Combine(profile.InstallDirectory, ".runner")));
            Assert.True(File.Exists(Path.Combine(profile.InstallDirectory, "new")));
            await manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(profile.InstallDirectory));
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Removal_does_not_wait_for_an_older_supervisor_that_never_lets_go()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            paths.EnsureCreated();
            var locks = new SupervisorLock(paths, Path.Combine(root, "locks"));
            using var home = new FileStream(Path.Combine(paths.StateDirectory, "supervisor.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using IDisposable? runner = locks.TryAcquireRunner(profile);
            var manager = new RunnerManager(config, new Downloader(), new Registrar(), new GitHub(), new Hooks(), locks, paths);
            var error = await Assert.ThrowsAsync<BuildPaneException>(() => manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("Restart BuildPane", error.Message);
            Assert.Null(Assert.Single((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners).Removing);
            Assert.True(Directory.Exists(profile.InstallDirectory));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_remote_removal_keeps_hooks_and_configuration(bool unregisterFails)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            paths.EnsureCreated();
            File.WriteAllText(Path.Combine(paths.StateDirectory, "r.owned"), profile.InstallDirectory);
            var hooks = new Hooks();
            var registrar = new Registrar { FailRemoval = unregisterFails };
            var github = new GitHub { RefuseRemoval = !unregisterFails };
            var manager = new RunnerManager(config, new Downloader(), registrar, github, hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await Assert.ThrowsAnyAsync<BuildPaneException>(() => manager.RemoveAsync("r", null, false, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(HookInstallState.Installed, (await hooks.GetStatusAsync(profile, TestContext.Current.CancellationToken)).State);
            Assert.Equal(unregisterFails, registrar.RemovalAttempted);
            Assert.Single((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
            Assert.True(Directory.Exists(profile.InstallDirectory));
            Assert.True(File.Exists(Path.Combine(paths.StateDirectory, "r.owned")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Successful_local_removal_uninstalls_hooks_only_after_unregistering()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var hooks = new Hooks();
            var registrar = new Registrar();
            registrar.OnRemoval = () => Assert.Equal(HookInstallState.Installed, hooks.State);
            hooks.OnUninstall = () => Assert.True(registrar.Removed);
            var manager = new RunnerManager(config, new Downloader(), registrar, new GitHub(), hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HookInstallState.NotInstalled, hooks.State);
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_update_keeps_credentials_and_work_and_restores_original_directory()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            string work = Path.Combine("work", "build");
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), WorkDirectory = work };
            Directory.CreateDirectory(Path.Combine(profile.InstallDirectory, work));
            foreach (string file in new[] { ".runner", ".credentials", ".credentials_rsaparams", ".env", ".path" })
                File.WriteAllText(Path.Combine(profile.InstallDirectory, file), file);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, work, "keep"), "work");
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var manager = new RunnerManager(config, new Downloader { FailWork = true }, new Registrar(), new GitHub(), new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await Assert.ThrowsAsync<IOException>(() => manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken));
            foreach (string file in new[] { ".runner", ".credentials", ".credentials_rsaparams", ".env", ".path" })
                Assert.Equal(file, File.ReadAllText(Path.Combine(profile.InstallDirectory, file)));
            Assert.Equal("work", File.ReadAllText(Path.Combine(profile.InstallDirectory, work, "keep")));
            Assert.DoesNotContain(Directory.GetDirectories(root), path => path.Contains(".backup-", StringComparison.Ordinal) || path.Contains(".temp-", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_hook_refresh_rolls_back_the_updated_runner()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, "original"), "keep");
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var manager = new RunnerManager(config, new Downloader(), new Registrar(), new GitHub(), new Hooks { FailRefresh = true }, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(profile.InstallDirectory, "original")));
            Assert.False(File.Exists(Path.Combine(profile.InstallDirectory, "new")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_hook_refresh_restores_work_out_of_the_installed_folder_before_rollback()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r",
                InstallDirectory = Path.Combine(root, "r"), WorkDirectory = Path.Combine("work", "build") };
            string work = Path.Combine(profile.InstallDirectory, profile.WorkDirectory);
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "keep"), "user work");
            File.WriteAllText(Path.Combine(profile.InstallDirectory, "original"), "old runner");
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var hooks = new Hooks
            {
                FailRefresh = true,
                OnRefresh = () => Assert.Equal("user work", File.ReadAllText(Path.Combine(work, "keep")))
            };
            var manager = new RunnerManager(config, new Downloader(), new Registrar(), new GitHub(), hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);

            var failure = await Assert.ThrowsAsync<BuildPaneException>(() => manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal("hook refresh failed", failure.Message);
            Assert.Equal("user work", File.ReadAllText(Path.Combine(work, "keep")));
            Assert.Equal("old runner", File.ReadAllText(Path.Combine(profile.InstallDirectory, "original")));
            Assert.False(File.Exists(Path.Combine(profile.InstallDirectory, "new")));
            Assert.DoesNotContain(Directory.GetDirectories(root), path => path.Contains(".backup-", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Update_creates_nested_work_parent_and_preserves_external_absolute_work()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), WorkDirectory = Path.Combine("work", "build") };
            Directory.CreateDirectory(Path.Combine(profile.InstallDirectory, "work", "build"));
            File.WriteAllText(Path.Combine(profile.InstallDirectory, "work", "build", "keep"), "work");
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var manager = new RunnerManager(config, new Downloader(), new Registrar(), new GitHub(), new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("work", File.ReadAllText(Path.Combine(profile.InstallDirectory, "work", "build", "keep")));
            string absolute = Path.Combine(profile.InstallDirectory, "absolute", "work");
            Directory.CreateDirectory(absolute);
            File.WriteAllText(Path.Combine(absolute, "keep"), "absolute");
            await config.UpdateAsync(value => value with { Runners = [profile with { WorkDirectory = absolute }] }, TestContext.Current.CancellationToken);
            await manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("absolute", File.ReadAllText(Path.Combine(absolute, "keep")));
            string external = Path.Combine(root, "external");
            Directory.CreateDirectory(external);
            File.WriteAllText(Path.Combine(external, "keep"), "external");
            await config.UpdateAsync(value => value with { Runners = [profile with { WorkDirectory = external }] }, TestContext.Current.CancellationToken);
            await manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("external", File.ReadAllText(Path.Combine(external, "keep")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Canceled_add_rolls_back_with_remote_removal_and_no_half_install()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var registrar = new Registrar();
            var github = new GitHub();
            var hooks = new Hooks { Cancel = true };
            var manager = new RunnerManager(config, new Downloader(), registrar, github, hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            var request = new AddRunnerRequest { Name = "R", Scope = RunnerScope.Repository, Target = "o/r" };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.AddAsync(request, cancellationToken: hooks.Cancellation.Token));
            Assert.True(registrar.Removed);
            Assert.True(github.RemovalRequested);
            Assert.False(Directory.Exists(Path.Combine(paths.RunnersDirectory, "r")));
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Canceled_add_reports_remote_registration_if_no_removal_token_is_available()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var registrar = new Registrar();
            var github = new GitHub { RefuseRemoval = true };
            var hooks = new Hooks { Cancel = true };
            var manager = new RunnerManager(config, new Downloader(), registrar, github, hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            var request = new AddRunnerRequest { Name = "R", Scope = RunnerScope.Repository, Target = "o/r" };
            OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.AddAsync(request, cancellationToken: hooks.Cancellation.Token));
            Assert.Contains("GitHub", error.Message);
            Assert.Contains("remove", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(registrar.Removed);
            Assert.False(Directory.Exists(Path.Combine(paths.RunnersDirectory, "r")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Removal_token_timeout_keeps_original_failure_and_rolls_back()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var registrar = new Registrar();
            var github = new GitHub { TimeoutRemoval = true };
            var manager = new RunnerManager(new JsonConfigStore(paths), new Downloader(), registrar, github, new Hooks { Fail = true },
                new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            var error = await Assert.ThrowsAsync<BuildPaneException>(() => manager.AddAsync(new() { Name = "R", Scope = RunnerScope.Repository, Target = "o/r" },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("hook failed", error.Message);
            Assert.Contains("Could not obtain a removal token", error.Message);
            Assert.IsType<BuildPaneException>(error.InnerException);
            Assert.True(github.RemovalRequested);
            Assert.True(registrar.Removed);
            Assert.False(Directory.Exists(Path.Combine(paths.RunnersDirectory, "r")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Remove_deletes_read_only_work_files()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var (manager, config, profile, _, registrar, github) = await RemovalAsync(root);
            string pack = Path.Combine(profile.InstallDirectory, "work", "pack.idx");
            Directory.CreateDirectory(Path.GetDirectoryName(pack)!);
            File.WriteAllText(pack, "pack");
            ReadOnly(pack);
            await manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(profile.InstallDirectory));
            Assert.True(registrar.Removed);
            Assert.False(github.RemovalRequested);
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Remove_unlinks_directory_links_without_touching_their_targets()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var (manager, _, profile, _, _, _) = await RemovalAsync(root);
            string external = Path.Combine(root, "external");
            Directory.CreateDirectory(external);
            string pack = Path.Combine(external, "pack.idx");
            File.WriteAllText(pack, "external");
            ReadOnly(pack);
            string link = Path.Combine(profile.InstallDirectory, "work", "linked");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            DirectoryLink(link, external);
            await manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(profile.InstallDirectory));
            Assert.Equal("external", File.ReadAllText(pack));
            Assert.NotEqual(FileAttributes.Normal, File.GetAttributes(pack) & FileAttributes.ReadOnly);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Failed_removal_deletion_can_be_retried_without_a_token()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        FileStream? locked = null;
        string? denied = null;
        try
        {
            var (manager, config, profile, paths, registrar, github) = await RemovalAsync(root);
            denied = Path.Combine(profile.InstallDirectory, "work");
            Directory.CreateDirectory(denied);
            string pack = Path.Combine(denied, "pack.idx");
            File.WriteAllText(pack, "pack");
            if (OperatingSystem.IsWindows()) locked = new FileStream(pack, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            else
            {
                File.SetUnixFileMode(denied, UnixFileMode.UserExecute);
                try { _ = Directory.EnumerateFiles(denied).ToArray(); Assert.Skip("Directory permission failures require a non-root Unix user."); }
                catch (UnauthorizedAccessException) { }
            }
            var failure = await Assert.ThrowsAsync<BuildPaneException>(() => manager.RemoveAsync("r", null, false, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains(profile.InstallDirectory, failure.Message);
            Assert.Contains("retry", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(paths.StateDirectory, "r.owned")));
            Assert.Single((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
            Assert.Equal(1, registrar.UnregisterCalls);
            Assert.True(github.RemovalRequested);
            locked?.Dispose();
            locked = null;
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(denied, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await manager.RemoveAsync("r", null, false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, registrar.UnregisterCalls);
            Assert.Equal(1, github.RemovalRequests);
            Assert.False(Directory.Exists(profile.InstallDirectory));
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
        }
        finally
        {
            locked?.Dispose();
            if (denied is not null && Directory.Exists(denied) && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(denied, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Cleanup(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_only_removal_works_when_runner_files_are_missing(bool registrationFileExists)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var (_, config, profile, paths, registrar, github) = await RemovalAsync(root);
            var hooks = new HookManager(paths, new Policies());
            Assert.Equal(HookInstallState.Installed, (await hooks.InstallAsync(profile, TestContext.Current.CancellationToken)).State);
            var manager = new RunnerManager(config, new Downloader(), registrar, github, hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            if (registrationFileExists) registrar.MissingExecutable = true;
            else Directory.Delete(profile.InstallDirectory, true);
            await manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(registrationFileExists ? 1 : 0, registrar.UnregisterCalls);
            Assert.False(github.RemovalRequested);
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
            Assert.False(File.Exists(Path.Combine(paths.StateDirectory, "r.hooks.json")));
            Assert.False(Directory.Exists(Path.Combine(paths.HooksDirectory, "r")));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Removal_reports_executable_failure_without_a_raw_native_message()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var (_, config, profile, paths, _, github) = await RemovalAsync(root);
            var registrar = new Registrar { FileRegistration = true, NativeFailure = 5 };
            var manager = new RunnerManager(config, new Downloader(), registrar, github, new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            var failure = await Assert.ThrowsAsync<BuildPaneException>(() => manager.RemoveAsync("r", null, false, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("configuration executable", failure.Message);
            Assert.Contains("--local-only", failure.Message);
            Assert.IsType<System.ComponentModel.Win32Exception>(failure.InnerException);
            Assert.Single((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken));
            registrar.NativeFailure = 2;
            await manager.RemoveAsync("r", null, true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Empty((await config.LoadAsync(TestContext.Current.CancellationToken)).Runners);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Update_keeps_original_failure_and_backup_when_rollback_cannot_delete_new_files()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("A held file prevents deletion on Windows.");
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        FileStream? locked = null;
        try
        {
            var (_, config, profile, paths, _, github) = await RemovalAsync(root);
            File.WriteAllText(Path.Combine(profile.InstallDirectory, "original"), "backup");
            var hooks = new Hooks { FailRefresh = true, OnRefresh = () => locked = new FileStream(Path.Combine(profile.InstallDirectory, "new"), FileMode.Open, FileAccess.ReadWrite, FileShare.None) };
            var manager = new RunnerManager(config, new Downloader(), new Registrar(), github, hooks, new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            var failure = await Assert.ThrowsAsync<BuildPaneException>(() => manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("hook refresh failed", failure.Message);
            Assert.Contains("Could not remove runner folder", failure.Message);
            Assert.IsType<BuildPaneException>(failure.InnerException);
            string backup = Assert.Single(Directory.GetDirectories(root, "*.backup-*"));
            Assert.Equal("backup", File.ReadAllText(Path.Combine(backup, "original")));
        }
        finally { locked?.Dispose(); Cleanup(root); }
    }

    [Fact]
    public async Task Update_and_add_rollback_remove_read_only_files()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var (manager, config, profile, paths, _, _) = await RemovalAsync(root);
            string old = Path.Combine(profile.InstallDirectory, "bin", "old");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            File.WriteAllText(old, "old");
            ReadOnly(old);
            await manager.UpdateAsync("r", cancellationToken: TestContext.Current.CancellationToken);
            Assert.DoesNotContain(Directory.GetDirectories(root), path => path.Contains(".backup-", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(profile.InstallDirectory, "new")));
            var rollback = new RunnerManager(config, new Downloader { ReadOnly = true }, new Registrar(), new GitHub(), new Hooks { Fail = true },
                new SupervisorLock(paths, Path.Combine(root, "locks")), paths);
            await Assert.ThrowsAsync<BuildPaneException>(() => rollback.AddAsync(new() { Name = "new", Scope = RunnerScope.Repository, Target = "o/r" },
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(Path.Combine(paths.RunnersDirectory, "new")));
        }
        finally { Cleanup(root); }
    }

    private static async Task<(RunnerManager Manager, JsonConfigStore Config, RunnerProfile Profile, AppPaths Paths, Registrar Registrar, GitHub GitHub)> RemovalAsync(string root)
    {
        var paths = new AppPaths(root);
        var config = new JsonConfigStore(paths);
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
        Directory.CreateDirectory(profile.InstallDirectory);
        File.WriteAllText(Path.Combine(profile.InstallDirectory, ".runner"), "registered");
        await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
        paths.EnsureCreated();
        File.WriteAllText(Path.Combine(paths.StateDirectory, "r.owned"), profile.InstallDirectory);
        var registrar = new Registrar { FileRegistration = true };
        var github = new GitHub();
        return (new RunnerManager(config, new Downloader(), registrar, github, new Hooks(), new SupervisorLock(paths, Path.Combine(root, "locks")), paths), config, profile, paths, registrar, github);
    }

    private static void ReadOnly(string file)
    {
        if (OperatingSystem.IsWindows()) File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        else File.SetUnixFileMode(file, UnixFileMode.UserRead);
    }

    private static void DirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
        })!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd());
    }

    private static void Cleanup(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (OperatingSystem.IsWindows() && (entry.Attributes & FileAttributes.Directory) != 0) Directory.Delete(entry.FullName);
                else File.Delete(entry.FullName);
            }
            else if ((entry.Attributes & FileAttributes.Directory) != 0)
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(entry.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Cleanup(entry.FullName);
            }
            else if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(entry.FullName, entry.Attributes & ~FileAttributes.ReadOnly);
                File.Delete(entry.FullName);
            }
            else File.Delete(entry.FullName);
        }
        Directory.Delete(path);
    }

    internal sealed class Policies : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new ProcessResult(0, "RemoteSigned", ""));
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    internal sealed class Downloader : IRunnerDownloader
    {
        public bool FailWork { get; init; }
        public bool ReadOnly { get; init; }
        public Task<RunnerRelease> GetLatestReleaseAsync(CancellationToken cancellationToken = default) => Task.FromResult(new RunnerRelease("2.0.0", "test", "runner.zip", new Uri("https://example.test/runner"), 1, ""));
        public Task<string> DownloadAsync(RunnerRelease release, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult("archive");
        public Task ExtractAsync(string archivePath, string destinationDirectory, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(destinationDirectory);
            File.WriteAllText(Path.Combine(destinationDirectory, "new"), "new");
            if (ReadOnly)
            {
                string pack = Path.Combine(destinationDirectory, "pack.idx");
                File.WriteAllText(pack, "pack");
                RunnerManagerTests.ReadOnly(pack);
            }
            if (FailWork)
            {
                Directory.CreateDirectory(Path.Combine(destinationDirectory, "work", "build"));
                File.WriteAllText(Path.Combine(destinationDirectory, "work", "build", "keep"), "different");
            }
            return Task.CompletedTask;
        }
    }

    internal sealed class Registrar : IRunnerRegistrar
    {
        public bool Removed { get; private set; }
        public bool RemovalAttempted { get; private set; }
        public bool FileRegistration { get; init; }
        public bool MissingExecutable { get; set; }
        public int? NativeFailure { get; set; }
        public int UnregisterCalls { get; private set; }
        public bool FailRemoval { get; init; }
        public Action? OnRemoval { get; set; }
        public bool IsRegistered(RunnerProfile profile) => !FileRegistration || File.Exists(Path.Combine(profile.InstallDirectory, ".runner"));
        public Task RegisterAsync(RunnerProfile profile, SecretValue registrationToken, bool replace, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnregisterAsync(RunnerProfile profile, SecretValue? removalToken, CancellationToken cancellationToken = default)
        {
            Assert.False(cancellationToken.IsCancellationRequested);
            RemovalAttempted = true;
            UnregisterCalls++;
            OnRemoval?.Invoke();
            if (MissingExecutable) throw new FileNotFoundException("runner executable missing");
            if (NativeFailure is int native) throw new System.ComponentModel.Win32Exception(native);
            if (FailRemoval) throw new BuildPaneException("unregister failed");
            Removed = true;
            if (FileRegistration) File.Delete(Path.Combine(profile.InstallDirectory, ".runner"));
            return Task.CompletedTask;
        }
    }

    internal sealed class GitHub : IGitHubClient
    {
        public int RemovalRequests { get; private set; }
        public bool RemovalRequested { get; private set; }
        public bool RefuseRemoval { get; init; }
        public bool TimeoutRemoval { get; init; }
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default)
        {
            if (kind == RunnerTokenKind.Removal)
            {
                Assert.False(cancellationToken.IsCancellationRequested);
                RemovalRequests++;
                RemovalRequested = true;
                if (RefuseRemoval) throw new RegistrationTokenRequiredException("no removal token");
                if (TimeoutRemoval) throw new TimeoutException("removal token timed out");
            }
            return Task.FromResult(new SecretValue("test-token"));
        }
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(RepositoryVisibility.Private);
    }

    internal sealed class Hooks : IHookManager
    {
        public bool Cancel { get; init; }
        public bool Fail { get; init; }
        public bool FailRefresh { get; init; }
        public bool Refreshed { get; private set; }
        public HookInstallState State { get; private set; } = HookInstallState.Installed;
        public Action? OnUninstall { get; set; }
        public Action? OnRefresh { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
        {
            if (Cancel) { Cancellation.Cancel(); cancellationToken.ThrowIfCancellationRequested(); }
            if (Fail) throw new BuildPaneException("hook failed");
            return Task.FromResult(new HookStatus(HookInstallState.Installed));
        }
        public Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
        {
            OnUninstall?.Invoke();
            State = HookInstallState.NotInstalled;
            return Task.CompletedTask;
        }
        public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => Task.FromResult(new HookStatus(State));
        public Task<HookStatus> RefreshAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
        {
            Refreshed = true;
            OnRefresh?.Invoke();
            if (FailRefresh) throw new BuildPaneException("hook refresh failed");
            return GetStatusAsync(profile, cancellationToken);
        }
    }

    [Fact]
    public async Task Rejects_duplicate_names_before_downloading()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var manager = new RunnerManager(config, Fake<IRunnerDownloader>(), Fake<IRunnerRegistrar>(), Fake<IGitHubClient>(), Fake<IHookManager>(), Fake<ISupervisorLock>(), paths);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.AddAsync(new() { Name = "R", Scope = RunnerScope.Repository, Target = "o/r" }, cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static T Fake<T>() where T : class => DispatchProxy.Create<T, EmptyProxy>();
    public class EmptyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }
}
