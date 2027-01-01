namespace BuildPane.Core.Models;

public enum RunnerScope
{
    Repository,
    Organization,
}

/// <summary>A configured runner, as stored in config.json. Contains no credentials.</summary>
public sealed record RunnerProfile
{
    /// <summary>Stable lowercase slug (<c>[a-z0-9-]</c>) used in file names, IPC and history.</summary>
    public required string Id { get; init; }

    /// <summary>Name shown on GitHub.</summary>
    public required string Name { get; init; }

    public required RunnerScope Scope { get; init; }

    /// <summary><c>owner/repo</c> for a repository, or the organization login.</summary>
    public required string Target { get; init; }

    /// <summary>Runner root. Must not contain whitespace: the runner passes script paths to bash unquoted.</summary>
    public required string InstallDirectory { get; init; }

    /// <summary>Absolute, or relative to <see cref="InstallDirectory"/>.</summary>
    public string WorkDirectory { get; init; } = "_work";

    public string GitHubUrl { get; init; } = "https://github.com";

    /// <summary>Custom labels only; <see cref="RunnerLabels.Effective"/> adds the ones GitHub assigns.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    public string? RunnerGroup { get; init; }

    public bool Ephemeral { get; init; }

    /// <summary>Limits for the jobs of this runner, in place of <see cref="BuildPaneSettings.Jobs"/>.</summary>
    public JobLimitSettings? Jobs { get; init; }

    /// <summary>False leaves the runner out of supervision and the dashboard.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Paused by the user. The runner stays visible as <see cref="RunnerStatus.Paused"/> but is not started. Stored here
    /// so that it survives a reboot and can be changed while nothing is supervising.
    /// </summary>
    public bool Paused { get; init; }

    /// <summary>
    /// Set while <c>runner remove</c> waits for a supervisor to let go of the runner, and says what to do with its job.
    /// The runner is not started while this is set.
    /// </summary>
    public StopMode? Removing { get; init; }
}
