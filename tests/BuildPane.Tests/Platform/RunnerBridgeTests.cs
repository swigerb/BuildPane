using System.IO.Pipes;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Platform.Ipc;

namespace BuildPane.Tests.Platform;

public sealed class RunnerBridgeTests
{
    [Theory]
    [InlineData(true, 103)]
    [InlineData(false, 107)]
    public void Unix_socket_limit_counts_utf8_bytes_and_reserves_the_terminating_nul(bool macOS, int limit)
    {
        string root = Path.Combine(Path.GetTempPath(), "bridge");
        string suffix = Path.DirectorySeparatorChar + "bridge.sock";
        int available = limit - System.Text.Encoding.UTF8.GetByteCount(root + suffix);
        string exact = root + new string('a', available);
        Assert.Null(BridgeTransport.SocketPathProblem(exact, macOS));
        string unicode = root + new string('a', available - 1) + "é";
        Assert.Equal(limit + 1, System.Text.Encoding.UTF8.GetByteCount(BridgeTransport.SocketPath(unicode)));
        string problem = Assert.IsType<string>(BridgeTransport.SocketPathProblem(unicode, macOS));
        Assert.Contains((limit + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " UTF-8 bytes", problem);
        Assert.Contains("limit " + limit.ToString(System.Globalization.CultureInfo.InvariantCulture), problem);
        Assert.Contains("BUILDPANE_HOME", problem);
        if (!macOS) Assert.Contains("XDG_RUNTIME_DIR", problem);
    }

    [Fact]
    public async Task Overlong_unix_socket_is_not_running_but_fails_before_starting_a_server()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Named pipes do not have a Unix socket path limit.");
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), new string('a', 120)));
        var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
        var connect = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var serve = await Assert.ThrowsAsync<BuildPaneException>(() => bridge.ServeAsync(new TestSource(), TestContext.Current.CancellationToken));
        Assert.Equal(BridgeConnectStatus.NotRunning, connect.Status);
        Assert.Null(connect.Source);
        Assert.Contains("BUILDPANE_HOME", serve.Message);
    }

    [Fact]
    public void Native_stat_layouts_match_the_supported_unix_architectures()
    {
        Type linux = typeof(BridgeTransport).GetNestedType("LinuxStat", BindingFlags.NonPublic)!;
        Assert.Equal(256, Marshal.SizeOf(linux));
        Assert.Equal(28, Marshal.OffsetOf(linux, "Mode").ToInt32());
        Assert.Equal(20, Marshal.OffsetOf(linux, "Uid").ToInt32());
        Type mac = typeof(BridgeTransport).GetNestedType("MacStat", BindingFlags.NonPublic)!;
        Assert.Equal(144, Marshal.SizeOf(mac));
        Assert.Equal(4, Marshal.OffsetOf(mac, "Mode").ToInt32());
        Assert.Equal(16, Marshal.OffsetOf(mac, "Uid").ToInt32());
    }

    [Fact]
    public async Task Unix_socket_backlog_accepts_a_burst_before_the_server_reads()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Unix socket backlog is only applicable on Unix.");
        var paths = new TestPaths();
        try
        {
            paths.EnsureCreated();
            using var listener = BridgeTransport.Listen(paths.RuntimeDirectory);
            Assert.True(BridgeTransport.Backlog >= 128);
            var clients = new List<Socket>();
            try
            {
                for (int i = 0; i < 32; i++)
                {
                    var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    clients.Add(client);
                    await client.ConnectAsync(new UnixDomainSocketEndPoint(BridgeTransport.SocketPath(paths.RuntimeDirectory)), TestContext.Current.CancellationToken).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                }
            }
            finally { foreach (var client in clients) client.Dispose(); }
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public void Rejection_status_is_based_on_protocol_version_not_message_text()
    {
        Assert.Equal(BridgeConnectStatus.Busy, BridgeClientSource.RejectionStatus(new RejectedMessage(BridgeProtocol.Version, "1", "arbitrary wording")));
        Assert.Equal(BridgeConnectStatus.IncompatibleVersion, BridgeClientSource.RejectionStatus(new RejectedMessage(999, "1", BridgeServer.CapacityMessage)));
    }

    [Fact]
    public async Task Missing_windows_pipe_is_probed_again_and_caller_cancellation_propagates()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        int calls = 0;
        Task<bool> available = RunnerBridge.WaitForPipeAsync(() => ++calls == 3, time, TestContext.Current.CancellationToken, CancellationToken.None);
        for (int i = 0; i < 2; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(25));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(await available.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(3, calls);
        calls = 0;
        Task<bool> absent = RunnerBridge.WaitForPipeAsync(() => { calls++; return false; }, time, TestContext.Current.CancellationToken, CancellationToken.None);
        for (int i = 0; i < 8; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(25));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.False(await absent.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunnerBridge.WaitForPipeAsync(() => false, time, cancellation.Token, CancellationToken.None));
    }

    [Fact]
    public async Task Busy_windows_pipe_is_not_reported_as_not_running()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Named pipe saturation is Windows-specific.");
        var paths = new TestPaths();
        try
        {
            string name = BridgeTransport.PipeName(paths.DataDirectory);
            await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await Task.WhenAll(server.WaitForConnectionAsync(TestContext.Current.CancellationToken), client.ConnectAsync(TestContext.Current.CancellationToken));
            Assert.True(BridgeTransport.PipeExists(paths.DataDirectory));
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);

            BridgeConnection result = await bridge.ConnectAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);

            Assert.Equal(BridgeConnectStatus.Unresponsive, result.Status);
            Assert.NotEqual("No daemon is running.", result.Message);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Connect_detach_reconnect_commands_and_logs_do_not_stop_source()
    {
        var paths = new TestPaths();
        try
        {
            var source = new TestSource();
            var bridge = new RunnerBridge(paths, "1.2.3", TimeProvider.System);
            var initial = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            Assert.Equal(BridgeConnectStatus.NotRunning, initial.Status);
            using var stop = new CancellationTokenSource();
            Task server = bridge.ServeAsync(source, stop.Token);
            BridgeConnection connected = await WaitForConnection(bridge);
            Assert.Equal(BridgeConnectStatus.Connected, connected.Status);
            await using (var client = connected.Source!)
            {
                Assert.Equal(DashboardMode.Attached, client.Mode);
                Assert.Equal(42, client.Current.ProcessId);
                var result = await client.SendAsync(new DashboardCommand(DashboardCommandKind.RestartRunner, "runner"), TestContext.Current.CancellationToken);
                Assert.True(result.Accepted);
                Assert.Equal("runner", source.LastCommand?.RunnerId);
                source.Publish(new LogEntry(1, DateTimeOffset.UtcNow, null, LogSource.BuildPane, LogSeverity.Info, "redacted"));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var enumerator = client.ReadLogsAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
                Assert.True(await enumerator.MoveNextAsync());
                Assert.Equal("redacted", enumerator.Current.Text);
            }
            Assert.False(source.Completion.IsCompleted);
            var again = await bridge.ConnectAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(BridgeConnectStatus.Connected, again.Status);
            await again.Source!.DisposeAsync();
            stop.Cancel();
            await server;
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Malformed_and_incompatible_clients_do_not_affect_other_connections()
    {
        var paths = new TestPaths();
        try
        {
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            using var stop = new CancellationTokenSource();
            Task server = bridge.ServeAsync(new TestSource(), stop.Token);
            var first = await WaitForConnection(bridge);
            await using var good = first.Source!;
            await using (var raw = await ConnectRaw(paths))
            {
                await raw.WriteAsync(new byte[] { 10, 0, 0, 0, 1, 2, 3, 4 }, TestContext.Current.CancellationToken);
            }
            await using (var raw = await ConnectRaw(paths))
            {
                await FrameCodec.WriteAsync(raw, new HelloMessage(999, "1.0"), BridgeProtocol.MaxClientFrameBytes, CancellationToken.None);
                var rejected = Assert.IsType<RejectedMessage>(await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, CancellationToken.None));
                Assert.Contains("Restart", rejected.Reason);
            }
            Assert.True((await good.SendAsync(new DashboardCommand(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken)).Accepted);
            stop.Cancel();
            await server;
        }
        finally { paths.Delete(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Many_commands_at_once_keep_within_what_the_daemon_accepts(bool parallel)
    {
        var paths = new TestPaths();
        try
        {
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            using var stop = new CancellationTokenSource();
            Task server = bridge.ServeAsync(new TestSource(), stop.Token);
            await using IDashboardSource client = (await WaitForConnection(bridge)).Source!;
            List<Task<DashboardCommandResult>> sent = [];
            for (int index = 0; index < 25; index++)
            {
                sent.Add(client.SendAsync(new(DashboardCommandKind.PauseRunner, "r" + index), TestContext.Current.CancellationToken));
                if (!parallel) await sent[^1];
            }
            // Stopping does not wait behind them for a free place.
            Assert.True((await client.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken)).Accepted);
            Assert.All(await Task.WhenAll(sent), result => Assert.True(result.Accepted, result.Message));
            Assert.False(client.Completion.IsCompleted);
            stop.Cancel();
            await server;
        }
        finally { paths.Delete(); }
    }

    [Theory]
    [InlineData(0, RunnerStatus.Stopped)]
    [InlineData(BridgeProtocol.PauseRevision, RunnerStatus.Paused)]
    public async Task Clients_only_receive_statuses_of_their_revision(int revision, RunnerStatus expected)
    {
        var paths = new TestPaths();
        try
        {
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            using var stop = new CancellationTokenSource();
            var source = new TestSource
            {
                Current = new()
                {
                    CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1.0", ProcessId = 42,
                    Runners = [new() { RunnerId = "r", Name = "R", Target = "o/r", Status = RunnerStatus.Paused, ChangedAt = DateTimeOffset.UtcNow }],
                },
            };
            Task server = bridge.ServeAsync(source, stop.Token);
            await using (var ready = (await WaitForConnection(bridge)).Source!) { }
            await using (var raw = await ConnectRaw(paths))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                await FrameCodec.WriteAsync(raw, new HelloMessage(BridgeProtocol.Version, "1.0", revision), BridgeProtocol.MaxClientFrameBytes, deadline.Token);
                Assert.IsType<WelcomeMessage>(await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, deadline.Token));

                // The first snapshot and the periodic ones take different paths.
                for (int count = 0; count < 2; count++)
                {
                    var snapshot = Assert.IsType<SnapshotMessage>(await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, deadline.Token));
                    Assert.Equal(expected, Assert.Single(snapshot.Snapshot.Runners).Status);
                }
            }
            stop.Cancel();
            await server;
        }
        finally { paths.Delete(); }
    }

    [Theory]
    [InlineData(DashboardCommandKind.PauseRunner, 0)]
    [InlineData(DashboardCommandKind.ResumeRunner, 0)]
    [InlineData(DashboardCommandKind.CancelJob, 0)]
    [InlineData(DashboardCommandKind.CancelJob, BridgeProtocol.PauseRevision)]
    [InlineData(DashboardCommandKind.ListProcesses, BridgeProtocol.CancelRevision)]
    [InlineData(DashboardCommandKind.EndProcess, BridgeProtocol.CancelRevision)]
    public async Task Newer_commands_are_not_sent_to_a_daemon_that_cannot_read_them(DashboardCommandKind kind, int revision)
    {
        string name = "bp-" + Guid.NewGuid().ToString("N")[..10];
        await using var daemon = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await Task.WhenAll(daemon.WaitForConnectionAsync(deadline.Token), pipe.ConnectAsync(deadline.Token));
        var connecting = BridgeClientSource.ConnectAsync(pipe, "2.0", TimeProvider.System, deadline.Token);
        await FrameCodec.ReadAsync(daemon, BridgeProtocol.MaxClientFrameBytes, deadline.Token);
        await FrameCodec.WriteAsync(daemon, new WelcomeMessage(BridgeProtocol.Version, "1.0", revision), BridgeProtocol.MaxServerFrameBytes, deadline.Token);
        await FrameCodec.WriteAsync(daemon, new SnapshotMessage(new TestSource().Current), BridgeProtocol.MaxServerFrameBytes, deadline.Token);
        await using IDashboardSource client = (await connecting).Source!;

        DashboardCommandResult refused = await client.SendAsync(new(kind, "r"), deadline.Token);
        Assert.False(refused.Accepted);
        Assert.Contains("Update BuildPane if needed, restart the daemon", refused.Message);

        // The next frame is the shutdown, so nothing was sent before it and an old daemon can still be stopped.
        Task<DashboardCommandResult> stopping = client.SendAsync(new(DashboardCommandKind.Shutdown), deadline.Token);
        var sent = Assert.IsType<CommandMessage>(await FrameCodec.ReadAsync(daemon, BridgeProtocol.MaxClientFrameBytes, deadline.Token));
        Assert.Equal(DashboardCommandKind.Shutdown, sent.Command.Kind);
        await FrameCodec.WriteAsync(daemon, new CommandResultMessage(sent.Id, new(true)), BridgeProtocol.MaxServerFrameBytes, deadline.Token);
        Assert.True((await stopping).Accepted);
    }

    [Fact]
    public async Task Immediate_disconnects_do_not_fault_the_accept_loop()
    {
        var paths = new TestPaths();
        try
        {
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            using var stop = new CancellationTokenSource();
            Task server = bridge.ServeAsync(new TestSource(), stop.Token);
            for (int i = 0; i < 150; i++)
            {
                await using var raw = await ConnectRaw(paths);
                await Task.Delay(2, TestContext.Current.CancellationToken);
            }
            Assert.False(server.IsFaulted);
            var connection = await WaitForConnection(bridge);
            Assert.Equal(BridgeConnectStatus.Connected, connection.Status);
            await connection.Source!.DisposeAsync();
            stop.Cancel();
            await server;
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Planned_shutdown_delivers_goodbye_and_connect_after_stop_is_not_running()
    {
        var paths = new TestPaths();
        try
        {
            var source = new TestSource();
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            Task server = bridge.ServeAsync(source, TestContext.Current.CancellationToken);
            var connection = await WaitForConnection(bridge);
            await using var client = connection.Source!;
            source.Complete(null);
            Assert.Equal(BridgeProtocol.ShutdownReason, await client.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await server.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var after = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            Assert.Equal(BridgeConnectStatus.NotRunning, after.Status);
        }
        finally { paths.Delete(); }
    }

    [Fact]
    public async Task Shutdown_sends_the_final_job_snapshot_before_goodbye()
    {
        var paths = new TestPaths();
        try
        {
            var source = new TestSource();
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            Task server = bridge.ServeAsync(source, TestContext.Current.CancellationToken);
            var connection = await WaitForConnection(bridge);
            await using var client = connection.Source!;
            JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "final-job", StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow, Result = JobResult.Failed };
            source.Current = source.Current with { Runners = [new() { RunnerId = "r", Name = "R", Target = "o/r", Status = RunnerStatus.Stopped,
                ChangedAt = job.CompletedAt.Value, LastJob = job }] };
            source.Complete(null);

            Assert.Equal(BridgeProtocol.ShutdownReason, await client.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(job.Id, Assert.Single(client.Current.Runners).LastJob?.Id);
            Assert.Equal(JobResult.Failed, Assert.Single(client.Current.Runners).LastJob?.Result);
            await server.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { paths.Delete(); }
    }

    [Theory]
    [InlineData("handled daemon failure")]
    [InlineData(null)]
    public async Task Daemon_errors_are_distinct_from_requested_shutdown(string? reason)
    {
        var paths = new TestPaths();
        using var stop = new CancellationTokenSource();
        try
        {
            var source = new TestSource();
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            Task server = bridge.ServeAsync(source, stop.Token);
            var connection = await WaitForConnection(bridge);
            await using var client = connection.Source!;
            if (reason is not null) source.Complete(reason);
            else stop.Cancel();
            Assert.Equal(reason ?? BridgeProtocol.FailureReason, await client.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await server.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { stop.Cancel(); paths.Delete(); }
    }

    [Fact]
    public async Task Shutdown_flushes_pending_command_results_before_goodbye()
    {
        var paths = new TestPaths();
        var source = new CommandSource();
        var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
        using var stop = new CancellationTokenSource();
        try
        {
            Task server = bridge.ServeAsync(source, stop.Token);
            var connection = await WaitForConnection(bridge);
            await using var client = connection.Source!;
            Task<DashboardCommandResult> first = client.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken);
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            source.Complete();
            await Task.Delay(100, TestContext.Current.CancellationToken);
            source.Release.TrySetResult();
            var result = await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(result.Accepted);
            Assert.Equal("first command", result.Message);
            Assert.Equal("The daemon is shutting down.", await client.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await server.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { source.Release.TrySetResult(); stop.Cancel(); paths.Delete(); }
    }

    [Fact]
    public async Task Queued_command_results_precede_goodbye_when_writer_is_blocked()
    {
        var paths = new TestPaths();
        var source = new CommandSource { LargeSnapshot = true };
        var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
        using var stop = new CancellationTokenSource();
        try
        {
            Task server = bridge.ServeAsync(source, stop.Token);
            await using var raw = await ConnectRaw(paths);
            await FrameCodec.WriteAsync(raw, new HelloMessage(BridgeProtocol.Version, "1.0"), BridgeProtocol.MaxClientFrameBytes, TestContext.Current.CancellationToken);
            Assert.IsType<WelcomeMessage>(await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken));
            await FrameCodec.WriteAsync(raw, new CommandMessage(7, new(DashboardCommandKind.Shutdown)), BridgeProtocol.MaxClientFrameBytes, TestContext.Current.CancellationToken);
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            source.Release.TrySetResult();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            source.Complete();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            var snapshot = Assert.IsType<SnapshotMessage>(await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken));
            Assert.Equal(2_000_000, snapshot.Snapshot.RecentRuns[0].JobName.Length);
            BridgeMessage? frame;
            do { frame = await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken); }
            while (frame is SnapshotMessage);
            var result = Assert.IsType<CommandResultMessage>(frame);
            Assert.Equal(7, result.Id);
            Assert.Equal("first command", result.Result.Message);
            Assert.IsType<GoodbyeMessage>(await FrameCodec.ReadAsync(raw, BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken));
            await server.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { source.Release.TrySetResult(); stop.Cancel(); paths.Delete(); }
    }

    [Fact]
    public async Task Unexpected_client_background_failure_releases_its_slot()
    {
        var paths = new TestPaths();
        var source = new FaultingSource();
        var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
        using var stop = new CancellationTokenSource();
        var clients = new List<IDashboardSource>();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(error => error is InvalidOperationException &&
                error.Message == "unexpected log failure"))
            {
                args.SetObserved();
                observed.TrySetResult();
            }
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            Task server = bridge.ServeAsync(source, stop.Token);
            for (int i = 0; i < 8; i++)
            {
                var connection = await WaitForConnection(bridge);
                Assert.Equal(BridgeConnectStatus.Connected, connection.Status);
                clients.Add(connection.Source!);
            }
            await source.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var full = await bridge.ConnectAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(BridgeConnectStatus.Busy, full.Status);
            source.Fault.TrySetResult();
            foreach (var client in clients) await client.DisposeAsync();
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.WhenAny(observed.Task, Task.Delay(100, TestContext.Current.CancellationToken));
            }
            var next = await WaitForConnection(bridge);
            Assert.Equal(BridgeConnectStatus.Connected, next.Status);
            await next.Source!.DisposeAsync();
            stop.Cancel();
            await server;
        }
        finally
        {
            source.Fault.TrySetResult();
            foreach (var client in clients) await client.DisposeAsync();
            TaskScheduler.UnobservedTaskException -= handler;
            paths.Delete();
        }
    }

    [Fact]
    public async Task Late_source_completion_after_server_shutdown_does_not_fault()
    {
        var paths = new TestPaths();
        var source = new TestSource();
        var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
        using var stop = new CancellationTokenSource();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(error => error is ObjectDisposedException &&
                error.StackTrace?.Contains(nameof(BridgeServer), StringComparison.Ordinal) == true))
            {
                args.SetObserved();
                observed.TrySetResult();
            }
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            Task server = bridge.ServeAsync(source, stop.Token);
            var connection = await WaitForConnection(bridge);
            await connection.Source!.DisposeAsync();
            stop.Cancel();
            await server;
            source.Complete("late");
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.WhenAny(observed.Task, Task.Delay(100, TestContext.Current.CancellationToken));
            }
            Assert.False(observed.Task.IsCompleted);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
            paths.Delete();
        }
    }

    [Fact]
    public async Task Client_background_fault_after_detach_is_awaited_before_cancellation_is_disposed()
    {
        var paths = new TestPaths();
        var source = new DelayedFaultSource();
        var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
        using var stop = new CancellationTokenSource();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(error => error is ObjectDisposedException &&
                error.StackTrace?.Contains(nameof(BridgeServer), StringComparison.Ordinal) == true))
            {
                args.SetObserved();
                observed.TrySetResult();
            }
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            Task server = bridge.ServeAsync(source, stop.Token);
            var connection = await WaitForConnection(bridge);
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await connection.Source!.DisposeAsync();
            stop.Cancel();
            await server;
            source.Fault.TrySetResult();
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.WhenAny(observed.Task, Task.Delay(100, TestContext.Current.CancellationToken));
            }
            Assert.False(observed.Task.IsCompleted);
        }
        finally
        {
            source.Fault.TrySetResult();
            TaskScheduler.UnobservedTaskException -= handler;
            paths.Delete();
        }
    }

    [Fact]
    public async Task Ninth_client_is_rejected_without_blocking_accepts()
    {
        var paths = new TestPaths();
        var clients = new List<IDashboardSource>();
        try
        {
            var bridge = new RunnerBridge(paths, "1.0", TimeProvider.System);
            using var stop = new CancellationTokenSource();
            Task server = bridge.ServeAsync(new TestSource(), stop.Token);
            for (int i = 0; i < 8; i++)
            {
                var connection = await WaitForConnection(bridge);
                Assert.Equal(BridgeConnectStatus.Connected, connection.Status);
                clients.Add(connection.Source!);
            }
            var rejected = await bridge.ConnectAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(BridgeConnectStatus.Busy, rejected.Status);
            Assert.Equal("Too many clients.", rejected.Message);
            await clients[0].DisposeAsync();
            var next = await WaitForConnection(bridge);
            Assert.Equal(BridgeConnectStatus.Connected, next.Status);
            await next.Source!.DisposeAsync();
            stop.Cancel();
            await server;
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
            paths.Delete();
        }
    }

    private static async Task<BridgeConnection> WaitForConnection(RunnerBridge bridge)
    {
        for (int i = 0; i < 50; i++)
        {
            var result = await bridge.ConnectAsync(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
            if (result.Status == BridgeConnectStatus.Connected) return result;
            await Task.Delay(20);
        }
        return await bridge.ConnectAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    private static async Task<Stream> ConnectRaw(TestPaths paths)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", BridgeTransport.PipeName(paths.DataDirectory), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(BridgeTransport.SocketPath(paths.RuntimeDirectory)));
        return new NetworkStream(socket, ownsSocket: true);
    }
}

