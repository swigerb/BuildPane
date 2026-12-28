namespace BuildPane.Core.Models;

/// <summary>What a runner's own settings say about it. A property is null when the settings do not have a usable value.</summary>
public sealed record InstalledRunner
{
    public required string Directory { get; init; }
    public long? AgentId { get; init; }
    public string? Name { get; init; }

    /// <summary>Full address the runner is registered with, such as <c>https://github.com/owner/repo</c>.</summary>
    public string? RegistrationUrl { get; init; }

    public string? WorkDirectory { get; init; }

    /// <summary>Null for the default group.</summary>
    public string? RunnerGroup { get; init; }

    public bool Ephemeral { get; init; }
}

/// <summary>Where a runner is registered.</summary>
public sealed record RegistrationTarget(RunnerScope Scope, string Target, string GitHubUrl)
{
    /// <exception cref="BuildPaneException">The address is not a repository or organization.</exception>
    public static RegistrationTarget Parse(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
            throw new BuildPaneException("The registration address must be a repository or organization URL, such as https://github.com/owner/repo.") { Code = ErrorCodes.InvalidArgument };
        string[] parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].Equals("enterprises", StringComparison.OrdinalIgnoreCase))
            throw new BuildPaneException("Enterprise runners are not supported; only repository and organization runners are.");
        if (parts.Length is not (1 or 2))
            throw new BuildPaneException("The registration address must be a repository or organization URL, such as https://github.com/owner/repo.") { Code = ErrorCodes.InvalidArgument };
        return new(parts.Length == 2 ? RunnerScope.Repository : RunnerScope.Organization, string.Join('/', parts), uri.GetLeftPart(UriPartial.Authority));
    }
}

public sealed record ImportRunnerRequest
{
    public required string Directory { get; init; }
    public required string Name { get; init; }
    public required RegistrationTarget Registration { get; init; }
    public required string WorkDirectory { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
    public string? RunnerGroup { get; init; }
    public bool Ephemeral { get; init; }
}
