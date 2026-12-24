using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public interface IHookManager
{
    /// <summary>
    /// Generates the hook scripts and points the runner's <c>.env</c> file at them, chaining hooks the user already
    /// had. Idempotent. Takes effect when the runner next starts.
    /// </summary>
    Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default);

    /// <summary>Refreshes only scripts and .env entries still owned by BuildPane.</summary>
    Task<HookStatus> RefreshAsync(RunnerProfile profile, CancellationToken cancellationToken = default) => GetStatusAsync(profile, cancellationToken);

    /// <summary>Puts back the previous hook settings and removes the scripts. Idempotent.</summary>
    Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default);

    Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default);
}

public interface IHookEventReader
{
    /// <summary>
    /// Yields and deletes queued events, oldest first, then waits for more. Malformed, oversized and foreign files are
    /// discarded without ending the stream.
    /// </summary>
    IAsyncEnumerable<HookEvent> ReadAllAsync(string runnerId, CancellationToken cancellationToken = default);
}
