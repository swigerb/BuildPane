using System.Diagnostics;
using System.Text.Json;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Tests.Integration;

public sealed class InteractiveDashboardTests
{
    private static readonly string[] RunnerNames = ["first", "second"];
    private static readonly string[] FakeExtensions = [".dll", ".runtimeconfig.json", ".deps.json"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_dashboard_tracks_a_job_hotkeys_resize_and_quit(bool attached)
    {
        using var home = new Home();
        Process? daemon = null;
        PseudoTerminal? terminal = null;
        bool stopped = false;
        try
        {
            if (attached)
            {
                daemon = home.Cli("daemon");
                await WaitAsync(async () =>
                {
                    using var status = await home.StatusAsync();
                    return status.RootElement.GetProperty("daemonRunning").GetBoolean();
                }, "daemon readiness");
            }
            terminal = home.Terminal();
            await terminal.WaitAsync(text => text.Contains("BuildPane", StringComparison.Ordinal) && text.Contains("Listening", StringComparison.Ordinal) &&
                text.Contains(attached ? "Attached to Daemon" : "Local", StringComparison.Ordinal), "listening dashboard and mode", TestContext.Current.CancellationToken);
            await WaitAsync(home.ListenersStarted, "both fake listeners to write their PID markers");
            File.WriteAllText(home.Start, "");
            await terminal.WaitAsync(text => text.Contains("Running job: build", StringComparison.Ordinal) || text.Contains("Job: build", StringComparison.Ordinal), "running job", TestContext.Current.CancellationToken);
            home.WriteHook();
            home.WriteWorker("JobId=" + home.JobId.ToString("D"), "Processing step: DisplayName='Checkout'");
            await terminal.WaitAsync(text => text.Contains("octo/dashboard", StringComparison.Ordinal) && text.Contains("Checkout", StringComparison.Ordinal), "job metadata and active step", TestContext.Current.CancellationToken);
            home.WritePage("screen log line");
            await terminal.WaitAsync(text => text.Contains("screen log line", StringComparison.Ordinal), "step log on screen", TestContext.Current.CancellationToken);
            for (int index = 1; index <= 20; index++) home.WritePage($"scroll-{index}");
            home.WritePage("screen log line");
            await terminal.WaitAsync(text => text.Contains("scroll-20", StringComparison.Ordinal) && text.Contains("screen log line", StringComparison.Ordinal), "scrollback fixture", TestContext.Current.CancellationToken);

            await terminal.SendAsync("p");
            await terminal.WaitAsync(text => text.Contains("[PAUSED ", StringComparison.Ordinal), "pause badge", TestContext.Current.CancellationToken);
            await terminal.SendAsync("\e[A");
            await terminal.WaitAsync(text => text.Contains("[PAUSED 1/", StringComparison.Ordinal), "arrow scroll", TestContext.Current.CancellationToken);
            await terminal.SendAsync("\e[B");
            await terminal.WaitAsync(text => text.Contains("[PAUSED 0/", StringComparison.Ordinal), "arrow back to tail", TestContext.Current.CancellationToken);
            await terminal.SendAsync("\e[5~");
            await terminal.WaitAsync(text => text.Contains("[PAUSED ", StringComparison.Ordinal) && !text.Contains("[PAUSED 0/", StringComparison.Ordinal), "page scroll", TestContext.Current.CancellationToken);
            await terminal.SendAsync("\e[6~");
            await terminal.WaitAsync(text => text.Contains("[PAUSED 0/", StringComparison.Ordinal), "page back to tail", TestContext.Current.CancellationToken);
            home.WritePage("paused log line");
            await WaitAsync(() => File.ReadAllText(home.Page).Contains("paused log line", StringComparison.Ordinal), "worker fixture");
            await Task.Delay(TimeSpan.FromMilliseconds(750), TestContext.Current.CancellationToken);
            await terminal.WaitAsync(text => text.Contains("[PAUSED ", StringComparison.Ordinal), "pause remains active after the log", TestContext.Current.CancellationToken);
            Assert.DoesNotContain("paused log line", terminal.Text);
            await terminal.SendAsync("p");
            await terminal.WaitAsync(text => text.Contains("[LIVE]", StringComparison.Ordinal) && text.Contains("paused log line", StringComparison.Ordinal), "resumed log", TestContext.Current.CancellationToken);
            await terminal.SendAsync("p");
            await terminal.WaitAsync(text => text.Contains("[PAUSED ", StringComparison.Ordinal), "pause again", TestContext.Current.CancellationToken);
            await terminal.SendAsync("\e[4~");
            await terminal.WaitAsync(text => text.Contains("[LIVE]", StringComparison.Ordinal), "End returns to live", TestContext.Current.CancellationToken);
            await terminal.SendAsync("f");
            await terminal.WaitAsync(text => text.Contains("[WARN/ERR]", StringComparison.Ordinal) && !text.Contains("screen log line", StringComparison.Ordinal), "filter badge and filtered output", TestContext.Current.CancellationToken);
            home.WritePage("##[warning] visible warning");
            await terminal.WaitAsync(text => text.Contains("visible warning", StringComparison.Ordinal), "warning after filtering", TestContext.Current.CancellationToken);
            await terminal.SendAsync("f");
            await terminal.WaitAsync(text => text.Contains("[ALL]", StringComparison.Ordinal), "all output filter", TestContext.Current.CancellationToken);

            await terminal.SendAsync("h");
            await terminal.WaitAsync(text => text.Contains("History & Stats", StringComparison.Ordinal) && text.Contains("No recent builds", StringComparison.Ordinal), "history overlay", TestContext.Current.CancellationToken);
            await terminal.SendAsync("h");
            await terminal.WaitAsync(text => text.Contains("Active Job & Step Pipeline", StringComparison.Ordinal), "closing history", TestContext.Current.CancellationToken);
            await terminal.SendAsync("?");
            await terminal.WaitAsync(text => text.Contains("Keyboard shortcuts", StringComparison.Ordinal) && text.Contains("Pause / Resume", StringComparison.Ordinal), "help overlay", TestContext.Current.CancellationToken);
            await terminal.SendAsync("?");
            await terminal.WaitAsync(text => text.Contains("Active Job & Step Pipeline", StringComparison.Ordinal), "closing help", TestContext.Current.CancellationToken);
            await terminal.SendAsync("n");
            await terminal.WaitAsync(text => text.Contains("[first]", StringComparison.Ordinal), "first focused runner", TestContext.Current.CancellationToken);
            await terminal.SendAsync("n");
            await terminal.WaitAsync(text => text.Contains("[second]", StringComparison.Ordinal), "second focused runner", TestContext.Current.CancellationToken);
            await terminal.SendAsync("n");
            await terminal.WaitAsync(text => text.Contains("Checkout", StringComparison.Ordinal), "return to first runner", TestContext.Current.CancellationToken);

            await terminal.ResizeAsync(80, 24);
            await terminal.WaitAsync(text => text.Contains("Checkout", StringComparison.Ordinal) && text.Contains(attached ? "[Q]Detach" : "[Q]Quit", StringComparison.Ordinal) &&
                text.Split('\n').Any(line => line.Contains("Checkout", StringComparison.Ordinal) &&
                    (line.LastIndexOf('|') >= 70 || line.LastIndexOf('│') >= 70)) &&
                !text.Contains("Fleet / Host / Recent Runs", StringComparison.Ordinal), "narrow dashboard", TestContext.Current.CancellationToken);
            await terminal.ResizeAsync(160, 45);
            await terminal.WaitAsync(text => text.Contains("Checkout", StringComparison.Ordinal) && text.Contains("Fleet / Host / Recent Runs", StringComparison.Ordinal)
                && text.Split('\n').Where(line => line.Contains("Runner first", StringComparison.Ordinal)).All(line =>
                    line.IndexOf('|', 1) is < 0 or >= 90 && line.IndexOf('│', 1) is < 0 or >= 90), "wide dashboard without stale borders", TestContext.Current.CancellationToken);

            if (attached)
            {
                await terminal.SendAsync("q");
                Assert.Equal(0, await terminal.WaitForExitAsync(TestContext.Current.CancellationToken));
                Assert.False(daemon!.HasExited);
                using var status = await home.StatusAsync();
                Assert.Equal("Busy", status.RootElement.GetProperty("snapshot").GetProperty("runners")[0].GetProperty("status").GetString());
                await terminal.DisposeAsync();
                terminal = home.Terminal();
                await terminal.WaitAsync(text => text.Contains("Checkout", StringComparison.Ordinal), "reattached dashboard", TestContext.Current.CancellationToken);
            }
            home.WriteWorker("Step result: Succeeded", "Processing step: DisplayName='Verify'", "Step result: Succeeded");
            await terminal.WaitAsync(text => text.Split('\n').Any(line => line.Contains("Verify", StringComparison.Ordinal) && (line.Contains('✓') || line.Contains('+'))), "completed second step", TestContext.Current.CancellationToken);
            File.WriteAllText(home.Finish, "");
            await terminal.WaitAsync(text => text.Contains("Last: ✓ build", StringComparison.Ordinal) || text.Contains("Last: + build", StringComparison.Ordinal), "final result", TestContext.Current.CancellationToken);
            await terminal.SendAsync("q");
            Assert.Equal(0, await terminal.WaitForExitAsync(TestContext.Current.CancellationToken));
            if (attached) Assert.False(daemon!.HasExited);
            await WaitAsync(async () =>
            {
                using var history = await home.HistoryAsync();
                return history.RootElement.EnumerateArray().Any(job => job.GetProperty("result").GetString() == "Succeeded");
            }, "saved successful history");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(terminal?.Diagnostic() ?? "No terminal started.", exception);
        }
        finally
        {
            try { if (terminal is not null) await terminal.DisposeAsync(); }
            finally
            {
                try
                {
                    if (daemon is not null)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        try
                        {
                            if (!daemon.HasExited) await home.StopDaemonAsync(cleanup.Token);
                            await daemon.WaitForExitAsync(cleanup.Token);
                            stopped = true;
                        }
                        finally
                        {
                            try
                            {
                                if (!daemon.HasExited) daemon.Kill(true);
                                using var killCleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                                await daemon.WaitForExitAsync(killCleanup.Token);
                            }
                            finally { daemon.Dispose(); }
                        }
                    }
                }
                finally { await home.StopListenersAsync(stopped); }
            }
        }
    }

