using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class ShutdownProcessTests
{
    [Fact]
    public async Task Real_daemon_pause_drains_resume_cancels_and_paused_survives_restart()
    {
        using var home = new Home(true);
        using var daemon = home.Cli("daemon");
        Task<string> output = daemon.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = daemon.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Process? second = null;
        try
        {
            int first = await home.WaitForBusyAsync();
            using (var pause = home.Cli("runner", "pause", "fake"))
            {
                await pause.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, pause.ExitCode);
            }
            await WaitState(home, "Draining");
            Assert.True(Home.Alive(first));
            using (var resume = home.Cli("runner", "resume", "fake"))
            {
                await resume.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, resume.ExitCode);
            }
            await WaitState(home, "Busy");
            using (var pause = home.Cli("runner", "pause", "fake"))
            {
                await pause.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, pause.ExitCode);
            }
            await WaitState(home, "Draining");
            File.WriteAllText(Path.Combine(home.Root, "finish"), "");
            await WaitState(home, "Paused");
            Assert.True(await Home.WaitForExitAsync(first));
            using (var stop = home.Cli("stop"))
            {
                await stop.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, stop.ExitCode);
            }
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(daemon.ExitCode == 0, await error + await output);
            second = home.Cli("daemon");
            await WaitState(home, "Paused");
            Assert.True(await Home.WaitForExitAsync(first));
            File.Delete(Path.Combine(home.Root, "finish"));
            using (var resume = home.Cli("runner", "resume", "fake"))
            {
                await resume.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, resume.ExitCode);
            }
            int restarted = await home.WaitForBusyAsync();
            Assert.NotEqual(first, restarted);
        }
        finally
        {
            await home.CleanupAsync(second ?? daemon);
            if (second is not null) second.Dispose();
        }
    }

    [Fact]
    public async Task Real_daemon_cancels_one_job_and_the_runner_takes_the_next()
    {
        using var home = new Home();
        using var daemon = home.Cli("daemon");
        Task<string> output = daemon.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = daemon.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            int first = await home.WaitForBusyAsync();
            File.Delete(Path.Combine(home.Root, "listener-state", "started"));
            using (var cancel = home.Cli("runner", "cancel", "fake", "--yes"))
            {
                Task<string> message = cancel.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
                await cancel.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, cancel.ExitCode);
                Assert.Contains("Canceling job 'build' on fake.", await message);
            }
            Assert.True(await Home.WaitForExitAsync(first));
            Assert.NotEqual(first, await home.WaitForBusyAsync());
            Assert.False(daemon.HasExited);
            using var history = await home.HistoryAsync();
            Assert.Equal("Canceled", Assert.Single(history.RootElement.EnumerateArray()).GetProperty("result").GetString());
        }
        finally { await home.CleanupAsync(daemon); }
    }

    [Fact]
    public async Task Mcp_server_writes_only_protocol_messages_and_cancels_a_real_job()
    {
        using var home = new Home();
        string config = Path.Combine(home.Root, "config.json");
        File.WriteAllText(config, File.ReadAllText(config).Replace("{\"schemaVersion\":1", "{\"mcp\":{\"allowActions\":true},\"schemaVersion\":1", StringComparison.Ordinal));
        using var daemon = home.Cli("daemon");
        Task<string> output = daemon.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = daemon.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            int first = await home.WaitForBusyAsync();
            await WaitState(home, "Busy");
            using var mcp = home.Cli("mcp");
            Task<string> diagnostics = mcp.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            int id = 0;
            async Task<JsonElement> RequestAsync(string method, object parameters)
            {
                await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters }));
                await mcp.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
                string? line = await mcp.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                using var message = JsonDocument.Parse(line!);
                Assert.Equal(id, message.RootElement.GetProperty("id").GetInt32());
                return message.RootElement.GetProperty("result").Clone();
            }
            async Task<string> CallAsync(string name, object arguments)
            {
                JsonElement result = await RequestAsync("tools/call", new { name, arguments });
                Assert.False(result.TryGetProperty("isError", out JsonElement failed) && failed.GetBoolean(), result.ToString());
                return result.GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            await RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
            await mcp.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            using var jobs = JsonDocument.Parse(await CallAsync("get_current_job", new { }));
            JsonElement job = Assert.Single(jobs.RootElement.EnumerateArray());
            Assert.Equal("build", job.GetProperty("jobName").GetString());
            using var lines = JsonDocument.Parse(await CallAsync("get_recent_output", new { runner = "fake" }));
            Assert.NotEqual(0, lines.RootElement.GetArrayLength());
            File.Delete(Path.Combine(home.Root, "listener-state", "started"));
            Assert.Equal("Canceling the job on fake.", await CallAsync("cancel_job", new { runner = "fake", jobId = job.GetProperty("id").GetString() }));
            Assert.True(await Home.WaitForExitAsync(first));
            Assert.NotEqual(first, await home.WaitForBusyAsync());
            mcp.StandardInput.Close();
            await mcp.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(0, mcp.ExitCode);
            Assert.Equal("", await mcp.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken));
            Assert.Equal("", await diagnostics);
            Assert.False(daemon.HasExited);
        }
        finally { await home.CleanupAsync(daemon); }
    }

    private static async Task WaitState(Home home, string expected)
    {
        for (int i = 0; i < 100; i++)
        {
            using var status = await home.StatusAsync(TestContext.Current.CancellationToken);
            var runners = status.RootElement.GetProperty("snapshot").GetProperty("runners");
            if (runners.GetArrayLength() > 0 && runners[0].GetProperty("status").GetString() == expected) return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Fail("Runner never reached " + expected);
    }

    [Fact]
    public async Task Watch_force_reaches_fleet_when_error_writer_is_broken()
    {
        using var signals = new ShutdownSignals();
        using var cancellation = new CancellationTokenSource();
        var fleet = new Fleet();
        var source = new LocalDashboardSource(fleet, new Metrics(), new History(), new BuildPane.Core.Logging.LogHub(new BuildPane.Core.Redaction.SecretRedactor(), TimeProvider.System), new(), "1", TimeProvider.System);
        var host = new SupervisionHost(new Lock(), fleet, source, signals);
        var output = new CommandOutput(new TestConsole(), new BrokenWriter());
        var command = new WatchCommand(output, new Bridge(), host, new ConsoleKeyReader(), TimeProvider.System, signals);
        var running = command.ExecuteAsync(null!, new() { NoTui = true }, cancellation.Token);
        await fleet.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await fleet.Drain.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        signals.Force();
        await fleet.Forced.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Broken_plain_output_does_not_stop_log_processing()
    {
        var source = new BuildPane.Tests.Platform.TestSource();
        source.Publish(new LogEntry(1, DateTimeOffset.UtcNow, null, LogSource.BuildPane, LogSeverity.Info, "hello"));
        source.Complete("done");
        var streamer = new PlainTextStreamer(new BrokenWriter(), source, false);
        Assert.Equal("done", await streamer.RunAsync(TestContext.Current.CancellationToken));
    }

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
        Exception? failure = null;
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
        catch (Exception exception) { failure = exception; throw; }
        finally { await home.CleanupAsync(daemon, failure); }
    }

    [Fact]
    public async Task Linux_managed_daemon_can_retry_after_local_watch_releases_supervision()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This is the Linux systemd takeover scenario.");
        using var home = new Home();
        using var watch = home.Cli("watch", "--no-tui");
        Task<string> watchOutput = watch.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> watchError = watch.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Process? daemon = null;
        try
        {
            int first = await home.WaitForListenerAsync();
            using var refused = home.ManagedDaemon();
            Task<string> refusedError = refused.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await refused.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(1, refused.ExitCode);
            Assert.Contains("Another BuildPane process is supervising this home", await refusedError);
            Assert.True(Home.Alive(first));
            Assert.Equal(0, Kill(watch.Id, 15));
            await watch.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(0, watch.ExitCode);
            Assert.Contains("Running job", await watchOutput);
            Assert.DoesNotContain("Could not read valid configuration", await watchError);
            Assert.True(await Home.WaitForExitAsync(first));
            daemon = home.ManagedDaemon();
            Task<string> daemonOutput = daemon.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> daemonError = daemon.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            int second = await home.WaitForBusyAsync();
            Assert.NotEqual(first, second);
            Assert.Equal(daemon.Id, await home.DaemonPidAsync());
            using var stop = home.Cli("stop", "--force");
            await stop.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(0, stop.ExitCode);
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(0, daemon.ExitCode);
            Assert.Contains("Daemon started.", await daemonOutput);
            Assert.Equal("", await daemonError);
        }
        finally
        {
            await home.CleanupAsync(daemon);
            if (!watch.HasExited) watch.Kill(true);
            daemon?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unix_terminal_close_stops_watch_and_saves_history(bool tui)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Pseudo-terminals are only available on Unix.");
        using var home = new Home();
        using var python = home.Terminal(tui);
        Task<string> output = python.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = python.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Exception? failure = null;
        try
        {
            int listener = await home.WaitForListenerAsync();
            await home.WaitForDashboardAsync(tui);
            await python.StandardInput.WriteLineAsync("close".AsMemory(), TestContext.Current.CancellationToken);
            await python.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
            await python.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.True(python.ExitCode == 0, await error);
            Assert.Contains("exit=0", await output);
            Assert.True(await Home.WaitForExitAsync(listener));
            using var history = await home.HistoryAsync();
            var job = Assert.Single(history.RootElement.EnumerateArray());
            Assert.Equal("Canceled", job.GetProperty("result").GetString());
        }
        catch (Exception exception) { failure = exception; throw; }
        finally { await home.CleanupAsync(python, failure); }
    }

    [Fact]
    public async Task Unix_attached_terminal_close_detaches_without_stopping_daemon_listener_or_job()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Pseudo-terminals are only available on Unix.");
        using var home = new Home();
        using var daemon = home.Cli("daemon");
        Task<string> daemonOutput = daemon.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> daemonError = daemon.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Exception? failure = null;
        try
        {
            int listener = await home.WaitForBusyAsync();
            int daemonPid = await home.DaemonPidAsync();
            using var python = home.Terminal(true);
            Task<string> output = python.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> error = python.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await home.WaitForDashboardAsync(true);
            await python.StandardInput.WriteLineAsync("close".AsMemory(), TestContext.Current.CancellationToken);
            await python.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
            await python.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(python.ExitCode == 0, await error);
            Assert.Contains("exit=0", await output);
            Assert.True(Home.Alive(daemonPid));
            Assert.True(Home.Alive(listener));
            Assert.Equal(listener, await home.WaitForBusyAsync());
            using var history = await home.HistoryAsync();
            Assert.Empty(history.RootElement.EnumerateArray());
        }
        catch (Exception exception) { failure = exception; throw; }
        finally { await home.CleanupAsync(daemon, failure); }
    }

    [Fact]
    public async Task Captured_start_exits_and_daemon_survives_its_caller()
    {
        using var home = new Home();
        using var start = home.Cli("start");
        Task<string> output = start.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = start.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Exception? failure = null;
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
            Assert.Contains("Daemon stopped", await stopOutput);
            Assert.True(await Home.WaitForExitAsync(listener));
            Assert.True(await Home.WaitForExitAsync(daemon));
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            await home.CleanupAsync(original: failure);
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
    public async Task Windows_parent_pid_finds_the_owner_without_status()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows process snapshots are only available on Windows.");
        using var home = new Home();
        using var child = home.Cli("status", "--json");
        Assert.Equal(Environment.ProcessId, ParentPid(child.Id));
        await child.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Cleanup_waits_for_the_owned_listener_before_returning()
    {
        using var home = new Home();
        using var listener = home.Listener();
        await home.WaitForListenerAsync();
        await home.CleanupAsync();
        Assert.True(listener.HasExited);
        home.Dispose();
        Assert.False(Directory.Exists(home.Root));
    }

    [Fact]
    public async Task Status_deadline_preserves_the_last_snapshot()
    {
        using var home = new Home();
        int calls = 0;
        async Task<JsonDocument> Status(CancellationToken token)
        {
            if (++calls == 1) return JsonDocument.Parse("""{"daemonRunning":false,"detail":"last-state"}""");
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => home.DaemonPidAsync(TimeSpan.FromMilliseconds(300), Status));
        Assert.Contains("last-state", exception.Message);
        await home.CleanupAsync();
    }

    [Fact]
    public async Task Busy_deadline_reports_status_cancellation_when_no_snapshot_exists()
    {
        using var home = new Home();
        string marker = Path.Combine(home.Root, "listener-state", "started");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        await File.WriteAllTextAsync(marker, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), TestContext.Current.CancellationToken);
        async Task<JsonDocument> Status(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => home.WaitForBusyAsync(TimeSpan.FromMilliseconds(300), Status));
        Assert.Contains("CanceledException", exception.Message);
        await home.CleanupAsync();
    }

    [Fact]
    public async Task Cleanup_continues_after_a_failed_process_and_preserves_original_failure()
    {
        using var home = new Home();
        using var first = home.Listener();
        await home.WaitForListenerAsync();
        using var second = home.Listener();
        var original = new InvalidOperationException("original failure");
        var timeout = new TimeoutException("simulated process timeout");
        async Task Terminate(Process process)
        {
            if (process.Id == first.Id) throw timeout;
            await Home.KillAndWaitAsync(process);
        }
        var exception = await Assert.ThrowsAsync<AggregateException>(() => home.CleanupAsync(original: original, terminate: Terminate));
        Assert.Same(original, exception.InnerExceptions[0]);
        Assert.Contains(timeout, exception.InnerExceptions);
        Assert.True(second.HasExited);
        await home.CleanupAsync();
    }

    [Fact]
    public async Task Windows_console_close_stops_listener_and_saves_history()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows console close is only available on Windows.");
        using var home = new Home();
        string title = "BuildPane probe " + Guid.NewGuid().ToString("N");
        Exception? failure = null;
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
        catch (Exception exception) { failure = exception; throw; }
        finally { await home.CleanupAsync(original: failure); }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)] private static extern int Kill(int pid, int signal);
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? className, string windowName);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr first, IntPtr second);
    [DllImport("kernel32.dll", EntryPoint = "CreateToolhelp32Snapshot", SetLastError = true)] private static extern IntPtr Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool First(IntPtr snapshot, ref Entry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Next(IntPtr snapshot, ref Entry entry);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    private static int? ParentPid(int pid)
    {
        IntPtr snapshot = Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return null;
        try
        {
            var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>() };
            if (First(snapshot, ref entry))
            {
                do { if (entry.Id == pid) return (int)entry.Parent; } while (Next(snapshot, ref entry));
            }
            return null;
        }
        finally { CloseHandle(snapshot); }
    }

    private sealed class BrokenWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("closed terminal");
        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) => throw new IOException("closed terminal");
    }

    private sealed class Fleet : IRunnerFleet
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Drain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Forced { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<RunnerState> States => [];
        public Task StartAsync(CancellationToken cancellationToken = default) { Started.TrySetResult(); return Task.CompletedTask; }
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
        {
            if (mode == StopMode.CancelJobs) { Forced.TrySetResult(); return Task.CompletedTask; }
            Drain.TrySetResult();
            return Forced.Task.WaitAsync(cancellationToken);
        }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Lock : ISupervisorLock
    {
        public IDisposable? TryAcquire() => new Lease();
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => new Lease();
        public bool IsHeld() => false;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class Bridge : IRunnerBridge
    {
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new BridgeConnection(BridgeConnectStatus.NotRunning));
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Metrics : IHostMetricsProvider
    {
        public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new HostMetricsSnapshot { SampledAt = DateTimeOffset.UtcNow });
    }

    private sealed class History : IRunHistoryStore
    {
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<JobExecution>>([]);
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult(RunHistorySummary.Empty);
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class Home : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "bp-shutdown-" + Guid.NewGuid().ToString("N")[..10]);
        private readonly string fixture = AppContext.BaseDirectory;
        private readonly List<Process> owned = [];
        private readonly bool finish;

        internal string Root => root;

        internal Home(bool finish = false)
        {
            this.finish = finish;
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

        internal Process Cli(params string[] args) => Cli(false, args);

        internal Process ManagedDaemon() => Cli(true, ["daemon"]);

        private Process Cli(bool managed, string[] args)
        {
            string name = OperatingSystem.IsWindows() ? "buildpane.exe" : "buildpane";
            string executable = Path.Combine(fixture, name);
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                RedirectStandardInput = args[0] == "mcp" };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            info.Environment["BUILDPANE_HOME"] = root;
            info.Environment[TestRunnerLocks.EnvironmentVariable] = TestRunnerLocks.DirectoryFor(root);
            info.Environment["FAKE_LISTENER_SCENARIO"] = "drain";
            info.Environment["FAKE_LISTENER_STATE"] = Path.Combine(root, "listener-state");
            if (finish) info.Environment["FAKE_LISTENER_FINISH_FILE"] = Path.Combine(root, "finish");
            if (managed) info.Environment["BUILDPANE_SERVICE"] = "1";
            var process = Process.Start(info)!;
            owned.Add(process);
            return process;
        }

        internal Process Listener()
        {
            string executable = Path.Combine(root, "runner", "bin", OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener");
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "run" } };
            info.Environment["FAKE_LISTENER_SCENARIO"] = "drain";
            info.Environment["FAKE_LISTENER_STATE"] = Path.Combine(root, "listener-state");
            var process = Process.Start(info)!;
            owned.Add(process);
            return process;
        }

        internal Process Terminal(bool tui)
        {
            string script = Path.Combine(root, "terminal.py");
            File.WriteAllText(script, """
                import fcntl, os, pty, select, sys, termios
                exe, mode, root = sys.argv[1:4]
                pid, master = pty.fork()
                if pid == 0:
                    fcntl.ioctl(0, termios.TIOCSCTTY, 0)
                    os.tcsetpgrp(0, os.getpgrp())
                    os.execv(exe, [exe, 'watch'] + (['--no-tui'] if mode == 'plain' else []))
                with open(os.path.join(root, 'watcher.pid'), 'w') as marker:
                    marker.write(str(pid))
                captured = b''
                while True:
                    ready, _, _ = select.select([sys.stdin, master], [], [])
                    if sys.stdin in ready: break
                    if master in ready:
                        try:
                            data = os.read(master, 4096)
                            if not data: break
                            captured += data
                            if b'BuildPane' in captured and (b'Local' in captured or b'Attached to Daemon' in captured):
                                with open(os.path.join(root, 'dashboard.drawn'), 'w') as marker:
                                    marker.write('drawn')
                        except OSError: break
                os.close(master)
                _, status = os.waitpid(pid, 0)
                print('exit=' + str(os.waitstatus_to_exitcode(status)), flush=True)
                """);
            var info = new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (string arg in new[] { script, Path.Combine(fixture, "buildpane"), tui ? "tui" : "plain", root }) info.ArgumentList.Add(arg);
            info.Environment["TERM"] = "xterm";
            info.Environment.Remove("GITHUB_ACTIONS");
            info.Environment.Remove("CI");
            info.Environment["BUILDPANE_HOME"] = root;
            info.Environment[TestRunnerLocks.EnvironmentVariable] = TestRunnerLocks.DirectoryFor(root);
            info.Environment["FAKE_LISTENER_SCENARIO"] = "drain";
            info.Environment["FAKE_LISTENER_STATE"] = Path.Combine(root, "listener-state");
            var process = Process.Start(info)!;
            owned.Add(process);
            return process;
        }

        internal async Task WaitForDashboardAsync(bool tui)
        {
            if (!tui) { await Task.Delay(300, TestContext.Current.CancellationToken); return; }
            string marker = Path.Combine(root, "dashboard.drawn");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, TestContext.Current.CancellationToken);
            while (!File.Exists(marker)) await Task.Delay(50, linked.Token);
        }

        internal async Task<int> WaitForListenerAsync()
        {
            string marker = Path.Combine(root, "listener-state", "started");
            for (int i = 0; i < 150; i++)
            {
                if (File.Exists(marker))
                {
                    try { return int.Parse(await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken), System.Globalization.CultureInfo.InvariantCulture); }
                    catch (IOException) { }
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            throw new TimeoutException("The fake listener never started.");
        }

        internal Process ConsoleDaemon(string title)
        {
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") { UseShellExecute = false };
            foreach (string value in new[] { "/d", "/s", "/c", "start", title, Path.Combine(fixture, "buildpane.exe"), "daemon" })
                info.ArgumentList.Add(value);
            info.Environment["BUILDPANE_HOME"] = root;
            info.Environment[TestRunnerLocks.EnvironmentVariable] = TestRunnerLocks.DirectoryFor(root);
            info.Environment["FAKE_LISTENER_SCENARIO"] = "drain";
            info.Environment["FAKE_LISTENER_STATE"] = Path.Combine(root, "listener-state");
            var process = Process.Start(info)!;
            owned.Add(process);
            return process;
        }

        internal async Task<int> WaitForBusyAsync(TimeSpan? timeout = null, Func<CancellationToken, Task<JsonDocument>>? status = null)
        {
            string marker = Path.Combine(root, "listener-state", "started");
            bool realStatus = status is null;
            status ??= StatusAsync;
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, TestContext.Current.CancellationToken);
            string? last = null;
            while (!linked.IsCancellationRequested)
            {
                if (File.Exists(marker))
                {
                    try
                    {
                        using var snapshot = await status(linked.Token);
                        var runners = snapshot.RootElement.GetProperty("snapshot").GetProperty("runners");
                        last = snapshot.RootElement.ToString();
                        if (runners.GetArrayLength() > 0 && runners[0].GetProperty("status").GetString() == "Busy" &&
                            int.TryParse(await File.ReadAllTextAsync(marker, linked.Token), out int listener))
                        {
                            if (realStatus) Assert.True(File.Exists(TestRunnerLocks.PathFor(root, Path.Combine(root, "runner"))));
                            return listener;
                        }
                    }
                    catch (Exception e) when (e is TimeoutException or InvalidOperationException or IOException or JsonException or KeyNotFoundException) { last = e.ToString(); }
                    catch (OperationCanceledException e) when (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
                    { last ??= e.ToString(); break; }
                }
                try { await Task.Delay(100, linked.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested) { break; }
            }
            throw new TimeoutException($"The fake listener never became busy. Last status: {last}");
        }

        internal async Task<int> DaemonPidAsync(TimeSpan? timeout = null, Func<CancellationToken, Task<JsonDocument>>? status = null)
        {
            status ??= StatusAsync;
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, TestContext.Current.CancellationToken);
            string? last = null;
            while (!linked.IsCancellationRequested)
            {
                try
                {
                    using var snapshot = await status(linked.Token);
                    if (snapshot.RootElement.GetProperty("daemonRunning").GetBoolean())
                        return snapshot.RootElement.GetProperty("snapshot").GetProperty("processId").GetInt32();
                    last = snapshot.RootElement.ToString();
                }
                catch (Exception e) when (e is TimeoutException or InvalidOperationException or IOException or JsonException or KeyNotFoundException) { last = e.ToString(); }
                catch (OperationCanceledException e) when (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
                { last ??= e.ToString(); break; }
                try { await Task.Delay(100, linked.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested) { break; }
            }
            throw new TimeoutException($"Could not determine the daemon PID. Last status: {last}");
        }

        private async Task<int?> TryDaemonPidAsync()
        {
            try
            {
                using var status = await StatusAsync(TestContext.Current.CancellationToken);
                return status.RootElement.GetProperty("daemonRunning").GetBoolean() ?
                    status.RootElement.GetProperty("snapshot").GetProperty("processId").GetInt32() : null;
            }
            catch (Exception e) when (e is TimeoutException or InvalidOperationException or IOException or JsonException or KeyNotFoundException) { return null; }
        }

        internal async Task<JsonDocument> StatusAsync(CancellationToken cancellationToken)
        {
            var process = Cli("status", "--json");
            Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
            try { await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken); }
            finally { if (!process.HasExited) await KillAndWaitAsync(process); }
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
            catch (InvalidOperationException) { return false; }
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

        internal async Task CleanupAsync(Process? daemon = null, Exception? original = null, Func<Process, Task>? terminate = null)
        {
            terminate ??= KillAndWaitAsync;
            var failures = new List<Exception>();
            var attempted = new HashSet<int>();
            async Task KillAsync(Process process)
            {
                if (!attempted.Add(process.Id)) return;
                try { await terminate(process); }
                catch (Exception exception) when (exception is TimeoutException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { failures.Add(exception); }
            }
            int? daemonPid = null;
            string watcher = Path.Combine(root, "watcher.pid");
            if (File.Exists(watcher) && int.TryParse(await File.ReadAllTextAsync(watcher), out int watchPid) && Alive(watchPid))
            {
                using var process = Process.GetProcessById(watchPid);
                if (process.ProcessName.Equals("buildpane", StringComparison.OrdinalIgnoreCase)) await KillAsync(process);
            }
            try
            {
                daemonPid = await TryDaemonPidAsync();
                if (daemonPid is not null)
                {
                    using var stop = Cli("stop", "--force");
                    await stop.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                }
            }
            catch (Exception exception) when (exception is TimeoutException or InvalidOperationException or IOException) { }
            if (daemon is not null && !daemon.HasExited) await KillAsync(daemon);
            string marker = Path.Combine(root, "listener-state", "started");
            int? listenerPid = File.Exists(marker) && int.TryParse(File.ReadAllText(marker), out int value) ? value : null;
            if (listenerPid is int listener) daemonPid ??= OperatingSystem.IsWindows() ? ParentPid(listener) : await UnixParentAsync(listener);
            if (daemonPid is int pid && Alive(pid))
            {
                using var process = Process.GetProcessById(pid);
                if (process.ProcessName.Equals("buildpane", StringComparison.OrdinalIgnoreCase)) await KillAsync(process);
            }
            if (listenerPid is int child && Alive(child))
            {
                using var process = Process.GetProcessById(child);
                if (process.ProcessName.Equals("Runner.Listener", StringComparison.OrdinalIgnoreCase)) await KillAsync(process);
            }
            foreach (var process in owned)
            {
                try { if (Alive(process.Id)) await KillAsync(process); }
                catch (InvalidOperationException) { }
            }
            if (failures.Count > 0)
            {
                if (original is not null) failures.Insert(0, original);
                throw new AggregateException("Process cleanup failed.", failures);
            }
        }

        internal static async Task KillAndWaitAsync(Process process)
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        private static async Task<int?> UnixParentAsync(int pid)
        {
            if (OperatingSystem.IsLinux())
            {
                string file = "/proc/" + pid + "/status";
                if (!File.Exists(file)) return null;
                string? line = (await File.ReadAllLinesAsync(file)).FirstOrDefault(value => value.StartsWith("PPid:", StringComparison.Ordinal));
                return line is not null && int.TryParse(line[5..].Trim(), out int parent) ? parent : null;
            }
            using var ps = Process.Start(new ProcessStartInfo("ps") { UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { "-o", "ppid=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture) } });
            if (ps is null) return null;
            string text = await ps.StandardOutput.ReadToEndAsync();
            await ps.WaitForExitAsync();
            return int.TryParse(text.Trim(), out int result) ? result : null;
        }

        public void Dispose()
        {
            foreach (var process in owned) process.Dispose();
            TestRunnerLocks.Delete(root, Path.Combine(root, "runner"));
            if (!Directory.Exists(root)) return;
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(root, true); return; }
                catch (Exception exception) when (OperatingSystem.IsWindows() && attempt < 20 &&
                    (exception is UnauthorizedAccessException or IOException) &&
                    (exception.HResult & 0xffff) is 5 or 32 or 33)
                { Thread.Sleep(100); }
            }
        }
    }
}
