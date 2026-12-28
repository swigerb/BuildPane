using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>
/// Makes sure only one process supervises runners. Leases are operating system file locks, so they end with their
/// process and never need cleaning up.
/// </summary>
public interface ISupervisorLock
{
    /// <summary>Lease for all runners of this BuildPane home, or null when another process has it.</summary>
    IDisposable? TryAcquire();

    /// <summary>Lease for one runner directory, which guards against a second BuildPane home using it.</summary>
    IDisposable? TryAcquireRunner(RunnerProfile profile);

    /// <summary>Exclusive cleanup lease; supervisors must not start a listener while this lease is held.</summary>
    IDisposable? TryAcquireCleaning(RunnerProfile profile) => new NoopCleaningLease();

    /// <summary>Whether some process, including this one, holds the home lease.</summary>
    bool IsHeld();

    /// <summary>
    /// Whether the process that holds the home lease loads added runners and lets go of removed ones while it runs.
    /// False when nothing holds it, and for BuildPane 0.2 and older, which can still be running after an update.
    /// </summary>
    bool FollowsConfiguration() => IsHeld();

    private sealed class NoopCleaningLease : IDisposable { public void Dispose() { } }
}