    private static async Task WaitAsync(Func<bool> condition, string label)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try { while (!condition()) await Task.Delay(25, deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Condition was not met: " + label); }
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, string label)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try { while (!await condition()) await Task.Delay(25, deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Condition was not met: " + label); }
    }

    private sealed class Home : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "bp-terminal-" + Guid.NewGuid().ToString("N")[..10]);
        internal string Start => Path.Combine(Root, "start");
        internal string Finish => Path.Combine(Root, "finish");
        internal string Worker => Path.Combine(Root, "first", "_diag", "Worker_1.log");
        internal string Page => Path.Combine(Root, "first", "_diag", "pages", $"1_{JobId:D}_1.log");
        internal Guid JobId { get; } = Guid.NewGuid();
        internal Dictionary<string, string?> Environment => new() { ["BUILDPANE_HOME"] = Root, ["FAKE_LISTENER_SCENARIO"] = "success",
            ["FAKE_LISTENER_START_FILE"] = Start, ["FAKE_LISTENER_FINISH_FILE"] = Finish, ["FAKE_LISTENER_STATE"] = Path.Combine(Root, "listener"),
            [TestRunnerLocks.EnvironmentVariable] = TestRunnerLocks.DirectoryFor(Root) };
        private readonly AppPaths paths;

        internal Home()
        {
            paths = new(Root);
            paths.EnsureCreated();
            Directory.CreateDirectory(Path.Combine(Root, "first", "_diag", "pages"));
            var runners = RunnerNames.Select(name =>
            {
                string install = Path.Combine(Root, name);
                string bin = Path.Combine(install, "bin");
                Directory.CreateDirectory(bin);
                string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
                string listener = Path.Combine(bin, "Runner.Listener" + suffix);
                File.Copy(Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener" + suffix), listener);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(listener, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                foreach (string extension in FakeExtensions)
                    File.Copy(Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener" + extension), Path.Combine(bin, "BuildPane.FakeListener" + extension));
                return new RunnerProfile { Id = name, Name = name, Scope = RunnerScope.Repository, Target = "octo/dashboard", InstallDirectory = install };
            }).ToArray();
            var config = new BuildPaneConfig { Runners = runners };
            new JsonConfigStore(paths).UpdateAsync(_ => config, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        }

        internal PseudoTerminal Terminal()
        {
            return PseudoTerminal.Start(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "buildpane.exe" : "buildpane"), ["watch"], Environment, 120, 40);
        }

        internal Process Cli(params string[] args)
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "buildpane.exe" : "buildpane"))
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            foreach (var pair in Environment) start.Environment[pair.Key] = pair.Value;
            var process = Process.Start(start)!;
            if (args[0] == "daemon")
            {
                _ = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
            }
            return process;
        }

