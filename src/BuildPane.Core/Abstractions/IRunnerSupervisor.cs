using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Owns one runner's listener process. All members are thread-safe.</summary>
public interface IRunnerSupervisor : IAsyncDisposable
{
    RunnerProfile Profile { get; }

    /// <summary>Latest state; replaced, never mutated.</summary>
    RunnerState State { get; }

    /// <summary>Begins supervising and returns without waiting for the runner to connect.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes when the listener has exited. A second call with <see cref="StopMode.CancelJobs"/> overrides a drain
    /// in progress. Canceling the token abandons the wait, not the stop.
    /// </summary>
    Task StopAsync(StopMode mode, CancellationToken cancellationToken = default);

    /// <summary>Restarts once idle, and also leaves <c>Faulted</c>, <c>BackingOff</c> and <c>NeedsRegistration</c>.</summary>
    Task RestartAsync(CancellationToken cancellationToken = default);

    Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// Supervises every enabled runner in the configuration, and follows changes to it until stopped. A runner that is
/// disabled or removed finishes its job first, or cancels it if its profile says so.
/// </summary>
public interface IRunnerFleet : IAsyncDisposable
{
    /// <summary>In configuration order.</summary>
    IReadOnlyList<RunnerState> States { get; }

    /// <summary>One runner failing to start does not stop the others. The caller must hold the supervision lease.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(StopMode mode, CancellationToken cancellationToken = default);

    /// <returns>False when the id is unknown.</returns>
    Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default);

    Task<bool> SetPausedAsync(string runnerId, bool paused, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
