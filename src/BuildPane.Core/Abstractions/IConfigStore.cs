using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public interface IConfigStore
{
    /// <summary>Returns defaults when the file does not exist.</summary>
    /// <exception cref="ConfigException">The file is unreadable or invalid.</exception>
    Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads, changes, validates and atomically replaces the file while holding a lock shared by all BuildPane
    /// processes. <paramref name="update"/> must be free of side effects.
    /// </summary>
    Task<BuildPaneConfig> UpdateAsync(
        Func<BuildPaneConfig, BuildPaneConfig> update,
        CancellationToken cancellationToken = default);
}
