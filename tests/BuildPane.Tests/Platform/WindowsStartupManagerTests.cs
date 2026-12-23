using System.Text;
using System.Xml.Linq;
using BuildPane.Core.Models;
using BuildPane.Platform.Startup;

namespace BuildPane.Tests.Platform;

public sealed class WindowsStartupManagerTests
{
    [Fact]
    public async Task Task_xml_quotes_paths_and_sets_unlimited_least_privilege_logon()
    {
        var launch = new LaunchCommand("C:\\Program Files\\Build Pane\\buildpane.exe", ["a'b", "x&y", "C:\\a\\"]);
        string xml = WindowsStartupManager.BuildXml(StartupMode.Background, launch);
        var root = XDocument.Parse(xml).Root!;
        XNamespace ns = root.Name.Namespace;
        Assert.Equal("PT0S", root.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("LeastPrivilege", root.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("false", root.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("true", root.Descendants(ns + "LogonTrigger").Single().Element(ns + "Enabled")!.Value);
        string encoded = root.Descendants(ns + "Arguments").Single().Value.Split(' ')[^1];
        string script = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        Assert.Contains("--headless", script);
        Assert.Contains("'daemon'", script);
        Assert.Contains("'C:\\Program Files\\Build Pane\\buildpane.exe'", script);
        Assert.Contains("'a''b'", script);
        Assert.Contains("'x&y'", script);
        Assert.Contains("$env:DOTNET_ROOT", script);
        Assert.Contains("$env:PATH", script);
        Assert.Contains("'start' '--watch'", Encoding.Unicode.GetString(Convert.FromBase64String(
            XDocument.Parse(WindowsStartupManager.BuildXml(StartupMode.Interactive, launch, "wt.exe")).Descendants(ns + "Arguments").Single().Value.Split(' ')[^1])));
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses();
            var manager = new WindowsStartupManager(fake, paths, launch);
            fake.Result = spec => spec.FileName == "reg.exe" ? new(1, "", "") :
                spec.Arguments.Contains("/Query") ? new(0, xml, "") : new(0, "", "");
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.Contains("/Create", fake.Calls[0].Arguments);
            Assert.Contains("/F", fake.Calls[0].Arguments);
            Assert.False(File.Exists(fake.Calls[0].Arguments[4]));
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsEnabled);
            Assert.Equal(StartupMode.Background, status.Mode);
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.Contains("/Delete", fake.Calls[^2].Arguments);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Access_denied_task_falls_back_to_per_user_registry()
    {
        var paths = new TestPaths();
        try
        {
            string? registered = null;
            var fake = new FakeProcesses();
            fake.Result = spec =>
            {
                if (spec.FileName == "schtasks.exe")
                    return spec.Arguments.Contains("/Create") ? new(1, "", "ERROR: Access is denied.") : new(1, "", "The system cannot find the file specified.");
                if (spec.Arguments[0] == "ADD") { registered = spec.Arguments[7]; return new(0, "", ""); }
                if (spec.Arguments[0] == "QUERY") return registered is null ? new(1, "", "") : new(0, "    BuildPane    REG_SZ    " + registered, "");
                if (spec.Arguments[0] == "DELETE") { registered = null; return new(0, "", ""); }
                return new(1, "", "");
            };
            var manager = new WindowsStartupManager(fake, paths, new LaunchCommand("buildpane", []));
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.NotNull(registered);
            Assert.Contains("-EncodedCommand", registered);
            Assert.Contains("HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run", fake.Calls[^1].Arguments[1]);
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsEnabled);
            Assert.True(status.IsHealthy);
            Assert.Equal(StartupMode.Background, status.Mode);
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.Null(registered);
        }
        finally { paths.Delete(); }
    }
}
