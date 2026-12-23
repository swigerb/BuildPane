using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>
/// Wraps the runner's own configuration script. Tokens are passed through the environment, never as arguments.
/// </summary>
public interface IRunnerRegistrar
{
    /// <summary>True when the runner directory holds a local registration. Credential files are never opened.</summary>
    bool IsRegistered(RunnerProfile profile);

    Task RegisterAsync(
        RunnerProfile profile,
        SecretValue registrationToken,
        bool replace,
        CancellationToken cancellationToken = default);

    /// <param name="removalToken">
    /// Null removes only the local registration and leaves an offline runner on GitHub.
    /// </param>
    Task UnregisterAsync(
        RunnerProfile profile,
        SecretValue? removalToken,
        CancellationToken cancellationToken = default);
}
