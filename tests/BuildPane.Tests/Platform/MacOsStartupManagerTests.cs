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
        Assert.Equal("45", dictionary.Element("integer")!.Value);
        Assert.NotNull(dictionary.Element("true"));
        Assert.Contains("DOTNET_ROOT", plist);
        Assert.Contains("PATH", plist);
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses { Result = spec => spec.Arguments.Contains("print") ? new(0, "state = running\n", "") : new(0, "", "") };
            var manager = new MacOsStartupManager(fake, paths, launch, paths.Root);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.EnableAsync(StartupMode.Interactive, TestContext.Current.CancellationToken));
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            string file = Path.Combine(paths.Root, "Library", "LaunchAgents", "com.swigerb.buildpane.plist");
            Assert.Equal(plist, File.ReadAllText(file));
            Assert.Equal("bootstrap", fake.Calls[1].Arguments[0]);
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsHealthy);
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.False(File.Exists(file));
        }
        finally { paths.Delete(); }
    }
}
