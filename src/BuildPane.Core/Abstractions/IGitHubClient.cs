using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public enum GitHubCliStatus
{
    NotInstalled,
    NotAuthenticated,
    Authenticated,
}

public enum RunnerTokenKind
{
    Registration,
    Removal,
}

/// <summary>Uses the GitHub CLI for anything that needs credentials, and anonymous HTTP otherwise.</summary>
public interface IGitHubClient
{
    Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default);

    /// <summary>Tokens expire after an hour; request one right before using it.</summary>
    /// <exception cref="RegistrationTokenRequiredException">The CLI is missing, signed out or lacks permission.</exception>
    Task<SecretValue> CreateRunnerTokenAsync(
        RunnerTokenKind kind,
        RunnerScope scope,
        string target,
        string gitHubUrl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Falls back to an anonymous request, which can prove that a repository is public but not that it is private.
    /// Returns <see cref="RepositoryVisibility.Unknown"/> instead of throwing when it cannot tell.
    /// </summary>
    Task<RepositoryVisibility> GetVisibilityAsync(
        string repository,
        string gitHubUrl,
        CancellationToken cancellationToken = default);

    /// <summary>Custom labels of a registered runner through signed-in gh, or null when they cannot be read.</summary>
    Task<IReadOnlyList<string>?> GetRunnerLabelsAsync(
        RunnerScope scope,
        string target,
        string gitHubUrl,
        long runnerId,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>Until when GitHub gives jobs to a runner version, or null when it cannot be asked. Needs admin access to the target.</summary>
    Task<RunnerVersionSupport?> GetRunnerVersionSupportAsync(
        RunnerScope scope,
        string target,
        string gitHubUrl,
        string version,
        CancellationToken cancellationToken = default) => Task.FromResult<RunnerVersionSupport?>(null);

    /// <summary>Gets public release metadata through signed-in gh, or returns null when gh is unavailable.</summary>
    Task<string?> GetLatestRunnerReleaseAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
}
