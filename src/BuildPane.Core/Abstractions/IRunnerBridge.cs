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
public sealed record BridgeConnection(BridgeConnectStatus Status, IDashboardSource? Source = null, string? Message = null);