        internal async Task<JsonDocument> StatusAsync()
        {
            using var process = Cli("status", "--json");
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            return JsonDocument.Parse(await output);
        }

        internal async Task<JsonDocument> HistoryAsync()
        {
            using var process = Cli("history", "--json");
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            return JsonDocument.Parse(await output);
        }

        internal bool ListenersStarted()
        {
            string directory = Path.Combine(Root, "listener");
            return Directory.Exists(directory) && Directory.EnumerateFiles(directory, "pid-*").Count() >= 2 &&
                RunnerNames.All(name => File.Exists(TestRunnerLocks.PathFor(Root, Path.Combine(Root, name))));
        }

        internal async Task StopDaemonAsync(CancellationToken token)
        {
            using var process = Cli("stop", "--force");
            Task<string> output = process.StandardOutput.ReadToEndAsync(token);
            Task<string> error = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException($"Stop failed ({process.ExitCode}): {await output}\n{await error}");
        }

        internal void WriteHook()
        {
            string directory = Path.Combine(paths.EventsDirectory, "first");
            Directory.CreateDirectory(directory);
            var value = new HookEvent { Kind = HookEventKind.JobStarted, RunnerId = "first", Timestamp = DateTimeOffset.UtcNow, Repository = "octo/dashboard",
                Workflow = "CI", Job = "build", RunId = "123", RunNumber = "45", RefName = "feature/dashboard", Sha = "abcdef12345678", Actor = "octocat" };
            File.WriteAllText(Path.Combine(directory, "start.json"), JsonSerializer.Serialize(value, WireJsonContext.Default.HookEvent));
        }

