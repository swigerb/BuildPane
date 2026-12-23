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
            var first = new SupervisorLock(paths);
            var second = new SupervisorLock(paths);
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
}
