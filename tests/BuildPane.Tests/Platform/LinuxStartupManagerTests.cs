using BuildPane.Core.Models;
using BuildPane.Core.Abstractions;
using BuildPane.Platform.Startup;

namespace BuildPane.Tests.Platform;

public sealed class LinuxStartupManagerTests
{
    [Fact]
    public async Task Generates_unit_and_uses_user_systemd_commands()
    {
        var launch = new LaunchCommand("/opt/build pane/buildpane", ["100%real", "$value", "a\"b"]);
        string unit = LinuxStartupManager.BuildUnit(launch);
        Assert.Contains("\"/opt/build pane/buildpane\" \"100%%real\" \"$$value\" \"a\\\"b\" \"daemon\"", unit);
        Assert.Contains("KillMode=mixed", unit);
        Assert.Contains("TimeoutStopSec=45", unit);
        Assert.Contains("Restart=on-failure", unit);
        Assert.Contains("RestartSec=10", unit);
        Assert.Contains("RestartPreventExitStatus=78", unit);
        Assert.Contains("StartLimitIntervalSec=0", unit);
        Assert.DoesNotContain("StartLimitBurst", unit);
        Assert.Contains("Environment=\"BUILDPANE_SERVICE=1\"", unit);
        Assert.Contains("WantedBy=default.target", unit);
        Assert.Equal(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")), unit.Contains("Environment=\"DOTNET_ROOT=", StringComparison.Ordinal));
        Assert.Contains("Environment=\"PATH=", unit);
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses
            {
                Result = spec => spec.Arguments.Contains("is-enabled") ? new(0, "enabled\n", "") :
                    spec.Arguments.Contains("is-active") ? new(0, "active\n", "") : new(0, "", ""),
            };
            var manager = new LinuxStartupManager(fake, paths, launch, paths.Root);
            Assert.Equal([StartupMode.Background], manager.SupportedModes);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.EnableAsync(StartupMode.Interactive, TestContext.Current.CancellationToken));
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            string file = Path.Combine(paths.Root, ".config", "systemd", "user", "buildpane.service");
            Assert.Equal(unit, File.ReadAllText(file));
            Assert.Equal(["--user", "enable", "--now", "buildpane.service"], fake.Calls[1].Arguments);
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsHealthy);
            Assert.Equal(StartupMode.Background, status.Mode);
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.False(File.Exists(file));
            Assert.Equal(["--user", "disable", "buildpane.service"], fake.Calls[^2].Arguments);
        }
        finally { paths.Delete(); }
    }

    [Theory]
    [InlineData("activating", true, true)]
    [InlineData("activating (auto-restart)", true, true)]
    [InlineData("activating", false, false)]
    [InlineData("inactive", true, false)]
    public async Task Startup_status_distinguishes_local_watch_retry_from_linger(string state, bool held, bool waiting)
    {
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses
            {
                Result = spec => spec.Arguments.Contains("is-enabled") ? new(0, "enabled", "") :
                    spec.Arguments.Contains("is-active") ? new(state == "active" ? 0 : 3, state, "") : new(0, "", "")
            };
            var manager = new LinuxStartupManager(fake, paths, new("buildpane", []), paths.Root, new Lock { Held = held });
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            fake.Calls.Clear();

            StartupStatus status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.True(status.IsEnabled);
            Assert.Equal(waiting, status.WaitingForLocalWatch == true);
            Assert.Equal(waiting, status.IsHealthy);
            if (waiting)
            {
                Assert.Contains("local watch", status.Detail);
                Assert.Contains("Close the watch", status.Detail);
                Assert.DoesNotContain("linger", status.Detail);
            }
            else Assert.Contains("loginctl enable-linger", status.Detail);
            Assert.Equal(["--user", "is-enabled", "buildpane.service"], fake.Calls[0].Arguments);
            Assert.Equal(["--user", "is-active", "buildpane.service"], fake.Calls[1].Arguments);
        }
        finally { paths.Delete(); }
    }

    private sealed class Lock : ISupervisorLock
    {
        internal bool Held { get; init; }
        public IDisposable? TryAcquire() => null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => null;
        public bool IsHeld() => Held;
    }
}
