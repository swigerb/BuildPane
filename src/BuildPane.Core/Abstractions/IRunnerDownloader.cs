using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public interface IRunnerDownloader
{
    /// <summary>Finds the latest release for this machine's operating system and architecture.</summary>
    /// <exception cref="BuildPaneException">No asset fits, or its SHA-256 is missing or ambiguous.</exception>
    Task<RunnerRelease> GetLatestReleaseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the path of a verified archive, downloading it if needed. A cached archive is hashed again, and nothing
    /// is left at the final path if verification fails.
    /// </summary>
    Task<string> DownloadAsync(
        RunnerRelease release,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts into a new or empty directory. Entries that would land outside it, including through links, abort the
    /// extraction and remove what was written.
    /// </summary>
    Task ExtractAsync(string archivePath, string destinationDirectory, CancellationToken cancellationToken = default);
}
