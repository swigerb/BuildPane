using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Takes over runners that were installed and registered without BuildPane.</summary>
public interface IRunnerImporter
{
    /// <summary>Reads the runner's settings, never its credentials. Changes nothing.</summary>
    /// <exception cref="BuildPaneException">
    /// The folder has no registered runner, cannot be used, or its runner is running or installed as a service.
    /// </exception>
    Task<InstalledRunner> InspectAsync(string directory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs the job hooks, chaining existing ones, and saves the profile. Does not contact GitHub. The folder
    /// stays the user's: removing the runner later does not delete it.
    /// </summary>
    Task<ImportResult> ImportAsync(ImportRunnerRequest request, CancellationToken cancellationToken = default);
}

/// <param name="Hooks">Hook problems do not fail an import; show the message to the user.</param>
public sealed record ImportResult(RunnerProfile Profile, HookStatus Hooks);