internal sealed class TestPaths : IAppPaths
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
    public string DataDirectory => Root;
    public string ConfigFile => Path.Combine(Root, "config.json");
    public string DatabaseFile => Path.Combine(Root, "history.db");
    public string DownloadsDirectory => Path.Combine(Root, "downloads");
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string StateDirectory => Path.Combine(Root, "state");
    public string RunnersDirectory => Path.Combine(Root, "runners");
    public string HooksDirectory => Path.Combine(Root, "hooks");
    public string EventsDirectory => Path.Combine(Root, "events");
    public string RuntimeDirectory => Path.Combine(Root, "run");
    public void EnsureCreated()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(RuntimeDirectory);
        else Directory.CreateDirectory(RuntimeDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(StateDirectory);
    }
    internal void Delete() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
}

internal sealed class TestSource : IDashboardSource
{
    private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>();
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current { get; set; } = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
        Version = "1.0", ProcessId = 42 };
    public Task<string?> Completion => completion.Task;
    public DashboardCommand? LastCommand { get; private set; }
    public void Publish(LogEntry entry) => logs.Writer.TryWrite(entry);
    public void Complete(string? reason) => completion.TrySetResult(reason);
    public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Subscribed.TrySetResult();
        await foreach (var log in logs.Reader.ReadAllAsync(cancellationToken))
        {
            yield return log;
            Consumed.TrySetResult();
        }
    }
    public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        LastCommand = command;
        return Task.FromResult(new DashboardCommandResult(true));
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class CommandSource : IDashboardSource
{
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool LargeSnapshot { get; init; }
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lazy<DashboardSnapshot> current;
    internal CommandSource()
    {
        current = new(() => new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1.0", ProcessId = 42,
            RecentRuns = LargeSnapshot ? [new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = new string('x', 2_000_000), StartedAt = DateTimeOffset.UtcNow }] : [] });
    }
    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current => current.Value;
    public Task<string?> Completion => completion.Task;
    public void Complete() => completion.TrySetResult(null);
    public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }
    public async Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return new(true, "first command");
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FaultingSource : IDashboardSource
{
    private int subscribers;
    internal TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Fault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current { get; } = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1.0", ProcessId = 42 };
    public Task<string?> Completion => completion.Task;
    public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref subscribers) == 8) Subscribed.TrySetResult();
        await Fault.Task.WaitAsync(cancellationToken);
        if (Fault.Task.IsCompleted) throw new InvalidOperationException("unexpected log failure");
        yield break;
    }
    public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DashboardCommandResult(true));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class DelayedFaultSource : IDashboardSource
{
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Fault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current { get; } = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
        Version = "1.0", ProcessId = 42 };
    public Task<string?> Completion { get; } = new TaskCompletionSource<string?>().Task;
    public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Started.TrySetResult();
        await Fault.Task;
        if (Fault.Task.IsCompletedSuccessfully) throw new IOException("Delayed log failure.");
        yield break;
    }
    public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DashboardCommandResult(true));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeProcesses : IProcessRunner
{
    internal List<ProcessSpec> Calls { get; } = [];
    internal Func<ProcessSpec, ProcessResult> Result { get; set; } = _ => new(0, "", "");
    public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Calls.Add(spec);
        return Task.FromResult(Result(spec));
    }
    public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
    public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
}
