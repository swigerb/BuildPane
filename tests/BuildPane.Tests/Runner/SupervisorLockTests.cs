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
            }
            using IDisposable? runner = first.TryAcquireRunner(profile);
            Assert.NotNull(runner);
            Assert.Null(second.TryAcquireRunner(profile));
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
    public void Default_runner_lock_path_is_fully_qualified_and_rejects_unavailable_or_relative_paths()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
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
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
