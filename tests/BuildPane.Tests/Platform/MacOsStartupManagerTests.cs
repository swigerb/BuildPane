using System.Xml.Linq;
using BuildPane.Core.Models;
using BuildPane.Platform.Startup;

namespace BuildPane.Tests.Platform;

public sealed class MacOsStartupManagerTests
{
    [Fact]
    public async Task Generates_plist_and_bootstraps_per_user()
    {
        var launch = new LaunchCommand("/opt/build pane/buildpane", ["a&b", "<tag>"]);
        string plist = MacOsStartupManager.BuildPlist(launch);
        var root = XDocument.Parse(plist).Root!;
        var dictionary = root.Element("dict")!;
        Assert.Equal("com.swigerb.buildpane", dictionary.Elements("string").First().Value);
        Assert.Equal(["/opt/build pane/buildpane", "a&b", "<tag>", "daemon"], dictionary.Element("array")!.Elements().Select(x => x.Value));
        Assert.Equal(["45", "10"], dictionary.Elements("integer").Select(value => value.Value));
        Assert.NotNull(dictionary.Element("true"));
        var keepAlive = dictionary.Element("dict")!;
        Assert.Equal("SuccessfulExit", keepAlive.Element("key")!.Value);
        Assert.NotNull(keepAlive.Element("false"));
        var environment = dictionary.Elements("dict").Last();
        Assert.Contains("BUILDPANE_SERVICE", environment.Elements("key").Select(value => value.Value));
        Assert.Contains("1", environment.Elements("string").Select(value => value.Value));
        Assert.Equal(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")), plist.Contains("DOTNET_ROOT", StringComparison.Ordinal));
        Assert.Contains("PATH", plist);
        Assert.Contains("Standard", plist);
        Assert.DoesNotContain("Background", plist);
        var paths = new TestPaths();
        try
        {
            bool registered = false;
            var fake = new FakeProcesses { Result = spec => spec.Arguments.Contains("print")
                ? registered ? new(0, "state = running\n", "") : new(1, "", "")
                : new(0, "", "") };
            var manager = new MacOsStartupManager(fake, paths, launch, paths.Root);
            Assert.Equal([StartupMode.Background], manager.SupportedModes);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.EnableAsync(StartupMode.Interactive, TestContext.Current.CancellationToken));
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            string file = Path.Combine(paths.Root, "Library", "LaunchAgents", "com.swigerb.buildpane.plist");
            Assert.Equal(plist, File.ReadAllText(file));
            Assert.Equal(["enable", "print", "bootstrap"], fake.Calls.Select(call => call.Arguments[0]));
            registered = true;
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsHealthy);
            fake.Calls.Clear();
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.Equal(["enable", "print"], fake.Calls.Select(call => call.Arguments[0]));
            fake.Calls.Clear();
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.False(File.Exists(file));
            Assert.Equal(["disable"], fake.Calls.Select(call => call.Arguments[0]));
            Assert.Contains("com.swigerb.buildpane", fake.Calls[0].Arguments[1]);
            fake.Calls.Clear();
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.Empty(fake.Calls);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Enable_reloads_a_registered_but_stopped_agent()
    {
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses { Result = spec => spec.Arguments.Contains("print") ? new(0, "state = waiting\n", "") : new(0, "", "") };
            var manager = new MacOsStartupManager(fake, paths, new LaunchCommand("buildpane", []), paths.Root);
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.Equal(["enable", "print", "bootout", "bootstrap"], fake.Calls.Select(x => x.Arguments[0]));
        }
        finally { paths.Delete(); }
    }
}
