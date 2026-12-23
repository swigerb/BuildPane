using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Ipc;

internal sealed class BridgeServer(IDashboardSource source, string appVersion, TimeProvider time) : IDisposable
{
    private readonly HashSet<Client> clients = [];
    private readonly object gate = new();
    internal async Task RunAsync(IAppPaths paths, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = source.Completion.ContinueWith(_ => linked.Cancel(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Socket? listener = OperatingSystem.IsWindows() ? null : BridgeTransport.Listen(paths.RuntimeDirectory);
        using (listener)
        {
            try
            {
                _ = BroadcastAsync(linked.Token);
                while (!linked.IsCancellationRequested)
                {
                    Stream stream;
                    if (listener is null) stream = await BridgeTransport.AcceptAsync(paths.DataDirectory, paths.RuntimeDirectory, linked.Token);
                    else
                    {
                        Socket socket = await listener.AcceptAsync(linked.Token);
                        stream = new NetworkStream(socket, ownsSocket: true);
                    }
                    var client = new Client(stream, source, appVersion, time);
                    bool accepted;
                    lock (gate)
                    {
                        accepted = clients.Count < 8;
                        if (accepted) clients.Add(client);
                    }
                    if (!accepted)
                    {
                        await client.RejectAsync("Too many clients.", CancellationToken.None);
                        continue;
                    }
                    _ = client.RunAsync(() => { lock (gate) clients.Remove(client); }, linked.Token);
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            finally
            {
                linked.Cancel();
                Client[] current;
                lock (gate) current = [.. clients];
                await Task.WhenAll(current.Select(x => x.CloseAsync("The daemon is shutting down.")));
                if (listener is not null) BridgeTransport.RemoveSocket(paths.RuntimeDirectory);
            }
        }
    }

    private async Task BroadcastAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100), time);
        DashboardSnapshot? last = null;
        DateTimeOffset heartbeat = time.GetUtcNow();
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var current = source.Current;
                if (!ReferenceEquals(current, last) || time.GetUtcNow() - heartbeat >= TimeSpan.FromSeconds(2))
                {
                    last = current;
                    heartbeat = time.GetUtcNow();
                    SendSnapshot(current);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void SendSnapshot(DashboardSnapshot snapshot)
    {
        lock (gate)
            foreach (var client in clients) client.Snapshot(snapshot);
    }

    public void Dispose() { }

    private sealed class Client(Stream stream, IDashboardSource source, string appVersion, TimeProvider time) : IDisposable
    {
        private readonly Channel<BridgeMessage> output = Channel.CreateUnbounded<BridgeMessage>(new UnboundedChannelOptions { SingleReader = true });
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private readonly object gate = new();
        private readonly Queue<LogEntry> logs = new();
        private DashboardSnapshot? snapshot;
        private int dropped;
        private bool ready;
        private int commands;
        private DateTimeOffset window = time.GetUtcNow();

        internal async Task RunAsync(Action finished, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                var hello = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxClientFrameBytes, linked.Token).WaitAsync(TimeSpan.FromSeconds(5), time, linked.Token);
                if (hello is not HelloMessage message) throw new InvalidDataException("Expected hello.");
                if (message.ProtocolVersion != BridgeProtocol.Version)
                {
                    await WriteAsync(new RejectedMessage(BridgeProtocol.Version, appVersion, "Incompatible protocol version. Restart the daemon."), linked.Token);
                    return;
                }
                if (string.IsNullOrWhiteSpace(message.AppVersion)) throw new InvalidDataException("Missing application version.");
                await WriteAsync(new WelcomeMessage(BridgeProtocol.Version, appVersion), linked.Token);
                lock (gate) { ready = true; }
                output.Writer.TryWrite(new SnapshotMessage(source.Current));
                _ = RunBackgroundAsync(WriteLoopAsync(linked.Token), linked);
                _ = RunBackgroundAsync(ReadLogsAsync(linked.Token), linked);
                while (!linked.IsCancellationRequested)
                {
                    var frame = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxClientFrameBytes, linked.Token);
                    if (frame is not CommandMessage command) throw new InvalidDataException("Unexpected bridge frame.");
                    if (command.Command is null || (command.Command.Kind == DashboardCommandKind.RestartRunner &&
                        string.IsNullOrWhiteSpace(command.Command.RunnerId))) throw new InvalidDataException("Invalid command.");
                    if (time.GetUtcNow() - window >= TimeSpan.FromSeconds(1)) { window = time.GetUtcNow(); commands = 0; }
                    if (++commands > 10) throw new InvalidDataException("Command rate exceeded.");
                    var result = await source.SendAsync(command.Command, linked.Token);
                    output.Writer.TryWrite(new CommandResultMessage(command.Id, result));
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or FormatException or
                                      OperationCanceledException or TimeoutException or SocketException or NotSupportedException)
            { }
            finally
            {
                linked.Cancel();
                output.Writer.TryComplete();
                await stream.DisposeAsync();
                finished();
                Dispose();
            }
        }

        private static async Task RunBackgroundAsync(Task task, CancellationTokenSource cancellation)
        {
            try { await task; }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException or ChannelClosedException)
            { cancellation.Cancel(); }
        }

        private async Task ReadLogsAsync(CancellationToken cancellationToken)
        {
            await foreach (var entry in source.ReadLogsAsync(cancellationToken)) Log(entry);
        }

        internal async Task RejectAsync(string reason, CancellationToken cancellationToken)
        {
            try { await WriteAsync(new RejectedMessage(BridgeProtocol.Version, appVersion, reason), cancellationToken); }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
            finally { await stream.DisposeAsync(); Dispose(); }
        }

        internal async Task CloseAsync(string reason)
        {
            try
            {
                if (stream.CanWrite) await WriteAsync(new GoodbyeMessage(reason), CancellationToken.None);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
            finally { await stream.DisposeAsync(); }
        }

        internal void Snapshot(DashboardSnapshot value)
        {
            lock (gate) if (ready) snapshot = value;
        }

        internal void Log(LogEntry entry)
        {
            lock (gate)
            {
                if (!ready) return;
                if (logs.Count >= 1000) { logs.Dequeue(); dropped++; }
                logs.Enqueue(entry);
            }
        }

        private async Task WriteLoopAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50), time);
            Task<bool> tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
            Task<BridgeMessage> queued = output.Reader.ReadAsync(cancellationToken).AsTask();
            while (!cancellationToken.IsCancellationRequested)
            {
                Task done = await Task.WhenAny(tick, queued);
                if (done == queued)
                {
                    await WriteAsync(await queued, cancellationToken);
                    queued = output.Reader.ReadAsync(cancellationToken).AsTask();
                }
                else
                {
                    if (!await tick) return;
                    BridgeMessage? frame = null;
                    lock (gate)
                    {
                        if (snapshot is not null) { frame = new SnapshotMessage(snapshot); snapshot = null; }
                        else if (logs.Count > 0) { frame = new LogsMessage([.. logs], dropped); logs.Clear(); dropped = 0; }
                    }
                    if (frame is not null) await WriteAsync(frame, cancellationToken);
                    tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                }
            }
        }

        private async Task WriteAsync(BridgeMessage message, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            await writeGate.WaitAsync(limit.Token);
            try { await FrameCodec.WriteAsync(stream, message, BridgeProtocol.MaxServerFrameBytes, limit.Token); }
            finally { writeGate.Release(); }
        }

        public void Dispose() => writeGate.Dispose();
    }
}
