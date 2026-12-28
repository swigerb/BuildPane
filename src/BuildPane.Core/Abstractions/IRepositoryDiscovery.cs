using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Finds repositories whose workflows use self-hosted runners, through the GitHub CLI.</summary>
public interface IRepositoryDiscovery
{
    /// <summary>Checks the repositories the signed-in account can reach: first its own, then others, each with the newest pushes first.</summary>
    Task<DiscoveryResult> FindAsync(string gitHubUrl, int limit, CancellationToken cancellationToken = default);
}

/// <param name="Checked">How many repositories were looked at.</param>
/// <param name="More">Whether the account can have more repositories than were looked at.</param>
/// <param name="Problem">Why the search ended early or missed something. What was found until then is still in the result.</param>
public sealed record DiscoveryResult(IReadOnlyList<DiscoveredRepository> Repositories, int Checked, bool More, string? Problem = null);

/// <param name="Use">Never <see cref="SelfHostedUse.No"/>.</param>
/// <param name="Labels">What the workflows ask for in <c>runs-on</c>, without labels of GitHub-hosted runners.</param>
/// <param name="CanAdminister">Only an administrator of a repository can add a runner to it.</param>
public sealed record DiscoveredRepository(GitHubRepository Repository, RepositoryVisibility Visibility, bool CanAdminister, SelfHostedUse Use, IReadOnlyList<string> Labels);

public enum SelfHostedUse
{
    No,

    /// <summary>An expression decides, such as a variable or an input, or only a runner group is named.</summary>
    Possible,
    Yes,
}
