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

    /// <summary>Fails if the runner is running. Deletes its directory only if BuildPane created it.</summary>
    /// <param name="localOnly">Do not contact GitHub; the runner stays listed there as offline.</param>
    Task RemoveAsync(
        string runnerId,
        SecretValue? removalToken,
        bool localOnly,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the runner binaries, keeping registration and hooks. Fails if the runner is running.</summary>
    /// <returns>The installed version, which is unchanged when already current.</returns>
    Task<string> UpdateAsync(
        string runnerId,
        IProgress<ProvisioningProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
