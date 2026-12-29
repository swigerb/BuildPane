using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Starts workflows by hand through the GitHub CLI. Failures are <see cref="BuildsException"/>.</summary>
public interface IWorkflowsClient
{
    /// <summary>The workflows that can be started by hand, as they are on the default branch, where GitHub looks for them.</summary>
    Task<StartableWorkflows> GetStartableAsync(GitHubRepository repository, CancellationToken cancellationToken = default);

    /// <summary>The same workflow as another branch has it, which can have other inputs. Null when it cannot be started there.</summary>
    Task<ManualWorkflow?> GetOnBranchAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, CancellationToken cancellationToken = default);

    /// <returns>The ID of the new run, or null when GitHub does not say, as older GitHub Enterprise servers don't.</returns>
    Task<long?> StartAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, IReadOnlyDictionary<string, string> inputs, CancellationToken cancellationToken = default);
}