        internal void WriteWorker(params string[] lines)
        {
            File.AppendAllLines(Worker, lines.Select(line => $"[{DateTime.UtcNow:O} INFO] {line}"));
        }

        internal void WritePage(string line)
        {
            File.AppendAllLines(Page, [$"{DateTime.UtcNow:O} {line}"]);
        }

        internal async Task StopListenersAsync(bool expectStopped)
        {
            string directory = Path.Combine(Root, "listener");
            if (!Directory.Exists(directory)) return;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var failures = new List<Exception>();
            foreach (string marker in Directory.EnumerateFiles(directory, "pid-*"))
            {
                if (!int.TryParse(Path.GetFileName(marker)[4..], out int child)) continue;
                try
                {
                    using var process = Process.GetProcessById(child);
                    if (!process.ProcessName.StartsWith("Runner.Listener", StringComparison.Ordinal)) continue;
                    if (!process.HasExited)
                    {
                        if (expectStopped) failures.Add(new IOException($"Fake listener {child} still running after daemon stop completed."));
                        process.Kill(true);
                    }
                    await process.WaitForExitAsync(cleanup.Token);
                }
                catch (ArgumentException) { }
                catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
                {
                    failures.Add(new IOException($"Fake listener {child} did not exit after cleanup.", exception));
                }
            }
            if (failures.Count != 0) throw new AggregateException(failures);
        }

        public void Dispose()
        {
            foreach (string name in RunnerNames)
            {
                string path = TestRunnerLocks.PathFor(Root, Path.Combine(Root, name));
                if (!OperatingSystem.IsWindows()) { TestRunnerLocks.DeleteFile(path); continue; }
                var timer = Stopwatch.StartNew();
                while (true)
                {
                    try { TestRunnerLocks.DeleteFile(path); break; }
                    catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(3)) { Thread.Sleep(25); }
                }
            }
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (IOException) { }
        }
    }
}
