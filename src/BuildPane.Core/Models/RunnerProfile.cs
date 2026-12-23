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

    public IReadOnlyList<string> Labels { get; init; } = [];

    public string? RunnerGroup { get; init; }

    public bool Ephemeral { get; init; }

    public bool Enabled { get; init; } = true;
}
