using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class SupervisorLockTests
{
    [Fact]
    public void Home_and_runner_leases_exclude_second_owner()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var first = new SupervisorLock(paths, Path.Combine(root, "locks"));
            var second = new SupervisorLock(paths, Path.Combine(root, "locks"));
            using (IDisposable? lease = first.TryAcquire())
            {
                Assert.NotNull(lease);
                Assert.Null(second.TryAcquire());
                Assert.True(second.IsHeld());
                Assert.True(second.FollowsConfiguration());
            }
            Assert.False(second.FollowsConfiguration());
            using IDisposable? runner = first.TryAcquireRunner(profile);
            Assert.NotNull(runner);
            Assert.Null(second.TryAcquireRunner(profile));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void An_older_supervisor_does_not_follow_the_configuration()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureCreated();
            var locks = new SupervisorLock(paths, Path.Combine(root, "locks"));
            using (new FileStream(Path.Combine(paths.StateDirectory, "supervisor.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(locks.IsHeld());
                Assert.False(locks.FollowsConfiguration());
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_supervisor_waits_for_another_process_that_is_only_checking()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureCreated();
            var locks = new SupervisorLock(paths, Path.Combine(root, "locks"));
            var check = new FileStream(Path.Combine(paths.StateDirectory, "supervisor.follows.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Task<IDisposable?> starting = Task.Run(locks.TryAcquire, TestContext.Current.CancellationToken);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            check.Dispose();
            using IDisposable? lease = await starting;
            Assert.NotNull(lease);
            Assert.True(locks.FollowsConfiguration());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Runner_lock_does_not_require_a_writable_install_parent_and_is_shared_between_homes()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        string parent = Path.Combine(root, "parent");
        string locks = Path.Combine(root, "locks");
        try
        {
            Directory.CreateDirectory(parent);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(parent, "runner") };
            var first = new SupervisorLock(new AppPaths(Path.Combine(root, "home-one")), locks);
            var second = new SupervisorLock(new AppPaths(Path.Combine(root, "home-two")), locks);
            using (IDisposable? lease = first.TryAcquireRunner(profile))
            {
                Assert.NotNull(lease);
                Assert.Null(second.TryAcquireRunner(profile));
                Assert.Empty(Directory.EnumerateFiles(parent));
            }
            using IDisposable? next = second.TryAcquireRunner(profile);
            Assert.NotNull(next);
        }
        finally
        {
            if (Directory.Exists(parent) && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Cleanup_leases_are_shared_between_homes_and_independent_from_runner_leases()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            string locks = Path.Combine(root, "locks");
            var first = new SupervisorLock(new AppPaths(Path.Combine(root, "home-one")), locks);
            var second = new SupervisorLock(new AppPaths(Path.Combine(root, "home-two")), locks);
            using IDisposable? runner = first.TryAcquireRunner(profile);
            using (IDisposable? cleaning = second.TryAcquireCleaning(profile))
            {
                Assert.NotNull(runner);
                Assert.NotNull(cleaning);
                Assert.Null(first.TryAcquireCleaning(profile));
            }
            using IDisposable? next = first.TryAcquireCleaning(profile);
            Assert.NotNull(next);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Default_runner_lock_path_is_fully_qualified_and_rejects_unavailable_or_relative_paths()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable(TestRunnerLocks.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TestRunnerLocks.EnvironmentVariable, null);
            var paths = new AppPaths(root);
            var first = new SupervisorLock(paths);
            var second = new SupervisorLock(new AppPaths(Path.Combine(root, "other")));
            string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            string expected = Path.Combine(data, "BuildPane", "locks");
            Assert.True(Path.IsPathFullyQualified(first.RunnerLockDirectory));
            Assert.Equal(expected, first.RunnerLockDirectory);
            Assert.Equal(expected, second.RunnerLockDirectory);
            Assert.Equal(Path.Combine(root, "BuildPane", "locks"), SupervisorLock.ResolveRunnerLockDirectory(root));
            Assert.Throws<BuildPaneException>(() => SupervisorLock.ResolveRunnerLockDirectory(""));
            Assert.Throws<BuildPaneException>(() => SupervisorLock.ResolveRunnerLockDirectory("relative"));
            Assert.Throws<BuildPaneException>(() => SupervisorLock.ResolveRunnerLockDirectory(root, "relative"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(TestRunnerLocks.EnvironmentVariable, previous);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Test_cleanup_deletes_only_its_runner_lock_in_the_isolated_directory()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-lock-" + Guid.NewGuid().ToString("N"));
        string install = Path.Combine(root, "runner");
        string file = TestRunnerLocks.PathFor(root, install);
        var paths = new AppPaths(root);
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = install };
        try
        {
            var supervisor = new SupervisorLock(paths, TestRunnerLocks.DirectoryFor(root));
            using (var lease = supervisor.TryAcquireRunner(profile))
            {
                Assert.NotNull(lease);
                Assert.True(File.Exists(file));
                Assert.Equal(TestRunnerLocks.DirectoryFor(root), Path.GetDirectoryName(file));
            }
            TestRunnerLocks.Delete(root, install);
            Assert.False(File.Exists(file));
            using var other = supervisor.TryAcquireRunner(profile with { InstallDirectory = Path.Combine(root, "other") });
            Assert.NotNull(other);
        }
        finally
        {
            TestRunnerLocks.Delete(root, install);
            TestRunnerLocks.Delete(root, Path.Combine(root, "other"));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Test_cleanup_ignores_missing_runner_lock_directories_and_files()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-lock-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, "locks");
        string file = Path.Combine(directory, "runner.lock");
        try
        {
            TestRunnerLocks.DeleteFile(file);
            Assert.False(Directory.Exists(directory));
            Directory.CreateDirectory(directory);
            TestRunnerLocks.DeleteFile(file);
            File.WriteAllText(file, "");
            TestRunnerLocks.DeleteFile(file);
            Assert.False(File.Exists(file));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
