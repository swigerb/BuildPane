using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Local connection between a supervising daemon and attached dashboards. See docs/architecture.md.</summary>
public interface IRunnerBridge
{
    /// <summary>
    /// Accepts clients until canceled. The caller must hold the supervision lease. Clients cannot slow down or stop
    /// <paramref name="source"/>, except through an accepted command.
    /// </summary>
    Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default);

    /// <summary>On success the first snapshot has already been received.</summary>
    Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a <see cref="Ipc.RelayGreeting"/>, then passes the daemon's protocol through until either side closes.
    /// </summary>
    /// <returns>False when there is no daemon to talk to.</returns>
    Task<bool> RelayAsync(Stream input, Stream output, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

public enum BridgeConnectStatus
{
    Connected,
    NotRunning,

    /// <summary>The endpoint exists but did not answer in time.</summary>
    Unresponsive,
    IncompatibleVersion,
    AccessDenied,

    /// <summary>The daemon has reached its client limit.</summary>
    Busy,
}

/// <param name="Source">Set only when connected; the caller disposes it, which detaches.</param>
/// <param name="PeerProtocol">The daemon's protocol version, when that is why it refused.</param>
public sealed record BridgeConnection(BridgeConnectStatus Status, IDashboardSource? Source = null, string? Message = null, int? PeerProtocol = null);
