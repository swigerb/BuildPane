using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Looks for a newer release of BuildPane on GitHub.</summary>
public interface IUpdateChecker
{
    /// <summary>
    /// Asks GitHub at most once a day, for all processes together, and otherwise uses the last answer. Never fails, and
    /// does nothing when <see cref="BuildPaneSettings.CheckForUpdates"/> is off.
    /// </summary>
    /// <returns>The newer release, or null. A prerelease only for someone who uses one.</returns>
    Task<ReleaseVersion?> FindAsync(string current, CancellationToken cancellationToken = default);

    /// <summary>Asks GitHub now, whatever the setting says.</summary>
    /// <exception cref="BuildPaneException">GitHub could not be asked.</exception>
    Task<ReleaseVersion?> CheckAsync(string current, CancellationToken cancellationToken = default);
}
