using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Platform.Ipc;

namespace BuildPane.Tests.Platform;

public sealed class RunnerBridgeTests
{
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
    public DashboardMode Mode => DashboardMode.Local;
    public DashboardSnapshot Current { get; } = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
        Version = "1.0", ProcessId = 42 };
    public Task<string?> Completion => completion.Task;
    public DashboardCommand? LastCommand { get; private set; }
    public void Publish(LogEntry entry) => logs.Writer.TryWrite(entry);
    public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var log in logs.Reader.ReadAllAsync(cancellationToken)) yield return log;
    }
    public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        LastCommand = command;
        return Task.FromResult(new DashboardCommandResult(true));
    }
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
