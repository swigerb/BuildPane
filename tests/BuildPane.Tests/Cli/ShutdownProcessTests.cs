using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BuildPane.Cli.Composition;

namespace BuildPane.Tests.Cli;

public sealed class ShutdownProcessTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(1)]
    public async Task Unix_termination_stops_listener_and_saves_history(int signal)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("POSIX signals are only available on Unix.");
        using var home = new Home();
        using var daemon = home.Cli("daemon");
        Task<string> output = daemon.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = daemon.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            int listener = await home.WaitForBusyAsync();
            Assert.Equal(0, Kill(daemon.Id, signal));
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, daemon.ExitCode);
            Assert.True(await Home.WaitForExitAsync(listener));
            using var history = await home.HistoryAsync();
            var job = Assert.Single(history.RootElement.EnumerateArray());
            Assert.Equal("Canceled", job.GetProperty("result").GetString());
            Assert.True(job.GetProperty("completedAt").ValueKind != JsonValueKind.Null);
            Assert.Contains("Canceled", await output);
            Assert.Equal("", await error);
        }
        finally { await home.CleanupAsync(daemon); }
    }

    [Fact]
    public async Task Captured_start_exits_and_daemon_survives_its_caller()
    {
        using var home = new Home();
        using var start = home.Cli("start");
        Task<string> output = start.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = start.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            await start.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, start.ExitCode);
            Assert.Contains("Daemon is running", await output);
            Assert.Equal("", await error);
            int listener = await home.WaitForBusyAsync();
            int daemon = await home.DaemonPidAsync();
            Assert.NotEqual(start.Id, daemon);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.True(Home.Alive(daemon));
            Assert.True(Home.Alive(listener));
            using var stop = home.Cli("stop", "--force");
            Task<string> stopOutput = stop.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> stopError = stop.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await stop.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, stop.ExitCode);
            Assert.Equal("", await stopError);
            Assert.Contains("shutdown requested", await stopOutput);
            Assert.True(await Home.WaitForExitAsync(listener));
            Assert.True(await Home.WaitForExitAsync(daemon));
        }
        finally
        {
            await home.CleanupAsync();
            if (!start.HasExited) start.Kill(true);
        }
    }

    [Theory]
    [InlineData(2u)]
    [InlineData(5u)]
    [InlineData(6u)]
    public void Windows_console_shutdown_events_force_termination(uint control)
    {
        int calls = 0;
        Assert.True(ShutdownSignals.HandleWindowsConsole(control, () => calls++, Task.CompletedTask));
        Assert.Equal(1, calls);
        Assert.False(ShutdownSignals.HandleWindowsConsole(0, () => calls++, Task.CompletedTask));
        Assert.False(ShutdownSignals.HandleWindowsConsole(1, () => calls++, Task.CompletedTask));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Windows_console_close_stops_listener_and_saves_history()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows console close is only available on Windows.");
        using var home = new Home();
        string title = "BuildPane probe " + Guid.NewGuid().ToString("N");
        try
        {
            using var launcher = home.ConsoleDaemon(title);
            await launcher.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            int listener = await home.WaitForBusyAsync();
            int daemon = await home.DaemonPidAsync();
            IntPtr window = IntPtr.Zero;
            for (int i = 0; i < 50 && window == IntPtr.Zero; i++)
            {
                window = FindWindow(null, title);
                if (window == IntPtr.Zero) await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            if (window == IntPtr.Zero) Assert.Skip("This Windows session cannot expose a console window.");
            Assert.True(PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero));
            Assert.True(await Home.WaitForExitAsync(listener));
            Assert.True(await Home.WaitForExitAsync(daemon));
            using var history = await home.HistoryAsync();
            var job = Assert.Single(history.RootElement.EnumerateArray());
            string? result = job.GetProperty("result").GetString();
            Assert.True(result is "Canceled" or "Unknown");
            Assert.True(job.GetProperty("completedAt").ValueKind != JsonValueKind.Null);
        }
        finally { await home.CleanupAsync(); }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)] private static extern int Kill(int pid, int signal);
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? className, string windowName);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr first, IntPtr second);

    private sealed class Home : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "bp-shutdown-" + Guid.NewGuid().ToString("N")[..10]);
        private readonly string fixture = AppContext.BaseDirectory;

        internal Home()
        {
            string bin = Path.Combine(root, "runner", "bin");
            Directory.CreateDirectory(bin);
            string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            string listener = Path.Combine(bin, "Runner.Listener" + suffix);
            File.Copy(Path.Combine(fixture, "BuildPane.FakeListener" + suffix), listener);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(listener, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Copy(Path.Combine(fixture, "BuildPane.FakeListener.dll"), Path.Combine(bin, "BuildPane.FakeListener.dll"));
            File.Copy(Path.Combine(fixture, "BuildPane.FakeListener.runtimeconfig.json"), Path.Combine(bin, "BuildPane.FakeListener.runtimeconfig.json"));
            var config = new { schemaVersion = 1, runners = new[] { new { id = "fake", name = "Fake", scope = "Repository",
                target = "owner/repo", installDirectory = Path.Combine(root, "runner"), workDirectory = "_work", enabled = true } } };
            File.WriteAllText(Path.Combine(root, "config.json"), JsonSerializer.Serialize(config));
        }

        internal Process Cli(params string[] args)
        {
            string name = OperatingSystem.IsWindows() ? "buildpane.exe" : "buildpane";
            string executable = Path.Combine(fixture, name);
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            info.Environment["BUILDPANE_HOME"] = root;
            info.Environment["FAKE_LISTENER_SCENARIO"] = "drain";
            info.Environment["FAKE_LISTENER_STATE"] = Path.Combine(root, "listener-state");
            return Process.Start(info)!;
        }

        internal Process ConsoleDaemon(string title)
        {
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") { UseShellExecute = false };
            foreach (string value in new[] { "/d", "/s", "/c", "start", title, Path.Combine(fixture, "buildpane.exe"), "daemon" })
                info.ArgumentList.Add(value);
            info.Environment["BUILDPANE_HOME"] = root;
            info.Environment["FAKE_LISTENER_SCENARIO"] = "drain";
            info.Environment["FAKE_LISTENER_STATE"] = Path.Combine(root, "listener-state");
            return Process.Start(info)!;
        }

        internal async Task<int> WaitForBusyAsync()
        {
            string marker = Path.Combine(root, "listener-state", "started");
            for (int i = 0; i < 100; i++)
            {
                if (File.Exists(marker))
                {
                    using var status = await StatusAsync();
                    var runners = status.RootElement.GetProperty("snapshot").GetProperty("runners");
                    if (runners.GetArrayLength() > 0 && runners[0].GetProperty("status").GetString() == "Busy")
                        return int.Parse(await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken), System.Globalization.CultureInfo.InvariantCulture);
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            throw new TimeoutException("The fake listener never became busy.");
        }

        internal async Task<int> DaemonPidAsync()
        {
            using var status = await StatusAsync();
            return status.RootElement.GetProperty("snapshot").GetProperty("processId").GetInt32();
        }

        private async Task<JsonDocument> StatusAsync()
        {
            using var process = Cli("status", "--json");
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            string text = await output;
            if (process.ExitCode != 0) throw new InvalidOperationException(await error);
            return JsonDocument.Parse(text);
        }

        internal async Task<JsonDocument> HistoryAsync()
        {
            using var process = Cli("history", "--json");
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            string text = await output;
            if (process.ExitCode != 0) throw new InvalidOperationException(await error);
            return JsonDocument.Parse(text);
        }

        internal static bool Alive(int pid)
        {
            try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }

        internal static async Task<bool> WaitForExitAsync(int pid)
        {
            for (int i = 0; i < 100; i++)
            {
                if (!Alive(pid)) return true;
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            return !Alive(pid);
        }

        internal async Task CleanupAsync(Process? daemon = null)
        {
            int? daemonPid = null;
            try
            {
                using var status = await StatusAsync();
                if (status.RootElement.GetProperty("daemonRunning").GetBoolean())
                {
                    daemonPid = status.RootElement.GetProperty("snapshot").GetProperty("processId").GetInt32();
                    using var stop = Cli("stop", "--force");
                    await stop.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                }
            }
            catch (Exception exception) when (exception is TimeoutException or InvalidOperationException or IOException) { }
            if (daemon is not null && !daemon.HasExited) daemon.Kill(true);
            if (daemonPid is int pid && Alive(pid))
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(true);
            }
            string marker = Path.Combine(root, "listener-state", "started");
            if (File.Exists(marker) && int.TryParse(File.ReadAllText(marker), out int listener) && Alive(listener))
            {
                using var process = Process.GetProcessById(listener);
                process.Kill(true);
            }
        }

        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
