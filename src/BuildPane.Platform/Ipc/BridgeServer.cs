using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Ipc;

internal sealed class BridgeServer(IDashboardSource source, string appVersion, TimeProvider time) : IDisposable
{
    internal const string CapacityMessage = "Too many clients.";
    private readonly HashSet<Client> clients = [];
    private readonly object gate = new();
    internal async Task RunAsync(IAppPaths paths, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var clientLifetime = new CancellationTokenSource();
        using var completionLifetime = new CancellationTokenSource();
        Socket? listener = OperatingSystem.IsWindows() ? null : BridgeTransport.Listen(paths.RuntimeDirectory);
        Task completion = source.Completion.ContinueWith(_ => linked.Cancel(), completionLifetime.Token,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        using (listener)
        {
            try
            {
                _ = BroadcastAsync(linked.Token);
                while (!linked.IsCancellationRequested)
                {
                    Stream stream;
                    try
                    {
                        if (listener is null) stream = await BridgeTransport.AcceptAsync(paths.DataDirectory, paths.RuntimeDirectory, linked.Token);
                        else
                        {
                            Socket socket = await listener.AcceptAsync(linked.Token);
                            stream = new NetworkStream(socket, ownsSocket: true);
                        }
                    }
                    catch (Exception e) when (e is IOException or SocketException && !linked.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(25), time, linked.Token);
                        continue;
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
                        _ = client.RejectAsync(CapacityMessage, clientLifetime.Token);
                        continue;
                    }
                    _ = client.RunAsync(() => { lock (gate) clients.Remove(client); }, clientLifetime.Token);
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            finally
            {
                await linked.CancelAsync();
                await completionLifetime.CancelAsync();
                try { await completion; }
                catch (OperationCanceledException) when (completionLifetime.IsCancellationRequested) { }
                Client[] current;
                lock (gate) current = [.. clients];
                try
                {
                    string reason = source.Completion.IsCompletedSuccessfully ? source.Completion.Result ?? BridgeProtocol.ShutdownReason : BridgeProtocol.FailureReason;
                    await Task.WhenAll(current.Select(x => x.CloseAsync(reason, source.Current)));
                }
                finally
                {
                    await clientLifetime.CancelAsync();
                }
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
        private DashboardSnapshot? sentSnapshot;
        private int dropped;
        private bool ready;
        private bool closing;
        private int clientRevision;
        private int commands;
        private DateTimeOffset window = time.GetUtcNow();
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? activeCommand;

        internal async Task RunAsync(Action finished, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] background = [];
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
                await WriteAsync(new WelcomeMessage(BridgeProtocol.Version, appVersion, BridgeProtocol.Revision), linked.Token);
                clientRevision = message.Revision;
                lock (gate)
                {
                    ready = true;
                    sentSnapshot = source.Current;
                    output.Writer.TryWrite(new SnapshotMessage(ForClient(sentSnapshot)));
                }
                background = [RunBackgroundAsync(WriteLoopAsync(linked.Token), linked), RunBackgroundAsync(ReadLogsAsync(linked.Token), linked)];
                while (!linked.IsCancellationRequested)
                {
                    var frame = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxClientFrameBytes, linked.Token);
                    if (frame is not CommandMessage command) throw new InvalidDataException("Unexpected bridge frame.");
                    if (command.Command is null || (command.Command.Kind is DashboardCommandKind.RestartRunner or DashboardCommandKind.PauseRunner or DashboardCommandKind.ResumeRunner or
                        DashboardCommandKind.CancelJob or DashboardCommandKind.ListProcesses or DashboardCommandKind.EndProcess &&
                        string.IsNullOrWhiteSpace(command.Command.RunnerId))) throw new InvalidDataException("Invalid command.");
                    if (time.GetUtcNow() - window >= TimeSpan.FromSeconds(1)) { window = time.GetUtcNow(); commands = 0; }
                    if (++commands > 10) throw new InvalidDataException("Command rate exceeded.");
                    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (gate) activeCommand = pending;
                    try
                    {
                        var result = await source.SendAsync(command.Command, linked.Token);
                        output.Writer.TryWrite(new CommandResultMessage(command.Id, result));
                    }
                    finally
                    {
                        lock (gate) activeCommand = null;
                        pending.TrySetResult();
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or FormatException or
                                      OperationCanceledException or TimeoutException or SocketException or NotSupportedException)
            { }
            finally
            {
                linked.Cancel();
                output.Writer.TryComplete();
                try
                {
                    await stream.DisposeAsync();
                    await Task.WhenAll(background);
                }
                finally
                {
                    finished();
                    closed.TrySetResult();
                }
            }
        }

        private static async Task RunBackgroundAsync(Task task, CancellationTokenSource cancellation)
        {
            try { await task; }
            catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or SocketException or ObjectDisposedException or ChannelClosedException)
            { cancellation.Cancel(); }
        }

        private async Task ReadLogsAsync(CancellationToken cancellationToken)
        {
            await foreach (var entry in source.ReadLogsAsync(cancellationToken)) Log(entry);
        }

        internal async Task RejectAsync(string reason, CancellationToken cancellationToken)
        {
            try
            {
                var hello = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxClientFrameBytes, cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), time, cancellationToken);
                if (hello is HelloMessage)
                    await WriteAsync(new RejectedMessage(BridgeProtocol.Version, appVersion, reason), cancellationToken);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or FormatException or
                                      OperationCanceledException or TimeoutException or SocketException or NotSupportedException) { }
            finally { await stream.DisposeAsync(); }
        }

        internal async Task CloseAsync(string reason, DashboardSnapshot final)
        {
            bool connected;
            bool sendSnapshot;
            Task? command;
            lock (gate)
            {
                connected = ready; command = activeCommand?.Task; sendSnapshot = connected && !ReferenceEquals(sentSnapshot, final);
                if (connected) { closing = true; snapshot = null; if (sendSnapshot) sentSnapshot = final; }
            }
            if (!connected)
            {
                await stream.DisposeAsync();
                return;
            }
            try
            {
                if (command is not null)
                {
                    try { await command.WaitAsync(TimeSpan.FromSeconds(1), time); }
                    catch (TimeoutException) { }
                }
                if (stream.CanWrite)
                {
                    if (sendSnapshot) output.Writer.TryWrite(new SnapshotMessage(ForClient(final)));
                    output.Writer.TryWrite(new GoodbyeMessage(reason));
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(1), time);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or SocketException or ObjectDisposedException) { }
            finally { await stream.DisposeAsync(); }
        }

        private DashboardSnapshot ForClient(DashboardSnapshot value) =>
            clientRevision >= BridgeProtocol.PauseRevision || value.Runners.All(runner => runner.Status != RunnerStatus.Paused) ? value
                : value with { Runners = [.. value.Runners.Select(runner => runner.Status == RunnerStatus.Paused ? runner with { Status = RunnerStatus.Stopped } : runner)] };

        internal void Snapshot(DashboardSnapshot value)
        {
            lock (gate) if (ready && !closing) snapshot = value;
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
                        if (snapshot is not null) { sentSnapshot = snapshot; frame = new SnapshotMessage(ForClient(snapshot)); snapshot = null; }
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

        public void Dispose() { }
    }
}
