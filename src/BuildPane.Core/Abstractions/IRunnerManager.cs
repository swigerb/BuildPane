using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Multi-step operations behind <c>init</c> and <c>runner add|remove|update</c>.</summary>
public interface IRunnerManager
{
    /// <summary>
    /// Downloads, extracts, registers, installs hooks and saves the profile, undoing completed steps on failure. The
    /// caller has already shown the public repository warning.
    /// </summary>
    Task<ProvisioningResult> AddAsync(
        AddRunnerRequest request,
        IProgress<ProvisioningProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks this home's supervisor to stop the runner and waits until the runner's lock is
    /// free; fails if the lock is held while nothing supervises this home. If the
    /// removal fails or is canceled before the runner is unregistered, the supervisor starts it again. Deletes its
    /// directory only if BuildPane created it.
    /// </summary>
    /// <param name="localOnly">Do not contact GitHub; the runner stays listed there as offline.</param>
    /// <param name="mode">What happens to an active job.</param>
    /// <param name="waiting">Called at most once, when the runner has to be stopped first.</param>
    Task RemoveAsync(
        string runnerId,
        SecretValue? removalToken,
        bool localOnly,
        StopMode mode = StopMode.Drain,
        Action? waiting = null,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the runner binaries, keeping registration and hooks. Fails if the runner is running.</summary>
    /// <returns>The installed version, which is unchanged when already current.</returns>
    Task<string> UpdateAsync(
        string runnerId,
        IProgress<ProvisioningProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
