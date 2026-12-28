using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Connects to the daemon of another machine through <c>buildpane relay</c> there.</summary>
public interface IMachineConnector
{
    /// <summary>Never asks anything and gives up after a while. Problems are results, not exceptions.</summary>
    Task<MachineConnection> ConnectAsync(MachineProfile machine, CancellationToken cancellationToken = default);
}

/// <param name="Source">Set only when connected; the caller disposes it, which ends the connection.</param>
/// <param name="Message">What is wrong and what to do about it. May contain text from the other machine.</param>
public sealed record MachineConnection(MachineStatus Status, IDashboardSource? Source = null, string? Message = null);
