using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Machines;

/// <summary>What is known about another machine right now.</summary>
/// <param name="Snapshot">Set only while connected, so that nothing old looks current.</param>
/// <param name="Message">What is wrong and what to do about it. May contain text from the other machine.</param>
/// <param name="LastSeen">When the last connection ended.</param>
/// <param name="NextTry">Null while connected or trying.</param>
public sealed record MachineState(MachineProfile Profile, MachineStatus Status, DashboardSnapshot? Snapshot = null, string? Message = null,
    DateTimeOffset? LastSeen = null, DateTimeOffset? NextTry = null);

/// <summary>Keeps a connection to each configured machine. They are independent, so a slow or missing one holds up no other.</summary>
public sealed class MachinesMonitor(IReadOnlyList<MachineProfile> machines, IMachineConnector connector, TimeProvider time)
{
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);

    /// <summary>A shorter connection does not count as a recovery, or a machine that keeps failing would be tried all the time.</summary>
    internal static readonly TimeSpan Stable = TimeSpan.FromSeconds(30);

    private readonly Follower[] followers = [.. machines.Select(machine => new Follower(machine, connector, time))];

    /// <summary>In the order of the configuration. Cheap, so a render loop can poll it.</summary>
    public IReadOnlyList<MachineState> Current => [.. followers.Select(follower => follower.Current)];

    /// <summary>Ends only when canceled, after closing every connection.</summary>
    public Task RunAsync(CancellationToken cancellationToken) => Task.WhenAll(followers.Select(follower => follower.RunAsync(cancellationToken)));

    /// <summary>Sends a command to a machine. Problems are results, not exceptions.</summary>
    /// <param name="command">With the runner's own ID on that machine.</param>
    public Task<DashboardCommandResult> SendAsync(string name, DashboardCommand command, CancellationToken cancellationToken = default) =>
        followers.FirstOrDefault(follower => follower.Name == name)?.Connected?.SendAsync(command, cancellationToken) ?? Task.FromResult(new DashboardCommandResult(false, $"{name} is not connected."));

    /// <summary>Tries a machine again now instead of at its next turn.</summary>
    public void Retry(string name) => followers.FirstOrDefault(follower => follower.Name == name)?.Retry();

    private sealed class Follower(MachineProfile machine, IMachineConnector connector, TimeProvider time)
    {
        private MachineState state = new(machine, MachineStatus.Connecting);
        private IDashboardSource? connected;
        private TaskCompletionSource retry = NewRetry();

        internal string Name => machine.Name;
        internal IDashboardSource? Connected => Volatile.Read(ref connected);

        internal MachineState Current
        {
            get
            {
                IDashboardSource? source = Volatile.Read(ref connected);
                return source is null ? Volatile.Read(ref state) : new(machine, MachineStatus.Connected, source.Current);
            }
        }

        internal void Retry() => Volatile.Read(ref retry).TrySetResult();

        internal async Task RunAsync(CancellationToken cancellationToken)
        {
            TimeSpan delay = FirstDelay;
            while (true)
            {
                Volatile.Write(ref state, state with { NextTry = null });
                MachineConnection connection = await ConnectAsync(cancellationToken);
                if (connection.Source is { } answered)
                {
                    var source = new MachineSource(answered, machine);
                    DateTimeOffset since = time.GetUtcNow();
                    string? reason;
                    await using (source)
                    {
                        Volatile.Write(ref connected, source);
                        try { reason = await FollowAsync(source, cancellationToken); }
                        finally
                        {
                            Volatile.Write(ref state, new(machine, MachineStatus.Unreachable, LastSeen: time.GetUtcNow()));
                            Volatile.Write(ref connected, null);
                        }
                    }
                    if (time.GetUtcNow() - since >= Stable) delay = FirstDelay;
                    connection = new(MachineStatus.Unreachable, Message: reason ?? "The connection was lost.");
                }
                TaskCompletionSource requested = NewRetry();
                Volatile.Write(ref retry, requested);
                using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // The wait starts before anyone can see when it ends, or a clock moved in between would be missed.
                    DateTimeOffset next = time.GetUtcNow() + delay;
                    Task wait = Task.Delay(delay, time, waiting.Token);
                    Volatile.Write(ref state, state with { Status = connection.Status, Message = connection.Message, NextTry = next });
                    await Task.WhenAny(wait, requested.Task);
                    cancellationToken.ThrowIfCancellationRequested();
                    await waiting.CancelAsync();
                }
                delay = delay * 2 < MaxDelay ? delay * 2 : MaxDelay;
            }
        }

        private async Task<MachineConnection> ConnectAsync(CancellationToken cancellationToken)
        {
            try { return await connector.ConnectAsync(machine, cancellationToken); }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested) { return new(MachineStatus.Unreachable, Message: error.Message); }
        }

        /// <summary>Reads the log lines away, because a connection keeps all of them until somebody does.</summary>
        private static async Task<string?> FollowAsync(MachineSource source, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (LogEntry _ in source.ReadLogsAsync(cancellationToken)) { }
                return await source.Completion.WaitAsync(cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested) { return error.Message; }
        }

        private static TaskCompletionSource NewRetry() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
