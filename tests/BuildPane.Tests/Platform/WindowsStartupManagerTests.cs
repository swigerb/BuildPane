using System.Text;
using System.Xml.Linq;
using System.Diagnostics;
using BuildPane.Core.Abstractions;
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
        Assert.Equal(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")), script.Contains("$env:DOTNET_ROOT", StringComparison.Ordinal));
        Assert.Contains("$env:PATH", script);
        Assert.Contains("'start' '--watch'", Encoding.Unicode.GetString(Convert.FromBase64String(
            XDocument.Parse(WindowsStartupManager.BuildXml(StartupMode.Interactive, launch, "wt.exe")).Descendants(ns + "Arguments").Single().Value.Split(' ')[^1])));
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses();
            var manager = new WindowsStartupManager(fake, paths, launch);
            Assert.Equal([StartupMode.Background, StartupMode.Interactive], manager.SupportedModes);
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
    public void Logon_trigger_includes_current_sid_and_exported_default_is_healthy()
    {
        const string sid = "S-1-5-21-100-200-300-1000";
        string xml = WindowsStartupManager.BuildXml(StartupMode.Background, new LaunchCommand("buildpane", []), userSid: sid);
        var root = XDocument.Parse(xml).Root!;
        XNamespace ns = root.Name.Namespace;
        Assert.Equal(sid, root.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value);
        Assert.Equal(sid, root.Descendants(ns + "Principal").Single().Element(ns + "UserId")!.Value);
        root.Descendants(ns + "LogonTrigger").Single().Element(ns + "Enabled")!.Remove();
        Assert.NotNull(root.Descendants(ns + "LogonTrigger").Single());
    }

    [Fact]
    public void Task_repeats_after_logon_until_it_has_started_once_in_the_session()
    {
        string xml = WindowsStartupManager.BuildXml(StartupMode.Background, new LaunchCommand("buildpane", []), sessionFile: @"C:\Users\O'Neil\startup.session");
        var root = XDocument.Parse(xml).Root!;
        XNamespace ns = root.Name.Namespace;
        Assert.Equal(["PT1M", "PT5M", "false"], root.Descendants(ns + "LogonTrigger").Single().Element(ns + "Repetition")!.Elements().Select(element => element.Value));
        string script = Encoding.Unicode.GetString(Convert.FromBase64String(root.Descendants(ns + "Arguments").Single().Value.Split(' ')[^1]));
        const string file = @"'C:\Users\O''Neil\startup.session'";
        int check = script.IndexOf("Test-Path -LiteralPath " + file, StringComparison.Ordinal), start = script.IndexOf("'daemon'", StringComparison.Ordinal),
            mark = script.IndexOf("Set-Content -LiteralPath " + file, StringComparison.Ordinal);
        Assert.True(check >= 0 && check < start && start < mark);
    }

    [Fact]
    public async Task Status_accepts_an_exported_logon_trigger_without_explicit_enabled()
    {
        var paths = new TestPaths();
        try
        {
            string xml = WindowsStartupManager.BuildXml(StartupMode.Background, new LaunchCommand("buildpane", []));
            var root = XDocument.Parse(xml).Root!;
            XNamespace ns = root.Name.Namespace;
            root.Descendants(ns + "LogonTrigger").Single().Element(ns + "Enabled")!.Remove();
            var fake = new FakeProcesses { Result = _ => new(0, root.ToString(), "") };
            var manager = new WindowsStartupManager(fake, paths, new LaunchCommand("buildpane", []));
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsHealthy);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Real_export_shape_uses_principal_sid_and_ascii_encoded_non_ascii_launch_path()
    {
        if (!OperatingSystem.IsWindows()) return;
        var paths = new TestPaths();
        try
        {
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            string executable = Path.Combine(paths.Root, "Zoë");
            Directory.CreateDirectory(executable);
            string launch = Path.Combine(executable, "buildpane.exe");
            File.WriteAllText(launch, "stand-in");
            string xml = WindowsStartupManager.BuildXml(StartupMode.Background, new LaunchCommand(launch, []), userSid: sid);
            var root = XDocument.Parse(xml).Root!;
            XNamespace ns = root.Name.Namespace;
            Assert.DoesNotContain("Zoë", root.Element(ns + "RegistrationInfo")!.Element(ns + "Documentation")!.Value);
            root.Element(ns + "Triggers")!.Element(ns + "LogonTrigger")!.Element(ns + "UserId")!.Value = "DOMAIN\\user";
            root.Element(ns + "Triggers")!.Element(ns + "LogonTrigger")!.Element(ns + "Enabled")!.Remove();
            var fake = new FakeProcesses { Result = _ => new(0, root.ToString(), "") };
            var manager = new WindowsStartupManager(fake, paths, new LaunchCommand(launch, []));
            Assert.True((await manager.GetStatusAsync(TestContext.Current.CancellationToken)).IsHealthy);
            root.Element(ns + "Principals")!.Element(ns + "Principal")!.Element(ns + "UserId")!.Value = "wrong";
            Assert.False((await manager.GetStatusAsync(TestContext.Current.CancellationToken)).IsHealthy);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Task_xml_is_utf16_with_bom_and_ascii_metadata_for_non_ascii_paths()
    {
        var paths = new TestPaths();
        try
        {
            var fake = new FakeProcesses
            {
                Result = spec =>
                {
                    if (spec.FileName == "schtasks.exe" && spec.Arguments.Contains("/Create"))
                    {
                        byte[] bytes = File.ReadAllBytes(spec.Arguments[4]);
                        Assert.Equal(0xff, bytes[0]);
                        Assert.Equal(0xfe, bytes[1]);
                        string xml = Encoding.Unicode.GetString(bytes[2..]);
                        Assert.Contains("utf-16", xml);
                        Assert.DoesNotContain("Zoë", xml);
                        var root = XDocument.Parse(xml).Root!;
                        XNamespace ns = root.Name.Namespace;
                        string documentation = root.Element(ns + "RegistrationInfo")!.Element(ns + "Documentation")!.Value;
                        Assert.StartsWith("base64:", documentation);
                        Assert.Equal("C:\\Zoë\\buildpane.exe", Encoding.UTF8.GetString(Convert.FromBase64String(documentation["base64:".Length..])));
                        string script = Encoding.Unicode.GetString(Convert.FromBase64String(root.Descendants(ns + "Arguments").Single().Value.Split(' ')[^1]));
                        Assert.Contains("Zoë", script);
                    }
                    return new(0, "", "");
                },
            };
            var manager = new WindowsStartupManager(fake, paths, new LaunchCommand("C:\\Zoë\\buildpane.exe", []));
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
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
                    return spec.Arguments.Contains("/Create") ? new(5, "", "") : new(1, "", "The system cannot find the file specified.");
                if (spec.Arguments[0] == "ADD") { registered = spec.Arguments[7]; return new(0, "", ""); }
                if (spec.Arguments[0] == "QUERY") return registered is null ? new(1, "", "") : new(0, "    BuildPane    REG_SZ    " + registered, "");
                if (spec.Arguments[0] == "DELETE") { registered = null; return new(0, "", ""); }
                return new(1, "", "");
            };
            var manager = new WindowsStartupManager(fake, paths, new LaunchCommand("buildpane", []));
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.NotNull(registered);
            Assert.Contains("-File", registered);
            Assert.Contains("-ExecutionPolicy Bypass -File", registered);
            Assert.True(registered.Length <= 260);
            Assert.True(File.Exists(Path.Combine(paths.StateDirectory, "startup.ps1")));
            Assert.Contains("HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run", fake.Calls[^1].Arguments[1]);
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsEnabled);
            Assert.True(status.IsHealthy);
            Assert.Equal(StartupMode.Background, status.Mode);
            var damaged = new FakeProcesses { Result = spec => spec.FileName == "schtasks.exe" ? new(1, "", "") : new(0, "    BuildPane    REG_SZ    powershell.exe -ExecutionPolicy Bypass -File \"garbled-??\"", "") };
            Assert.True((await new WindowsStartupManager(damaged, paths, new LaunchCommand("buildpane", [])).GetStatusAsync(TestContext.Current.CancellationToken)).IsHealthy);
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.Null(registered);
            Assert.False(File.Exists(Path.Combine(paths.StateDirectory, "startup.ps1")));
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Legacy_encoded_registry_entry_remains_readable()
    {
        var paths = new TestPaths();
        try
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("# BuildPane startup:background\n# BuildPane launch:buildpane\n"));
            var fake = new FakeProcesses { Result = spec => spec.FileName == "schtasks.exe" ? new(1, "", "")
                : new(0, "    BuildPane    REG_SZ    powershell.exe -EncodedCommand " + encoded, "") };
            var manager = new WindowsStartupManager(fake, paths, new LaunchCommand("buildpane", []));
            var status = await manager.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.True(status.IsHealthy);
            Assert.Equal(StartupMode.Background, status.Mode);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public void Dotnet_root_is_only_forwarded_when_explicitly_set()
    {
        Assert.False(StartupHelpers.EnvironmentValues(null, "", "").ContainsKey("DOTNET_ROOT"));
        Assert.Equal("/custom/dotnet", StartupHelpers.EnvironmentValues("/custom/dotnet", "", "")["DOTNET_ROOT"]);
        Assert.False(StartupHelpers.EnvironmentValues(null, "", "").ContainsKey("BUILDPANE_RUNNER_LOCK_DIRECTORY"));
        Assert.False(StartupHelpers.EnvironmentValues(null, "", "", " ").ContainsKey("BUILDPANE_RUNNER_LOCK_DIRECTORY"));
        Assert.Equal("/custom/locks", StartupHelpers.EnvironmentValues(null, "", "", "/custom/locks")["BUILDPANE_RUNNER_LOCK_DIRECTORY"]);
    }

    [Fact]
    public void Access_denied_recognizes_localized_system_messages_and_numeric_errors()
    {
        Assert.True(WindowsStartupManager.IsDenied(new(1, "", "FEHLER: Zugriff verweigert."), "Zugriff verweigert."));
        Assert.True(WindowsStartupManager.IsDenied(new(1, "FEHLER: Zugriff verweigert.", ""), "Zugriff verweigert."));
        Assert.True(WindowsStartupManager.IsDenied(new(1, "", "HRESULT: 0x80070005")));
        Assert.True(WindowsStartupManager.IsDenied(new(1, "", "ERROR: Access is denied."), "localized"));
        Assert.True(WindowsStartupManager.IsDenied(new(1, "ERROR: Access denied.", ""), "localized"));
        Assert.True(WindowsStartupManager.IsDenied(new(5, "", "")));
        Assert.True(WindowsStartupManager.IsDenied(new(1314, "", "")));
        Assert.False(WindowsStartupManager.IsDenied(new(1, "", "The system cannot find the file specified."), "Zugriff verweigert."));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(WindowsStartupManager.IsDenied(new(1, "", new System.ComponentModel.Win32Exception(5).Message)));
            Assert.True(WindowsStartupManager.IsDenied(new(1, "", new System.ComponentModel.Win32Exception(1314).Message)));
        }
    }

    [Fact]
    public async Task Real_windows_task_and_registry_are_healthy_and_removed_when_explicitly_enabled()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("BUILDPANE_REAL_STARTUP") != "1")
            Assert.Skip("Set BUILDPANE_REAL_STARTUP=1 on Windows to exercise real startup registration.");
        string name = "BuildPaneProbe-" + Guid.NewGuid().ToString("N");
        var paths = new TestPaths();
        var startupPaths = new StartupPaths(paths);
        var processes = new RealProcesses();
        try
        {
            string executable = Path.Combine(paths.Root, "Zoë");
            Directory.CreateDirectory(executable);
            executable = Path.Combine(executable, "stand-in.cmd");
            File.WriteAllText(executable, "@echo off\r\necho started>>\"%~dp0starts.txt\"\r\nexit /b 0\r\n");
            var manager = new WindowsStartupManager(processes, startupPaths, new LaunchCommand(executable, []), name);
            await manager.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.True((await manager.GetStatusAsync(TestContext.Current.CancellationToken)).IsHealthy);
            string starts = Path.Combine(Path.GetDirectoryName(executable)!, "starts.txt"), session = Path.Combine(startupPaths.StateDirectory, "startup.session");
            for (int run = 0; run < 3; run++)
            {
                // The mark of an earlier Windows session that had the same ID does not count.
                if (run == 2) File.SetLastWriteTimeUtc(session, DateTime.UtcNow.AddMinutes(-11));
                await processes.RunAsync(new("schtasks.exe", ["/Run", "/TN", name]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                for (int i = 0; i < 100 && !(File.Exists(starts) && File.Exists(session)); i++) await Task.Delay(100, TestContext.Current.CancellationToken);
                // The second run must not start anything, which only shows after it had the time to.
                await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
                Assert.Equal(run == 2 ? 2 : 1, (await File.ReadAllLinesAsync(starts, TestContext.Current.CancellationToken)).Length);
            }
            await manager.DisableAsync(TestContext.Current.CancellationToken);
            Assert.False((await manager.GetStatusAsync(TestContext.Current.CancellationToken)).IsEnabled);
            Assert.NotEqual(0, (await processes.RunAsync(new("schtasks.exe", ["/Query", "/TN", name]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)).ExitCode);
            Assert.NotEqual(0, (await processes.RunAsync(new("reg.exe", ["QUERY", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", name]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)).ExitCode);
            var fallback = new WindowsStartupManager(new DeniedTaskProcesses(processes), startupPaths, new LaunchCommand(executable, []), name);
            await fallback.EnableAsync(StartupMode.Background, TestContext.Current.CancellationToken);
            Assert.True((await fallback.GetStatusAsync(TestContext.Current.CancellationToken)).IsHealthy);
            string safeScript = Path.Combine(startupPaths.StateDirectory, "safe.ps1");
            File.WriteAllText(safeScript, "exit 0");
            string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            string inner = "& " + StartupHelpers.QuotePowerShell(shell) + " -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File " +
                StartupHelpers.QuotePowerShell(safeScript);
            var launch = await processes.RunAsync(new(shell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Restricted", "-Command", inner]),
                TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Assert.Equal(0, launch.ExitCode);
            await fallback.DisableAsync(TestContext.Current.CancellationToken);
            Assert.NotEqual(0, (await processes.RunAsync(new("reg.exe", ["QUERY", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", name]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)).ExitCode);
        }
        finally
        {
            await processes.RunAsync(new("schtasks.exe", ["/Delete", "/TN", name, "/F"]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            await processes.RunAsync(new("reg.exe", ["DELETE", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", name, "/f"]), TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            paths.Delete();
        }
    }

    private sealed class StartupPaths(TestPaths paths) : IAppPaths
    {
        public string DataDirectory => paths.DataDirectory;
        public string ConfigFile => paths.ConfigFile;
        public string DatabaseFile => paths.DatabaseFile;
        public string DownloadsDirectory => paths.DownloadsDirectory;
        public string LogsDirectory => paths.LogsDirectory;
        public string StateDirectory => Path.Combine(paths.Root, "Zoë", "state");
        public string RunnersDirectory => paths.RunnersDirectory;
        public string HooksDirectory => paths.HooksDirectory;
        public string EventsDirectory => paths.EventsDirectory;
        public string RuntimeDirectory => paths.RuntimeDirectory;
        public void EnsureCreated() { paths.EnsureCreated(); Directory.CreateDirectory(StateDirectory); }
    }

    private sealed class DeniedTaskProcesses(IProcessRunner real) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            spec.FileName == "schtasks.exe" && spec.Arguments.Contains("/Create")
                ? Task.FromResult(new ProcessResult(5, "", ""))
                : real.RunAsync(spec, timeout, cancellationToken);
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class RealProcesses : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var info = new ProcessStartInfo(spec.FileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string argument in spec.Arguments) info.ArgumentList.Add(argument);
            using var child = Process.Start(info)!;
            Task<string> output = child.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> error = child.StandardError.ReadToEndAsync(cancellationToken);
            await child.WaitForExitAsync(cancellationToken);
            return new(child.ExitCode, await output, await error);
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
