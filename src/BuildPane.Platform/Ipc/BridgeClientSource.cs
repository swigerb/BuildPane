using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Ipc;

internal sealed class BridgeClientSource : IDashboardSource
{
    private readonly Stream stream;
    private readonly TimeProvider time;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<int, TaskCompletionSource<DashboardCommandResult>> commands = new();
    private readonly SemaphoreSlim writer = new(1, 1);

    /// <summary>The daemon closes a connection that sends more than 10 commands in a second. Two are left for stopping it.</summary>
    private readonly SemaphoreSlim rate = new(8, 8);
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(1.2);
    private readonly int daemonRevision;
    private int nextId;

    private BridgeClientSource(Stream stream, TimeProvider time, DashboardSnapshot initial, int daemonRevision)
    {
        this.daemonRevision = daemonRevision;
        this.stream = stream;
        this.time = time;
        Current = initial;
    }

    public DashboardMode Mode => DashboardMode.Attached;
    public DashboardSnapshot Current { get; private set; }
    public Task<string?> Completion => completion.Task;

    internal static async Task<BridgeConnection> ConnectAsync(Stream stream, string appVersion, TimeProvider time, CancellationToken cancellationToken)
    {
        try
        {
            await FrameCodec.WriteAsync(stream, new HelloMessage(BridgeProtocol.Version, appVersion, BridgeProtocol.Revision), BridgeProtocol.MaxClientFrameBytes, cancellationToken);
            var answer = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxServerFrameBytes, cancellationToken);
            if (answer is RejectedMessage rejected)
            {
                await stream.DisposeAsync();
                return new BridgeConnection(RejectionStatus(rejected), Message: rejected.Reason, PeerProtocol: rejected.ProtocolVersion);
            }
            if (answer is not WelcomeMessage welcome || welcome.ProtocolVersion != BridgeProtocol.Version)
                throw new InvalidDataException("The daemon did not send a compatible welcome.");
            var first = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxServerFrameBytes, cancellationToken);
            if (first is not SnapshotMessage snapshot) throw new InvalidDataException("The daemon did not send an initial snapshot.");
            var client = new BridgeClientSource(stream, time, Checked(snapshot.Snapshot), welcome.Revision);
            _ = client.ReadAsync();
            return new BridgeConnection(BridgeConnectStatus.Connected, client);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>The serializer refuses null lists but not null elements, which would end the dashboard that draws them.</summary>
    private static DashboardSnapshot Checked(DashboardSnapshot snapshot)
    {
        static bool Broken<T>(IReadOnlyList<T> items) where T : class => items.Any(item => item is null);
        static bool BrokenJob(JobExecution? job) => job is not null && Broken(job.Steps);
        if (Broken(snapshot.Runners) || Broken(snapshot.AssignedLabels) || Broken(snapshot.RecentRuns) || Broken(snapshot.Alerts) || Broken(snapshot.RunnerSupport) || Broken(snapshot.UndeliveredNotices)
            || Broken(snapshot.Totals.Repositories) || Broken(snapshot.Totals.SlowerJobs) || Broken(snapshot.Totals.FlakyJobs) || snapshot.Host is { } host && Broken(host.Disks) || snapshot.RecentRuns.Any(BrokenJob)
            || snapshot.Runners.Any(runner => Broken(runner.Labels) || BrokenJob(runner.CurrentJob) || BrokenJob(runner.LastJob)))
            throw new InvalidDataException("The daemon sent an incomplete snapshot.");
        return snapshot;
    }

    internal static BridgeConnectStatus RejectionStatus(RejectedMessage rejected) =>
        rejected.ProtocolVersion == BridgeProtocol.Version ? BridgeConnectStatus.Busy : BridgeConnectStatus.IncompatibleVersion;

    public async IAsyncEnumerable<LogEntry> ReadLogsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var entry in logs.Reader.ReadAllAsync(cancellationToken)) yield return entry;
    }

    public async Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        if (completion.Task.IsCompleted) return new DashboardCommandResult(false, "The daemon connection is closed.");
        if (command.Kind is DashboardCommandKind.PauseRunner or DashboardCommandKind.ResumeRunner && daemonRevision < BridgeProtocol.PauseRevision)
            return new DashboardCommandResult(false, "The running daemon is too old to pause or resume runners. Update BuildPane if needed, restart the daemon, and try again.");
        if (command.Kind == DashboardCommandKind.CancelJob && daemonRevision < BridgeProtocol.CancelRevision)
            return new DashboardCommandResult(false, "The running daemon is too old to cancel one job. Update BuildPane if needed, restart the daemon, and try again.");
        if (command.Kind is DashboardCommandKind.ListProcesses or DashboardCommandKind.EndProcess && daemonRevision < BridgeProtocol.ProcessRevision)
            return new DashboardCommandResult(false, "The running daemon is too old to show processes. Update BuildPane if needed, restart the daemon, and try again.");
        bool paced = command.Kind != DashboardCommandKind.Shutdown;
        if (paced) await rate.WaitAsync(cancellationToken);
        int id = Interlocked.Increment(ref nextId);
        var result = new TaskCompletionSource<DashboardCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        commands[id] = result;
        try
        {
            await writer.WaitAsync(cancellationToken);
            try
            {
                await FrameCodec.WriteAsync(stream, new CommandMessage(id, command), BridgeProtocol.MaxClientFrameBytes, cancellationToken);
            }
            finally { writer.Release(); }
            return await result.Task.WaitAsync(cancellationToken);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            return new DashboardCommandResult(false, "The daemon connection was lost.");
        }
        finally
        {
            commands.TryRemove(id, out _);
            // Counted from the answer, because the daemon reads the next command only then, however long ago it was sent.
            if (paced) _ = ReleaseAsync();
        }
    }

    private async Task ReleaseAsync()
    {
        await Task.Delay(RateWindow, time);
        rate.Release();
    }

    private async Task ReadAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var frame = await FrameCodec.ReadAsync(stream, BridgeProtocol.MaxServerFrameBytes, lifetime.Token)
                    .WaitAsync(TimeSpan.FromSeconds(10), time);
                switch (frame)
                {
                    case SnapshotMessage snapshot: Current = Checked(snapshot.Snapshot); break;
                    case LogsMessage batch:
                        if (batch.Entries.Contains(null!)) throw new InvalidDataException("The daemon sent an empty log entry.");
                        foreach (var entry in batch.Entries) logs.Writer.TryWrite(entry);
                        break;
                    case CommandResultMessage result when commands.TryGetValue(result.Id, out var pending):
                        pending.TrySetResult(result.Result);
                        break;
                    case GoodbyeMessage goodbye:
                        completion.TrySetResult(goodbye.Reason);
                        return;
                    default: throw new InvalidDataException("Unexpected daemon frame.");
                }
            }
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException or FormatException or
                                  OperationCanceledException or TimeoutException or SocketException or ObjectDisposedException or NotSupportedException)
        {
            completion.TrySetResult("The daemon connection was lost.");
        }
        finally
        {
            completion.TrySetResult("The daemon connection was lost.");
            logs.Writer.TryComplete();
            foreach (var pending in commands.Values) pending.TrySetResult(new DashboardCommandResult(false, "The daemon connection was lost."));
            await stream.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        completion.TrySetResult(null);
        lifetime.Cancel();
        await stream.DisposeAsync();
    }
}
